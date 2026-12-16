using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Threading;

namespace EnglishPlayer;

/// <summary>One running (or queued) translation of a YouTube video. Lives independently of what is on screen.</summary>
public sealed class TransJob
{
    public required string Id { get; init; }
    public required string Title { get; init; }
    public required VideoMeta Meta { get; init; }
    public required List<Fragment> Frags { get; init; }
    public required TranslationState State { get; init; }
    public required string Backend { get; init; }
    public required ModelOption Model { get; init; }
    public CancellationTokenSource Cts { get; } = new();
    /// <summary>True while the video is the one on screen (its chunks are translated in playhead order).</summary>
    public bool Attached { get; set; }
    /// <summary>Playhead of the on-screen video in seconds (-1 = unknown).</summary>
    public Func<double>? Playhead { get; set; }
    public string Status { get; set; } = "";
    /// <summary>Login/availability check passed: chunks may be dispatched.</summary>
    public bool Ready { get; set; }
    public bool Aborted { get; set; }
    /// <summary>Added through the background-translation window (remembered across restarts until done).</summary>
    public bool Background { get; set; }
    public HashSet<int> InFlight { get; } = new();
    public int RateRetries { get; set; }
    public DateTime LoginFixedAt { get; set; }
    public SemaphoreSlim LoginLock { get; } = new(1, 1);
    public TaskCompletionSource Completion { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public int Percent => State.Chunks.Count == 0 ? 0 : State.Chunks.Count(c => c.Cues != null) * 100 / State.Chunks.Count;
    public int DoneChunks => State.Chunks.Count(c => c.Cues != null);
    /// <summary>Ran to the end (not cancelled), possibly with failed chunks.</summary>
    public bool Finished => Completion.Task.IsCompletedSuccessfully && !Cts.IsCancellationRequested;
    public string EngineText => $"{AppSettings.LabelFor(Backend)} · {Model.Short}";

    /// <summary>Next chunk to dispatch: the one under the playhead, then the following ones, then the earlier ones.</summary>
    public int NextChunk()
    {
        var ch = State.Chunks; int n = ch.Count;
        if (n == 0) return -1;
        int pivot = 0;
        double ph = Attached ? (Playhead?.Invoke() ?? -1) : -1;
        if (ph >= 0)
        {
            pivot = ch.FindIndex(c => Frags[c.A].S - 2 <= ph && ph < Frags[c.B - 1].E + 2);
            if (pivot < 0) { pivot = ch.FindIndex(c => Frags[c.A].S > ph); if (pivot < 0) pivot = n - 1; }
        }
        for (int k = 0; k < n; k++)
        {
            int i = (pivot + k) % n;
            if (ch[i].Cues == null && ch[i].Failed != true && !InFlight.Contains(i)) return i;
        }
        return -1;
    }
}

/// <summary>One row of the background-translation window: a video that is being fetched, translated, or finished.</summary>
public sealed class BgEntry
{
    public required string Id { get; init; }
    public string Title { get; set; } = "";
    public string Engine { get; set; } = "";
    /// <summary>Caption download status while no job exists yet.</summary>
    public string Fetch { get; set; } = "";
    public TransJob? Job { get; set; }
    /// <summary>Result text once the job is gone: 완료 / 취소됨 / 오류 …</summary>
    public string Final { get; set; } = "";
    public int Done { get; set; }
    public int Total { get; set; }
    public bool Background { get; set; }
    public CancellationTokenSource? FetchCts { get; set; }
    /// <summary>Playlist this row came from (bulk queue), else null.</summary>
    public string? Batch { get; set; }
    /// <summary>Waiting in the playlist queue: captions are fetched only when it gets its turn.</summary>
    public bool Queued { get; set; }
    public string BackendKey { get; set; } = "";
    public string ModelKey { get; set; } = "";
    public bool Active => Queued || FetchCts != null || Job != null;
    public bool IsFailed => Final.StartsWith("오류") || Final.StartsWith("번역 실패") || Final == "자막 없음";
}

public sealed record BgSaved(string Id, string Backend, string Model, string? Batch = null, string? Title = null);

/// <summary>Background jobs that were not finished when the app closed (resumed on the next start).</summary>
public static class BgStore
{
    static string FilePath => Path.Combine(Util.AppData, "bgjobs.json");
    static readonly object Gate = new();
    public static List<BgSaved> Load()
    {
        lock (Gate) { try { return JsonSerializer.Deserialize<List<BgSaved>>(File.ReadAllText(FilePath)) ?? new(); } catch { return new(); } }
    }
    static void Write(List<BgSaved> l) { try { Util.AtomicWrite(FilePath, JsonSerializer.Serialize(l, Util.Json)); } catch { } }
    /// <summary>Adds or updates in place (keeps the playlist tag and queue position).</summary>
    public static void Add(string id, string backend, string model) => AddRange([new(id, backend, model)]);
    public static void AddRange(IEnumerable<BgSaved> items)
    {
        lock (Gate)
        {
            var l = Load();
            foreach (var x in items)
            {
                int i = l.FindIndex(y => y.Id == x.Id);
                if (i < 0) l.Add(x);
                else l[i] = x with { Batch = x.Batch ?? l[i].Batch, Title = x.Title ?? l[i].Title };
            }
            Write(l);
        }
    }
    public static void Remove(string id) => RemoveRange([id]);
    public static void RemoveRange(IEnumerable<string> ids)
    {
        var set = ids.ToHashSet();
        lock (Gate) { var l = Load(); if (l.RemoveAll(x => set.Contains(x.Id)) > 0) Write(l); }
    }
}

public sealed class PlItem
{
    public string Id { get; set; } = "";
    public string Title { get; set; } = "";
    public double Duration { get; set; }
    /// <summary>No English captions (bulk translation gave up on it).</summary>
    public bool NoCaps { get; set; }
}

public sealed class Playlist
{
    public string Id { get; set; } = "";
    /// <summary>"" = a YouTube playlist, "local" = 내 목록 (made in the library; shown there, not in 번역 기록).</summary>
    public string Kind { get; set; } = "";
    [System.Text.Json.Serialization.JsonIgnore] public bool IsLocal => Kind == "local";
    public string Title { get; set; } = "";
    public DateTime AddedAt { get; set; }
    public List<PlItem> Items { get; set; } = new();
}

/// <summary>Playlists queued with [전부 번역]: the history window groups their videos under one row.</summary>
public static class PlaylistStore
{
    static string FilePath => Path.Combine(Util.AppData, "playlists.json");
    static readonly object Gate = new();
    public static List<Playlist> Load()
    {
        lock (Gate) { try { return JsonSerializer.Deserialize<List<Playlist>>(File.ReadAllText(FilePath)) ?? new(); } catch { return new(); } }
    }
    static void Write(List<Playlist> l) { try { Util.AtomicWrite(FilePath, JsonSerializer.Serialize(l, Util.Json)); } catch { } }
    public static void Save(Playlist p)
    {
        lock (Gate)
        {
            var l = Load();
            var old = l.FirstOrDefault(x => x.Id == p.Id);
            if (old != null)
            {
                var no = old.Items.Where(x => x.NoCaps).Select(x => x.Id).ToHashSet();
                foreach (var it in p.Items) if (no.Contains(it.Id)) it.NoCaps = true;
                l.Remove(old);
            }
            l.Insert(0, p);
            Write(l);
        }
    }
    public static void Remove(string id) { lock (Gate) { var l = Load(); if (l.RemoveAll(x => x.Id == id) > 0) Write(l); } }
    /// <summary>Replaces a list in place (keeps its position).</summary>
    public static void Update(Playlist p)
    {
        lock (Gate)
        {
            var l = Load();
            int i = l.FindIndex(x => x.Id == p.Id);
            if (i >= 0) l[i] = p; else l.Insert(0, p);
            Write(l);
        }
    }
    public static void MarkNoCaps(string vid)
    {
        lock (Gate)
        {
            var l = Load(); bool any = false;
            foreach (var it in l.Where(p => !p.IsLocal).SelectMany(p => p.Items).Where(x => x.Id == vid && !x.NoCaps)) { it.NoCaps = true; any = true; }
            if (any) Write(l);
        }
    }
    /// <summary>Clears every "no captions" mark; returns (playlist id, item) of the cleared ones.</summary>
    public static List<(string pl, PlItem it)> ClearNoCaps()
    {
        lock (Gate)
        {
            var l = Load();
            var res = l.Where(p => !p.IsLocal).SelectMany(p => p.Items.Where(x => x.NoCaps).Select(x => (p.Id, x))).ToList();
            foreach (var (_, it) in res) it.NoCaps = false;
            if (res.Count > 0) Write(l);
            return res.GroupBy(x => x.x.Id).Select(g => g.First()).ToList();
        }
    }
    /// <summary>The playlist (most recent first) that holds this video, with its position.</summary>
    public static (string id, int index)? FindFor(string vid)
    {
        foreach (var p in Load().Where(p => !p.IsLocal)) { int i = p.Items.FindIndex(x => x.Id == vid); if (i >= 0) return (p.Id, i); }
        return null;
    }
}

/// <summary>Registry + one global pool of translation slots (MaxRunning chunks at once, across all videos).
/// All scheduling runs on the UI thread.</summary>
public static class TransJobs
{
    public static int MaxRunning { get; private set; } = 3;
    static readonly List<TransJob> All = new();
    static int _running;
    static readonly Dictionary<string, (DateTime until, int level)> Backoff = new();
    static readonly int[] BackoffSecs = [30, 120, 300];

