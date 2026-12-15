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
            ? "저장된 키가 있지만 이 PC에서는 풀 수 없어요(다른 PC에서 저장됨). 다시 넣어 주세요."
            : saved ? "키가 저장되어 있어요. 바꾸려면 새 키를 넣으세요."
            : Environment.GetEnvironmentVariable("ANTHROPIC_API_KEY") != null ? "환경 변수 ANTHROPIC_API_KEY를 쓰고 있어요."
            : "이 PC의 Windows 계정으로 암호화해 저장해요.";
        VersionText.Text = $"영어 듣기 플레이어 v{UpdateCheck.CurrentVersion}" + (Util.PortableData != null ? " · 포터블 모드(data 폴더)" : "");
        Loaded += async (_, _) => { await RefreshLogin(); await RefreshYouTube(); };
    }

    async Task RefreshLogin()
    {
        LoginText.Text = "확인 중…";
        var (st, detail) = await ClaudeAuth.CheckAsync();
        LoginText.Text = st switch
        {
            ClaudeAuth.State.LoggedIn => $"로그인됨 ({detail})",
            ClaudeAuth.State.LoggedOut => "로그인 안 됨 — [로그인…]을 눌러 주세요",
            ClaudeAuth.State.NotInstalled => "Claude Code가 설치되어 있지 않아요",
            _ => "확인 실패: " + detail,
        };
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
            YtLoginText.Text = on ? "유튜브 로그인됨 (Premium이면 광고 없이 재생)" : "로그인 안 됨 — 광고가 나올 수 있어요";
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
            MessageBox.Show(this, "API 방식인데 키가 없어요. 번역하려면 키를 넣어 주세요.", "설정", MessageBoxButton.OK, MessageBoxImage.Information);
        DialogResult = true;
    }
}
