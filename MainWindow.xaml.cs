using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using Microsoft.Win32;

namespace EnglishPlayer;

public partial class MainWindow : Window
{
    const double Pre = 0.25, Post = 0.35;

    // ---- state ----
    readonly PlaybackState _pb;   // video, lines, repeat modes, list and open sequence
    readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromMilliseconds(40) };
    bool _showEn = true, _showKo = true, _dragging;
    static readonly double[] Rates = [1.0, 0.75, 0.5, 0.25];
    int _rateIdx;   // index into Rates; S / the button steps 1 → 0.75 → 0.5 → 0.25 → 1

    IMediaBackend? _media;
    readonly LocalBackend _local;
    readonly YouTubeBackend _yt;
    AppSettings _settings = AppSettings.Load();
    internal AppSettings Settings => _settings;

    // current item
    string? _histKey;
    HistoryEntry? _hist;
    double _lastHistSave;
    double _resumeAt = -1;
    bool _pauseOnOpen;
    bool _holdPaused;   // reopened at startup: sit at the resume point until the user presses play
    bool _autoHold;   // YouTube: keep paused until the first subtitles exist (cleared when the user presses play)

    // youtube translation job
    VideoMeta? _meta;
    List<Fragment>? _frags;
    TranslationState? _state;
    CancellationTokenSource? _jobCts;
    readonly Stopwatch _openClock = new();

    static readonly Brush OnBg = (Brush)new BrushConverter().ConvertFrom("#5AA9E6")!;
    static readonly Brush OnFg = (Brush)new BrushConverter().ConvertFrom("#0B1520")!;
    static readonly Brush KoBrush = (Brush)new BrushConverter().ConvertFrom("#FFD84D")!;
    static readonly Brush DimBrush = (Brush)new BrushConverter().ConvertFrom("#8B8F98")!;

    public MainWindow()
    {
        _pb = new PlaybackState(() => _settings);
        InitializeComponent();
        YouTubeAuth.DeleteStaleCookieFiles();
        CueList.AddHandler(ScrollViewer.ScrollChangedEvent, new ScrollChangedEventHandler(CueList_Scrolled));
        System.ComponentModel.DependencyPropertyDescriptor.FromProperty(TextBlock.TextProperty, typeof(TextBlock)).AddValueChanged(SubEn, SubEn_TextChanged);
        HookSeekBar();
        _local = new LocalBackend(Player);
        _yt = new YouTubeBackend(Web);
        _yt.OnClick += () => { TogglePlay(); };
        _yt.OnKey += (key, code) => HandleKey(WebKey(key, code));
        _yt.OnEnded += () => { SaveHistory(); Dispatcher.BeginInvoke(VideoEnded); };
        _yt.OnError += code => SetStatus(code switch
        {
            101 or 150 or 152 => "퍼가기가 금지된 영상이라 여기선 재생할 수 없어요",
            100 => "영상을 찾을 수 없어요(삭제되었거나 비공개).",
            5 => "유튜브 플레이어 오류(HTML5).",
            _ => $"유튜브 플레이어 오류 {code}",
        });
        _yt.OnReady += OnYouTubeReady;
        _timer.Tick += (_, _) => Tick();
        _showEn = _settings.ShowEn; _showKo = _settings.ShowKo; _pb.Loop = _settings.LoopLine; _pb.StopEach = _settings.StopEach;
        SetOn(BEn, _showEn); SetOn(BKo, _showKo); SetOn(BLoop, _pb.Loop); SetOn(BStop, _pb.StopEach);
        SetRateIdx(Math.Clamp(_settings.RateIdx, 0, Rates.Length - 1), save: false);
        Loaded += (_, _) => { MeasureNav(); FitNav(); };
        NavGrid.SizeChanged += (_, e) => { if (e.WidthChanged) FitNav(); };
        PreviewMouseDown += Window_PreviewMouseDown;
        Seek.SizeChanged += (_, _) => PlaceAbMarks();
        if (_settings.DictOpen && _settings.DictWord.Length > 0) Loaded += (_, _) => LookUp(_settings.DictWord, null, restore: true);
        _loadingVol = true; VolSlider.Value = _settings.Volume; _loadingVol = false;
        ShowRepeat();
        ShowMute(); ShowBoost(); _yt.SetBoost(_settings.BoostDb);
        _local.SetVolume(_settings.Volume, _settings.Muted);

        FillModelBox();
        ModelBox.DropDownOpened += ModelBox_DropDownOpened; ModelBox.DropDownClosed += ModelBox_DropDownClosed;
        TransJobs.Runner = RunChunkAsync;
        TransJobs.SetMax(_settings.MaxConcurrent);
        TransJobs.Changed += () => Dispatcher.Invoke(() => { UpdateBgCount(); Feed(); });
        ApiCost.Changed += OnApiCost;

        Loaded += (_, _) =>
        {
            var args = Environment.GetCommandLineArgs();
            if (args.Length > 1)
            {
                if (File.Exists(args[1])) LoadVideo(args[1]);
                else if (YouTube.ParseId(args[1]) != null) _ = OpenYouTubeAsync(args[1]);
            }
            else if (HistoryStore.Load().OrderByDescending(h => h.LastWatched).FirstOrDefault() is { } last
                     && (last.Kind == "youtube" ? last.VideoId != null : File.Exists(last.Source)))
            {
                _holdPaused = true;   // reopen the last video where it was left, paused until play is pressed
                OpenHistoryEntry(last);
            }
            _timer.Start();
            foreach (var b in BgStore.Load())   // unfinished background jobs from last time (playlist items wait in the queue again)
                if (b.Batch != null) Enqueue(b.Id, b.Title, b.Backend, b.Model, b.Batch);
                else _ = AddBackgroundAsync(b.Id, b.Backend, b.Model);
            RequeueUnverifiedNoCaps();
            Feed();
            _ = RefreshUsageAsync();
            _ = RefreshEnginesAsync(force: true);
            // only the selected engine's quota: another engine's CLI is never started in the background
            var every = double.TryParse(Environment.GetEnvironmentVariable("EP_USAGE_TIMER_SEC"), out var sec) && sec >= 10 ? TimeSpan.FromSeconds(sec) : TimeSpan.FromMinutes(5);   // test hook
            new DispatcherTimer(every, DispatcherPriority.Background, (_, _) => _ = RefreshUsageAsync(force: true), Dispatcher).Start();
            // the reset countdowns tick each minute from the last answer (no CLI run)
            new DispatcherTimer(TimeSpan.FromMinutes(1), DispatcherPriority.Background, (_, _) => { if (_settings.Backend != "api") ApplyUsage(_settings.Backend, Engines.Cached(_settings.Backend)); }, Dispatcher).Start();
            _ = AutoUpdateYtDlpAsync();
            _ = CheckForUpdateAsync(force: Environment.GetEnvironmentVariable("EP_UPDATE_URL") != null);   // test feed → check now
            Dispatcher.BeginInvoke(ShowWhatsNew, DispatcherPriority.ApplicationIdle);
        };
        Title = BaseTitle;
        ShowYtLogin(_settings.YouTubeSignedIn);
        YouTubeBackend.DebugLog = Log;
    }

    static string BaseTitle => $"영어 듣기 플레이어 v{UpdateCheck.CurrentVersion}";

    UpdateCheck.Release? _update;

    async Task CheckForUpdateAsync(bool force = false)
    {
        var rel = await UpdateCheck.CheckAsync(_settings, force);
        if (rel == null) return;
        ShowUpdate(rel);
    }

    public void ShowUpdate(UpdateCheck.Release rel)
    {
        _update = rel;
        bool auto = rel.Info != null;
        UpdateText.Text = auto ? $"새 버전 v{rel.Version} — [업데이트]를 누르면 받아서 다시 시작해요"
                               : $"새 버전 v{rel.Version}이 나왔어요 — [다운로드 페이지]에서 받아 주세요";
        BUpdate.Content = auto ? "업데이트" : "다운로드 페이지";
        BUpdate.IsEnabled = true;
        UpdateBar.Visibility = Visibility.Visible;
        _ = LoadUpdateNotesAsync(rel.Version);
    }

    /// <summary>What the new version (and any skipped ones) changed, shown under the update bar before 업데이트.</summary>
    async Task LoadUpdateNotesAsync(Version to, Version? from = null)
    {
        var secs = await PatchNotes.BetweenAsync(from ?? UpdateCheck.CurrentVersion, to);
        if (_update?.Version != to || secs.Count == 0) return;
        UpdateNotesScroll.Content = PatchNotes.Render(secs);
        BUpdNotes.Visibility = Visibility.Visible;
        UpdateNotes.Visibility = Visibility.Visible;
        BUpdNotes.Content = "바뀐 점 접기";
    }
    void UpdateNotes_Click(object s, RoutedEventArgs e)
    {
        bool show = UpdateNotes.Visibility != Visibility.Visible;
        UpdateNotes.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
        BUpdNotes.Content = show ? "바뀐 점 접기" : "바뀐 점";
    }

    /// <summary>First start of a new version: "vX 바뀐 점" once (a fresh install just records the version).</summary>
    void ShowWhatsNew()
    {
        var cur = UpdateCheck.CurrentVersion;
        var seen = Version.TryParse(_settings.LastSeenVersion, out var sv) ? sv : null;
        if (seen != null && seen >= cur) return;
        bool fresh = _settings.IsNew;
        _settings.LastSeenVersion = cur.ToString(3);
        try { _settings.Save(); } catch { }
        if (fresh || (!UpdateCheck.IsInstalled && !UpdateCheck.IsPortableZip)) return;
        var secs = seen == null ? PatchNotes.Bundled.Where(x => x.Version == cur).ToList()   // from a version that didn't record this yet
                                : PatchNotes.Between(PatchNotes.Bundled, seen, cur);
        if (secs.Count == 0) return;
        new PatchNotesWindow($"v{cur.ToString(3)} 바뀐 점", secs) { Owner = this }.Show();
    }
    public void ShowPatchNotes(Window owner) => new PatchNotesWindow("패치 노트", PatchNotes.Bundled) { Owner = owner }.ShowDialog();

    async void Update_Click(object s, RoutedEventArgs e)
    {
        if (_update == null) return;
        if (_update.Info == null)
        {
            Process.Start(new ProcessStartInfo(_update.Url) { UseShellExecute = true });
            return;
        }
        BUpdate.IsEnabled = false;
        SaveHistory();
        try
        {
            await UpdateCheck.DownloadAndRestartAsync(_update, p => Dispatcher.Invoke(() => UpdateText.Text = $"새 버전 v{_update.Version} 받는 중 {p}%"));
        }
        catch (Exception ex)
        {
            UpdateText.Text = "업데이트 실패: " + ex.Message;
            BUpdate.IsEnabled = true;
        }
    }

    void UpdateClose_Click(object s, RoutedEventArgs e) => UpdateBar.Visibility = Visibility.Collapsed;

    void SetStatus(string s, string? detail = null) => Dispatcher.Invoke(() =>
    {
        StatusText.Text = s;
        StatusText.ToolTip = string.IsNullOrWhiteSpace(detail) ? null : detail;
    });
    static void Log(string s)
    {
        try { File.AppendAllText(Path.Combine(Util.LocalData, "translate.log"), $"{DateTime.Now:yyyy-MM-dd HH:mm:ss} {s}\n"); } catch { }
    }

    // =====================================================================
    //  Opening things
    // =====================================================================
    void BeginItem()
    {
        SaveHistory();
        CancelJob();
        _autoHold = false; _pb.PlayNext = false;   // set again by the open that follows
        ClearAb(); _lastCueClick = -1;
        ClearLinkOffer();
        LeaveUrlBox();
        Dispatcher.BeginInvoke(LeaveUrlBox, DispatcherPriority.ApplicationIdle);   // after a closing dialog hands focus back
        _pb.Cur = _pb.Target = -1;   // 한 문장 반복 stays on: it picks up the first line played in the next video
        _resumeAt = -1;
        NoticeBar.Visibility = Visibility.Collapsed;
        BRetry.Visibility = Visibility.Collapsed;
        BRetranslate.IsEnabled = false;
        if (TransJobs.Find(_pb.YtId) is { } cur) cur.Attached = false;   // keeps translating in the background
        _pb.YtId = null; _meta = null; _frags = null; _state = null; _firstReported = false;
        UpdateBgCount();
    }

    void UseLocalSurface()
    {
        _yt.Stop();
        Web.Visibility = Visibility.Collapsed;
        Player.Visibility = Visibility.Visible;
        Grid.SetRow(SubPanel, 0);
        SubPanel.Margin = new Thickness(30, 0, 30, 28);
        _media = _local;
    }

    void UseYouTubeSurface()
    {
        Player.Stop(); Player.Source = null; _local.MarkPaused();
        Player.Visibility = Visibility.Collapsed;
        Web.Visibility = Visibility.Visible;
        // WebView2 is a native window: WPF can't draw over it, so subtitles move to a band below the video
        Grid.SetRow(SubPanel, 1);
        SubPanel.Margin = new Thickness(20, 10, 20, 14);
        SubPanel.MinHeight = 86;
        _media = _yt;
    }

    // ---------- local file ----------
    void LoadVideo(string path)
    {
        _pb.PlSeq++; PlaylistBar.Visibility = Visibility.Collapsed;
        _pb.PlCtx = null; UpdatePlPos();
        BeginItem();
        UseLocalSurface();
        SubPanel.MinHeight = 0;
        var stem = Path.Combine(Path.GetDirectoryName(path)!, Path.GetFileNameWithoutExtension(path));
        var en = ParseSrt(stem + ".en.srt");
        var ko = ParseSrt(stem + ".ko.srt");
        var main = en.Count > 0 ? en : ko;
        SetCues(main.Select((c, i) => new Cue
        {
            S = c.s, E = c.e,
            En = en.Count > i ? en[i].text : "",
            Ko = ko.Count > i ? ko[i].text : "",
        }).ToList());
        ListHeader.Text = _pb.Cues.Count > 0
            ? $"대사 {_pb.Cues.Count}개"
            : "자막 파일(.en.srt / .ko.srt)을 찾지 못했어요";
        Title = $"{BaseTitle} — {Path.GetFileName(path)}";
        StatusText.Text = "";

        _histKey = "file:" + Path.GetFullPath(path).ToLowerInvariant();
        _forgotten.Remove(_histKey);
        _hist = HistoryStore.Find(_histKey) ?? new HistoryEntry { Key = _histKey, Kind = "file", Source = Path.GetFullPath(path) };
        _hist.Title = Path.GetFileNameWithoutExtension(path);
        _resumeAt = ResumePoint(_hist);
        ApplyOpenAt();

        string playPath;
        try { playPath = PlayableCopy(path); }
        catch (Exception ex)
        {
            EmptyText.Text = "영상을 준비하지 못했어요: " + ex.Message;
            EmptyText.Visibility = Visibility.Visible;
            return;
        }
        EmptyText.Visibility = Visibility.Collapsed;
        Player.Source = new Uri(playPath);
        _local.Duration = 0;
        _pauseOnOpen = true;             // WPF only raises MediaOpened while playing: play, then pause on the first frame
        Player.Play();
        _local.MarkPaused();
        SaveHistory(force: true);
    }

    /// <summary>Where to resume an entry: a little before the start of the last sentence. -1 = from the start.</summary>
    double ResumePoint(HistoryEntry h)
    {
        if (h.LastPos < 5) return -1;
        if (h.Duration > 0 && h.LastPos > h.Duration - 5) return -1;
        if (h.LastCue >= 0 && h.LastCue < _pb.Cues.Count && Math.Abs(_pb.Cues[h.LastCue].S - h.LastPos) < 30)
            return Math.Max(0, _pb.Cues[h.LastCue].S - Pre - 0.5);
        return Math.Max(0, h.LastPos - 1.5);
    }

    void ShowResumeNotice(double at)
    {
        if (at < 1) return;
        NoticeText.Text = $"지난번 {Util.Fmt(at)}부터 이어서 재생";
        NoticeBar.Visibility = Visibility.Visible;
    }

    // =====================================================================
    //  Local-file helpers
    // =====================================================================
    // Fragmented MP4 (YouTube/DASH style) can't be seeked by Windows' media engine.
    // Remux such files losslessly into a cache copy with ffmpeg; the original is never touched.
    static string PlayableCopy(string path)
    {
        if (!IsFragmentedMp4(path)) return path;
        var cacheDir = Util.Dir(Util.LocalData, "cache");
        var fi = new FileInfo(path);
        var key = $"{fi.FullName}|{fi.Length}|{fi.LastWriteTimeUtc.Ticks}";
        var hash = Convert.ToHexString(System.Security.Cryptography.SHA1.HashData(System.Text.Encoding.UTF8.GetBytes(key)))[..16];
        var outFile = Path.Combine(cacheDir, hash + ".mp4");
        if (File.Exists(outFile)) return outFile;

        var ffmpeg = Util.FindFfmpeg() ?? throw new Exception("조각난 MP4라 ffmpeg가 필요한데 찾지 못했어요 (tools\\ffmpeg.exe).");
        var tmp = outFile + ".part.mp4";
        var psi = new ProcessStartInfo(ffmpeg) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardError = true };
        foreach (var a in new[] { "-v", "error", "-y", "-i", path, "-c", "copy", "-movflags", "+faststart", tmp })
            psi.ArgumentList.Add(a);
        using var p = Process.Start(psi)!;
        using var job = ChildJob.Hold(p);
        var err = p.StandardError.ReadToEnd();
        p.WaitForExit();
        if (p.ExitCode != 0 || !File.Exists(tmp)) throw new Exception("ffmpeg 재포장 실패: " + err.Trim());
        File.Move(tmp, outFile, true);
        return outFile;
    }

    static bool IsFragmentedMp4(string path)
    {
        if (!path.EndsWith(".mp4", StringComparison.OrdinalIgnoreCase) && !path.EndsWith(".m4v", StringComparison.OrdinalIgnoreCase)) return false;
        using var fs = File.OpenRead(path);   // walk top-level boxes; a 'moof' box means fragmented
        var hdr = new byte[16];
        long pos = 0;
        for (int n = 0; n < 64 && pos + 8 <= fs.Length; n++)
        {
            fs.Position = pos;
            if (fs.Read(hdr, 0, 8) < 8) break;
            long size = (uint)(hdr[0] << 24 | hdr[1] << 16 | hdr[2] << 8 | hdr[3]);
            var type = System.Text.Encoding.ASCII.GetString(hdr, 4, 4);
            if (type == "moof") return true;
            if (type == "mdat" && n > 0) return false;
            if (size == 1) { fs.ReadExactly(hdr, 8, 8); size = (long)System.Buffers.Binary.BinaryPrimitives.ReadUInt64BigEndian(hdr.AsSpan(8, 8)); }
            if (size < 8) break;
            pos += size;
        }
        return false;
    }

    static readonly Regex TimeRx = new(@"(\d+):(\d+):(\d+)[,.](\d+)\s*-->\s*(\d+):(\d+):(\d+)[,.](\d+)");
    static List<(double s, double e, string text)> ParseSrt(string file)
    {
        var list = new List<(double, double, string)>();
        if (!File.Exists(file)) return list;
        var blocks = File.ReadAllText(file).Replace("\r", "").Trim().Split("\n\n", StringSplitOptions.RemoveEmptyEntries);
        foreach (var b in blocks)
        {
            var lines = b.Split('\n');
            int ti = Array.FindIndex(lines, l => TimeRx.IsMatch(l));
            if (ti < 0) continue;
            var m = TimeRx.Match(lines[ti]);
            double T(int k) => int.Parse(m.Groups[k].Value) * 3600 + int.Parse(m.Groups[k + 1].Value) * 60
                               + int.Parse(m.Groups[k + 2].Value) + int.Parse(m.Groups[k + 3].Value) / Math.Pow(10, m.Groups[k + 3].Length);
            list.Add((T(1), T(5), string.Join(" ", lines.Skip(ti + 1)).Trim()));
        }
        return list;
    }

    // =====================================================================
    //  History
    // =====================================================================
    void SaveHistory(bool force = false)
    {
        if (_hist == null || _media == null || _forgotten.Contains(_hist.Key)) return;
        double t = Now;
        if (!force && t < 0.5 && _hist.LastPos <= 0) return;
        _lastHistSave = Environment.TickCount64 / 1000.0;
        if (_media.Duration > 0) _hist.Duration = _media.Duration;
        if (t > 0.5 || force)
        {
            _hist.LastPos = t;
            _hist.MaxPos = Math.Max(_hist.MaxPos, t);
        }
        int c = _pb.Cur >= 0 && _pb.Cur < _pb.Cues.Count ? _pb.Cur : LastBefore(t);
        _hist.LastCue = c;
        _hist.LastCueText = c >= 0 && c < _pb.Cues.Count ? _pb.Cues[c].En : _hist.LastCueText;
        _hist.LastWatched = DateTime.UtcNow;
        try { HistoryStore.Upsert(_hist); } catch (Exception ex) { Log("history save failed: " + ex.Message); }
    }

    void OpenHistoryEntry(HistoryEntry e)
    {
        if (e.Kind == "youtube" && e.VideoId != null) _ = OpenYouTubeAsync(e.VideoId, e.PlaylistId);
        else if (File.Exists(e.Source)) LoadVideo(e.Source);
        else MessageBox.Show(this, "파일을 찾을 수 없어요:\n" + e.Source, "번역 기록", MessageBoxButton.OK, MessageBoxImage.Warning);
    }

    // =====================================================================
    //  UI events
    // =====================================================================
    static void SetOn(Button b, bool on)
    {
        b.ClearValue(BackgroundProperty); b.ClearValue(ForegroundProperty); b.ClearValue(FontWeightProperty);
        if (on) { b.Background = OnBg; b.Foreground = OnFg; b.FontWeight = FontWeights.Bold; }
    }
    void Open_Click(object s, RoutedEventArgs e)
    {
        var dlg = new OpenFileDialog { Filter = "영상 파일|*.mp4;*.mkv;*.avi;*.wmv;*.mov;*.m4v|모든 파일|*.*" };
        if (dlg.ShowDialog(this) == true) LoadVideo(dlg.FileName);
    }

    // ---------- YouTube in Chrome, link back on return ----------
    void Browse_Click(object s, RoutedEventArgs e) => ChromeLink.OpenYouTube();
    void History_Click(object s, RoutedEventArgs e)
    {
        SaveHistory(force: true);
        var w = new HistoryWindow { Owner = this };
        if (w.ShowDialog() == true && w.Selected != null) OpenHistoryEntry(w.Selected);
    }
    /// <summary>YouTube sign-in lives in 설정 now; nothing on the main window to update.</summary>
    void ShowYtLogin(bool on) { }

    void Settings_Click(object s, RoutedEventArgs e)    {
        bool ytBefore = _settings.YouTubeSignedIn;
        var w = new SettingsWindow(_settings) { Owner = this };
        bool saved = w.ShowDialog() == true;
        _settings.YouTubeSignedIn = AppSettings.Load().YouTubeSignedIn;   // 로그아웃 in 설정 is written at once, even when the dialog is closed without [저장]
        if (!ytBefore && AppSettings.Load().YouTubeSignedIn && _media == _yt && _pb.YtId != null)   // signed in from 설정: reload the player signed in
        {
            _settings.YouTubeSignedIn = true;
            SetStatus("유튜브 로그인됨");
            var at = Now; _autoHold = false; _ = _yt.LoadAsync(_pb.YtId, at);
        }
        if (saved)
        {
            var live = _settings;
            _settings = AppSettings.Load();
            _settings.CopySheet = live.CopySheet; _settings.PrintSheet = live.PrintSheet;   // the same objects an open 옮겨 적기 / 인쇄 window keeps changing
            FillModelBox();
            _ = RefreshEnginesAsync(force: true);
            TransJobs.SetMax(_settings.MaxConcurrent);
            ShowYtLogin(_settings.YouTubeSignedIn);
            _ = RefreshUsageAsync(force: true);
        }
    }
    /// <summary>
    /// Bottom buttons: a fixed grid that fills the width (left block 3 columns, right block 2). Labels that change
    /// (느리게 0.75×, the repeat modes, bold when on) never move or resize a button: for each density step the widest
    /// label every column can show is measured once, and the window width picks the largest step that fits.
    /// </summary>
    // density steps in order of preference: the shortcut letters go last
    static readonly (double font, double pad, bool keys)[] NavSteps = [(14, 10, true), (13, 8, true), (12, 6, true), (11.5, 5, true), (11, 4, true), (12, 6, false), (11, 5, false), (10, 4, false)];
    double[][]? _navNeed;   // [step][column]: the widest label each column can show at that step
    int _navStep = -1;
    List<Button> NavButtons => NavGrid.Children.OfType<Button>().ToList();

    void ApplyNavStep(int k)
    {
        var (font, pad, keys) = NavSteps[k];
        foreach (var b in NavButtons)
        {
            b.FontSize = font; b.Padding = new Thickness(pad, 0, pad, 0);
            b.Margin = new Thickness(0, 0, Grid.GetColumn(b) + Grid.GetColumnSpan(b) - 1 == NavGrid.ColumnDefinitions.Count - 1 ? 0 : 7, 8);
            foreach (var t in FindAll<TextBlock>(b))
            {
                if (t.Style == (Style)FindResource("NavKey")) t.Visibility = keys ? Visibility.Visible : Visibility.Collapsed;
                else if (t.Style == (Style)FindResource("NavIcon"))
                {
                    if (t.Tag is not double baseSize) t.Tag = baseSize = t.FontSize;
                    t.FontSize = baseSize * font / 14;
                }
            }
        }
        _navStep = k;
    }

    void MeasureNav()
    {
        var buttons = NavButtons;
        var weights = buttons.ToDictionary(b => b, b => b.ReadLocalValue(FontWeightProperty));
        string slow = SlowText.Text, rep = RepeatText.Text, ab = AbText.Text;
        int cols = NavGrid.ColumnDefinitions.Count;
        _navNeed = new double[NavSteps.Length][];
        for (int k = 0; k < NavSteps.Length; k++)
        {
            ApplyNavStep(k);
            var need = new double[cols];
            for (int i = 0; i < Math.Max(Rates.Length, RepeatLabels.Length); i++)
            {
                SlowText.Text = i == 0 || i >= Rates.Length ? "느리게" : $"느리게 {Rates[i]:0.##}×";
                RepeatText.Text = RepeatLabels[Math.Min(i, RepeatLabels.Length - 1)];
                AbText.Text = AbLabels[Math.Min(i, AbLabels.Length - 1)];
                foreach (var bold in new[] { false, true })   // a toggled-on button is bold, and wider
                    foreach (var b in buttons)
                    {
                        b.FontWeight = bold ? FontWeights.Bold : FontWeights.Normal;
                        foreach (var d in FindAll<FrameworkElement>(b).Prepend(b)) d.InvalidateMeasure();
                        b.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
                        int span = Grid.GetColumnSpan(b);
                        for (int c = Grid.GetColumn(b); c < Grid.GetColumn(b) + span; c++) need[c] = Math.Max(need[c], b.DesiredSize.Width / span);
                    }
            }
            _navNeed[k] = need;
        }
        SlowText.Text = slow; RepeatText.Text = rep; AbText.Text = ab;
        foreach (var (b, w) in weights) if (w == DependencyProperty.UnsetValue) b.ClearValue(FontWeightProperty); else b.FontWeight = (FontWeight)w;
    }

    void FitNav()
    {
        if (_navNeed == null || NavGrid.ActualWidth <= 0) return;
        const int gap = 3;   // the narrow column between the two blocks
        double avail = NavGrid.ActualWidth - NavGrid.ColumnDefinitions[gap].Width.Value;
        // equal columns in each block when they fit, else columns as wide as their labels; then a smaller step
        double Equal(double[] n) => 3 * n.Take(gap).Max() + 2 * n.Skip(gap + 1).Max();
        int k = 0;
        while (k < NavSteps.Length - 1 && _navNeed[k].Sum() > avail) k++;
        if (k != _navStep) ApplyNavStep(k);
        var need = _navNeed[k];
        bool equal = Equal(need) <= avail;
        for (int c = 0; c < NavGrid.ColumnDefinitions.Count; c++)
            if (c != gap) NavGrid.ColumnDefinitions[c].Width = new GridLength(Math.Max(1, equal ? (c < gap ? need.Take(gap).Max() : need.Skip(gap + 1).Max()) : need[c]), GridUnitType.Star);
    }

    static IEnumerable<T> FindAll<T>(DependencyObject root) where T : DependencyObject
    {
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
        {
            var c = VisualTreeHelper.GetChild(root, i);
            if (c is T t) yield return t;
            foreach (var x in FindAll<T>(c)) yield return x;
        }
    }

    void Library_Click(object s, RoutedEventArgs e) => ShowLibrary();
    public void ShowLibrary()
    {
        var w = new LibraryWindow(this) { Owner = this };
        if (w.ShowDialog() == true && w.SelectedItem != null && w.SelectedCtx != null) OpenInContext(w.SelectedItem, w.SelectedCtx);
    }

    void Vocab_Click(object s, RoutedEventArgs e) => ShowVocab();
    public VocabWindow ShowVocab() { var w = new VocabWindow(this) { Owner = this }; w.Show(); return w; }

    void Window_Drop(object s, DragEventArgs e)
    {
        if (e.Data.GetData(DataFormats.FileDrop) is string[] { Length: > 0 } files) LoadVideo(files[0]);
        else if (e.Data.GetData(DataFormats.Text) is string text && YouTube.ParseId(text) != null) _ = OpenYouTubeAsync(text);
    }

    static Key WebKey(string key, string code) => code switch
    {
        "ArrowLeft" => Key.Left, "ArrowRight" => Key.Right, "ArrowUp" => Key.Up, "ArrowDown" => Key.Down, "Space" => Key.Space, "Home" => Key.Home,
        _ when code.StartsWith("Key") && Enum.TryParse<Key>(code[3..], out var k) => k,
        _ => Key.None,
    };

    bool HandleKey(Key k)
    {
        Action? a = k switch
        {
            Key.Left => Prev, Key.Right => Next, Key.R => Rep, Key.Space => TogglePlay, Key.Home => FromStart,
            Key.L => () => Loop_Click(this, new()), Key.P => () => Stop_Click(this, new()),
            Key.S => () => Slow_Click(this, new()), Key.E => () => En_Click(this, new()),
            Key.K => () => Ko_Click(this, new()), Key.O => () => Open_Click(this, new()),
            Key.H => () => History_Click(this, new()), Key.B => ShowBackgroundWindow,
            Key.Up => () => StepVolume(5), Key.Down => () => StepVolume(-5), Key.M => ToggleMute,
            Key.G => ToggleSkipSilence, Key.A => () => Repeat_Click(this, new()), Key.V => () => ShowVocab(), Key.Y => ShowLibrary, Key.Q => () => Ab_Click(this, new()),
            _ => null,
        };
        a?.Invoke();
        return a != null;
    }

    void Window_PreviewKeyDown(object s, KeyEventArgs e)
    {
        if (Keyboard.FocusedElement is TextBox) return;          // typing a URL
        var k = e.Key == Key.ImeProcessed ? e.ImeProcessedKey : e.Key;   // works with the Korean IME on
        if (k == Key.Enter && _linkOffered && Mods() == ModifierKeys.None) { OpenUrlBox(); e.Handled = true; return; }   // a link offered from Chrome or the clipboard
        if (Mods() == ModifierKeys.Shift && k is Key.Left or Key.Right) { if (!e.IsRepeat) NextVideo(k == Key.Right ? 1 : -1, ListWraps); e.Handled = true; return; }   // held down: one video, not one per repeat
        if (Mods() != ModifierKeys.None) return;
        if (HandleKey(k)) e.Handled = true;
    }

    void Window_Closing(object? s, CancelEventArgs e)
    {
        ApiCost.Changed -= OnApiCost;
        SaveHistory(force: true);
        CancelJob();
        TransJobs.CancelAll();   // partial chunks are already cached; reopening resumes from the first missing one
        // yt-dlp / whisper still downloading: stopped too (the queue in bgjobs.json is kept and resumes next start)
        _batchCts.Cancel();
        foreach (var e2 in TransJobs.Entries.ToList()) e2.FetchCts?.Cancel();
    }
}