    /// <summary>Translates one chunk (set by the main window). Handles its own errors; returns when the slot is free.</summary>
    public static Func<TransJob, int, Task>? Runner;

    public static event Action? Changed;
    public static void Raise() => Changed?.Invoke();
    public static int Running => _running;
    public static IReadOnlyList<TransJob> Snapshot() => All.ToList();

    static Dispatcher? Disp => Application.Current?.Dispatcher;

    public static TransJob? Find(string? id) => id == null ? null : All.LastOrDefault(j => j.Id == id);
    public static int CountOther(string? id) => All.Where(j => j.Id != id).Select(j => j.Id).Distinct().Count();
    public static readonly List<BgEntry> Entries = new();
    public static bool Shutdown { get; private set; }
    /// <summary>YouTube answered 429 to a playlist caption fetch: the playlist queue waits until then.</summary>
    public static DateTime BulkPauseUntil { get; set; }
    public static BgEntry EntryFor(string id)
    {
        var e = Entries.FirstOrDefault(x => x.Id == id);
        if (e == null) { e = new BgEntry { Id = id }; Entries.Add(e); }
        return e;
    }

    public static void Register(TransJob j)
    {
        All.Add(j);
        var e = EntryFor(j.Id);
        e.Job = j; e.Queued = false; e.Title = j.Title; e.Engine = j.EngineText; e.Fetch = ""; e.Final = ""; e.Total = j.State.Chunks.Count; e.Done = j.DoneChunks;
        if (j.Background) { e.Background = true; BgStore.Add(j.Id, j.Backend, j.Model.Key); }
        Raise();
    }
    public static void Unregister(TransJob j)
    {
        All.Remove(j);
        var e = Entries.FirstOrDefault(x => x.Id == j.Id);
        if (e != null && e.Job == j)
        {
            e.Job = null; e.Done = j.DoneChunks; e.Total = j.State.Chunks.Count;
            e.Final = j.State.Complete ? "완료" : j.Aborted ? "오류: " + j.Status : j.Finished ? $"번역 실패 {j.State.FailedCount}개" : "취소됨";
        }
        if (!Shutdown && (j.State.Complete || j.Aborted || j.Finished)) BgStore.Remove(j.Id);
        Raise(); Pump();
    }
    public static void CancelAll() { Shutdown = true; foreach (var j in All.ToList()) j.Cts.Cancel(); }

