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
    List<Cue> _cues = new();
    readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromMilliseconds(40) };
    int _cur = -1, _target = -1;
    bool _loop, _stopEach, _showEn = true, _showKo = true, _dragging;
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
    string? _ytId;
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
        _showEn = _settings.ShowEn; _showKo = _settings.ShowKo; _loop = _settings.LoopLine; _stopEach = _settings.StopEach;
        SetOn(BEn, _showEn); SetOn(BKo, _showKo); SetOn(BLoop, _loop); SetOn(BStop, _stopEach);
        SetRateIdx(Math.Clamp(_settings.RateIdx, 0, Rates.Length - 1), save: false);
        Loaded += (_, _) => { MeasureNav(); FitNav(); };
        NavGrid.SizeChanged += (_, e) => { if (e.WidthChanged) FitNav(); };
        PreviewMouseDown += Window_PreviewMouseDown;
        Seek.SizeChanged += (_, _) => PlaceAbMarks();
        if (_settings.DictOpen && _settings.DictWord.Length > 0) Loaded += (_, _) => LookUp(_settings.DictWord, null, restore: true);
        _loadingVol = true; VolSlider.Value = _settings.Volume; _loadingVol = false;
        ShowRepeat();
        ShowMute();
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
        _autoHold = false; _playNext = false;   // set again by the open that follows
        ClearAb(); _lastCueClick = -1;
        ClearLinkOffer();
        LeaveUrlBox();
        Dispatcher.BeginInvoke(LeaveUrlBox, DispatcherPriority.ApplicationIdle);   // after a closing dialog hands focus back
        _cur = _target = -1;   // 한 문장 반복 stays on: it picks up the first line played in the next video
        _resumeAt = -1;
        NoticeBar.Visibility = Visibility.Collapsed;
        BRetry.Visibility = Visibility.Collapsed;
        BRetranslate.IsEnabled = false;
        if (TransJobs.Find(_ytId) is { } cur) cur.Attached = false;   // keeps translating in the background
        _ytId = null; _meta = null; _frags = null; _state = null; _firstReported = false;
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
        _plSeq++; PlaylistBar.Visibility = Visibility.Collapsed;
        _plCtx = null; UpdatePlPos();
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
        ListHeader.Text = _cues.Count > 0
            ? $"대사 {_cues.Count}개"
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
        if (h.LastCue >= 0 && h.LastCue < _cues.Count && Math.Abs(_cues[h.LastCue].S - h.LastPos) < 30)
            return Math.Max(0, _cues[h.LastCue].S - Pre - 0.5);
        return Math.Max(0, h.LastPos - 1.5);
    }

    void ShowResumeNotice(double at)
    {
        if (at < 1) return;
        NoticeText.Text = $"지난번 {Util.Fmt(at)}부터 이어서 재생";
        NoticeBar.Visibility = Visibility.Visible;
    }

    // ---------- YouTube ----------
    int _plSeq;
    Playlist? _offer;

    /// <summary>Opens a YouTube link. A link with list= also offers to translate the whole playlist (a playlist-only link plays its first video).</summary>
    /// <summary>plCtx: the playlist this video is played as part of (from 번역 기록 or 연속 재생); a plain link clears it.</summary>
    async Task OpenYouTubeAsync(string input, string? plCtx = null)
    {
        int seq = ++_plSeq;
        PlaylistBar.Visibility = Visibility.Collapsed;
        if (YouTube.ParseList(input) == null)
        {
            _plCtx = plCtx;
            await OpenVideoAsync(input);
            _next = null;   // used by that open, or left over by one that stopped early
            UpdatePlPos(); return;
        }
        _plCtx = null;
        bool hasVideo = YouTube.ParseId(input) != null;
        if (hasVideo) await OpenVideoAsync(input);   // the video on screen first: the listing waits for its captions
        else SetStatus("재생목록 불러오는 중");
        if (seq != _plSeq) return;
        Playlist? pl = null;
        try { pl = await WithCookiesAsync(c => YouTube.PlaylistAsync(input, CancellationToken.None, c), CancellationToken.None); }
        catch (Exception ex) { Log("playlist: " + ex.Message); if (!hasVideo) SetStatus("재생목록을 가져오지 못했어요", ex.Message); }
        if (seq != _plSeq || pl == null || pl.Items.Count == 0) return;
        Log($"playlist {pl.Id} \"{pl.Title}\" {pl.Items.Count} videos");
        if (!hasVideo) { await OpenVideoAsync(pl.Items[0].Id); if (seq != _plSeq) return; }
        PlaylistStore.Save(pl);   // its order is what 연속 재생 follows
        _plCtx = pl.Id; UpdatePlPos();
        _offer = pl;
        PlaylistText.Text = $"재생목록 {pl.Items.Count}개";
        PlaylistBar.Visibility = Visibility.Visible;
    }

    void PlaylistAll_Click(object s, RoutedEventArgs e)
    {
        PlaylistBar.Visibility = Visibility.Collapsed;
        if (_offer is not { } pl) return;
        _offer = null;
        QueuePlaylist(pl);
        ShowBackgroundWindow();
    }
    void PlaylistClose_Click(object s, RoutedEventArgs e) { PlaylistBar.Visibility = Visibility.Collapsed; _offer = null; }

    async Task OpenVideoAsync(string input)
    {
        var id = YouTube.ParseId(input);
        if (id == null) { SetStatus("유튜브 링크를 알아보지 못했어요"); return; }

        if (!await EnsureWebView2Async()) return;
        BeginItem();
        UseYouTubeSurface();
        _openClock.Restart();
        _ytId = id;
        UpdatePlPos();   // the list position is right while the captions download
        _autoHold = true;
        EmptyText.Visibility = Visibility.Collapsed;
        SetCues(new());
        ListHeader.Text = "자막 준비 중";
        Title = $"{BaseTitle} — 유튜브";

        _histKey = "yt:" + id;
        _forgotten.Remove(_histKey);
        _hist = HistoryStore.Find(_histKey) ?? new HistoryEntry { Key = _histKey, Kind = "youtube", VideoId = id, Source = "https://www.youtube.com/watch?v=" + id };
        if (_hist.PlaylistId == null && PlaylistStore.FindFor(id) is { } inPl) { _hist.PlaylistId = inPl.id; _hist.PlaylistIndex = inPl.index; }
        var cachedMeta = YouTube.LoadMeta(id);
        if (cachedMeta != null) _hist.Title = cachedMeta.Title;
        _resumeAt = _hist.LastPos >= 5 && (_hist.Duration <= 0 || _hist.LastPos < _hist.Duration - 5) ? Math.Max(0, _hist.LastPos - 1.5) : -1;
        ApplyOpenAt();

        try { await _yt.LoadAsync(id, Math.Max(0, _resumeAt)); }
        catch (Exception ex) { SetStatus("유튜브 플레이어를 열지 못했어요: " + ex.Message); return; }

        if (TransJobs.Find(id) is { } running)   // translation still going in the background: re-attach, no second job
        {
            running.Attached = true;
            _meta = running.Meta; _frags = running.Frags; _state = running.State;
            _hist.Title = running.Meta.Title;
            if (running.Meta.Duration > 0) _hist.Duration = running.Meta.Duration;
            Title = $"{BaseTitle} — {running.Meta.Title}";
            SaveHistory(force: true);
            BRetranslate.IsEnabled = true;
            RebuildCues();
            SetStatus(running.Status);
            StartIfWaiting();
            UpdateBgCount();
            return;
        }

        var cts = _jobCts = new CancellationTokenSource();
        try
        {
            var (meta, frags) = await FetchCaptionsCoreAsync(id, cts.Token, (t, d) => SetStatus(t, d));
            if (cts.IsCancellationRequested) return;
            _meta = meta; _frags = frags;
            _hist.Title = meta.Title;
            if (meta.Duration > 0) _hist.Duration = meta.Duration;
            Title = $"{BaseTitle} — {meta.Title}";
            SaveHistory(force: true);

            var st = BuildState(id, frags);
            _state = st;
            BRetranslate.IsEnabled = true;
            RebuildCues();
            Log($"open {id} \"{meta.Title}\" source={meta.CaptionSource} frags={frags.Count} chunks={st.Chunks.Count} done={st.Chunks.Count(c => c.Cues != null)} captionsReady={_openClock.Elapsed.TotalSeconds:F1}s");

            if (st.Complete) { SetStatus($"저장된 번역 사용 ({HeaderModel()})"); StartIfWaiting(); }
            else
            {
                // nothing is translated until [번역 시작]: play right away with what is cached
                SetStatus(NotTranslatedText(st));
                StartIfWaiting();
            }
            UpdateBgCount();
        }
        catch (OperationCanceledException) { }
        catch (NotEnglishException ex)
        {
            if (cts.IsCancellationRequested || _ytId != id) return;   // a newer open replaced this one
            Log($"captions: audio language {ex.Code}, no native English track → play without subtitles");
            SetStatus(ex.Message);
            ListHeader.Text = "영어 자막 없음";
            if (_autoHold && _media == _yt && _yt.Ready) Play(); else _autoHold = false;
        }
        catch (YtRateLimitException ex)
        {
            if (cts.IsCancellationRequested || _ytId != id) return;   // a newer open replaced this one
            Log("captions 429 (gave up): " + ex.Detail);
            SetStatus(ex.Message, ex.Detail);
            ListHeader.Text = "자막을 가져오지 못했어요";
            ShowRetry(input);
        }
        catch (YtDlpException ex)
        {
            if (cts.IsCancellationRequested || _ytId != id) return;   // a newer open replaced this one
            Log("captions yt-dlp error: " + ex.Detail);
            SetStatus(ex.Message, ex.Detail);
            ListHeader.Text = "자막을 가져오지 못했어요";
            ShowRetry(input);
        }
        catch (YtFetchException ex)
        {
            if (cts.IsCancellationRequested || _ytId != id) return;   // a newer open replaced this one
            Log("captions error: " + ex.Detail);
            SetStatus(ex.Message, ex.Detail);
            ListHeader.Text = "자막을 가져오지 못했어요";
            ShowRetry(input);
        }
        catch (Exception ex)
        {
            if (cts.IsCancellationRequested || _ytId != id) return;   // a newer open replaced this one
            Log("captions error: " + ex);
            SetStatus(OneLine(ex.Message), ex.Message);
            ListHeader.Text = "자막을 가져오지 못했어요";
            ShowRetry(input);
        }
    }

    static TranslationState BuildState(string id, List<Fragment> frags)
    {
        var plan = SubtitleTranslator.PlanChunks(frags);
        var st = YouTube.LoadState(id);
        if (st == null || st.Chunks.Count != plan.Count || st.Chunks.Where((c, i) => c.A != plan[i].a || c.B != plan[i].b).Any())
            st = new TranslationState { Chunks = plan.Select(p => new TranslationState.Chunk { A = p.a, B = p.b }).ToList() };
        return st;
    }

    /// <summary>Captions with the user's YouTube session (if signed in) and backoff on 429: 30s, 2m, 5m, then give up.</summary>
    readonly SemaphoreSlim _capLock = new(1, 1);   // background additions download captions one at a time; opening a video on screen never waits

    async Task<(VideoMeta, List<Fragment>)> FetchCaptionsWithRetryAsync(string id, CancellationToken ct, Action<string, string?> status)
    {
        await _capLock.WaitAsync(ct);
        try { return await FetchCaptionsCoreAsync(id, ct, status); }
        finally { _capLock.Release(); }
    }

    static readonly int[] CaptionWaits = [30, 120, 300];

    /// <summary>waits = pauses after a 429 before retrying (empty: throw at once). whisper = allow the speech-to-text fallback.</summary>
    async Task<(VideoMeta, List<Fragment>)> FetchCaptionsCoreAsync(string id, CancellationToken ct, Action<string, string?> status, int[]? waits = null, bool whisper = true)
    {
        waits ??= CaptionWaits;
        if (YouTube.LoadFragments(id) is { Count: > 0 } cf && YouTube.LoadMeta(id) is { } cm) return (cm, cf);   // cached: no yt-dlp, no waiting
        for (int attempt = 0; ; attempt++)
        {
            YtRateLimitException? limited = null; YtDlpException? broken = null;
            try
            {
                return await WithCookiesAsync(cookies =>
                {
                    Log($"captions fetch {id} attempt {attempt + 1} cookies={(cookies != null ? "yes" : "no")}");
                    return YouTube.GetCaptionsAsync(id, t => status(t, null), ct, cookies, whisper);
                }, ct);
            }
            catch (YtRateLimitException ex) when (attempt < waits.Length) { limited = ex; }
            catch (YtDlpException ex) when (!_forcedYtDlpUpdate && YouTube.LooksFixableByUpdate(ex.Detail)) { broken = ex; }
            if (limited != null)
            {
                Log($"captions 429 (attempt {attempt + 1}): {limited.Detail}");
                for (int left = waits[attempt]; left > 0; left--)
                {
                    status($"유튜브가 잠시 요청을 막았어요(429). {Util.Fmt(left)} 후 자동으로 다시 시도해요", limited.Detail);
                    await Task.Delay(1000, ct);
                }
            }
            else if (broken != null)
            {
                _forcedYtDlpUpdate = true;   // once per session
                Log("captions yt-dlp error, forcing yt-dlp update then retry: " + broken.Detail);
                status("yt-dlp 업데이트 중", null);
                if (await YouTube.UpdateYtDlpAsync(_settings, true, Log) is { } changed) SetStatus(changed);
            }
        }
    }

    /// <summary>Runs a yt-dlp call with the user's YouTube session exported to the (single) cookie file; one at a time, file deleted right after.</summary>
    readonly SemaphoreSlim _cookieLock = new(1, 1);
    /// <summary>Runs a yt-dlp call with its own exported cookie file (deleted right after), so runs can overlap.</summary>
    async Task<T> WithCookiesAsync<T>(Func<string?, Task<T>> run, CancellationToken ct)
    {
        string? cookies = null;
        await _cookieLock.WaitAsync(ct);
        try
        {
            try { if (Web.CoreWebView2 != null) cookies = await YouTubeAuth.ExportCookiesAsync(Web.CoreWebView2); }
            catch (Exception ex) { Log("cookie export failed: " + ex.GetType().Name); }
        }
        finally { _cookieLock.Release(); }
        try { return await run(cookies); }
        finally { YouTubeAuth.DeleteCookieFile(cookies); }
    }
    bool _forcedYtDlpUpdate;

    string? _retryInput;
    void ShowRetry(string input) { _retryInput = input; BRetry.Visibility = Visibility.Visible; }
    async void Retry_Click(object s, RoutedEventArgs e)
    {
        BRetry.Visibility = Visibility.Collapsed;
        if (_retryInput != null) await OpenYouTubeAsync(_retryInput);
    }

    static string OneLine(string s)
    {
        var l = s.Replace("\r", "").Split('\n').FirstOrDefault(x => x.Trim().Length > 0)?.Trim() ?? "";
        return l.Length > 90 ? l[..90] : l;
    }

    void OnYouTubeReady()
    {
        Dispatcher.Invoke(() =>
        {
            if (_media != _yt) return;   // a local file is on screen now: a late "ready" of the page before it
            if (_hist != null && _yt.Duration > 0) _hist.Duration = _yt.Duration;
            _yt.SetVolume(_settings.Volume, _settings.Muted);   // each load starts at the player's own volume
            if (_rateIdx != 0) _yt.SetRate(Rates[_rateIdx]);   // 느리게 stays across videos
            if (_resumeAt >= 0 && _holdPaused) { _holdPaused = false; _autoHold = false; ShowResumeNotice(_resumeAt); _yt.SeekPaused(_resumeAt); }
            else if (_resumeAt >= 0) { _autoHold = false; ShowResumeNotice(_resumeAt); _media?.Seek(_resumeAt); _media?.Play(); }
            else { if (_yt.IsPlaying) _yt.Pause(); StartIfWaiting(); }
        });
    }

    /// <summary>Env-gated self test (EP_AUTOTEST_YT=1): seek, loop, history dialog, then close.</summary>
    void RunYouTubeAutotest()
    {
        if (Environment.GetEnvironmentVariable("EP_AUTOTEST_YT") != "1") return;
        var steps = new (double at, Action act)[]
        {
            (1, () => { Log($"autotest: go(10) -> cue S={_cues[10].S:F1}"); Go(10); }),
            (4, () => Log($"autotest: after go(10) t={Now:F1} cur={_cur}")),
            (4.2, () => { Log($"autotest: go(3) -> cue S={_cues[3].S:F1}, loop on"); Go(3); Loop_Click(this, new()); }),
            (12, () => Log($"autotest: looping cue 3 [{_cues[3].S:F1}-{_cues[3].E:F1}] t={Now:F1} cur={_cur}")),
            (12.2, () => { Loop_Click(this, new()); Log("autotest: open history"); Dispatcher.BeginInvoke(() => History_Click(this, new())); }),
            (16, () => { foreach (Window w in OwnedWindows) w.Close(); }),
            (17, () => Close()),
        };
        var start = Stopwatch.StartNew();
        int k = 0;
        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(100) };
        timer.Tick += (_, _) =>
        {
            while (k < steps.Length && start.Elapsed.TotalSeconds >= steps[k].at) steps[k++].act();
            if (k >= steps.Length) timer.Stop();
        };
        timer.Start();
    }

    /// <summary>Start YouTube playback once the player is ready and the first subtitles exist.</summary>
    void StartIfWaiting()
    {
        if (_media != _yt || !_yt.Ready || !_autoHold) return;
        if (_state != null && _state.Chunks.Count > 0 && (_state.Chunks[0].Cues != null || _state.Chunks[0].Failed == true || TransJobs.Find(_ytId) == null))   // nothing translating: play what there is
        {
            _autoHold = false;
            if (!_yt.IsPlaying && (_yt.Position < 1 || _playNext)) _yt.Play();
            _playNext = false;
            RunYouTubeAutotest();
        }
    }

    async Task<bool> EnsureWebView2Async()
    {
        try
        {
            Microsoft.Web.WebView2.Core.CoreWebView2Environment.GetAvailableBrowserVersionString();
            return true;
        }
        catch (Microsoft.Web.WebView2.Core.WebView2RuntimeNotFoundException)
        {
            var r = MessageBox.Show(this,
                "유튜브 재생에 WebView2 런타임이 필요해요. 설치 페이지를 열까요?",
                "WebView2 필요", MessageBoxButton.YesNo, MessageBoxImage.Information);
            if (r == MessageBoxResult.Yes)
                Process.Start(new ProcessStartInfo("https://developer.microsoft.com/microsoft-edge/webview2/") { UseShellExecute = true });
            await Task.CompletedTask;
            return false;
        }
    }

    // =====================================================================
    //  Progressive translation
    // =====================================================================
    void CancelJob()
    {
        _jobCts?.Cancel();
        _jobCts = null;
    }

    ILlmBackend? MakeBackend(string backend, ModelOption model, out string? problem, bool structured = true)
    {
        problem = null;
        if (backend == "api")
        {
            var key = AppSettings.LoadApiKey();
            if (key == null) { problem = "API 키가 없어요"; return null; }
            return new ClaudeApiBackend(model, key, structured);
        }
        return backend switch
        {
            "agy" => new AgyBackend(model),
            "codex" => new CodexBackend(model),
            "grok" => new GrokBackend(model),
            _ => new ClaudeCliBackend(model),
        };
    }

    readonly SemaphoreSlim _loginGate = new(1, 1);
    async Task<bool> EnsureClaudeLoginAsync(CancellationToken ct, string backend)
    {
        await _loginGate.WaitAsync(ct);   // several jobs at once must not stack login dialogs
        try { return await EnsureLoginCoreAsync(ct, backend); }
        finally { _loginGate.Release(); }
    }

    async Task<bool> EnsureLoginCoreAsync(CancellationToken ct, string backend)
    {
        if (backend == "api") return true;
        if (backend is "agy" or "codex" or "grok")
        {
            var (os, od) = await ClaudeAuth.CheckOtherAsync(backend, ct);
            string name = AppSettings.LabelFor(backend), cmd = backend;
            if (os == ClaudeAuth.State.NotInstalled) { SetStatus($"{name} CLI({cmd})를 찾지 못했어요"); return false; }
            if (os == ClaudeAuth.State.LoggedOut) { SetStatus($"{name} 로그인이 필요해요 (터미널에서 {cmd} login)", od); return false; }
            return true;
        }
        var (st, _) = await ClaudeAuth.CheckAsync(ct);
        if (st == ClaudeAuth.State.LoggedIn) return true;
        if (st == ClaudeAuth.State.NotInstalled)
        {
            SetStatus("Claude Code가 없어 영어 자막만 표시해요");
            MessageBox.Show(this,
                "Claude Code가 없어요.\n설치: PowerShell에서  irm https://claude.ai/install.ps1 | iex",
                "Claude Code 필요", MessageBoxButton.OK, MessageBoxImage.Information);
            return false;
        }
        var dlg = new LoginWindow { Owner = this };
        return dlg.ShowDialog() == true;
    }

    /// <summary>Start translating the video on screen as a background job that outlives it.</summary>
    void StartJob(string id, VideoMeta meta, List<Fragment> frags, TranslationState st, bool background = false, string? backend = null, ModelOption? model = null)
    {
        bool hadFailed;
        lock (st) { hadFailed = st.FailedCount > 0; foreach (var c in st.Chunks) c.Failed = null; }   // a new run retries the chunks the last one gave up on
        if (hadFailed && _ytId == id && _state == st) RebuildCues();
        var job = new TransJob
        {
            Id = id, Title = meta.Title, Meta = meta, Frags = frags, State = st,
            Backend = backend ?? _settings.Backend, Model = model ?? _settings.ModelOption, Attached = !background, Background = background,
        };
        job.Playhead = () => _ytId == id ? (_media?.Position ?? 0) : -1;
        TransJobs.Register(job);
        _ = RunJobAsync(job);
    }

    /// <summary>One job per video: checks the login, then waits while the global slot pool translates its chunks (RunChunkAsync).</summary>
    async Task RunJobAsync(TransJob job)
    {
        var ct = job.Cts.Token; var id = job.Id; var st = job.State;
        using var reg = ct.Register(() => job.Completion.TrySetCanceled());
        try
        {
            job.Status = "번역 대기"; TransJobs.Raise();
            if (id == _ytId) SetStatus(job.Status);
            if (!await EnsureClaudeLoginAsync(ct, job.Backend)) { StatusOf(job, "로그인하지 않아 번역을 멈췄어요"); return; }
            Log($"[{id}] job start: {job.EngineText}, {st.Chunks.Count} chunks, slots={TransJobs.MaxRunning}");
            job.Ready = true;
            TransJobs.Pump();
            await job.Completion.Task;
            if (st.Complete)
            {
                StatusOf(job, $"번역 완료 ({HeaderModel(st)}) · {Util.Fmt(_openClock.Elapsed.TotalSeconds)} 걸림" + (job.ApiUsd > 0 ? $" · 이 영상 번역 {ApiCost.Usd(job.ApiUsd)}" : ""));
                if (job.ApiUsd > 0) Log($"[{id}] API cost ${job.ApiUsd:0.0000}");
                Log($"[{id}] all chunks done");
            }
            else if (st.FailedCount > 0)
            {
                StatusOf(job, $"번역 실패 {st.FailedCount}개");
                Log($"[{id}] finished with {st.FailedCount} failed chunks");
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            StatusOf(job, "번역 실패: " + ex.Message + " (영어 자막은 그대로 볼 수 있어요)");
            Log("translate failed: " + ex);
        }
        finally
        {
            TransJobs.Unregister(job);
            if (id == _ytId && _state == st) Dispatcher.BeginInvoke(RebuildCues);   // stopped: drop the "번역 중" marks
        }
    }

    void StatusOf(TransJob job, string s, string? detail = null)
    {
        job.Status = s;
        if (_ytId == job.Id) SetStatus(s, detail);
        TransJobs.Raise();
    }

    /// <summary>Translate one chunk of a job. Called by the slot pool; on rate limit the chunk goes back to the pool after a pause.</summary>
    async Task RunChunkAsync(TransJob job, int ci)
    {
        var ct = job.Cts.Token; var id = job.Id; var st = job.State; var frags = job.Frags;
        if (ct.IsCancellationRequested) return;
        var llm = MakeBackend(job.Backend, job.Model, out var problem);
        if (llm == null) { TransJobs.Abort(job, problem!); StatusOf(job, problem!); return; }
        var chunk = st.Chunks[ci];
        List<CueRec> context;
        lock (st) context = ci > 0 && st.Chunks[ci - 1].Cues is { } prev ? prev : new List<CueRec>();
        var sw = Stopwatch.StartNew();
        Log($"[{id}] chunk {ci + 1}/{st.Chunks.Count} start ({llm.Name}) {Util.Fmt(frags[chunk.A].S)}~{Util.Fmt(frags[chunk.B - 1].E)}, in flight {job.InFlight.Count}, slots {TransJobs.Running}/{TransJobs.MaxRunning}, bg {TransJobs.BgRunning}{(job.Attached ? " [screen]" : "")}");
        StatusOf(job, Progress(job, llm));
        List<CueRec> cues;
        try
        {
            cues = await SubtitleTranslator.TranslateRangeAsync(job.Title, frags, chunk.A, chunk.B, context, llm, s => Log($"[{id}] {s}"), ct);
        }
        catch (OperationCanceledException) { return; }
        catch (Exception ex) when (job.Backend != "api" ? ClaudeAuth.LooksLikeRateLimit(ex.Message) : ex.Message.Contains("429"))
        {
            int secs = TransJobs.Pause(job.Backend);
            Log($"[{id}] chunk {ci + 1}/{st.Chunks.Count} rate limit → pause {job.Backend} {secs}s: {OneLine(ex.Message)}");
            if (++job.RateRetries > 8) { var m = "요청 한도에 걸려 번역을 멈췄어요: " + OneLine(ex.Message); TransJobs.Abort(job, m); StatusOf(job, m, ex.Message); return; }
            StatusOf(job, $"요청 한도 — {secs}초 뒤 다시 시도해요", ex.Message);
            return;   // slot is freed, the chunk stays undone and is dispatched again after the pause
        }
        catch (Exception ex) when (job.Backend != "api" && ClaudeAuth.LooksLikeAuthError(ex.Message))
        {
            Log($"[{id}] chunk {ci + 1} auth error: " + ex.Message);
            if (job.Backend is "agy" or "codex" or "grok")
            {
                var m = $"{AppSettings.LabelFor(job.Backend)} 로그인이 필요해요 (터미널에서 {job.Backend} login)";
                TransJobs.Abort(job, m); StatusOf(job, m, ex.Message); return;
            }
            var started = DateTime.UtcNow - sw.Elapsed;
            bool ok;
            await job.LoginLock.WaitAsync(CancellationToken.None);
            try
            {
                if (job.LoginFixedAt > started) ok = true;   // another chunk already re-logged in
                else { ok = await EnsureClaudeLoginAsync(ct, job.Backend); if (ok) job.LoginFixedAt = DateTime.UtcNow; }
            }
            finally { job.LoginLock.Release(); }
            if (!ok) { var m = "로그인하지 않아 번역을 멈췄어요."; TransJobs.Abort(job, m); StatusOf(job, m); }
            return;   // chunk is dispatched again
        }
        catch (Exception ex) when (job.Backend == "api" && ClaudeAuth.LooksLikeAuthError(ex.Message))
        {
            Log($"[{id}] chunk {ci + 1} auth error: " + ex.Message);
            var m = "번역 실패: " + OneLine(ex.Message);
            TransJobs.Abort(job, m); StatusOf(job, m, ex.Message); return;
        }
        catch (Exception ex)
        {
            // give up on this chunk only (English only for its range); the other chunks go on
            Log($"[{id}] chunk {ci + 1}/{st.Chunks.Count} failed after {sw.Elapsed.TotalSeconds:F1}s: " + ex.Message);
            lock (st)
            {
                if (ct.IsCancellationRequested) return;
                chunk.Failed = true;
                YouTube.SaveState(id, st);
            }
            await Dispatcher.InvokeAsync(() =>
            {
                if (_ytId == id && _state == st) { RebuildCues(); StartIfWaiting(); }
                StatusOf(job, Progress(job, llm), ex.Message);
            });
            return;
        }
        finally { if (llm is ClaudeApiBackend api) lock (job) job.ApiUsd += api.Total; }   // what this video's translation cost
        lock (st)
        {
            if (ct.IsCancellationRequested) return;
            chunk.Cues = cues;
            chunk.Model = llm.Name;
            st.Model = job.Model.Short; st.Backend = AppSettings.LabelFor(job.Backend);
            YouTube.SaveState(id, st);   // persist every finished chunk, whether or not the video is on screen
        }
        TransJobs.NoteSuccess(job.Backend); job.RateRetries = 0;
        Log($"[{id}] chunk {ci + 1}/{st.Chunks.Count} done in {sw.Elapsed.TotalSeconds:F1}s, {cues.Count} cues, {job.DoneChunks}/{st.Chunks.Count} complete");
        await Dispatcher.InvokeAsync(() =>
        {
            if (_ytId == id && _state == st)
            {
                bool first = !_firstReported && st.Chunks[0].Cues != null;
                RebuildCues();
                if (first) { _firstReported = true; Log($"[{id}] first playable subtitles at t+{_openClock.Elapsed.TotalSeconds:F1}s"); }
                StartIfWaiting();
            }
            if (!st.Complete) StatusOf(job, Progress(job, llm));
            _ = RefreshUsageAsync();
            TransJobs.Raise();
        });
    }
    bool _firstReported;

    static string Progress(TransJob job, ILlmBackend llm)
    {
        var st = job.State;
        return $"번역 중 ({llm.Name}) {job.DoneChunks}/{st.Chunks.Count} · 동시 {job.InFlight.Count}" + (st.FailedCount > 0 ? $" · 실패 {st.FailedCount}" : "");
    }

    // =====================================================================
    //  Background translation (window with a live list)
    // =====================================================================
    BackgroundWindow? _bgWin;

    public string CurrentEngineText => $"{AppSettings.LabelFor(_settings.Backend)} · {_settings.ModelOption.Short}";

    void BgWindow_Click(object s, RoutedEventArgs e) => ShowBackgroundWindow();
    public void ShowBackgroundWindow()
    {
        if (_bgWin != null) { _bgWin.Activate(); return; }
        _bgWin = new BackgroundWindow(this) { Owner = this };
        _bgWin.Closed += (_, _) => _bgWin = null;
        _bgWin.Show();
    }

    /// <summary>Links pasted into the background window: one per line (or space separated). Any link with list=
    /// (also watch?v=…&amp;list=…) means the whole playlist, queued like [전부 번역]; a plain video link adds that video.</summary>
    /// <summary>listName: the video links also become a 내 목록 in the order given; already translated ones are only listed (no fetch, no translation).</summary>
    public async void AddLinks(string text, string? listName = null)
    {
        var ids = new List<string>();
        var lists = new List<string>();
        foreach (var tok in text.Split(['\r', '\n', ' ', '\t', ','], StringSplitOptions.RemoveEmptyEntries))
        {
            if (YouTube.ParseList(tok) is { } list) { if (!lists.Contains(list)) lists.Add(list); }
            else if (YouTube.ParseId(tok) is { } id) ids.Add(id);
        }
        if (listName != null && ids.Count > 0)
        {
            var order = ids.Distinct().ToList();
            var pl = new Playlist { Id = "my:" + Guid.NewGuid().ToString("N")[..10], Kind = "local", Title = listName, AddedAt = DateTime.UtcNow,
                Items = order.Select(id => { var m = YouTube.LoadMeta(id); var h = HistoryStore.Find("yt:" + id); return new PlItem { Id = id, Title = m?.Title ?? h?.Title ?? "", Duration = m?.Duration ?? h?.Duration ?? 0 }; }).ToList() };
            PlaylistStore.Save(pl);
            var todo = order.Where(id => !YouTube.IsTranslated(id)).ToList();
            foreach (var id in todo) _ = AddBackgroundAsync(id);
            _bgWin?.Note($"내 목록 '{listName}' 만듦: 영상 {order.Count}개" + (todo.Count > 0 ? $", 번역할 영상 {todo.Count}개 추가" : ", 모두 번역돼 있어요") + " (라이브러리에서 보기)");
            Log($"list '{listName}': {order.Count} videos, {todo.Count} to translate");
        }
        else foreach (var id in ids.Distinct()) _ = AddBackgroundAsync(id);
        foreach (var list in lists)
        {
            _bgWin?.Note("재생목록 불러오는 중");
            try
            {
                var url = "https://www.youtube.com/playlist?list=" + list;
                var pl = await WithCookiesAsync(c => YouTube.PlaylistAsync(url, CancellationToken.None, c), CancellationToken.None);
                var (queued, skipped) = QueuePlaylist(pl);
                _bgWin?.Note($"재생목록 {pl.Items.Count}개 추가" + (skipped > 0 ? $" (이미 번역 {skipped}개 건너뜀)" : ""));
                Log($"background add playlist {list}: {pl.Items.Count} videos, queued {queued}, skipped {skipped}");
            }
            catch (Exception ex) { Log("playlist: " + ex.Message); _bgWin?.Note("재생목록을 불러오지 못했어요: " + OneLine(ex.Message)); }
        }
    }

    // ---------- playlist queue: captions are fetched only when an item gets its turn ----------
    /// <summary>[전부 번역]: every video of the playlist, in order, with the engine · model chosen now. Already translated ones are skipped.</summary>
    public (int queued, int skipped) QueuePlaylist(Playlist pl)
    {
        var be = _settings.Backend; var model = _settings.ModelOption;
        PlaylistStore.Save(pl);
        var vids = pl.Items.Select(x => x.Id).ToList();
        HistoryStore.TagPlaylist(pl.Id, vids);
        int ci = _hist?.VideoId is { } cur ? vids.IndexOf(cur) : -1;
        if (ci >= 0) { _hist!.PlaylistId = pl.Id; _hist.PlaylistIndex = ci; }
        var saved = new List<BgSaved>();
        int skipped = 0;
        foreach (var it in pl.Items)
        {
            if (_ytId == it.Id || TransJobs.Find(it.Id) != null) continue;   // on screen / already translating
            if (TransJobs.Entries.FirstOrDefault(x => x.Id == it.Id) is { Active: true }) continue;
            if (YouTube.IsTranslated(it.Id)) { skipped++; continue; }
            Enqueue(it.Id, it.Title, be, model.Key, pl.Id);
            saved.Add(new(it.Id, be, model.Key, pl.Id, it.Title));
        }
        BgStore.AddRange(saved);
        Log($"playlist {pl.Id}: queued {saved.Count}, already translated {skipped}, engine {CurrentEngineText}");
        TransJobs.Raise();
        Feed();
        return (saved.Count, skipped);
    }

    void Enqueue(string id, string? title, string backend, string modelKey, string batch)
    {
        var model = AppSettings.ModelsFor(backend).FirstOrDefault(m => m.Key == modelKey) ?? AppSettings.ModelsFor(backend)[0];
        var e = TransJobs.Entries.FirstOrDefault(x => x.Id == id);
        if (e is { Active: true }) return;
        if (e != null) TransJobs.Entries.Remove(e);   // finished row of an earlier run: re-add at the end (queue order)
        e = TransJobs.EntryFor(id);
        e.Title = YouTube.LoadMeta(id)?.Title ?? (string.IsNullOrEmpty(title) ? id : title);
        e.Batch = batch; e.Queued = true; e.Background = true; e.Final = ""; e.Fetch = ""; e.Done = e.Total = 0;
        e.BackendKey = backend; e.ModelKey = model.Key; e.Engine = $"{AppSettings.LabelFor(backend)} · {model.Short}";
    }

    bool _feeding;
    int _bulk429;

    // ---- playlist captions, fetched ahead in batches so the translation slots never wait for yt-dlp ----
    readonly Dictionary<string, TaskCompletionSource<object>> _capAhead = new();   // id → (meta, frags) or Exception
    readonly HashSet<string> _capRunning = new();   // ids in a running batch (the rest of _capAhead waits for a batch slot)
    int _batches;
    CancellationTokenSource _batchCts = new();
    const int BatchSize = 20, MaxBatches = 1;   // one polite lane: a single yt-dlp run reads 20 videos one after another
    int _batchLimit = MaxBatches, _batchOk;   // one batch at a time after YouTube pushed back, one more per 5 clean batches
    readonly Queue<DateTime> _noCapsAt = new();   // confirmed "no captions" lately: many in a row means YouTube is degrading answers

    /// <summary>Captions of a playlist item: from disk, or from its batch (started now if it isn't in one yet).</summary>
    async Task<(VideoMeta, List<Fragment>)> BulkCaptionsAsync(string id, CancellationToken ct)
    {
        if (YouTube.LoadFragments(id) is { Count: > 0 } f && YouTube.LoadMeta(id) is { } m) { _capAhead.Remove(id); return (m, f); }
        while (DateTime.UtcNow < TransJobs.BulkPauseUntil) await Task.Delay(1000, ct);   // YouTube asked us to slow down
        if (!_capAhead.TryGetValue(id, out var tcs))
            _capAhead[id] = tcs = new TaskCompletionSource<object>(TaskCreationOptions.RunContinuationsAsynchronously);   // waits for a batch slot
        Prefetch();
        object r;
        try { r = await tcs.Task.WaitAsync(ct); }
        finally { if (tcs.Task.IsCompleted) _capAhead.Remove(id); }
        if (r is Exception ex) throw ex;
        return ((VideoMeta, List<Fragment>))r;
    }

    /// <summary>Keep caption batches running for the items that wait now and the next ones in the queue
    /// (twice the concurrency ahead), up to MaxBatches yt-dlp runs at a time. Videos on screen don't wait for these.</summary>
    void Prefetch()
    {
        if (TransJobs.Shutdown || DateTime.UtcNow < TransJobs.BulkPauseUntil || _batches >= _batchLimit) return;
        int ahead = Math.Max(BatchSize, TransJobs.MaxRunning * 2);
        // items already waiting first, then the next ones in the queue
        var want = _capAhead.Where(p => !_capRunning.Contains(p.Key) && !p.Value.Task.IsCompleted).Select(p => p.Key).ToList();
        foreach (var x in TransJobs.Entries.Where(x => x.Batch != null && (x.FetchCts != null || x.Queued)).OrderBy(x => x.Queued ? 1 : 0))
        {
            if (want.Count >= ahead) break;
            if (_capAhead.ContainsKey(x.Id) || _ytId == x.Id || x.Fetch == "자막 다시 확인") continue;   // that one is being read in full
            if (System.IO.File.Exists(System.IO.Path.Combine(Util.LocalData, "yt", x.Id, "fragments.json"))) continue;
            want.Add(x.Id);
        }
        while (want.Count > 0 && _batches < _batchLimit)
        {
            var ids = want.Take(BatchSize).ToList();
            want.RemoveRange(0, ids.Count);
            foreach (var id in ids)
            {
                if (!_capAhead.ContainsKey(id)) _capAhead[id] = new TaskCompletionSource<object>(TaskCreationOptions.RunContinuationsAsynchronously);
                _capRunning.Add(id);
            }
            _ = RunBatchAsync(ids);
        }
    }

    async Task RunBatchAsync(List<string> ids)
    {
        _batches++;
        var ct = _batchCts.Token;
        var sw = Stopwatch.StartNew();
        var tcs = ids.ToDictionary(id => id, id => _capAhead[id]);
        try
        {
            await Task.Yield();
            // public videos need no sign-in, and the light read is lighter without it; anything that fails here is fetched again in full (with the session)
            var got = new Dictionary<string, object>();
            static bool NoCaps(object r) => r is YtFetchException { Detail: YouTube.BatchNoCaps };
            // each video is handed over as soon as its line is read (translation starts while the run goes on);
            // "no caption tracks" answers wait for the end of the run, to tell YouTube stripping answers from a real absence
            await YouTube.BatchCaptionsAsync(ids, null, (id, r) =>
            {
                lock (got) got[id] = r;
                if (!NoCaps(r) && r is not YtNotReachedException) Dispatcher.BeginInvoke(() => tcs[id].TrySetResult(r));
            }, ct);
            int bad = got.Values.Count(NoCaps);
            if (bad >= 3 && bad * 4 >= got.Count)   // many "no captions" in one run: YouTube is handing out stripped answers, not a real absence
                foreach (var k in got.Where(p => NoCaps(p.Value)).Select(p => p.Key).ToList()) got[k] = new YtRateLimitException($"batch: {bad}/{ids.Count} came back without caption tracks");
            foreach (var (id, r) in got) if (r is not YtNotReachedException) tcs[id].TrySetResult(r);   // not reached: stays pending for the next run
            string Mark(string id) => !got.TryGetValue(id, out var r) ? "-" : r is not Exception ? "ok" : NoCaps(r) ? "?" : r is YtRateLimitException ? "429" : r is YtNotReachedException ? "." : "x";
            Log($"captions batch {ids.Count} in {sw.Elapsed.TotalSeconds:F1}s (lane {_batches}/{_batchLimit}): " + string.Join(" ", ids.Select(Mark)));
            if (got.Values.Any(r => r is YtRateLimitException)) { _batchLimit = 1; _batchOk = 0; }
            else if (got.Values.All(r => r is not Exception) && ++_batchOk >= 5 && _batchLimit < MaxBatches) { _batchLimit++; _batchOk = 0; }
        }
        catch (OperationCanceledException) { foreach (var t in tcs.Values) t.TrySetCanceled(); }
        catch (Exception ex) { Log("captions batch failed: " + ex.Message); foreach (var t in tcs.Values) t.TrySetResult(ex); }
        finally
        {
            foreach (var (id, t) in tcs)
            {
                _capRunning.Remove(id);
                if (ct.IsCancellationRequested) t.TrySetCanceled();   // [전부 취소]; otherwise unreached ones wait for the next run
                if ((t.Task.IsCanceled || t.Task.IsFaulted) && _capAhead.GetValueOrDefault(id) == t) _capAhead.Remove(id);
            }
            _batches--;
            Prefetch();
        }
    }

    /// <summary>Starts queued playlist items while fewer than MaxConcurrent are fetching or translating. Never touches the slot reserve of the video on screen.</summary>
    void Feed()
    {
        if (_feeding || TransJobs.Shutdown) return;
        _feeding = true;
        try
        {
            if (DateTime.UtcNow < TransJobs.BulkPauseUntil) return;
            int active = TransJobs.Entries.Count(x => x.Batch != null && !x.Queued && (x.FetchCts != null || x.Job is { } j && !j.Attached && !j.Completion.Task.IsCompleted));
            while (active < TransJobs.MaxRunning && TransJobs.Entries.FirstOrDefault(x => x.Queued) is { } next)
            {
                next.Queued = false; active++;
                _ = RunBulkItemAsync(next);
            }
            Prefetch();   // captions for the next ones while these translate
        }
        finally { _feeding = false; }
    }

    async Task RunBulkItemAsync(BgEntry e)
    {
        var id = e.Id;
        if (_ytId == id || TransJobs.Find(id) != null) return;   // on screen: that job owns it
        var model = AppSettings.ModelsFor(e.BackendKey).FirstOrDefault(m => m.Key == e.ModelKey) ?? AppSettings.ModelsFor(e.BackendKey)[0];
        var cts = e.FetchCts = new CancellationTokenSource();
        e.Fetch = "자막 대기";
        try
        {
            await Task.Yield();   // never start inside Feed / the slot pump
            TransJobs.Raise();
            e.Fetch = "자막 받는 중";
            (VideoMeta, List<Fragment>) got;
            try { got = await BulkCaptionsAsync(id, cts.Token); }
            catch (Exception ex) when (ex is not (OperationCanceledException or YtRateLimitException))
            {
                // the batch's light read is never the last word: read this video in full (signed in) before giving up on it
                Log($"[{id}] batch: {ex.Message} ({(ex as YtFetchException)?.Detail ?? ex.GetType().Name}) → full check");
                e.Fetch = "자막 다시 확인";
                got = await WithCookiesAsync(c => YouTube.GetCaptionsAsync(id, _ => { }, cts.Token, c, whisper: false, background: true), cts.Token);
                Log($"[{id}] full check: captions found");
            }
            var (meta, frags) = got;
            _bulk429 = 0;
            e.Title = meta.Title;
            if (_ytId == id || TransJobs.Find(id) != null) return;
            var st = BuildState(id, frags);
            e.Fetch = ""; e.FetchCts = null;
            if (st.Complete) { e.Total = e.Done = st.Chunks.Count; e.Final = "완료"; BgStore.Remove(id); return; }
            Log($"[{id}] playlist item \"{meta.Title}\" frags={frags.Count} chunks={st.Chunks.Count} engine={e.Engine}");
            StartJob(id, meta, frags, st, background: true, e.BackendKey, model);
        }
        catch (OperationCanceledException) { if (!e.Queued) e.Final = "취소됨"; }
        catch (YtRateLimitException ex)
        {
            // YouTube is pushing back: put it back at the head of the queue and let the whole queue rest (2, 5, 10 min)
            TransJobs.Entries.Remove(e);
            int qi = TransJobs.Entries.FindIndex(x => x.Queued);
            TransJobs.Entries.Insert(qi >= 0 ? qi : TransJobs.Entries.Count, e);
            e.Queued = true;
            // other items of the same batch got the same 429: drop those answers so they are fetched again later
            foreach (var k in _capAhead.Where(p => p.Value.Task.IsCompletedSuccessfully && p.Value.Task.Result is YtRateLimitException).Select(p => p.Key).ToList()) _capAhead.Remove(k);
            if (DateTime.UtcNow >= TransJobs.BulkPauseUntil)   // one pause per 429, not one per item of the batch
            {
                int mins = new[] { 2, 5, 10 }[Math.Min(_bulk429++, 2)];
                _batchLimit = 1; _batchOk = 0;
                Log($"[{id}] playlist captions 429 → queue paused {mins} min, then one batch at a time: {ex.Detail}");
                TransJobs.BulkPauseUntil = DateTime.UtcNow.AddMinutes(mins);
                _ = Task.Delay(TimeSpan.FromMinutes(mins) + TimeSpan.FromSeconds(1)).ContinueWith(_ => Dispatcher.BeginInvoke(Feed));
            }
        }
        catch (Exception ex) when (ex is NotEnglishException || ex is YtFetchException { Detail: var dt } && (dt.Contains("No native English captions") || dt.Contains("caption track was empty")))
        {
            if (LooksDegraded(e)) return;   // back in the queue, the queue rests
            Log($"[{id}] playlist item: no English captions, confirmed by a full read ({ex.Message})");
            e.Final = "자막 없음"; BgStore.Remove(id); PlaylistStore.MarkNoCaps(id);
        }
        catch (Exception ex) { Log($"[{id}] playlist captions error: {ex.Message}"); e.Final = "오류: " + OneLine(ex.Message); BgStore.Remove(id); }
        finally { e.Fetch = ""; if (e.FetchCts == cts) e.FetchCts = null; cts.Dispose(); TransJobs.Raise(); }
    }

    /// <summary>A 4th confirmed "no captions" within 3 minutes: YouTube is more likely stripping answers than all these videos lacking captions.
    /// The item goes back to the queue head and the queue rests like after a 429.</summary>
    bool LooksDegraded(BgEntry e)
    {
        var now = DateTime.UtcNow;
        while (_noCapsAt.Count > 0 && now - _noCapsAt.Peek() > TimeSpan.FromMinutes(3)) _noCapsAt.Dequeue();
        _noCapsAt.Enqueue(now);
        if (_noCapsAt.Count < 4) return false;
        _noCapsAt.Clear();
        TransJobs.Entries.Remove(e);
        int qi = TransJobs.Entries.FindIndex(x => x.Queued);
        TransJobs.Entries.Insert(qi >= 0 ? qi : TransJobs.Entries.Count, e);
        e.Queued = true; _batchLimit = 1; _batchOk = 0;
        if (DateTime.UtcNow >= TransJobs.BulkPauseUntil)
        {
            int mins = new[] { 2, 5, 10 }[Math.Min(_bulk429++, 2)];
            Log($"[{e.Id}] 4 \"no captions\" in 3 min → treated as throttling, queue paused {mins} min");
            TransJobs.BulkPauseUntil = DateTime.UtcNow.AddMinutes(mins);
            _ = Task.Delay(TimeSpan.FromMinutes(mins) + TimeSpan.FromSeconds(1)).ContinueWith(_ => Dispatcher.BeginInvoke(Feed));
        }
        return true;
    }

    /// <summary>Once (v1.2.0): playlist videos that 1.1.15's batch marked "자막 없음" without a full read go back to the queue.</summary>
    void RequeueUnverifiedNoCaps()
    {
        if (_settings.NoCapsRechecked) return;
        var items = PlaylistStore.ClearNoCaps();
        int n = 0;
        foreach (var (pl, it) in items)
        {
            if (YouTube.IsTranslated(it.Id) || TransJobs.Entries.Any(x => x.Id == it.Id && x.Active)) continue;
            Enqueue(it.Id, it.Title, _settings.Backend, _settings.ModelOption.Key, pl);
            BgStore.AddRange([new(it.Id, _settings.Backend, _settings.ModelOption.Key, pl, it.Title)]);
            n++;
        }
        Log($"re-queued {n} playlist videos marked \"no captions\" before full checks existed");
        _settings.NoCapsRechecked = true; _settings.Save();
    }

    /// <summary>[전부 취소]: everything queued or translating in the background (the video on screen keeps going).</summary>
    public void BgCancelAll()
    {
        var ids = new List<string>();
        foreach (var e in TransJobs.Entries.ToList())
        {
            if (e.Job is { Attached: true }) continue;
            if (!e.Active) continue;
            ids.Add(e.Id);
            if (e.Queued) { e.Queued = false; e.Final = "취소됨"; }
            e.FetchCts?.Cancel();
            e.Job?.Cts.Cancel();
        }
        _batchCts.Cancel(); _batchCts = new();   // caption batches running ahead
        foreach (var t in _capAhead.Values) t.TrySetCanceled();   // and requests waiting for one
        _capAhead.Clear();
        BgStore.RemoveRange(ids);
        Log($"background: cancelled {ids.Count}");
        TransJobs.Raise();
    }

    /// <summary>Fetch captions and translate without opening the video. Uses the engine · model chosen now (or the remembered one when resuming).</summary>
    async Task AddBackgroundAsync(string id, string? backend = null, string? modelKey = null)
    {
        if (TransJobs.Find(id) != null || _ytId == id) return;
        var be = backend ?? _settings.Backend;
        var model = AppSettings.ModelsFor(be).FirstOrDefault(m => m.Key == modelKey) ?? (backend == null ? _settings.ModelOption : AppSettings.ModelsFor(be)[0]);
        var e = TransJobs.EntryFor(id);
        if (e.Job != null || e.FetchCts != null) return;
        e.Background = true; e.Final = ""; e.Fetch = "자막 받는 중";
        e.Engine = $"{AppSettings.LabelFor(be)} · {model.Short}";
        if (e.Title == "") e.Title = YouTube.LoadMeta(id)?.Title ?? id;
        var cts = e.FetchCts = new CancellationTokenSource();
        BgStore.Add(id, be, model.Key);
        TransJobs.Raise();
        try
        {
            await _capLock.WaitAsync(cts.Token);
            VideoMeta meta; List<Fragment> frags;
            try { (meta, frags) = await FetchCaptionsCoreAsync(id, cts.Token, (t, d) => e.Fetch = OneLine(t)); }
            finally { _capLock.Release(); }
            cts.Token.ThrowIfCancellationRequested();   // removed (or deleted from the library) while downloading
            e.Title = meta.Title;
            if (HistoryStore.Find("yt:" + id) == null)
                HistoryStore.Upsert(new HistoryEntry { Key = "yt:" + id, Kind = "youtube", VideoId = id, Title = meta.Title, Duration = meta.Duration, Source = "https://www.youtube.com/watch?v=" + id, LastWatched = DateTime.UtcNow });
            if (_ytId == id || TransJobs.Find(id) != null) { e.Fetch = ""; return; }   // opened meanwhile: that job (or open flow) owns it
            var st = BuildState(id, frags);
            e.Fetch = ""; e.FetchCts = null;
            if (st.Complete) { e.Total = e.Done = st.Chunks.Count; e.Final = "완료"; BgStore.Remove(id); TransJobs.Raise(); return; }
            Log($"[{id}] background add \"{meta.Title}\" frags={frags.Count} chunks={st.Chunks.Count} done={st.Chunks.Count(c => c.Cues != null)} engine={e.Engine}");
            StartJob(id, meta, frags, st, background: true, be, model);
        }
        catch (OperationCanceledException) { e.Final = "취소됨"; }
        catch (NotEnglishException) { e.Final = "오류: 영어 음성이 아니에요"; BgStore.Remove(id); }
        catch (Exception ex) { Log($"[{id}] background captions error: {ex.Message}"); e.Final = "오류: " + OneLine(ex.Message); BgStore.Remove(id); }
        finally { e.Fetch = ""; if (e.FetchCts == cts) e.FetchCts = null; cts.Dispose(); TransJobs.Raise(); }
    }

    public void BgPlay(BgEntry e) => _ = OpenYouTubeAsync(e.Id);

    /// <summary>History keys deleted from 라이브러리 while their video is on screen: not saved again until reopened.</summary>
    readonly HashSet<string> _forgotten = new();

    /// <summary>
    /// 라이브러리 delete: stops any background job, then removes the 번역 기록 entries and, for YouTube videos,
    /// the whole cache folder (captions, translation, meta). Local media and their .srt files are left alone.
    /// </summary>
    public void DeleteVideos(IReadOnlyCollection<string> ytIds, IReadOnlyCollection<string> historyKeys)
    {
        foreach (var id in ytIds)
        {
            if (TransJobs.Entries.FirstOrDefault(x => x.Id == id) is { } e) { BgCancel(e); TransJobs.Entries.Remove(e); }
            else BgStore.Remove(id);
            TransJobs.Find(id)?.Cts.Cancel();
        }
        var keys = historyKeys.Concat(ytIds.Select(id => "yt:" + id)).Distinct().ToList();
        foreach (var k in keys) _forgotten.Add(k);
        HistoryStore.DeleteMany(keys);
        // the play order on screen (내 파일, 채널별…) forgets them too, so 연속 재생 doesn't bring them back
        if (_ctxOverride != null)
        {
            var gone = ytIds.ToHashSet();
            var files = historyKeys.Where(k => k.StartsWith("file:")).Select(k => k[5..]).ToHashSet(StringComparer.OrdinalIgnoreCase);
            _ctxOverride.Items.RemoveAll(x => gone.Contains(x) || files.Contains(x));
            UpdatePlPos();
        }
        void Wipe(bool again)
        {
            foreach (var id in ytIds)
            {
                // opened or added again since (within the 2.5 s): it is in use, leave it
                if (again && (_ytId == id || TransJobs.Find(id) != null || TransJobs.Entries.Any(x => x.Id == id && (x.Queued || x.FetchCts != null)))) continue;
                try { var d = Path.Combine(Util.LocalData, "yt", id); if (Directory.Exists(d)) Directory.Delete(d, true); }
                catch (Exception ex) { Log($"delete cache {id}: {ex.Message}"); }
            }
        }
        Wipe(false);
        _ = Task.Delay(2500).ContinueWith(_ => Dispatcher.BeginInvoke(() => Wipe(true)));   // a cancelled job may still write its last state
        Log($"library delete: {ytIds.Count} videos, {keys.Count} history entries");
        TransJobs.Raise();
    }

    public void BgCancel(BgEntry e)
    {
        BgStore.Remove(e.Id);
        if (e.Queued) { e.Queued = false; e.Final = "취소됨"; }
        e.FetchCts?.Cancel();
        e.Job?.Cts.Cancel();
        TransJobs.Raise();
    }

    public void BgRetranslate(BgEntry e)
    {
        if (MessageBox.Show(this, $"{CurrentEngineText}로 다시 번역할까요?", "다시 번역", MessageBoxButton.OKCancel, MessageBoxImage.Question) != MessageBoxResult.OK) return;
        var id = e.Id;
        bool onScreen = _ytId == id && _state != null && _frags != null;
        var old = TransJobs.Find(id);
        var meta = old?.Meta ?? _meta ?? YouTube.LoadMeta(id);
        var frags = old?.Frags ?? (onScreen ? _frags : YouTube.LoadFragments(id));
        var st = old?.State ?? (onScreen ? _state : null) ?? (frags != null ? BuildState(id, frags) : null);
        if (meta == null || frags == null || st == null) return;
        old?.Cts.Cancel();
        if (st.Complete) lock (st) { foreach (var c in st.Chunks) { c.Cues = null; c.Model = null; } YouTube.SaveState(id, st); }
        if (onScreen) { RebuildCues(); _openClock.Restart(); _firstReported = false; }
        e.Final = "";
        StartJob(id, meta, frags, st, background: !onScreen);
    }

    void UpdateBgCount()
    {
        int n = TransJobs.Snapshot().Select(j => j.Id).Concat(TransJobs.Entries.Where(x => x.Queued || x.FetchCts != null).Select(x => x.Id))
            .Where(x => x != _ytId).Distinct().Count();
        int run = TransJobs.Running, max = TransJobs.MaxRunning, cap = TransJobs.ActiveCap();
        int wait = TransJobs.Entries.Count(x => x.Queued || x.FetchCts != null);
        BgText.Text = n > 0 ? $"백그라운드 번역 · 번역 중 {run}/{max}" + (cap < max ? $" (제한 {cap})" : "") + (wait > 0 ? $" · 대기 {wait}" : "") : "";
        BgText.Visibility = n > 0 ? Visibility.Visible : Visibility.Collapsed;
        BgBadge.Text = run.ToString();
        BgBadgeBox.Visibility = n > 0 && run > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    string HeaderModel() => _state == null ? "" : HeaderModel(_state);
    static string HeaderModel(TranslationState st)
    {
        var models = st.Chunks.Where(c => c.Model != null).Select(c => c.Model!).Distinct().ToList();
        return models.Count switch { 0 => "", 1 => models[0], _ => models[^1] + " 외" };
    }

    /// <summary>Translated chunks as cues; untranslated chunks as English-only fragments marked "번역 중".</summary>
    void RebuildCues()
    {
        if (_state == null || _frags == null) return;
        var list = new List<Cue>();
        bool translating = _ytId != null && TransJobs.Find(_ytId) is { } run && !run.Cts.IsCancellationRequested;
        foreach (var c in _state.Chunks)
        {
            if (c.Cues != null) list.AddRange(c.Cues.Select(r => new Cue { S = r.s, E = r.e, En = r.en, Ko = r.ko, Noise = r.noise }));
            else if (c.Failed == true || !translating)   // not translated (yet): English only
                for (int i = c.A; i < c.B; i++) list.Add(new Cue { S = _frags[i].S, E = _frags[i].E, En = _frags[i].Text });
            else for (int i = c.A; i < c.B; i++) list.Add(new Cue { S = _frags[i].S, E = _frags[i].E, En = _frags[i].Text, Ko = Strings.Translating, Pending = true });
        }
        list = SoundTags.Merge(list);
        double targetS = _target >= 0 && _target < _cues.Count ? _cues[_target].S : -1;
        // 구간 반복 is kept by time: a translated chunk has other lines than its English fragments
        double abS = _abA >= 0 && _abA < _cues.Count ? _cues[_abA].S : -1, abE = _abB >= 0 && _abB < _cues.Count ? _cues[_abB].E : -1;
        SetCues(list);
        if (targetS >= 0) _target = Math.Max(0, LastBefore(targetS + 0.01));
        if (abS >= 0 && _cues.Count > 0)
        {
            int a = Math.Max(0, LastBefore(abS + 0.01));
            int b = -1;
            if (abE >= 0) { b = a; for (int k = a; k < _cues.Count && _cues[k].E <= abE + 0.05; k++) b = k; }   // the last line that ends by B
            _abA = a; _abB = b; ShowAb();
        }
        _lastCueClick = -1;
        int done = _state.Chunks.Count(c => c.Cues != null);
        var m = HeaderModel();
        ListHeader.Text = $"대사 {_cues.Count}개 · " + (done == _state.Chunks.Count ? $"번역: {m}" : $"번역 {done}/{_state.Chunks.Count}" + (m != "" ? $" · {m}" : ""));
    }

    void SetCues(List<Cue> list)
    {
        if (_dragTb != null && _dragTb != SubEn) CancelWordDrag();
        else if (_hlTb != null && _hlTb != SubEn) Highlight(null, -1, -1);
        foreach (var c in list) c.KoVisibility = _showKo ? Visibility.Visible : Visibility.Hidden;
        _cues = list;
        _cur = -1;
        if (_abA >= _cues.Count || _abB >= _cues.Count) { _abA = _abB = -1; }   // a different set of lines (RebuildCues maps the range by time)
        ShowAb();
        CueList.ItemsSource = _cues;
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
    //  Playback core (shared by both backends)
    // =====================================================================
    double Now => _media?.Position ?? 0;
    bool Playing => _media?.IsPlaying ?? false;
    void Play() { _autoHold = false; _holdPaused = false; _media?.Play(); }
    void Pause() { _media?.Pause(); SaveHistory(force: true); }

    int IdxAt(double t)
    {
        for (int i = 0; i < _cues.Count; i++)
            if (t >= _cues[i].S - 0.05 && t <= _cues[i].E + 0.05) return i;
        return -1;
    }
    int LastBefore(double t)
    {
        int r = -1;
        for (int i = 0; i < _cues.Count; i++) if (_cues[i].S <= t + 0.05) r = i;
        return r;
    }

    void Go(int i)
    {
        if (_cues.Count == 0 || _media == null) return;
        i = Math.Clamp(i, 0, _cues.Count - 1);
        _target = i;
        _media.Seek(Math.Max(0, _cues[i].S - Pre));
        RespectGapAt(_cues[i].S);
        Play();
    }

    void Tick()
    {
        if (_media == null) return;
        if (_autoHold && _media == _yt && _yt.Ready && _yt.IsPlaying) _yt.Pause();   // YouTube started on its own
        double t = Now;
        if (AbOn && _abB < _cues.Count && t >= _cues[_abB].E + Post)   // 구간 반복: back to A
        {
            if (_stopEach && Playing) Pause();   // 문장 멈춤 also stops after the last line of the range
            _target = -1;
            _media.Seek(Math.Max(0, _cues[_abA].S - Pre)); RespectGapAt(_cues[_abA].S);
            return;
        }
        if (_target >= 0 && _target < _cues.Count && t >= _cues[_target].E + Post)
        {
            if (_loop) { _media.Seek(Math.Max(0, _cues[_target].S - Pre)); return; }
            if (_stopEach) Pause();
            _target = -1;
        }
        int i = IdxAt(t);
        if (AbOn && i >= 0 && (i < _abA || i > _abB)) i = Math.Clamp(i, _abA, _abB);   // overlapping neighbours at the edges of 구간 반복
        bool pending = i >= 0 && _cues[i].Pending;
        bool noise = i >= 0 && _cues[i].Noise;
        SubEn.Text = i >= 0 && (_showEn || noise) ? _cues[i].En : "";   // noise: "♪" or sound tags like "[Music]"
        SubKo.Text = i >= 0 && _showKo && (!noise || _cues[i].Ko != _cues[i].En) ? _cues[i].Ko : "";
        SubPanel.Opacity = noise ? 0.5 : 1.0;
        SubKo.Foreground = pending ? DimBrush : KoBrush;
        SubKo.FontSize = pending ? 18 : 26;
        SetCur(i >= 0 ? i : LastBefore(t));
        if ((_stopEach || _loop) && _target < 0 && i >= 0 && Playing) _target = i;
        SkipSilence(t, i);

        if (Environment.GetEnvironmentVariable("EP_DEBUG") is { } dbg)
            try { File.AppendAllText(dbg, $"t={t:F2} dur={_media.Duration:F2} playing={Playing} cues={_cues.Count} cur={_cur}\n"); } catch { }

        double dur = _media.Duration;
        if (dur > 0)
        {
            if (!_dragging) { Seek.Maximum = dur; Seek.Value = Math.Min(t, dur); }
            TimeText.Text = $"{Util.Fmt(t)} / {Util.Fmt(dur)}";
        }
        if (Playing && Environment.TickCount64 / 1000.0 - _lastHistSave >= 5) SaveHistory();
    }

    void SetCur(int i)
    {
        if (i == _cur) return;
        _cur = i;
        CueList.SelectedIndex = i;
        if (i >= 0 && _settings.AutoScroll && (_dragTb == null || _dragTb == SubEn)) CenterCue(i);   // not under a phrase being dragged
    }

    ScrollViewer? _cueSv;
    void CenterCue(int i)
    {
        _cueSv ??= FindChild<ScrollViewer>(CueList);
        CueList.ScrollIntoView(_cues[i]);
        if (_cueSv == null) return;
        CueList.UpdateLayout();
        if (CueList.ItemContainerGenerator.ContainerFromIndex(i) is not FrameworkElement c || !c.IsDescendantOf(_cueSv)) return;
        double y = c.TransformToAncestor(_cueSv).Transform(new Point(0, 0)).Y;
        _cueSv.ScrollToVerticalOffset(_cueSv.VerticalOffset + y + c.ActualHeight / 2 - _cueSv.ViewportHeight / 2);
    }

    static T? FindChild<T>(DependencyObject d) where T : DependencyObject
    {
        for (int k = 0; k < VisualTreeHelper.GetChildrenCount(d); k++)
        {
            var ch = VisualTreeHelper.GetChild(d, k);
            if (ch is T t) return t;
            if (FindChild<T>(ch) is { } r) return r;
        }
        return null;
    }

    int Ref() => LastBefore(Now);
    void Prev() { int c = Ref(); int k = SkipNoise(IdxAt(Now) >= 0 || _target == c ? c - 1 : c, -1); Go(AbOn && (k < _abA || k > _abB) ? _abB : k); }
    void Next() { int k = SkipNoise(Ref() + 1, +1); Go(AbOn && (k > _abB || k < _abA) ? _abA : k); }   // 구간 반복: ←/→ go round inside the range

    /// <summary>←/→ jump over ♪ (music/noise) cues.</summary>
    int SkipNoise(int k, int dir)
    {
        int start = k;
        while (k >= 0 && k < _cues.Count && _cues[k].Noise) k += dir;
        return k >= 0 && k < _cues.Count ? k : start;
    }
    void Rep() => Go(Math.Max(0, Ref()));
    void TogglePlay() { if (Playing) Pause(); else Play(); }
    void FromStart() { ClearAb(); NoticeBar.Visibility = Visibility.Collapsed; _resumeAt = -1; _target = -1; _media?.Seek(0); RespectGapAt(0); Play(); }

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
        int c = _cur >= 0 && _cur < _cues.Count ? _cur : LastBefore(t);
        _hist.LastCue = c;
        _hist.LastCueText = c >= 0 && c < _cues.Count ? _cues[c].En : _hist.LastCueText;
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

    void Prev_Click(object s, RoutedEventArgs e) => Prev();
    void Next_Click(object s, RoutedEventArgs e) => Next();
    void Rep_Click(object s, RoutedEventArgs e) => Rep();
    void Play_Click(object s, RoutedEventArgs e) => TogglePlay();
    // ---------- 구간 반복 (A-B) ----------
    static readonly string[] AbLabels = ["구간 반복", "구간 A", "구간 반복"];   // on = the same label, lit (keeps the button narrow enough for the shortcut letters)
    int _abA = -1, _abB = -1;   // sentence indexes; A set and B not yet = waiting for the second press
    int _lastCueClick = -1;
    bool AbOn => _abA >= 0 && _abB >= 0 && _abA < _cues.Count;

    /// <summary>Q / [구간 반복]: 1st = A at the start of the sentence on screen, 2nd = B at the end of the sentence on screen, 3rd = off.</summary>
    void Ab_Click(object s, RoutedEventArgs e)
    {
        if (_cues.Count == 0 || _media == null) return;
        int c = Math.Clamp(Ref(), 0, _cues.Count - 1);
        if (AbOn) { ClearAb(); SetStatus("구간 반복 끔"); return; }
        if (_abA < 0)
        {
            _abA = c; _abB = -1;
            if (_loop) { _loop = false; SetOn(BLoop, false); _settings.LoopLine = false; _settings.Save(); _target = -1; }
            ShowAb();
            SetStatus($"구간 A: {Util.Fmt(_cues[c].S)}. 끝낼 문장에서 한 번 더 누르세요");
            return;
        }
        SetAb(Math.Min(_abA, c), Math.Max(_abA, c));
        if (IdxAt(Now) is int i && (i < _abA || i > _abB)) Go(_abA);
    }
    void SetAb(int a, int b)
    {
        _abA = a; _abB = b;
        if (_loop) { _loop = false; SetOn(BLoop, false); _settings.LoopLine = false; _settings.Save(); }
        _target = -1;
        ShowAb();
        SetStatus($"구간 반복: {Util.Fmt(_cues[a].S)} ~ {Util.Fmt(_cues[b].E)} (문장 {b - a + 1}개)");
    }
    void ClearAb()
    {
        if (_abA < 0 && _abB < 0) return;
        _abA = _abB = -1;
        ShowAb();
    }
    void ShowAb()
    {
        AbText.Text = AbOn ? AbLabels[2] : _abA >= 0 ? AbLabels[1] : AbLabels[0];
        SetOn(BAb, _abA >= 0);
        for (int k = 0; k < _cues.Count; k++) _cues[k].InLoop = AbOn && k >= _abA && k <= _abB || !AbOn && k == _abA;
        PlaceAbMarks();
    }
    /// <summary>A and B on the seek bar (the track runs between the thumb's half widths).</summary>
    void PlaceAbMarks()
    {
        double dur = _media?.Duration ?? 0;
        if (_abA < 0 || _abA >= _cues.Count || dur <= 0 || Seek.ActualWidth <= 0) { AbMarks.Visibility = Visibility.Collapsed; return; }
        const double inset = 5.5;
        double w = Seek.ActualWidth - 2 * inset, y = Seek.ActualHeight / 2;
        double X(double t) => inset + Math.Clamp(t / dur, 0, 1) * w;
        double xa = X(_cues[_abA].S), xb = AbOn ? X(_cues[_abB].E) : xa;
        Canvas.SetLeft(AbBand, xa); Canvas.SetTop(AbBand, y - 3); AbBand.Width = Math.Max(2, xb - xa);
        Canvas.SetLeft(AbMarkA, xa - 3); Canvas.SetTop(AbMarkA, y - 18);
        Canvas.SetLeft(AbMarkB, xb - 3); Canvas.SetTop(AbMarkB, y - 18);
        AbMarkB.Visibility = AbOn ? Visibility.Visible : Visibility.Collapsed;
        AbMarks.Visibility = Visibility.Visible;
    }

    void Loop_Click(object s, RoutedEventArgs e)
    {
        _loop = !_loop; SetOn(BLoop, _loop);
        if (_loop) ClearAb();   // 한 문장 반복 and 구간 반복 are one or the other
        _settings.LoopLine = _loop; _settings.Save();
        if (_loop && _target < 0 && _cues.Count > 0) _target = Math.Max(0, Ref());
    }
    void Stop_Click(object s, RoutedEventArgs e) { _stopEach = !_stopEach; SetOn(BStop, _stopEach); _settings.StopEach = _stopEach; _settings.Save(); }
    // ---------- 대사 없는 부분 건너뛰기 ----------
    int _respectNext = -1;   // the next speech cue after a manual seek into a gap: that gap is left alone

    int NextSpeech(double t)
    {
        for (int k = 0; k < _cues.Count; k++) if (!_cues[k].Noise && _cues[k].S > t + 0.05) return k;
        return -1;
    }
    void RespectGapAt(double t) => _respectNext = IdxAt(t) is int i && i >= 0 && !_cues[i].Noise ? -1 : NextSpeech(t);

    /// <summary>While playing: from a ≥ 3 s stretch without dialogue, or a music / sound-tag row, to 0.3 s before the next line.</summary>
    void SkipSilence(double t, int i)
    {
        if (!_settings.SkipSilence || _media == null || !Playing || _dragging || _autoHold || _loop || AbOn || _cues.Count == 0) return;
        if (_stopEach && _target >= 0) return;   // waiting at the end of a line
        if (i >= 0 && !_cues[i].Noise) { _respectNext = -1; return; }   // dialogue
        int n = NextSpeech(t);
        if (n < 0 || n == _respectNext) return;   // the end, or a gap the user chose
        if (i < 0)
        {
            if (_cues[n].S - t < 3) return;
            int p = n - 1; while (p >= 0 && _cues[p].Noise) p--;
            if (p >= 0 && t - _cues[p].E < 0.5) return;   // let the line finish
        }
        double to = Math.Max(0, _cues[n].S - 0.3);
        if (to <= t + 0.5) return;
        _media.Seek(to);
    }

    void ToggleSkipSilence()
    {
        _settings.SkipSilence = !_settings.SkipSilence; _settings.Save();
        SetStatus(_settings.SkipSilence ? "대사 없는 부분 건너뛰기 켬" : "대사 없는 부분 건너뛰기 끔");
    }

    // ---------- 반복 / 연속 재생 ----------
    string? _plCtx;   // playlist the video on screen is played from
    static readonly string[] RepeatLabels = ["반복 끔", "연속 재생", "영상 반복", "목록 반복"];
    static readonly string[] RepeatIcons = ["\uE8EE", "\uE8E4", "\uE8ED", "\uE8EE"];

    void ShowRepeat()
    {
        int m = Math.Clamp(_settings.RepeatMode, 0, 3);
        RepeatText.Text = RepeatLabels[m]; RepeatIcon.Text = RepeatIcons[m];
        SetOn(BRepeat, m != 0);
    }
    void Repeat_Click(object s, RoutedEventArgs e)
    {
        _settings.RepeatMode = (Math.Clamp(_settings.RepeatMode, 0, 3) + 1) % 4; _settings.Save();
        ShowRepeat();
        UpdatePlPos();
        SetStatus(RepeatLabels[_settings.RepeatMode] + (_settings.RepeatMode is 1 or 3 && _plCtx == null ? " (재생목록 영상에서)" : ""));
    }

    PlayCtx? _ctxOverride;   // a library section (course, list, channel, files): its order, kept in memory

    /// <summary>The ordered set the video on screen is played from: a library section, else a stored playlist.</summary>
    PlayCtx? CurrentCtx()
    {
        if (_plCtx == null) return null;
        if (_ctxOverride?.Id == _plCtx) return _ctxOverride;
        var pl = PlaylistStore.Load().FirstOrDefault(p => p.Id == _plCtx);
        return pl == null ? null : new PlayCtx(pl.Id, pl.IsLocal ? pl.Title : "재생목록", pl.Items.Select(x => x.Id).ToList());
    }
    /// <summary>YouTube id, or the full path of a local file.</summary>
    string? CurrentItem => _ytId ?? (_hist?.Kind == "file" ? _hist.Source : null);

    void UpdatePlPos()
    {
        var c = CurrentCtx();
        int i = c != null && CurrentItem is { } cur ? c.IndexOf(cur) : -1;
        PlPosText.Text = c != null && i >= 0 ? $"{c.Label} {i + 1}/{c.Items.Count}" : "";
        PlPosText.Visibility = PlPosText.Text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        BPrevVideo.Visibility = BNextVideo.Visibility = PlPosText.Visibility;
        BPrevVideo.IsEnabled = c != null && i >= 0 && (i > 0 || ListWraps && c.Items.Count > 1);
        BNextVideo.IsEnabled = c != null && i >= 0 && (i < c.Items.Count - 1 || ListWraps && c.Items.Count > 1);
    }

    /// <summary>Opens a library item (YouTube id or file path) as part of its section, so 연속 재생 and Shift+←/→ follow that order.</summary>
    public void OpenInContext(string item, PlayCtx ctx)
    {
        _ctxOverride = ctx;
        if (PlayCtx.IsPath(item))
        {
            if (!File.Exists(item)) { MessageBox.Show(this, "파일을 찾을 수 없어요:\n" + item, "라이브러리", MessageBoxButton.OK, MessageBoxImage.Warning); return; }
            LoadVideo(item); _plCtx = ctx.Id; UpdatePlPos();
        }
        else _ = OpenYouTubeAsync(item, ctx.Id);
    }

    /// <summary>The next (dir 1) or previous (-1) video of the list on screen; false when there is none.</summary>
    /// <summary>play: start the opened video (end of video, or moving while playing); false opens it paused.</summary>
    bool NextVideo(int dir, bool wrap, bool? play = null)
    {
        if (CurrentCtx() is not { } c || CurrentItem is not { } cur) return false;
        int i = c.IndexOf(cur);
        if (i < 0) return false;
        int n = i + dir;
        if (n < 0 || n >= c.Items.Count) { if (!wrap) return false; n = (n + c.Items.Count) % c.Items.Count; }
        var next = c.Items[n];
        if (PlayCtx.IsPath(next) && !File.Exists(next)) return false;
        bool go = play ?? (Playing || _media == _yt && _autoHold && !_holdPaused);   // a YouTube video still waiting to start counts as playing
        Log($"{c.Label} {(dir > 0 ? "next" : "previous")}: {n + 1}/{c.Items.Count} {(go ? "play" : "paused")}");
        SaveHistory(force: true);
        _next = go;
        if (PlayCtx.IsPath(next)) { LoadVideo(next); _plCtx = c.Id; UpdatePlPos(); }
        else _ = OpenYouTubeAsync(next, c.Id);
        return true;
    }
    bool ListWraps => _settings.RepeatMode == 3;
    void PrevVideo_Click(object s, RoutedEventArgs e) => NextVideo(-1, ListWraps);
    void NextVideo_Click(object s, RoutedEventArgs e) => NextVideo(1, ListWraps);

    /// <summary>The video reached its end (YouTube state 0 / MediaEnded).</summary>
    void VideoEnded()
    {
        if (_media == null) return;
        if (_loop && _target >= 0 && _target < _cues.Count) { Go(_target); return; }   // 한 문장 반복 on the last line
        if (AbOn) { Go(_abA); return; }   // 구간 반복 that runs to the end of the video: no next video
        switch (_settings.RepeatMode)
        {
            case 2: _target = -1; _media.Seek(0); RespectGapAt(0); Play(); return;
            case 1 or 3: NextVideo(1, wrap: _settings.RepeatMode == 3, play: true); return;
        }
    }

    void Slow_Click(object s, RoutedEventArgs e) => SetRateIdx((_rateIdx + 1) % Rates.Length);
    void SetRateIdx(int i, bool save = true)
    {
        _rateIdx = i;
        if (save) { _settings.RateIdx = i; _settings.Save(); }
        double r = Rates[i];
        _media?.SetRate(r);
        SlowText.Text = i == 0 ? "느리게" : $"느리게 {r:0.##}×";
        SetOn(BSlow, i != 0);
    }
    void En_Click(object s, RoutedEventArgs e) { _showEn = !_showEn; SetOn(BEn, _showEn); _settings.ShowEn = _showEn; _settings.Save(); }
    void Ko_Click(object s, RoutedEventArgs e)
    {
        _showKo = !_showKo; SetOn(BKo, _showKo); _settings.ShowKo = _showKo; _settings.Save();
        foreach (var c in _cues) c.KoVisibility = _showKo ? Visibility.Visible : Visibility.Hidden;
    }
    void Open_Click(object s, RoutedEventArgs e)
    {
        var dlg = new OpenFileDialog { Filter = "영상 파일|*.mp4;*.mkv;*.avi;*.wmv;*.mov;*.m4v|모든 파일|*.*" };
        if (dlg.ShowDialog(this) == true) LoadVideo(dlg.FileName);
    }

    // ---------- YouTube in Chrome, link back on return ----------
    void Browse_Click(object s, RoutedEventArgs e) => ChromeLink.OpenYouTube();

    readonly HashSet<string> _offered = new();
    DateTime _lastLinkCheck;
    bool _wasActivated;

    /// <summary>Back in the app: the URL of the front Chrome tab (address bar only) or a YouTube link on the clipboard
    /// goes into the link box with [열기] lit. Nothing plays by itself.</summary>
    async void Window_Activated(object? s, EventArgs e)
    {
        if (!_wasActivated) { _wasActivated = true; return; }   // launch: only coming back to the app offers a link
        if (DateTime.UtcNow - _lastLinkCheck < TimeSpan.FromSeconds(1)) return;
        _lastLinkCheck = DateTime.UtcNow;
        string? clip = null;
        try { if (Clipboard.ContainsText()) clip = Clipboard.GetText(); } catch { }
        var chrome = await ChromeLink.FrontTabUrlAsync(TimeSpan.FromSeconds(1.5));
        foreach (var raw in new[] { chrome, clip })
        {
            var url = ChromeLink.YouTubeUrl(raw);
            if (url == null) continue;
            var id = YouTube.ParseId(url); var list = YouTube.ParseList(url);
            if (id != null && id == _ytId && (list == null || _offer?.Id == list || PlaylistBar.Visibility == Visibility.Visible)) continue;   // already on screen
            if (!_offered.Add(url) || UrlBox.Text.Trim() == url) continue;
            UrlBox.Text = url;   // offered, not focused: the shortcuts keep working (Enter opens it)
            _linkOffered = true;
            BOpenLink.Background = OnBg; BOpenLink.Foreground = OnFg;
            Log("link offered from " + (raw == chrome ? "chrome" : "clipboard"));
            return;
        }
    }

    void OpenLink_Click(object s, RoutedEventArgs e) { OpenUrlBox(); }
    void OpenUrlBox()
    {
        ClearLinkOffer();
        _ = OpenYouTubeAsync(UrlBox.Text);
        FocusPlayer();
    }
    bool _linkOffered;
    void ClearLinkOffer() { _linkOffered = false; BOpenLink.ClearValue(BackgroundProperty); BOpenLink.ClearValue(ForegroundProperty); }
    /// <summary>An open (자동 다음 영상 too) takes the keyboard out of the link box, or out of nowhere; a word being typed in the dictionary box keeps it.</summary>
    void LeaveUrlBox()
    {
        if (Keyboard.FocusedElement is TextBox t && t != UrlBox || FocusManager.GetFocusedElement(this) is TextBox l && l != UrlBox) return;
        FocusPlayer();
    }

    /// <summary>Takes keyboard focus out of a text box (never out of the video), so ←/→, Space and the other shortcuts work.</summary>
    void FocusPlayer()
    {
        if (!IsActive)   // another window (a dialog, 백그라운드 번역) has the keyboard: only make the window, not a text box, get it back
        {
            if (FocusManager.GetFocusedElement(this) is TextBox) FocusManager.SetFocusedElement(this, this);
            return;
        }
        if (Keyboard.FocusedElement is not (TextBox or null) && FocusManager.GetFocusedElement(this) is not TextBox) return;
        Keyboard.ClearFocus();
        FocusManager.SetFocusedElement(this, this);
        Focus();
    }
    /// <summary>A click anywhere but a text box (video area, sentence list, empty space) leaves the text box.</summary>
    void Window_PreviewMouseDown(object s, MouseButtonEventArgs e)
    {
        if (Keyboard.FocusedElement is TextBox && !(e.OriginalSource is DependencyObject d && FindAncestor<TextBox>(d) != null)) FocusPlayer();
    }
    static T? FindAncestor<T>(DependencyObject? d) where T : DependencyObject
    {
        for (; d != null; d = d is Visual or System.Windows.Media.Media3D.Visual3D ? VisualTreeHelper.GetParent(d) : LogicalTreeHelper.GetParent(d))
            if (d is T t) return t;
        return null;
    }

    void UrlBox_KeyDown(object s, KeyEventArgs e)
    {
        if (e.Key == Key.Enter) { OpenUrlBox(); e.Handled = true; }
        else if (e.Key == Key.Escape) { FocusPlayer(); e.Handled = true; }
    }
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
        if (!ytBefore && AppSettings.Load().YouTubeSignedIn && _media == _yt && _ytId != null)   // signed in from 설정: reload the player signed in
        {
            _settings.YouTubeSignedIn = true;
            SetStatus("유튜브 로그인됨");
            var at = Now; _autoHold = false; _ = _yt.LoadAsync(_ytId, at);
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

    // ---- remaining subscription usage (Claude Code backend only) ----
    /// <summary>Label for the engine selected in the model box: cached value at once, then refreshed in the background.</summary>
    Task RefreshUsageAsync(bool force = false)
    {
        ApplyUsage(_settings.Backend, Engines.Cached(_settings.Backend));
        return FetchUsageForAsync(_settings.Backend, force);
    }

    async Task FetchUsageForAsync(string be, bool force)
    {
        if (be == "api") { if (be == _settings.Backend) ShowApiCost(); return; }
        if (!_settings.ShowsUsage && be == _settings.Backend) { ApplyUsage(be, null); return; }
        var u = await Engines.UsageAsync(be, force);
        ApplyUsage(be, u);
    }

    void ApplyUsage(string be, EngineUsage? u)
    {
        if (be != _settings.Backend) return;   // another engine is selected now
        if (be == "api") { ShowApiCost(); return; }
        if (!_settings.ShowsUsage || u == null) { UsageText.Visibility = Visibility.Collapsed; return; }
        var now = DateTimeOffset.Now;
        UsageText.Text = u.Compact(now);
        UsageText.Foreground = u.MinLeft < 5 ? Brushes.IndianRed : u.MinLeft < 20 ? Brushes.Orange : (Brush)FindResource("Dim");
        UsageText.ToolTip = u.Full(now).Replace(" / ", "\n") + (string.IsNullOrEmpty(u.Tip) ? "" : "\n\n" + u.Tip);
        UsageText.Visibility = Visibility.Visible;
    }

    /// <summary>Claude API: "API 사용 $1.23 · 남음 약 $98.77", counted here from each reply (the key can't read the balance).</summary>
    void ShowApiCost()
    {
        _costShown = DateTime.UtcNow;
        if (_settings.Backend != "api" || ApiCost.Current() is not { } t) { if (_settings.Backend == "api") UsageText.Visibility = Visibility.Collapsed; return; }
        UsageText.Text = ApiCost.Line(t, _settings.ApiCredit);
        double left = _settings.ApiCredit is { } c ? c - t.Usd : double.MaxValue;
        UsageText.Foreground = left < 1 ? Brushes.IndianRed : left < 5 ? Brushes.Orange : (Brush)FindResource("Dim");
        UsageText.ToolTip = $"이 PC에서 API로 쓴 금액 (앱 계산, {t.Calls}번 호출{(t.Approx ? ", 값표에 없는 모델은 Sonnet 값으로 셈" : "")})\n정확한 잔액은 콘솔 기준이에요 (설정 > 콘솔에서 잔액 확인)";
        UsageText.Visibility = Visibility.Visible;
    }
    DateTime _costShown;
    bool _costPending;
    /// <summary>Spend was added: refresh the line now, or once 5 s after the last refresh (background jobs call often).</summary>
    void OnApiCost() => Dispatcher.BeginInvoke(async () =>
    {
        if (_costPending) return;
        var wait = _costShown.AddSeconds(5) - DateTime.UtcNow;
        if (wait > TimeSpan.Zero) { _costPending = true; await Task.Delay(wait); _costPending = false; }
        ShowApiCost();
    });

    bool _fillingModels;
    /// <summary>All usable engines' models in one list: "Claude · Opus 5.5", "Antigravity · …", "Codex · …" (API only with a key).</summary>
    void FillModelBox()
    {
        _fillingModels = true;
        var list = new List<EngineModel>();
        foreach (var be in Engines.Order)
            if (Engines.Usable(be) || _settings.Backend == be)
                list.AddRange(AppSettings.ModelsFor(be).Select(m => new EngineModel(be, m)));
        ModelBox.ItemsSource = list;
        ModelBox.SelectedItem = list.FirstOrDefault(e => e.Backend == _settings.Backend && e.Model.Key == _settings.CurrentModelKey)
                                ?? list.FirstOrDefault(e => e.Backend == _settings.Backend);
        _fillingModels = false;
    }

    /// <summary>
    /// Check the selected engine's sign-in and quota and refresh the list (the others keep what 설정 last found: their CLIs
    /// are only started when 설정 is open or the user picks them).
    /// </summary>
    async Task RefreshEnginesAsync(bool force = false)
    {
        var be = _settings.Backend;
        var usage = FetchUsageForAsync(be, force);   // runs alongside the login check
        await Engines.RefreshAsync(be, force);
        if (!ModelBox.IsDropDownOpen) FillModelBox();
        await usage;
        var lines = Engines.Order.Where(b => b != "api" && Engines.Usable(b)).Select(b => Engines.Cached(b)?.Text).Where(t => t != null);
        ModelBox.ToolTip = lines.Any() ? string.Join("\n", lines) : null;
    }
    void ModelBox_DropDownOpened(object? s, EventArgs e) => _ = RefreshEnginesAsync();
    /// <summary>Settings: a login finished, refill the model list (engine checks already refreshed).</summary>
    public void EnginesChanged() { if (!ModelBox.IsDropDownOpen) FillModelBox(); }
    void ModelBox_DropDownClosed(object? s, EventArgs e) => FillModelBox();
    void ModelBox_SelectionChanged(object s, SelectionChangedEventArgs e)
    {
        if (_fillingModels) return;
        if (ModelBox.SelectedItem is EngineModel em && (em.Backend != _settings.Backend || em.Model.Key != _settings.CurrentModelKey))
        {
            bool engineChanged = em.Backend != _settings.Backend;
            _settings.Backend = em.Backend;
            _settings.CurrentModelKey = em.Model.Key;
            _settings.Save();
            SetStatus($"번역 모델: {em}");
            if (engineChanged) _ = RefreshUsageAsync(force: true);
        }
    }
    static string NotTranslatedText(TranslationState st)
    {
        int done; lock (st) done = st.Chunks.Count(c => c.Cues != null);
        return done == 0 ? "번역 안 됨" : $"번역 {done}/{st.Chunks.Count}";
    }

    /// <summary>[번역 시작]: missing parts only; a finished video is translated again (after asking).</summary>
    void Retranslate_Click(object s, RoutedEventArgs e)
    {
        if (_ytId == null || _frags == null || _state == null) return;
        if (!_state.Complete && TransJobs.Find(_ytId) is { } now && !now.Cts.IsCancellationRequested) { SetStatus(now.Status); return; }   // already translating
        if (_state.Complete && MessageBox.Show(this, $"{_settings.ModelOption.Short}({_settings.BackendLabel})로 다시 번역할까요?",
                "번역 시작", MessageBoxButton.OKCancel, MessageBoxImage.Question) != MessageBoxResult.OK) return;
        CancelJob();
        TransJobs.Find(_ytId)?.Cts.Cancel();
        // unfinished (failed or missing chunks): translate only those; finished: start over
        if (_state.Complete) lock (_state) { foreach (var c in _state.Chunks) { c.Cues = null; c.Model = null; } YouTube.SaveState(_ytId, _state); }
        _openClock.Restart(); _firstReported = false;
        StartJob(_ytId, _meta ?? new VideoMeta(_ytId, "", 0, ""), _frags, _state);
        RebuildCues();
    }
    void NoticeClose_Click(object s, RoutedEventArgs e) => NoticeBar.Visibility = Visibility.Collapsed;
    void FromStart_Click(object s, RoutedEventArgs e) => FromStart();

    async Task AutoUpdateYtDlpAsync()
    {
        try
        {
            if (await YouTube.UpdateYtDlpAsync(_settings, false, Log) is { } changed) SetStatus(changed);
        }
        catch (Exception ex) { Log("yt-dlp auto-update: " + ex.Message); }
    }

    void CueList_Click(object s, MouseButtonEventArgs e)
    {
        if (WordUp(e)) return;   // a word or a dragged phrase of the English line: looked up, no seek
        if (ItemsControl.ContainerFromElement(CueList, (DependencyObject)e.OriginalSource) is ListBoxItem item)
        {
            int i = CueList.ItemContainerGenerator.IndexFromContainer(item);
            if (Mods() == ModifierKeys.Shift && _cues.Count > 0)   // Shift+click: from the line clicked before (or on screen) to this one
            {
                int from = _lastCueClick >= 0 && _lastCueClick < _cues.Count ? _lastCueClick : Math.Max(0, Ref());
                SetAb(Math.Min(from, i), Math.Max(from, i));
                Go(_abA);
            }
            else
            {
                if (AbOn && (i < _abA || i > _abB)) ClearAb();
                _lastCueClick = i;
                Go(i);
            }
        }
        e.Handled = true;
    }
    void Video_Click(object s, MouseButtonEventArgs e) => TogglePlay();

    // ---------- volume ----------
    bool _loadingVol;
    readonly DispatcherTimer _volHide = new() { Interval = TimeSpan.FromSeconds(1.5) };

    void ApplyVolume(bool save = true)
    {
        _local.SetVolume(_settings.Volume, _settings.Muted);
        if (_yt.Ready) _yt.SetVolume(_settings.Volume, _settings.Muted);
        ShowMute();
        VolText.Text = _settings.Muted ? "0%" : $"{_settings.Volume}%";
        _volHide.Stop(); _volHide.Tick -= HideVol; _volHide.Tick += HideVol; _volHide.Start();
        if (save) { try { var f = AppSettings.Load(); f.Volume = _settings.Volume; f.Muted = _settings.Muted; f.Save(); } catch { } }
    }
    void HideVol(object? s, EventArgs e) { _volHide.Stop(); VolText.Text = ""; }
    void ShowMute() => MuteIcon.Text = _settings.Muted || _settings.Volume == 0 ? "\uE74F" : "\uE767";

    void Vol_ValueChanged(object s, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_loadingVol) return;
        _settings.Volume = (int)Math.Round(e.NewValue);
        if (_settings.Muted && _settings.Volume > 0) _settings.Muted = false;   // moving the slider unmutes
        ApplyVolume();
    }
    void StepVolume(int d)
    {
        _settings.Muted = false;
        VolSlider.Value = Math.Clamp(_settings.Volume + d, 0, 100);   // → Vol_ValueChanged
        ApplyVolume();
    }
    void ToggleMute() { _settings.Muted = !_settings.Muted; ApplyVolume(); }
    void Mute_Click(object s, RoutedEventArgs e) => ToggleMute();

    // ---------- English dictionary (Naver, shown in our own panel) ----------
    int _dictSeq;
    string? _dictAudio;
    System.Windows.Media.MediaPlayer? _dictPlayer;

    /// <summary>restore: reopening the panel at start (not saved to the 단어장, no AI 풀이).</summary>
    async void LookUp(string word, VocabCtx? ctx = null, bool restore = false)
    {
        word = word.Trim();
        if (word.Length == 0) return;
        if (!_settings.DictOpen || _settings.DictWord != word) { _settings.DictOpen = true; _settings.DictWord = word; _settings.Save(); }
        int seq = ++_dictSeq;
        DictSaved.Visibility = Visibility.Collapsed;
        DictBox.Text = word;
        DictWord.Text = word; DictPhon.Text = ""; DictFreq.Text = ""; BDictAudio.Visibility = Visibility.Collapsed; _dictAudio = null;
        DictBody.Inlines.Clear();
        _ctxCts?.Cancel(); _ctxCts = null; DictCtx.Inlines.Clear(); DictCtx.Visibility = Visibility.Collapsed; _dEntry = null;
        DictPanel.Visibility = Visibility.Visible;
        DictEntry? e;
        try { e = await NaverDict.LookUpBestAsync(word); }
        catch (Exception ex)
        {
            if (seq != _dictSeq) return;
            Log("dictionary: " + ex.Message);
            DictBody.Inlines.Clear(); DictBody.Inlines.Add(new System.Windows.Documents.Run("사전에 연결하지 못했어요") { Foreground = DimBrush });
            return;
        }
        if (seq != _dictSeq) return;   // a newer lookup is on the way
        DictBody.Inlines.Clear();
        if (e == null)
        {
            await NoEntry(word, ctx, seq, save: !restore);   // the panel restored at startup doesn't count as a new lookup   // a phrase or sentence the dictionary doesn't have: each word's meaning + [AI 풀이]
            return;
        }
        // a British spelling found under the American one: "disorganised (= disorganized)"
        bool alias = !string.Equals(e.Word, word, StringComparison.OrdinalIgnoreCase) && !word.Contains(' ')
            && NaverDict.UsVariants(word).Contains(e.Word.ToLowerInvariant());
        DictWord.Text = alias ? $"{word} (= {e.Word})" : e.Word; DictPhon.Text = e.Phonetic ?? ""; DictFreq.Text = "   " + WordFreq.Label(e.Word);
        if (e.EnEn)   // no Korean meaning anywhere: the English definition, marked, with [AI 풀이]
        {
            DictBody.Inlines.Add(new System.Windows.Documents.Run("영영 풀이") { Foreground = OnBg, FontSize = 12 });
            DictBody.Inlines.Add(new System.Windows.Documents.LineBreak());
        }
        // 문맥 뜻: kept from an earlier click, or read off the Korean subtitle — known before the word is saved
        CtxMeaning? cm = null;
        bool inLine = !e.EnEn && ctx is { En.Length: > 0 };
        if (inLine)
        {
            cm = ContextSense.Cached(e.Word, ctx!);
            if (cm == null && ContextSense.FromTranslation(e, ctx!.Ko) is { } h) { cm = h; ContextSense.Remember(e.Word, ctx, h); }
            if (cm != null) ctx!.Sense = cm.Meaning;
        }
        if (!e.EnEn && !restore) try { VocabStore.Add(e, ctx); DictSaved.Visibility = Visibility.Visible; } catch (Exception ex) { Log("vocab: " + ex.Message); }
        _dictAudio = e.Audio; BDictAudio.Visibility = e.Audio != null ? Visibility.Visible : Visibility.Collapsed;
        _dEntry = e; _dOthers = false;
        bool ask = inLine && cm == null && CanAskContext();
        ShowCtx(cm, ask);
        RenderSenses(e, cm?.Sense ?? -1);
        if (e.EnEn) AddAiButton(word, ctx, seq);
        if (ask) _ = AskContextAsync(seq, e.Word, ctx!, e.Senses.SelectMany(x => x.Means).ToList(), e);
    }

    // ---------- 문맥 뜻 ----------
    DictEntry? _dEntry;          // the entry on screen (for 다른 뜻 펼치기)
    int _dSense = -1;            // its meaning that fits the line
    bool _dOthers;               // 다른 뜻 shown
    CancellationTokenSource? _ctxCts;

    bool CanAskContext() => _settings.ContextAi && (ContextSense.Override != null || ExplainBackend() != null);

    /// <summary>"이 문장에서: 통행증, 출입증 (명사)" and why, or "문맥 확인 중" while the AI is asked.</summary>
    void ShowCtx(CtxMeaning? cm, bool pending)
    {
        DictCtx.Inlines.Clear();
        if (cm == null && !pending) { DictCtx.Visibility = Visibility.Collapsed; return; }
        DictCtx.Inlines.Add(new System.Windows.Documents.Run("이 문장에서  ") { Foreground = OnBg, FontSize = 12 });
        if (cm == null) DictCtx.Inlines.Add(new System.Windows.Documents.Run("문맥 확인 중") { Foreground = DimBrush });
        else
        {
            DictCtx.Inlines.Add(new System.Windows.Documents.Run(cm.Meaning) { Foreground = KoBrush, FontWeight = FontWeights.Bold, FontSize = 14 });
            if (cm.Pos.Length > 0) DictCtx.Inlines.Add(new System.Windows.Documents.Run($"  ({cm.Pos})") { Foreground = DimBrush });
            if (cm.Why.Length > 0)
            {
                DictCtx.Inlines.Add(new System.Windows.Documents.LineBreak());
                DictCtx.Inlines.Add(new System.Windows.Documents.Run(cm.Why) { Foreground = DimBrush, FontSize = 12 });
            }
        }
        DictCtx.Visibility = Visibility.Visible;
    }

    /// <summary>The dictionary meanings: the one that fits the line first (lit), the rest under "다른 뜻"; all of them when none is known.</summary>
    void RenderSenses(DictEntry e, int fit)
    {
        _dSense = fit;
        var keep = DictBody.Inlines.FirstOrDefault() is System.Windows.Documents.Run { Text: "영영 풀이" };
        DictBody.Inlines.Clear();
        if (keep) { DictBody.Inlines.Add(new System.Windows.Documents.Run("영영 풀이") { Foreground = OnBg, FontSize = 12 }); DictBody.Inlines.Add(new System.Windows.Documents.LineBreak()); }
        var flat = e.Senses.SelectMany(x => x.Means.Select(m => (x.Pos, m))).ToList();
        void Line(IEnumerable<(string pos, string m, int n)> items)
        {
            foreach (var g in items.GroupBy(x => x.pos))
            {
                if (DictBody.Inlines.Count > 0 && DictBody.Inlines.LastInline is not System.Windows.Documents.LineBreak) DictBody.Inlines.Add(new System.Windows.Documents.LineBreak());
                if (g.Key.Length > 0) DictBody.Inlines.Add(new System.Windows.Documents.Run(g.Key + "  ") { Foreground = OnBg });
                DictBody.Inlines.Add(new System.Windows.Documents.Run(string.Join("  ", g.Select(x => $"{x.n}. {x.m}"))));
            }
        }
        var all = flat.Select((x, i) => (x.Pos, x.m, n: i + 1)).ToList();
        if (fit >= 0 && fit < all.Count && all.Count > 1)
        {
            var (pos, m, n) = all[fit];
            if (DictBody.Inlines.Count > 0 && DictBody.Inlines.LastInline is not System.Windows.Documents.LineBreak) DictBody.Inlines.Add(new System.Windows.Documents.LineBreak());
            if (pos.Length > 0) DictBody.Inlines.Add(new System.Windows.Documents.Run(pos + "  ") { Foreground = OnBg });
            DictBody.Inlines.Add(new System.Windows.Documents.Run($"{n}. {m}") { Background = new SolidColorBrush(Color.FromRgb(0x3A, 0x33, 0x18)), Foreground = KoBrush });
            DictBody.Inlines.Add(new System.Windows.Documents.LineBreak());
            var more = new System.Windows.Documents.Hyperlink(new System.Windows.Documents.Run(_dOthers ? "다른 뜻 접기 ▴" : $"다른 뜻 {all.Count - 1}개 ▾"))
                { Foreground = DimBrush, TextDecorations = null, Cursor = Cursors.Hand, FontSize = 12 };
            more.Click += (_, _) => { _dOthers = !_dOthers; if (_dEntry is { } d) RenderSenses(d, _dSense); };
            DictBody.Inlines.Add(more);
            if (_dOthers) { DictBody.Inlines.Add(new System.Windows.Documents.LineBreak()); Line(all.Where((_, i) => i != fit)); }
        }
        else Line(all);
        if (e.Example != null && (fit < 0 || _dOthers))
        {
            DictBody.Inlines.Add(new System.Windows.Documents.LineBreak());
            DictBody.Inlines.Add(new System.Windows.Documents.Run(e.Example) { FontFamily = new FontFamily("Arial"), FontStyle = FontStyles.Italic, Foreground = DimBrush });
            if (e.ExampleKo != null) { DictBody.Inlines.Add(new System.Windows.Documents.LineBreak()); DictBody.Inlines.Add(new System.Windows.Documents.Run(e.ExampleKo) { Foreground = KoBrush }); }
        }
    }

    /// <summary>
    /// The AI's 문맥 뜻 for a word whose meaning the Korean subtitle doesn't show. Waits a moment first (a quick next click
    /// asks for that word instead), and a newer click cancels the question. The answer is kept: a second click never asks again.
    /// </summary>
    async Task AskContextAsync(int seq, string word, VocabCtx ctx, List<string> means, DictEntry? e)
    {
        _ctxCts?.Cancel();
        var cts = _ctxCts = new CancellationTokenSource();
        CtxMeaning? cm = null;
        try
        {
            await Task.Delay(ContextDebounceMs, cts.Token);
            if (seq != _dictSeq) return;
            var be = ContextSense.Override == null ? ExplainBackend() : null;
            var sw = Stopwatch.StartNew();
            cm = await ContextSense.AskAsync(be, word, ctx, means, cts.Token);
            if (cm != null) Log($"문맥 뜻 \"{word}\" in {sw.Elapsed.TotalSeconds:F1}s{(be != null ? " (" + be.Name + ")" : "")}{(be is ClaudeApiBackend a ? $" ${a.Total:0.0000}" : "")}");
        }
        catch (OperationCanceledException) { return; }
        catch (Exception ex) { Log("문맥 뜻: " + ex.Message); }
        if (cm != null) try { VocabStore.SetSense(word, ctx, cm.Meaning); } catch (Exception ex) { Log("vocab: " + ex.Message); }
        if (seq != _dictSeq || cts.IsCancellationRequested) return;
        ShowCtx(cm, false);
        if (e != null && cm != null) RenderSenses(e, cm.Sense);
    }
    internal static int ContextDebounceMs = 250;

    void DictAudio_Click(object s, RoutedEventArgs e)
    {
        if (_dictAudio == null) return;
        _dictPlayer ??= new System.Windows.Media.MediaPlayer();
        _dictPlayer.Open(new Uri(_dictAudio));
        _dictPlayer.Play();
    }

    void DictSearch_Click(object s, RoutedEventArgs e) => LookUp(DictBox.Text);

    // ---------- AI 풀이 ----------
    /// <summary>A fast model of an engine that is installed and signed in: Claude Code Haiku, else Antigravity's light model, else the chosen engine's first model.</summary>
    ILlmBackend? ExplainBackend()
    {
        string? p;
        if (Engines.Usable("cli")) return MakeBackend("cli", AppSettings.Models[0], out p);
        if (Engines.Usable("agy")) return MakeBackend("agy", AppSettings.AgyModels.FirstOrDefault(m => m.Key.EndsWith("-low")) ?? AppSettings.AgyModels[0], out p);
        var be = _settings.Backend;
        if (!Engines.Usable(be)) return null;
        return MakeBackend(be, be == "api" ? AppSettings.Models[0] : AppSettings.ModelsFor(be)[0], out p, structured: false);
    }

    /// <summary>
    /// No dictionary entry: each word's short meaning (particular → 특정한 · occasion → 경우, 때) and an [AI 풀이] button.
    /// The AI is only called on that button (an explanation already made for this line is shown right away).
    /// </summary>
    async Task NoEntry(string text, VocabCtx? ctx, int seq, string? note = null, bool save = true)
    {
        DictBody.Inlines.Clear();
        if (note != null) { DictBody.Inlines.Add(new System.Windows.Documents.Run(note) { Foreground = DimBrush }); DictBody.Inlines.Add(new System.Windows.Documents.LineBreak()); }
        if (Explainer.Cached(text, ctx?.En) != null && note == null) { await ExplainInPanel(text, ctx, seq, save); return; }
        var words = System.Text.RegularExpressions.Regex.Matches(text, @"[A-Za-z][A-Za-z'’\-]*").Select(m => m.Value)
            .Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        var shown = words.Count > 1 ? words.Where(w => !NaverDict.IsFiller(w)).Take(8).ToList() : [];
        var parts = new List<(string w, string mean)>();
        // a dragged phrase in a line: its 문맥 뜻 too (kept, or asked once the words' meanings are in)
        bool inLine = note == null && save && ctx is { En.Length: > 0 } && words.Count > 0 && (text.Trim().Contains(' ') || WordFreq.Rank(text) != int.MaxValue);
        CtxMeaning? pcm = inLine ? ContextSense.Cached(text, ctx!) : null;
        bool ask = inLine && pcm == null && CanAskContext();
        if (inLine) ShowCtx(pcm, ask);
        if (shown.Count > 0)
        {
            var found = await Task.WhenAll(shown.Select(async w =>
            {
                try
                {
                    var lw = w.ToLowerInvariant();
                    foreach (var v in new[] { WordFreq.Lemma(lw), lw.EndsWith('s') && !lw.EndsWith("ss") ? lw[..^1] : lw, lw }.Distinct())
                        if (await NaverDict.LookUpBestAsync(v) is { EnEn: false } hit && hit.Senses.SelectMany(x => x.Means).Any(x => ShortMeaning(x).Length > 0)) return hit;
                    return null;
                }
                catch { return null; }
            }));
            if (seq != _dictSeq) return;
            for (int i = 0; i < shown.Count; i++)
                if (found[i] is { EnEn: false } f && f.Senses.SelectMany(x => x.Means).Select(ShortMeaning).Where(x => x.Length > 0).Distinct().Take(2).ToList() is { Count: > 0 } ms)
                    parts.Add((f.Word, string.Join(", ", ms)));
        }
        if (parts.Count > 0)
        {
            for (int i = 0; i < parts.Count; i++)
            {
                if (i > 0) DictBody.Inlines.Add(new System.Windows.Documents.LineBreak());
                var link = new System.Windows.Documents.Hyperlink(new System.Windows.Documents.Run(parts[i].w)) { Foreground = OnBg, TextDecorations = null, Cursor = Cursors.Hand, ToolTip = parts[i].w + " 찾기" };
                string w = parts[i].w;
                link.Click += (_, _) => LookUp(w, ctx);
                DictBody.Inlines.Add(link);
                DictBody.Inlines.Add(new System.Windows.Documents.Run(" → " + parts[i].mean));
            }
        }
        else if (note == null) DictBody.Inlines.Add(new System.Windows.Documents.Run("사전에 없는 말이에요") { Foreground = DimBrush });
        if (ask && seq == _dictSeq) _ = AskContextAsync(seq, text, ctx!, parts.Select(x => $"{x.w}: {x.mean}").ToList(), null);
        // [AI 풀이]: a phrase, or a single word that is English (not a typo or a name)
        bool worth = text.Trim().Contains(' ') || WordFreq.Rank(text) != int.MaxValue;
        if (!worth) return;
        AddAiButton(text, ctx, seq);
    }

    /// <summary>[AI 풀이] under the dictionary text: the AI is only called when it is pressed.</summary>
    void AddAiButton(string text, VocabCtx? ctx, int seq)
    {
        bool can = Explainer.Override != null || ExplainBackend() != null;
        var b = new Button
        {
            Content = "AI 풀이", Padding = new Thickness(10, 1, 10, 1), Margin = new Thickness(0, 6, 0, 0), FontSize = 12, Focusable = false,
            IsEnabled = can, ToolTip = can ? "이 대사 속 뜻을 AI가 짧게 풀이 (설정의 번역 엔진 사용)" : "쓸 수 있는 AI 엔진이 없어요 (설정에서 로그인)",
        };
        ToolTipService.SetShowOnDisabled(b, true);
        b.Click += async (_, _) => { if (seq == _dictSeq) await ExplainInPanel(text, ctx, seq); };
        DictBody.Inlines.Add(new System.Windows.Documents.LineBreak());
        DictBody.Inlines.Add(new System.Windows.Documents.InlineUIContainer(b) { BaselineAlignment = BaselineAlignment.Center });
    }

    /// <summary>A dictionary meaning cut to its core: "(어떤 일이 일어나는 특정한) 때, 경우" → "때".</summary>
    static string ShortMeaning(string m)
    {
        m = System.Text.RegularExpressions.Regex.Replace(m, @"\([^)]*\)|\[[^\]]*\]|\{[^}]*\}|=\S+|\.\.\.|…", " ");
        m = m.Split([',', ';', '/', '.'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).FirstOrDefault(x => x.Any(char.IsLetter)) ?? "";
        m = System.Text.RegularExpressions.Regex.Replace(m, @"\s+", " ").Trim(' ', '·', '-', '~');
        return m.Length > 12 ? m[..12] + "…" : m;
    }

    async Task ExplainInPanel(string phrase, VocabCtx? ctx, int seq, bool save = true)
    {
        var label = new System.Windows.Documents.Run("AI 풀이") { Foreground = OnBg, FontSize = 12 };
        DictBody.Inlines.Clear();
        DictBody.Inlines.Add(label); DictBody.Inlines.Add(new System.Windows.Documents.LineBreak());
        DictBody.Inlines.Add(new System.Windows.Documents.Run("풀이 중") { Foreground = DimBrush });
        Explanation? x = null;
        try
        {
            var be = Explainer.Override == null && Explainer.Cached(phrase, ctx?.En) == null ? ExplainBackend() : null;
            if (be == null && Explainer.Override == null && Explainer.Cached(phrase, ctx?.En) == null)
            {
                if (seq == _dictSeq) await NoEntry(phrase, ctx, seq, "쓸 수 있는 AI 엔진이 없어요 (설정에서 로그인)");
                return;
            }
            var sw = Stopwatch.StartNew();
            x = await Explainer.ExplainAsync(be, phrase, ctx?.En, CancellationToken.None);
            Log($"AI 풀이 \"{phrase}\" in {sw.Elapsed.TotalSeconds:F1}s{(be != null ? " (" + be.Name + ")" : "")}{(be is ClaudeApiBackend a ? $" ${a.Total:0.0000}" : "")}");
        }
        catch (Exception ex) { Log("AI 풀이: " + ex.Message); }
        if (seq != _dictSeq) return;
        if (x == null) { await NoEntry(phrase, ctx, seq, "AI 풀이를 받지 못했어요. 잠시 뒤 다시 눌러 보세요"); return; }
        DictBody.Inlines.Clear();
        DictBody.Inlines.Add(label); DictBody.Inlines.Add(new System.Windows.Documents.LineBreak());
        DictBody.Inlines.Add(new System.Windows.Documents.Run(x.Meaning));
        if (x.Nuance.Length > 0) { DictBody.Inlines.Add(new System.Windows.Documents.LineBreak()); DictBody.Inlines.Add(new System.Windows.Documents.Run(x.Nuance) { Foreground = DimBrush }); }
        if (x.Literal.Length > 0) { DictBody.Inlines.Add(new System.Windows.Documents.LineBreak()); DictBody.Inlines.Add(new System.Windows.Documents.Run("직역: " + x.Literal) { Foreground = DimBrush }); }
        if (ctx is { En.Length: > 0 })
        {
            DictBody.Inlines.Add(new System.Windows.Documents.LineBreak());
            DictBody.Inlines.Add(new System.Windows.Documents.Run(ctx.En) { FontFamily = new FontFamily("Arial"), FontStyle = FontStyles.Italic, Foreground = DimBrush });
        }
        if (x.Ko.Length > 0) { DictBody.Inlines.Add(new System.Windows.Documents.LineBreak()); DictBody.Inlines.Add(new System.Windows.Documents.Run(x.Ko) { Foreground = KoBrush }); }
        DictFreq.Text = "   " + WordFreq.Label(phrase);
        if (save) try { VocabStore.AddAi(phrase, x, ctx); DictSaved.Visibility = Visibility.Visible; } catch (Exception ex) { Log("vocab: " + ex.Message); }
    }

    // ---------- 단어장 ----------
    VocabCtx CtxFor(Cue c)
    {
        int i = _cues.IndexOf(c);
        return new()
        {
            En = c.En, Ko = c.Pending ? "" : c.Ko, T = c.S, Index = i,
            Prev = i > 0 ? _cues[i - 1].En : "", Next = i >= 0 && i + 1 < _cues.Count ? _cues[i + 1].En : "",
            VideoId = _ytId, Source = _hist?.Source, Title = _hist?.Title ?? "", Kind = _hist?.Kind ?? (_ytId != null ? "youtube" : "local"),
        };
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

    double _openAt = -1;   // next open: start paused here (a 단어장 line)
    /// <summary>Open the video a 단어장 line came from, paused at that line. False when the file is gone.</summary>
    public bool OpenContext(VocabCtx c)
    {
        if (c.VideoId != null) { _openAt = c.T; _ = OpenYouTubeAsync(c.VideoId); return true; }
        if (c.Source != null && File.Exists(c.Source)) { _openAt = c.T; LoadVideo(c.Source); return true; }
        MessageBox.Show(this, "영상을 찾을 수 없어요", "단어장", MessageBoxButton.OK, MessageBoxImage.Warning);
        return false;
    }
    void ApplyOpenAt()
    {
        if (_next is { } play)   // 연속 재생 / 이전·다음 영상: keep playing, or stay paused if it was paused
        {
            _next = null;
            if (play) { _holdPaused = false; _playNext = true; }
            else { _holdPaused = true; _playNext = false; if (_resumeAt < 0) _resumeAt = 0; }
        }
        if (_openAt < 0) return;
        _resumeAt = Math.Max(0, _openAt - 0.5); _holdPaused = true; _openAt = -1;
    }
    /// <summary>Modifier keys for the window's key handler (a test seam: Keyboard.Modifiers reads the physical keyboard).</summary>
    internal static Func<ModifierKeys> Mods = () => Keyboard.Modifiers;
    bool? _next;       // set by NextVideo for the open it starts: true = play, false = open paused
    bool _playNext;    // that open must start playing even if the player still reports the last video's position
    void DictClose_Click(object s, RoutedEventArgs e) { DictPanel.Visibility = Visibility.Collapsed; _settings.DictOpen = false; _settings.Save(); }
    void DictBox_KeyDown(object s, KeyEventArgs e)
    {
        if (e.Key == Key.Enter) { LookUp(DictBox.Text); e.Handled = true; }
        else if (e.Key == Key.Escape) { Keyboard.ClearFocus(); FocusManager.SetFocusedElement(this, this); e.Handled = true; }
    }

    // ---------- words of the English lines: hover highlight, click = word, drag = phrase ----------
    TextBlock? _hlTb; int _hlA = -1, _hlB = -1;
    TextBlock? _dragTb; int _dragFrom, _dragTo;

    void Highlight(TextBlock? tb, int a, int b)
    {
        if (tb == null || a < 0) { WordPick.Clear(_hlTb); _hlTb = null; _hlA = _hlB = -1; return; }
        if (tb == _hlTb && a == _hlA && b == _hlB) return;
        if (_hlTb != tb) WordPick.Clear(_hlTb);
        _hlTb = tb; _hlA = a; _hlB = b;
        WordPick.Show(tb, a, b);
    }

    void CancelWordDrag()
    {
        var tb = _dragTb; _dragTb = null;
        tb?.ReleaseMouseCapture();
        Highlight(null, -1, -1);
    }

    static TextBlock? EnLineFrom(object src, DependencyObject stop)
    {
        for (var d = src as DependencyObject; d != null && d != stop; d = d is Visual ? VisualTreeHelper.GetParent(d) : LogicalTreeHelper.GetParent(d))
            if (d is TextBlock { Tag: "en" } tb) return tb;
        return null;
    }

    bool WordDown(TextBlock tb, MouseButtonEventArgs e)
    {
        if (!WordDownAt(tb, e.GetPosition(tb))) return false;
        e.Handled = true;   // no item selection, no list drag-scrolling
        return true;
    }
    bool WordDownAt(TextBlock tb, Point p)
    {
        int k = WordPick.IndexAt(tb, p, false);
        if (k < 0) return false;
        _dragTb = tb; _dragFrom = _dragTo = k;
        tb.LostMouseCapture -= WordCaptureLost; tb.LostMouseCapture += WordCaptureLost;
        tb.CaptureMouse();
        Highlight(tb, k, k);
        return true;
    }
    void WordCaptureLost(object s, MouseEventArgs e) { if (_dragTb == s) { _dragTb = null; Highlight(null, -1, -1); } }

    void WordMove(TextBlock? over, MouseEventArgs e) => WordMoveAt(over, tb => e.GetPosition(tb));
    void WordMoveAt(TextBlock? over, Func<TextBlock, Point> pos)
    {
        if (_dragTb is { } d)
        {
            int k = WordPick.IndexAt(d, pos(d), true);
            if (k >= 0) { _dragTo = k; Highlight(d, Math.Min(_dragFrom, k), Math.Max(_dragFrom, k)); }
            return;
        }
        int w = over != null ? WordPick.IndexAt(over, pos(over), false) : -1;
        Highlight(w >= 0 ? over : null, w, w);
    }

    /// <summary>End of a press that started on a word: look up the word or the dragged phrase (the selection stays lit).</summary>
    bool WordUp(MouseButtonEventArgs e)
    {
        if (!WordUpCore()) return false;
        e.Handled = true;
        return true;
    }
    bool WordUpCore()
    {
        if (_dragTb is not { } tb) return false;
        _dragTb = null;
        tb.ReleaseMouseCapture();
        int a = Math.Min(_dragFrom, _dragTo), b = Math.Max(_dragFrom, _dragTo);
        var cue = tb == SubEn ? (IdxAt(Now) is int ci && ci >= 0 ? _cues[ci] : null) : tb.DataContext as Cue;
        if (WordPick.Text(tb, a, b) is { } text) LookUp(text, cue != null ? CtxFor(cue) : null);
        Highlight(tb, a, b);
        return true;
    }

    void CueList_Down(object s, MouseButtonEventArgs e) { if (EnLineFrom(e.OriginalSource, CueList) is { } tb) WordDown(tb, e); }
    void CueList_Move(object s, MouseEventArgs e) => WordMove(EnLineFrom(e.OriginalSource, CueList), e);
    void CueList_Leave(object s, MouseEventArgs e) { if (_dragTb == null && _hlTb != SubEn) Highlight(null, -1, -1); }
    void CueList_Scrolled(object s, ScrollChangedEventArgs e)
    {
        if (e.VerticalChange == 0 && e.ExtentHeightChange == 0) return;
        if (_dragTb != null && _dragTb != SubEn) CancelWordDrag();   // rows get recycled under the mouse
        else if (_hlTb != null && _hlTb != SubEn) Highlight(null, -1, -1);
    }

    void SubEn_Down(object s, MouseButtonEventArgs e) => WordDown(SubEn, e);
    void SubEn_Move(object s, MouseEventArgs e) => WordMove(SubEn, e);
    void SubEn_Up(object s, MouseButtonEventArgs e) => WordUp(e);
    void SubEn_Leave(object s, MouseEventArgs e) { if (_dragTb == null && _hlTb == SubEn) Highlight(null, -1, -1); }
    void SubEn_TextChanged(object? s, EventArgs e)
    {
        if (_dragTb == SubEn) CancelWordDrag();
        else if (_hlTb == SubEn) Highlight(null, -1, -1);
    }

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

    // ---------- seek bar ----------
    // The Slider marks track clicks as handled before ordinary handlers run, so its mouse events are hooked with
    // handledEventsToo and the bar is driven by hand: press anywhere → jump there, drag → follow, release → seek.
    void HookSeekBar()
    {
        Seek.AddHandler(PreviewMouseLeftButtonDownEvent, new MouseButtonEventHandler(Seek_Down), true);
        Seek.AddHandler(PreviewMouseMoveEvent, new MouseEventHandler(Seek_Move), true);
        Seek.AddHandler(PreviewMouseLeftButtonUpEvent, new MouseButtonEventHandler(Seek_Up), true);
        Seek.LostMouseCapture += (_, _) => { if (_dragging) EndSeekDrag(); };
    }
    double SeekValueAt(MouseEventArgs e)
    {
        if (Seek.Template.FindName("PART_Track", Seek) is System.Windows.Controls.Primitives.Track tr && tr.ActualWidth > 0)
            return Math.Clamp(tr.ValueFromPoint(e.GetPosition(tr)), Seek.Minimum, Seek.Maximum);
        return Math.Clamp(e.GetPosition(Seek).X / Math.Max(1, Seek.ActualWidth) * Seek.Maximum, Seek.Minimum, Seek.Maximum);
    }
    void Seek_Down(object s, MouseButtonEventArgs e)
    {
        if (_media == null || Seek.Maximum <= 1) return;
        _dragging = true;
        Seek.Value = SeekValueAt(e);
        Seek.CaptureMouse();
        e.Handled = true;
    }
    void Seek_Move(object s, MouseEventArgs e)
    {
        if (_dragging && e.LeftButton == MouseButtonState.Pressed) Seek.Value = SeekValueAt(e);
    }
    void Seek_Up(object s, MouseButtonEventArgs e)
    {
        if (!_dragging) return;
        Seek.Value = SeekValueAt(e);
        e.Handled = true;
        EndSeekDrag();
    }
    void EndSeekDrag()
    {
        _dragging = false; _target = -1;
        if (AbOn && (Seek.Value < _cues[_abA].S - Pre - 0.5 || Seek.Value > _cues[_abB].E + Post + 0.5)) ClearAb();   // left the range
        if (Seek.IsMouseCaptured) Seek.ReleaseMouseCapture();
        _media?.Seek(Seek.Value);
        RespectGapAt(Seek.Value);
    }
    void Seek_ValueChanged(object s, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_dragging) TimeText.Text = $"{Util.Fmt(Seek.Value)} / {Util.Fmt(Seek.Maximum)}";
    }

    // ---------- local media events ----------
    void Player_MediaOpened(object s, RoutedEventArgs e)
    {
        _local.SetVolume(_settings.Volume, _settings.Muted);
        if (_rateIdx != 0) _local.SetRate(Rates[_rateIdx]);
        if (Player.NaturalDuration.HasTimeSpan) _local.Duration = Player.NaturalDuration.TimeSpan.TotalSeconds;
        if (_hist != null && _local.Duration > 0) _hist.Duration = _local.Duration;
        if (_pauseOnOpen)
        {
            _pauseOnOpen = false;
            if (_resumeAt >= 0 && _holdPaused) { _holdPaused = false; ShowResumeNotice(_resumeAt); Player.Pause(); _local.MarkPaused(); _local.Seek(_resumeAt); }
            else if (_resumeAt >= 0) { ShowResumeNotice(_resumeAt); _local.Seek(_resumeAt); _local.Play(); }
            else if (_playNext) { _playNext = false; _local.Seek(0); _local.Play(); }
            else { Player.Pause(); _local.MarkPaused(); _local.Seek(0); }
        }
        if (Environment.GetEnvironmentVariable("EP_AUTOTEST") == "1")
            new DispatcherTimer(TimeSpan.FromSeconds(1), DispatcherPriority.Normal, (t, _) =>
            {
                ((DispatcherTimer)t!).Stop();
                if (_cues.Count > 8) Go(8);   // like clicking a sentence in the list
                new DispatcherTimer(TimeSpan.FromSeconds(5), DispatcherPriority.Normal, (t2, _) => { ((DispatcherTimer)t2!).Stop(); Close(); }, Dispatcher).Start();
            }, Dispatcher).Start();
    }
    void Player_MediaEnded(object s, RoutedEventArgs e)
    {
        SaveHistory(force: true);
        if (_loop && _target >= 0 || AbOn || _settings.RepeatMode == 2) { VideoEnded(); return; }
        if (_settings.RepeatMode is 1 or 3 && NextVideo(1, wrap: _settings.RepeatMode == 3, play: true)) return;   // a file in a library list
        _local.Pause(); _local.Seek(0); _target = -1;
    }
    void Player_MediaFailed(object s, ExceptionRoutedEventArgs e)
    {
        EmptyText.Text = "영상을 열지 못했어요: " + e.ErrorException.Message;
        EmptyText.Visibility = Visibility.Visible;
    }
}
