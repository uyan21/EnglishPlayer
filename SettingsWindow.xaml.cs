using System.Windows;

namespace EnglishPlayer;

public partial class SettingsWindow : Window
{
    readonly AppSettings _s;

    public SettingsWindow(AppSettings s)
    {
        InitializeComponent();
        MaxHeight = SystemParameters.WorkArea.Height;   // small screens: scroll instead of clipping
        _s = s;
        _loading = true;
        (s.Backend switch { "api" => RApi, "agy" => RAgy, "codex" => RCodex, "grok" => RGrok, _ => RCli }).IsChecked = true;
        _loading = false;
        ModelBox.ItemsSource = AppSettings.ModelsFor(s.Backend);
        ModelBox.SelectedItem = s.ModelOption;
        ConcBox.ItemsSource = Enumerable.Range(1, 8).ToList();
        ConcBox.SelectedItem = Math.Clamp(s.MaxConcurrent, 1, 8);
        UpdChk.IsChecked = s.CheckUpdates;
        bool saved = AppSettings.HasSavedKey;
        bool usable = AppSettings.LoadApiKey() != null;
        KeyHint.Text = saved && !usable
            ? "저장된 키를 이 PC에서 풀 수 없어요"
            : saved ? "키 저장됨"
            : Environment.GetEnvironmentVariable("ANTHROPIC_API_KEY") != null ? "ANTHROPIC_API_KEY 사용 중"
            : "";
        VersionText.Text = $"영어 듣기 플레이어 v{UpdateCheck.CurrentVersion} · {UpdateCheck.ModeLabel}";
        Loaded += async (_, _) => { _ = ShowUsages(); await RefreshLogin(); await RefreshYouTube(); };
    }

    /// <summary>Remaining quota next to each engine's radio button.</summary>
    async Task ShowUsages()
    {
        foreach (var (be, rb, name) in new[] { ("cli", RCli, "Claude Code (구독)"), ("agy", RAgy, "Antigravity (Google 구독)"), ("codex", RCodex, "Codex (ChatGPT 구독)") })
        {
            if (!Engines.Installed(be)) continue;
            var u = await Engines.UsageAsync(be);
            if (u != null) rb.Content = $"{name}  ·  {u.Text.Substring(u.Text.IndexOf(' ') + 1)}";
        }
    }

    bool _loading = true;
    string SelBackend => RApi.IsChecked == true ? "api" : RAgy.IsChecked == true ? "agy" : RCodex.IsChecked == true ? "codex" : RGrok.IsChecked == true ? "grok" : "cli";

    async void Backend_Changed(object s, RoutedEventArgs e)
    {
        if (_loading) return;
        var be = SelBackend;
        var saved = AppSettings.Load();
        saved.Backend = be;
        ModelBox.ItemsSource = AppSettings.ModelsFor(be);
        ModelBox.SelectedItem = saved.ModelOption;
        await RefreshLogin();
    }

    async Task RefreshLogin()
    {
        var be = SelBackend;
        bool claude = be == "cli";
        LoginHead.Text = be switch { "agy" => "Antigravity 상태", "codex" => "Codex 로그인", "grok" => "Grok 로그인", "api" => "Claude Code 로그인", _ => "Claude Code 로그인" };
        BLogin.Visibility = BCheckLogin.Visibility = (claude || be == "api") ? Visibility.Visible : Visibility.Collapsed;
        if (be is "agy" or "codex" or "grok")
        {
            LoginText.Text = "확인 중…";
            var (os, od) = await ClaudeAuth.CheckOtherAsync(be);
            if (SelBackend != be) return;
            LoginText.Text = os switch
            {
                ClaudeAuth.State.LoggedIn => $"로그인됨 ({od})",
                ClaudeAuth.State.LoggedOut => $"로그인 안 됨 — 터미널에서 {be} login",
                ClaudeAuth.State.NotInstalled => $"{be}가 설치되어 있지 않아요",
                _ => od,
            };
            return;
        }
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
        fresh.Backend = SelBackend;
        if (ModelBox.SelectedItem is ModelOption m) fresh.CurrentModelKey = m.Key;
        fresh.CheckUpdates = UpdChk.IsChecked == true;
        if (ConcBox.SelectedItem is int n) fresh.MaxConcurrent = n;
        fresh.Save();
        if (ClearKey.IsChecked == true) AppSettings.SaveApiKey(null);
        else if (KeyBox.Password.Length > 0) AppSettings.SaveApiKey(KeyBox.Password);
        if (fresh.Backend == "api" && AppSettings.LoadApiKey() == null)
            MessageBox.Show(this, "API 키가 없어요", "설정", MessageBoxButton.OK, MessageBoxImage.Information);
        DialogResult = true;
    }
}