    public static void Abort(TransJob j, string status)
    {
        j.Status = status; j.Aborted = true;
        j.Cts.Cancel();
        Raise();
    }

    /// <summary>Short text for the history list: running job, otherwise what the cache holds.</summary>
    public static string? StatusFor(string id) => LiveStatus(id) ?? DiskStatus(id);

    /// <summary>Status from memory only (job, playlist queue, result of this session); null = ask the cache.</summary>
    public static string? LiveStatus(string id)
    {
        if (Find(id) is { } j) return j.InFlight.Count == 0 ? $"번역 대기 {j.Percent}%" : $"번역 중 {j.Percent}%";
        var e = Entries.FirstOrDefault(x => x.Id == id);
        if (e == null) return null;
        if (e.Queued) return "대기";
        if (e.FetchCts != null) return "자막 받는 중";
        if (e.Final == "완료") return "번역 완료";
        if (e.Final == "자막 없음") return "자막 없음";
        if (e.Final.StartsWith("오류")) return "오류";
        return null;
    }

    public static string? DiskStatus(string id)
    {
        if (!File.Exists(Path.Combine(Util.LocalData, "yt", id, "cues.json"))) return null;   // CacheDir would create the folder
        var st = YouTube.LoadState(id);
        if (st == null || st.Chunks.Count == 0) return null;
        if (st.Complete) return "번역 완료";
        if (st.FailedCount > 0) return $"번역 실패 {st.FailedCount}개";
        int p = st.Chunks.Count(c => c.Cues != null) * 100 / st.Chunks.Count;
        return p == 0 ? null : $"번역 {p}%";
    }

