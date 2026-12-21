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

/// <summary>MainWindow, part: opening YouTube links and playlists, captions, and links offered from the clipboard.</summary>
public partial class MainWindow
{
    // ---------- YouTube ----------
    Playlist? _offer;

    /// <summary>Opens a YouTube link. A link with list= also offers to translate the whole playlist (a playlist-only link plays its first video).</summary>
    /// <summary>plCtx: the playlist this video is played as part of (from 번역 기록 or 연속 재생); a plain link clears it.</summary>
    async Task OpenYouTubeAsync(string input, string? plCtx = null)
    {
        int seq = ++_pb.PlSeq;
        PlaylistBar.Visibility = Visibility.Collapsed;
        if (YouTube.ParseList(input) == null)
        {
            _pb.PlCtx = plCtx;
            await OpenVideoAsync(input);
            _pb.Next = null;   // used by that open, or left over by one that stopped early
            UpdatePlPos(); return;
        }
        _pb.PlCtx = null;
        bool hasVideo = YouTube.ParseId(input) != null;
        if (hasVideo) await OpenVideoAsync(input);   // the video on screen first: the listing waits for its captions
        else SetStatus("재생목록 불러오는 중");
        if (seq != _pb.PlSeq) return;
        Playlist? pl = null;
        try { pl = await WithCookiesAsync(c => YouTube.PlaylistAsync(input, CancellationToken.None, c), CancellationToken.None); }
        catch (Exception ex) { Log("playlist: " + ex.Message); if (!hasVideo) SetStatus("재생목록을 가져오지 못했어요", ex.Message); }
        if (seq != _pb.PlSeq || pl == null || pl.Items.Count == 0) return;
        Log($"playlist {pl.Id} \"{pl.Title}\" {pl.Items.Count} videos");
        if (!hasVideo) { await OpenVideoAsync(pl.Items[0].Id); if (seq != _pb.PlSeq) return; }
        PlaylistStore.Save(pl);   // its order is what 연속 재생 follows
        _pb.PlCtx = pl.Id; UpdatePlPos();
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
        _pb.YtId = id;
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
            if (cts.IsCancellationRequested || _pb.YtId != id) return;   // a newer open replaced this one
            Log($"captions: audio language {ex.Code}, no native English track → play without subtitles");
            SetStatus(ex.Message);
            ListHeader.Text = "영어 자막 없음";
            if (_autoHold && _media == _yt && _yt.Ready) Play(); else _autoHold = false;
        }
        catch (YtRateLimitException ex)
        {
            if (cts.IsCancellationRequested || _pb.YtId != id) return;   // a newer open replaced this one
            Log("captions 429 (gave up): " + ex.Detail);
            SetStatus(ex.Message, ex.Detail);
            ListHeader.Text = "자막을 가져오지 못했어요";
            ShowRetry(input);
        }
        catch (YtDlpException ex)
        {
            if (cts.IsCancellationRequested || _pb.YtId != id) return;   // a newer open replaced this one
            Log("captions yt-dlp error: " + ex.Detail);
            SetStatus(ex.Message, ex.Detail);
            ListHeader.Text = "자막을 가져오지 못했어요";
            ShowRetry(input);
        }
        catch (YtFetchException ex)
        {
            if (cts.IsCancellationRequested || _pb.YtId != id) return;   // a newer open replaced this one
            Log("captions error: " + ex.Detail);
            SetStatus(ex.Message, ex.Detail);
            ListHeader.Text = "자막을 가져오지 못했어요";
            ShowRetry(input);
        }
        catch (Exception ex)
        {
            if (cts.IsCancellationRequested || _pb.YtId != id) return;   // a newer open replaced this one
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
            _yt.SetBoost(_settings.BoostDb);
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
            (1, () => { Log($"autotest: go(10) -> cue S={_pb.Cues[10].S:F1}"); Go(10); }),
            (4, () => Log($"autotest: after go(10) t={Now:F1} cur={_pb.Cur}")),
            (4.2, () => { Log($"autotest: go(3) -> cue S={_pb.Cues[3].S:F1}, loop on"); Go(3); Loop_Click(this, new()); }),
            (12, () => Log($"autotest: looping cue 3 [{_pb.Cues[3].S:F1}-{_pb.Cues[3].E:F1}] t={Now:F1} cur={_pb.Cur}")),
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
        if (_state != null && _state.Chunks.Count > 0 && (_state.Chunks[0].Cues != null || _state.Chunks[0].Failed == true || TransJobs.Find(_pb.YtId) == null))   // nothing translating: play what there is
        {
            _autoHold = false;
            if (!_yt.IsPlaying && (_yt.Position < 1 || _pb.PlayNext)) _yt.Play();
            _pb.PlayNext = false;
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
            if (id != null && id == _pb.YtId && (list == null || _offer?.Id == list || PlaylistBar.Visibility == Visibility.Visible)) continue;   // already on screen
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

    async Task AutoUpdateYtDlpAsync()
    {
        try
        {
            if (await YouTube.UpdateYtDlpAsync(_settings, false, Log) is { } changed) SetStatus(changed);
        }
        catch (Exception ex) { Log("yt-dlp auto-update: " + ex.Message); }
    }
}
