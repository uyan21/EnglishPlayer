using System.Windows;
using System.Windows.Controls;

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
        ConcBox.ItemsSource = Enumerable.Range(1, 16).ToList();
        ConcBox.SelectedItem = Math.Clamp(s.MaxConcurrent, 1, 16);
        UpdChk.IsChecked = s.CheckUpdates;
        ScrollChk.IsChecked = s.AutoScroll;
        CtxChk.IsChecked = s.ContextAi;
        CreditBox.Text = s.ApiCredit is { } cr ? cr.ToString("0.##", System.Globalization.CultureInfo.InvariantCulture) : "";
        ShowSpent();
        SkipChk.IsChecked = s.SkipSilence;
        bool saved = AppSettings.HasSavedKey;
        bool usable = AppSettings.LoadApiKey() != null;
        KeyHint.Text = saved && !usable
            ? "저장된 키를 이 PC에서 풀 수 없어요"
            : saved ? "키 저장됨"
            : Environment.GetEnvironmentVariable("ANTHROPIC_API_KEY") != null ? "ANTHROPIC_API_KEY 사용 중"
            : "";
        VersionText.Text = $"영어 듣기 플레이어 v{UpdateCheck.CurrentVersion} · {UpdateCheck.ModeLabel}{(YouTube.YtDlpVersion is { } yv ? " · yt-dlp " + yv : "")}";
        BuildLoginRows();
        BApiKey.Visibility = s.Backend == "api" ? Visibility.Visible : Visibility.Collapsed;
        Loaded += async (_, _) => { _ = ShowUsages(); await Task.WhenAll(RefreshLogin(), RefreshYouTube()); };
    }

    /// <summary>Remaining quota next to each engine's radio button.</summary>
    async Task ShowUsages()
    {
        var shown = new List<(RadioButton rb, string name, EngineUsage u)>();
        void Draw((RadioButton rb, string name, EngineUsage u) x)
        {
            x.rb.Content = new TextBlock { Text = $"{x.name}  ·  {x.u.Full(DateTimeOffset.Now)}", TextWrapping = TextWrapping.Wrap };
            x.rb.ToolTip = x.u.Tip;
        }
        foreach (var (be, rb, name) in new[] { ("cli", RCli, "Claude Code (구독)"), ("agy", RAgy, "Antigravity (Google 구독)"), ("codex", RCodex, "Codex (ChatGPT 구독)"), ("grok", RGrok, "Grok (xAI 구독)") })
        {
            if (!Engines.Installed(be)) continue;
            var u = await Engines.UsageAsync(be);
            if (u == null) continue;
            shown.Add((rb, name, u)); Draw(shown[^1]);
        }
        if (shown.Count == 0 || !IsVisible) return;
        // the countdowns go down each minute while 설정 is open (from these answers, no new run)
        var tick = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromMinutes(1) };
        tick.Tick += (_, _) => shown.ForEach(Draw);
        tick.Start();
        Closed += (_, _) => tick.Stop();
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
        BApiKey.Visibility = be == "api" ? Visibility.Visible : Visibility.Collapsed;
        await Task.CompletedTask;
    }

    static readonly (string be, string name)[] LoginEngines = [("cli", "Claude Code"), ("agy", "Antigravity"), ("codex", "Codex"), ("grok", "Grok")];
    readonly Dictionary<string, (TextBlock status, Button login)> _loginRows = new();

    /// <summary>One row per CLI engine, whatever engine is selected: name, state, [로그인].</summary>
    void BuildLoginRows()
    {
        foreach (var (be, name) in LoginEngines)
        {
            var row = new DockPanel { Margin = new Thickness(0, 4, 0, 0) };
            var btn = new Button { Content = "로그인", Margin = new Thickness(6, 0, 0, 0), Tag = be };
            btn.Click += Login_Click;
            DockPanel.SetDock(btn, Dock.Right);
            var label = new TextBlock { Text = name, Width = 120, VerticalAlignment = VerticalAlignment.Center, Foreground = (System.Windows.Media.Brush)FindResource("Text") };
            var status = new TextBlock { Text = "—", VerticalAlignment = VerticalAlignment.Center, TextWrapping = TextWrapping.Wrap, Foreground = (System.Windows.Media.Brush)FindResource("Dim") };
            row.Children.Add(btn); row.Children.Add(label); row.Children.Add(status);
            LoginRows.Children.Add(row);
            _loginRows[be] = (status, btn);
        }
    }

    /// <summary>All engines checked in parallel (hidden processes).</summary>
    Task RefreshLogin() => Task.WhenAll(LoginEngines.Select(x => RefreshLoginRow(x.be)));

    async Task RefreshLoginRow(string be)
    {
        var (status, btn) = _loginRows[be];
        status.Text = "확인 중";
        var (st, _) = be == "cli" ? await ClaudeAuth.CheckAsync() : await ClaudeAuth.CheckOtherAsync(be);
        if ((Environment.GetEnvironmentVariable("EP_TEST_MISSING") ?? "").Split(',').Contains(be)) st = ClaudeAuth.State.NotInstalled;   // test hook
        btn.Content = st == ClaudeAuth.State.NotInstalled ? "설치" : "로그인";
        status.Text = st switch
        {
            ClaudeAuth.State.LoggedIn => "로그인됨",
            ClaudeAuth.State.LoggedOut => "설치됨 (로그인 필요)",
            ClaudeAuth.State.NotInstalled => "설치 안 됨",
            _ => "설치됨 (확인 실패)",
        };
    }

    void PatchNotes_Click(object s, RoutedEventArgs e) => (Owner as MainWindow)?.ShowPatchNotes(this);

    async void CheckUpdate_Click(object s, RoutedEventArgs e)
    {
        var baseText = $"영어 듣기 플레이어 v{UpdateCheck.CurrentVersion} · {UpdateCheck.ModeLabel}";
        if (!UpdateCheck.IsInstalled && !UpdateCheck.IsPortableZip)
        {
            VersionText.Text = baseText + " — 개발 빌드라 업데이트를 확인하지 않아요";
            return;
        }
        BCheckUpd.IsEnabled = false;
        VersionText.Text = baseText + " — 확인 중";
        var rel = await UpdateCheck.CheckAsync(AppSettings.Load(), force: true);
        BCheckUpd.IsEnabled = true;
        if (rel == null) { VersionText.Text = baseText + " — 최신 버전이에요"; return; }
        VersionText.Text = baseText + $" — 새 버전 v{rel.Version}";
        (Owner as MainWindow)?.ShowUpdate(rel);
    }

    async void CheckLogin_Click(object s, RoutedEventArgs e)
    {
        BCheckLogin.IsEnabled = false;
        EngineSetup.RefreshPath();
        await Task.WhenAll(RefreshLogin(), Engines.RefreshAllAsync(force: true));   // a fresh login makes the engine usable at once
        (Owner as MainWindow)?.EnginesChanged();
        BCheckLogin.IsEnabled = true;
    }

    /// <summary>"사용한 금액 $x.xx (앱 계산)" for the saved key.</summary>
    void ShowSpent()
    {
        var t = ApiCost.Current();
        SpentText.Text = t == null ? "사용한 금액 — (API 키 없음)" : $"사용한 금액 {(t.Approx ? "약 " : "")}{ApiCost.Usd(t.Usd)} (앱 계산)";
        BCostReset.IsEnabled = t is { Usd: > 0 };
    }

    void CostReset_Click(object s, RoutedEventArgs e)
    {
        if (AppSettings.LoadApiKey() is not { } k) return;
        if (MessageBox.Show(this, "사용한 금액을 0부터 다시 셀까요?\n콘솔에서 크레딧을 확인한 직후에 시작 크레딧과 함께 맞춰 두면 좋아요.", "API 사용 금액", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return;
        ApiCost.Reset(ApiCost.Fingerprint(k));
        ShowSpent();
    }

    void Billing_Click(object s, RoutedEventArgs e) => ChromeLink.Open("https://platform.claude.com/spending/billing");

    void ApiKey_Click(object s, RoutedEventArgs e)
    {
        try { System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("https://platform.claude.com/settings/keys") { UseShellExecute = true }); } catch { }
    }

    /// <summary>[로그인] opens the engine's own login in a console; [설치] (not installed) asks, then installs and logs in there.
    /// Closing that console re-checks the engine and refreshes the main model list.</summary>
    void Login_Click(object s, RoutedEventArgs e)
    {
        if (s is not Button { Tag: string be } btn) return;
        var (status, _) = _loginRows[be];
        bool install = (string)btn.Content == "설치";
        var name = LoginEngines.First(x => x.be == be).name;
        if (install)
        {
            var msg = $"{name}이(가) 설치되어 있지 않아요. 설치할까요?";
            if (EngineSetup.NeedsNode(be) && EngineSetup.FindNpm() == null) msg += "\nNode.js도 함께 설치해요.";
            if (!Ask(this, msg, "설치")) return;
        }
        var main = Owner as MainWindow;
        try
        {
            EngineSetup.Run(be, install, () => main?.Dispatcher.BeginInvoke(new Action(async () =>
            {
                EngineSetup.RefreshPath();
                await Engines.RefreshAsync(be, force: true);
                main.EnginesChanged();
                if (IsLoaded) await RefreshLoginRow(be);
            })));
            status.Text = install ? "설치 중" : "로그인 중";
        }
        catch (Exception ex) { status.Text = ex.Message; }
    }

    /// <summary>Small yes/no prompt in the app's dark style.</summary>
    public static bool Ask(Window owner, string text, string ok)
    {
        var w = new Window
        {
            Owner = owner, Title = owner.Title, SizeToContent = SizeToContent.WidthAndHeight, ResizeMode = ResizeMode.NoResize,
            WindowStartupLocation = WindowStartupLocation.CenterOwner, ShowInTaskbar = false,
            Background = (System.Windows.Media.Brush)owner.FindResource("Bg"), FontFamily = new System.Windows.Media.FontFamily("Malgun Gothic"),
        };
        var panel = new StackPanel { Margin = new Thickness(24, 20, 24, 18) };
        panel.Children.Add(new TextBlock { Text = text, Foreground = (System.Windows.Media.Brush)owner.FindResource("Text"), FontSize = 14, TextWrapping = TextWrapping.Wrap, MaxWidth = 420 });
        var row = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 18, 0, 0) };
        var bOk = new Button { Content = ok, IsDefault = true, Padding = new Thickness(18, 7, 18, 7), Margin = new Thickness(0, 0, 6, 0) };
        bOk.Click += (_, _) => w.DialogResult = true;
        row.Children.Add(bOk);
        row.Children.Add(new Button { Content = "취소", IsCancel = true, Padding = new Thickness(18, 7, 18, 7) });
        panel.Children.Add(row);
        w.Content = panel;
        return w.ShowDialog() == true;
    }

    async Task RefreshYouTube()
    {
        YtLoginText.Text = "확인 중";
        try
        {
            bool on = await YouTubeAuth.CheckAsync(this);
            var f = AppSettings.Load(); f.YouTubeSignedIn = on; f.Save();
            YtLoginText.Text = on ? "로그인됨" : "로그인 안 됨";
            BYtLogout.IsEnabled = on;
            BYtLogin.Visibility = on ? Visibility.Collapsed : Visibility.Visible;   // signed in: the login window would just close again
        }
        catch (Exception ex) { YtLoginText.Text = "확인 실패: " + ex.Message; }
    }

    async void YtLogin_Click(object s, RoutedEventArgs e)
    {
        if (await YouTubeAuth.CheckAsync(this)) { await RefreshYouTube(); return; }   // already signed in
        new YouTubeLoginWindow { Owner = this }.ShowDialog();
        await RefreshYouTube();
    }

    async void YtLogout_Click(object s, RoutedEventArgs e)
    {
        try { await YouTubeAuth.SignOutAsync(this); } catch (Exception ex) { YtLoginText.Text = ex.Message; return; }
        await RefreshYouTube();
    }

    void Save_Click(object s, RoutedEventArgs e)
    {
        var fresh = AppSettings.Load();
        fresh.Backend = SelBackend;
        if (ModelBox.SelectedItem is ModelOption m) fresh.CurrentModelKey = m.Key;
        fresh.CheckUpdates = UpdChk.IsChecked == true;
        fresh.AutoScroll = ScrollChk.IsChecked == true;
        fresh.ContextAi = CtxChk.IsChecked == true;
        fresh.ApiCredit = double.TryParse(CreditBox.Text.Trim().TrimStart('$'), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var credit) && credit > 0 ? credit : null;
        fresh.SkipSilence = SkipChk.IsChecked == true;
        if (ConcBox.SelectedItem is int n) fresh.MaxConcurrent = n;
        fresh.Save();
        if (ClearKey.IsChecked == true) AppSettings.SaveApiKey(null);
        else if (KeyBox.Password.Length > 0) AppSettings.SaveApiKey(KeyBox.Password);
        if (fresh.Backend == "api" && AppSettings.LoadApiKey() == null)
            MessageBox.Show(this, "API 키가 없어요", "설정", MessageBoxButton.OK, MessageBoxImage.Information);
        DialogResult = true;
    }
}