    /// <summary>Applies at once; lowering it never stops running chunks.</summary>
    public static void SetMax(int n) { MaxRunning = Math.Clamp(n, 1, 16); Pump(); }

    // ---- adaptive per-engine limit (AIMD): a rate limit halves it, every 10 successes in a row add one back ----
    static readonly Dictionary<string, (int limit, int ok)> EngineLimit = new();
    /// <summary>How many chunks this engine may run at once right now (the user's setting unless it was rate-limited).</summary>
    public static int EngineCap(string backend) => EngineLimit.TryGetValue(backend, out var l) ? Math.Min(l.limit, MaxRunning) : MaxRunning;
    static int EngineRunning(string backend) => All.Where(x => x.Backend == backend).Sum(x => x.InFlight.Count);
    /// <summary>e.g. "Claude Code 제한 4" for throttled engines, "" when none.</summary>
    /// <summary>The lowest engine limit among engines with work now (MaxRunning when none is throttled).</summary>
    public static int ActiveCap() => All.Select(x => x.Backend).Distinct().Select(EngineCap).DefaultIfEmpty(MaxRunning).Min();
    public static string LimitText() => string.Join(", ", EngineLimit.Where(x => x.Value.limit < MaxRunning).Select(x => $"{AppSettings.LabelFor(x.Key)} 제한 {x.Value.limit}"));

    public static bool IsPaused(string backend) => Backoff.TryGetValue(backend, out var b) && b.until > DateTime.UtcNow;
    public static int PausedSeconds(string backend) => Backoff.TryGetValue(backend, out var b) ? Math.Max(0, (int)(b.until - DateTime.UtcNow).TotalSeconds) : 0;

    /// <summary>A rate limit hit: stop dispatching to this backend for a while (30 s, 2 min, 5 min, ...). Returns the pause in seconds.</summary>
    public static int Pause(string backend)
    {
        if (IsPaused(backend)) return PausedSeconds(backend);   // another chunk already triggered it
        EngineLimit[backend] = (Math.Max(1, EngineCap(backend) / 2), 0);
        int level = Backoff.TryGetValue(backend, out var b) ? Math.Min(b.level + 1, BackoffSecs.Length - 1) : 0;
        int secs = BackoffSecs[level];
        Backoff[backend] = (DateTime.UtcNow.AddSeconds(secs), level);
        _ = Task.Delay(TimeSpan.FromSeconds(secs + 0.5)).ContinueWith(_ => Pump());
        return secs;
    }

