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

/// <summary>MainWindow, part: translating: engines, the job for the video on screen, and the background queue.</summary>
public partial class MainWindow
{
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
        if (hadFailed && _pb.YtId == id && _state == st) RebuildCues();
        var job = new TransJob
        {
            Id = id, Title = meta.Title, Meta = meta, Frags = frags, State = st,
            Backend = backend ?? _settings.Backend, Model = model ?? _settings.ModelOption, Attached = !background, Background = background,
        };
        job.Playhead = () => _pb.YtId == id ? (_media?.Position ?? 0) : -1;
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
            if (id == _pb.YtId) SetStatus(job.Status);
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
            if (id == _pb.YtId && _state == st) Dispatcher.BeginInvoke(RebuildCues);   // stopped: drop the "번역 중" marks
        }
    }

    void StatusOf(TransJob job, string s, string? detail = null)
    {
        job.Status = s;
        if (_pb.YtId == job.Id) SetStatus(s, detail);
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
                if (_pb.YtId == id && _state == st) { RebuildCues(); StartIfWaiting(); }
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
            if (_pb.YtId == id && _state == st)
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
            if (_pb.YtId == it.Id || TransJobs.Find(it.Id) != null) continue;   // on screen / already translating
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
            if (_capAhead.ContainsKey(x.Id) || _pb.YtId == x.Id || x.Fetch == "자막 다시 확인") continue;   // that one is being read in full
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
        if (_pb.YtId == id || TransJobs.Find(id) != null) return;   // on screen: that job owns it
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
            if (_pb.YtId == id || TransJobs.Find(id) != null) return;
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
        if (TransJobs.Find(id) != null || _pb.YtId == id) return;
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
            if (_pb.YtId == id || TransJobs.Find(id) != null) { e.Fetch = ""; return; }   // opened meanwhile: that job (or open flow) owns it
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
        if (_pb.CtxOverride != null)
        {
            var gone = ytIds.ToHashSet();
            var files = historyKeys.Where(k => k.StartsWith("file:")).Select(k => k[5..]).ToHashSet(StringComparer.OrdinalIgnoreCase);
            _pb.CtxOverride.Items.RemoveAll(x => gone.Contains(x) || files.Contains(x));
            UpdatePlPos();
        }
        void Wipe(bool again)
        {
            foreach (var id in ytIds)
            {
                // opened or added again since (within the 2.5 s): it is in use, leave it
                if (again && (_pb.YtId == id || TransJobs.Find(id) != null || TransJobs.Entries.Any(x => x.Id == id && (x.Queued || x.FetchCts != null)))) continue;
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
        bool onScreen = _pb.YtId == id && _state != null && _frags != null;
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
            .Where(x => x != _pb.YtId).Distinct().Count();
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
    static string NotTranslatedText(TranslationState st)
    {
        int done; lock (st) done = st.Chunks.Count(c => c.Cues != null);
        return done == 0 ? "번역 안 됨" : $"번역 {done}/{st.Chunks.Count}";
    }

    /// <summary>[번역 시작]: missing parts only; a finished video is translated again (after asking).</summary>
    void Retranslate_Click(object s, RoutedEventArgs e)
    {
        if (_pb.YtId == null || _frags == null || _state == null) return;
        if (!_state.Complete && TransJobs.Find(_pb.YtId) is { } now && !now.Cts.IsCancellationRequested) { SetStatus(now.Status); return; }   // already translating
        if (_state.Complete && MessageBox.Show(this, $"{_settings.ModelOption.Short}({_settings.BackendLabel})로 다시 번역할까요?",
                "번역 시작", MessageBoxButton.OKCancel, MessageBoxImage.Question) != MessageBoxResult.OK) return;
        CancelJob();
        TransJobs.Find(_pb.YtId)?.Cts.Cancel();
        // unfinished (failed or missing chunks): translate only those; finished: start over
        if (_state.Complete) lock (_state) { foreach (var c in _state.Chunks) { c.Cues = null; c.Model = null; } YouTube.SaveState(_pb.YtId, _state); }
        _openClock.Restart(); _firstReported = false;
        StartJob(_pb.YtId, _meta ?? new VideoMeta(_pb.YtId, "", 0, ""), _frags, _state);
        RebuildCues();
    }
}
