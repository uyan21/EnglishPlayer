using System.IO;
using System.Text.RegularExpressions;
using System.Windows;
using Microsoft.Web.WebView2.Core;

namespace EnglishPlayer;

/// <summary>Google sign-in for YouTube inside the app's shared WebView2 profile, so the embedded player
/// is signed in (e.g. Premium: no ads). Closes itself with DialogResult=true once the sign-in cookies exist.</summary>
public partial class YouTubeLoginWindow : Window
{
    public bool Blocked { get; private set; }
    public string? BrowserUrl { get; init; }
    bool _triedUa, _done;

    public YouTubeLoginWindow()
    {
        InitializeComponent();
        Loaded += async (_, _) =>
        {
            try
            {
                await Web.EnsureCoreWebView2Async(await WebEnv.GetAsync());
                Web.CoreWebView2.NavigationCompleted += OnNavigated;
                Web.CoreWebView2.Navigate(YouTubeAuth.LoginUrl);
            }
            catch (Exception ex) { Info.Text = "로그인 창을 열지 못했어요: " + ex.Message; }
        };
    }

    async void OnNavigated(object? sender, CoreWebView2NavigationCompletedEventArgs e)
    {
        if (_done) return;
        var core = Web.CoreWebView2;
        var uri = new Uri(core.Source);
        Log($"youtube-login: page {uri.Host}{uri.AbsolutePath}");   // host+path only, no query (it can carry tokens)

        if (uri.Host.EndsWith("youtube.com") && await YouTubeAuth.IsSignedInAsync(core))
        {
            _done = true;
            Log("youtube-login: signed in");
            DialogResult = true;
            return;
        }
        if (uri.Host == "accounts.google.com" && await LooksBlocked(core, uri))
        {
            Log("youtube-login: google blocked the embedded browser" + (_triedUa ? " (also with plain UA)" : ""));
            if (!_triedUa)
            {
                // Retry once with the stock desktop browser UA (no "Edg/" token) — sometimes enough.
                _triedUa = true;
                core.Settings.UserAgent = Regex.Replace(core.Settings.UserAgent, @"\s+Edg/[\d.]+", "");
                core.Navigate(YouTubeAuth.LoginUrl);
                return;
            }
            Blocked = true;
            Info.Text = "구글이 이 프로그램 안에서의 로그인을 막았어요(\"안전하지 않은 브라우저\"). 이 경우 프로그램 안 재생은 광고가 나올 수 있어요. " +
                        "대신 이미 Premium으로 로그인된 기본 브라우저(크롬·엣지)에서 영상을 열 수 있어요.";
            BBrowser.Visibility = Visibility.Visible;
        }
    }

    static async Task<bool> LooksBlocked(CoreWebView2 core, Uri uri)
    {
        if (uri.AbsolutePath.Contains("rejected", StringComparison.OrdinalIgnoreCase)) return true;
        try
        {
            var r = await core.ExecuteScriptAsync(
                "(document.body&&document.body.innerText||'').match(/may not be secure|browser or app may not be secure|안전하지 않을 수 있습니다|안전하지 않은 브라우저/i)!=null");
            return r == "true";
        }
        catch { return false; }
    }

    void Browser_Click(object s, RoutedEventArgs e)
    {
        YouTubeAuth.OpenInBrowser(BrowserUrl ?? "https://www.youtube.com/");
        Close();
    }

    static void Log(string s)
    {
        try { File.AppendAllText(Path.Combine(Util.LocalData, "translate.log"), $"{DateTime.Now:yyyy-MM-dd HH:mm:ss} {s}\n"); } catch { }
    }
}