    public static void NoteSuccess(string backend)
    {
        void Go()
        {
            if (Backoff.ContainsKey(backend) && !IsPaused(backend)) Backoff.Remove(backend);
            if (!EngineLimit.TryGetValue(backend, out var l)) return;
            if (++l.ok < 10) { EngineLimit[backend] = l; return; }
            if (l.limit + 1 >= MaxRunning) EngineLimit.Remove(backend); else EngineLimit[backend] = (l.limit + 1, 0);
            Pump();
        }
        var d = Disp;
        if (d != null && !d.CheckAccess()) d.BeginInvoke(Go); else Go();
    }

    /// <summary>Slots kept free for the on-screen video: background jobs never take them.</summary>
    public static int Reserved => MaxRunning <= 2 ? 1 : 2;
    public static int BgRunning => All.Where(x => !x.Attached).Sum(x => x.InFlight.Count);

    public static void Pump()
    {
        var d = Disp;
        if (d != null && !d.CheckAccess()) { d.BeginInvoke(Pump); return; }
        while (true)
        {
            var (job, ci) = Choose();
            if (job == null) break;
            job.InFlight.Add(ci); _running++;
            _ = StartChunk(job, ci);
        }
        foreach (var j in All.ToList())
            if (j.Ready && !j.Cts.IsCancellationRequested && j.InFlight.Count == 0 && j.NextChunk() < 0 && !j.Completion.Task.IsCompleted)
                j.Completion.TrySetResult();
        Raise();
    }

    static bool Dispatchable(TransJob j) => j.Ready && !j.Aborted && !j.Cts.IsCancellationRequested && !IsPaused(j.Backend);
    /// <summary>Below the engine's adaptive limit (the video on screen keeps its reserve on top of it).</summary>
    static bool EngineFree(TransJob j) => EngineRunning(j.Backend) < EngineCap(j.Backend) + (j.Attached ? Reserved : 0);

    /// <summary>The on-screen video never waits for background work: it may exceed the slot limit by the reserved amount,
    /// and background jobs stay below (limit - reserved) while the on-screen video still has chunks to do.</summary>
    static (TransJob?, int) Choose()
    {
        var on = All.Where(x => x.Attached).ToList();
        int onRun = on.Sum(x => x.InFlight.Count);
        if (_running < MaxRunning + Reserved && (_running < MaxRunning || onRun < MaxRunning))
            foreach (var j in on)
            {
                if (!Dispatchable(j) || !EngineFree(j)) continue;
                int ci = j.NextChunk();
                if (ci >= 0) return (j, ci);
            }
        if (_running >= MaxRunning) return (null, -1);
        bool reserve = on.Any(j => !j.Aborted && !j.Cts.IsCancellationRequested && !j.Completion.Task.IsCompleted && !IsPaused(j.Backend)
                                   && (!j.Ready || j.InFlight.Count > 0 || j.NextChunk() >= 0));
        int cap = reserve ? Math.Max(0, MaxRunning - Reserved) : MaxRunning;
        if (BgRunning >= cap) return (null, -1);
        // background videos share what is left fairly (fewest chunks running first, then oldest)
        foreach (var j in All.Where(x => !x.Attached).OrderBy(x => x.InFlight.Count))
        {
            if (!Dispatchable(j) || !EngineFree(j)) continue;
            int ci = j.NextChunk();
            if (ci >= 0) return (j, ci);
        }
        return (null, -1);
    }

    static async Task StartChunk(TransJob j, int ci)
    {
        await Task.Yield();   // never run the chunk inside the dispatch loop
        try { await Runner!(j, ci); }
        catch (OperationCanceledException) { }
        catch (Exception ex) { Abort(j, "번역 실패: " + ex.Message); }
        finally { j.InFlight.Remove(ci); _running--; Pump(); }
    }
}
