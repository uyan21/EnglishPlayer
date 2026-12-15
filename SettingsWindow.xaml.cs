using System.Windows;

namespace EnglishPlayer;

public partial class SettingsWindow : Window
{
    readonly AppSettings _s;

    public SettingsWindow(AppSettings s)
    {
        InitializeComponent();
        _s = s;
        RCli.IsChecked = s.Backend != "api";
        RApi.IsChecked = s.Backend == "api";
        ModelBox.ItemsSource = AppSettings.Models;
        ModelBox.SelectedItem = s.ModelOption;
        UpdChk.IsChecked = s.CheckUpdates;
        bool saved = AppSettings.HasSavedKey;
        bool usable = AppSettings.LoadApiKey() != null;
        KeyHint.Text = saved && !usable
            ? "저장된 키를 이 PC에서 풀 수 없어요"
            : saved ? "키 저장됨"
            : Environment.GetEnvironmentVariable("ANTHROPIC_API_KEY") != null ? "ANTHROPIC_API_KEY 사용 중"
            : "";
        VersionText.Text = $"영어 듣기 플레이어 v{UpdateCheck.CurrentVersion} · {UpdateCheck.ModeLabel}";
        Loaded += async (_, _) => { await RefreshLogin(); await RefreshYouTube(); };
    }

    async Task RefreshLogin()
    {
        LoginText.Text = "확인 중…";
        var (st, detail) = await ClaudeAuth.CheckAsync();
        LoginText.Text = st switch
        {
            ClaudeAuth.State.LoggedIn => $"로그인됨 ({detail})",
            ClaudeAuth.State.LoggedOut => "로그인 안 됨",
            ClaudeAuth.State.NotInstalled => "Claude Code가 설치되어 있지 않아요",
            _ => "확인 실패: " + detail,
        };
    }

    async void CheckUpdate_Click(object s, RoutedEventArgs e)
    {
        var baseText = $"영어 듣기 플레이어 v{UpdateCheck.CurrentVersion} · {UpdateCheck.ModeLabel}";
        if (!UpdateCheck.IsInstalled && !UpdateCheck.IsPortableZip)
        {
            VersionText.Text = baseText + " — 개발 빌드라 업데이트를 확인하지 않아요";
            return;
        }
        BCheckUpd.IsEnabled = false;
        VersionText.Text = baseText + " — 확인 중…";
        var rel = await UpdateCheck.CheckAsync(AppSettings.Load(), force: true);
        BCheckUpd.IsEnabled = true;
        if (rel == null) { VersionText.Text = baseText + " — 최신 버전이에요"; return; }
        VersionText.Text = baseText + $" — 새 버전 v{rel.Version}";
        (Owner as MainWindow)?.ShowUpdate(rel);
    }

    async void CheckLogin_Click(object s, RoutedEventArgs e) => await RefreshLogin();

    async void Login_Click(object s, RoutedEventArgs e)
    {
        var w = new LoginWindow { Owner = this };
        w.ShowDialog();
        await RefreshLogin();
    }

    async Task RefreshYouTube()
    {
        YtLoginText.Text = "확인 중…";
        try
        {
            bool on = await YouTubeAuth.CheckAsync(this);
            var f = AppSettings.Load(); f.YouTubeSignedIn = on; f.Save();
            YtLoginText.Text = on ? "로그인됨" : "로그인 안 됨";
            BYtLogout.IsEnabled = on;
        }
        catch (Exception ex) { YtLoginText.Text = "확인 실패: " + ex.Message; }
    }

    async void YtLogin_Click(object s, RoutedEventArgs e)
    {
        new YouTubeLoginWindow { Owner = this }.ShowDialog();
        await RefreshYouTube();
    }

    async void YtLogout_Click(object s, RoutedEventArgs e)
    {
        try { await YouTubeAuth.SignOutAsync(this); } catch (Exception ex) { YtLoginText.Text = ex.Message; return; }
        await RefreshYouTube();
    }

    async void UpdateYtDlp_Click(object s, RoutedEventArgs e)
    {
        YtText.Text = "업데이트 중…";
        try { YtText.Text = await YouTube.UpdateYtDlpAsync(); }
        catch (Exception ex) { YtText.Text = ex.Message; }
    }

    void Save_Click(object s, RoutedEventArgs e)
    {
        var fresh = AppSettings.Load();
        fresh.Backend = RApi.IsChecked == true ? "api" : "cli";
        if (ModelBox.SelectedItem is ModelOption m) fresh.Model = m.Key;
        fresh.CheckUpdates = UpdChk.IsChecked == true;
        fresh.Save();
        if (ClearKey.IsChecked == true) AppSettings.SaveApiKey(null);
        else if (KeyBox.Password.Length > 0) AppSettings.SaveApiKey(KeyBox.Password);
        if (fresh.Backend == "api" && AppSettings.LoadApiKey() == null)
            MessageBox.Show(this, "API 키가 없어요", "설정", MessageBoxButton.OK, MessageBoxImage.Information);
        DialogResult = true;
    }
}
