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
}

public sealed record BgSaved(string Id, string Backend, string Model);

/// <summary>Background jobs that were not finished when the app closed (resumed on the next start).</summary>
public static class BgStore
{
    static string FilePath => Path.Combine(Util.AppData, "bgjobs.json");
    static readonly object Gate = new();
    public static List<BgSaved> Load()
    {
        lock (Gate) { try { return JsonSerializer.Deserialize<List<BgSaved>>(File.ReadAllText(FilePath)) ?? new(); } catch { return new(); } }
    }
    public static void Add(string id, string backend, string model)
    {
        lock (Gate) { var l = Load(); l.RemoveAll(x => x.Id == id); l.Add(new(id, backend, model)); try { Util.AtomicWrite(FilePath, JsonSerializer.Serialize(l, Util.Json)); } catch { } }
    }
    public static void Remove(string id)
    {
        lock (Gate) { var l = Load(); if (l.RemoveAll(x => x.Id == id) > 0) try { Util.AtomicWrite(FilePath, JsonSerializer.Serialize(l, Util.Json)); } catch { } }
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
        e.Job = j; e.Title = j.Title; e.Engine = j.EngineText; e.Fetch = ""; e.Final = ""; e.Total = j.State.Chunks.Count; e.Done = j.DoneChunks;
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
    public static string? StatusFor(string id)
    {
        if (Find(id) is { } j) return j.InFlight.Count == 0 ? $"번역 대기 {j.Percent}%" : $"번역 중 {j.Percent}%";
        var st = YouTube.LoadState(id);
        if (st == null || st.Chunks.Count == 0) return null;
        if (st.Complete) return "번역 완료";
        if (st.FailedCount > 0) return $"번역 실패 {st.FailedCount}개";
        int p = st.Chunks.Count(c => c.Cues != null) * 100 / st.Chunks.Count;
        return p == 0 ? null : $"번역 {p}%";
    }

    /// <summary>Applies at once; lowering it never stops running chunks.</summary>
    public static void SetMax(int n) { MaxRunning = Math.Clamp(n, 1, 8); Pump(); }

    public static bool IsPaused(string backend) => Backoff.TryGetValue(backend, out var b) && b.until > DateTime.UtcNow;
    public static int PausedSeconds(string backend) => Backoff.TryGetValue(backend, out var b) ? Math.Max(0, (int)(b.until - DateTime.UtcNow).TotalSeconds) : 0;

    /// <summary>A rate limit hit: stop dispatching to this backend for a while (30 s, 2 min, 5 min, ...). Returns the pause in seconds.</summary>
    public static int Pause(string backend)
    {
        if (IsPaused(backend)) return PausedSeconds(backend);   // another chunk already triggered it
        int level = Backoff.TryGetValue(backend, out var b) ? Math.Min(b.level + 1, BackoffSecs.Length - 1) : 0;
        int secs = BackoffSecs[level];
        Backoff[backend] = (DateTime.UtcNow.AddSeconds(secs), level);
        _ = Task.Delay(TimeSpan.FromSeconds(secs + 0.5)).ContinueWith(_ => Pump());
        return secs;
    }

    public static void NoteSuccess(string backend) { if (Backoff.ContainsKey(backend) && !IsPaused(backend)) Backoff.Remove(backend); }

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

    /// <summary>The on-screen video never waits for background work: it may exceed the slot limit by the reserved amount,
    /// and background jobs stay below (limit - reserved) while the on-screen video still has chunks to do.</summary>
    static (TransJob?, int) Choose()
    {
        var on = All.Where(x => x.Attached).ToList();
        int onRun = on.Sum(x => x.InFlight.Count);
        if (_running < MaxRunning + Reserved && (_running < MaxRunning || onRun < MaxRunning))
            foreach (var j in on)
            {
                if (!Dispatchable(j)) continue;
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
            if (!Dispatchable(j)) continue;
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
