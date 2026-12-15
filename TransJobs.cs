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
    public string Status { get; set; } = "";
    internal TaskCompletionSource? Waiter;
    public int Percent => State.Chunks.Count == 0 ? 0 : State.Chunks.Count(c => c.Cues != null) * 100 / State.Chunks.Count;
}

/// <summary>Registry + concurrency gate (at most MaxRunning CLI jobs at once; the video on screen goes first in the queue).</summary>
public static class TransJobs
{
    public static int MaxRunning { get; private set; } = 3;
    static readonly Dictionary<string, TransJob> All = new();
    static readonly List<TransJob> Waiting = new();
    static int _running;

    public static event Action? Changed;
    public static void Raise() => Changed?.Invoke();

    public static TransJob? Find(string? id) => id != null && All.TryGetValue(id, out var j) ? j : null;
    public static int CountOther(string? id) => All.Values.Count(j => j.Id != id);
    public static void Register(TransJob j) { All[j.Id] = j; Raise(); }
    public static void Unregister(TransJob j) { if (All.TryGetValue(j.Id, out var x) && x == j) All.Remove(j.Id); Raise(); }
    public static void CancelAll() { foreach (var j in All.Values.ToList()) j.Cts.Cancel(); }

    /// <summary>Short text for the history list: running job, otherwise what the cache holds.</summary>
    public static string? StatusFor(string id)
    {
        if (Find(id) is { } j) return Waiting.Contains(j) ? $"번역 대기 {j.Percent}%" : $"번역 중 {j.Percent}%";
        var st = YouTube.LoadState(id);
        if (st == null || st.Chunks.Count == 0) return null;
        if (st.Complete) return "번역 완료";
        int p = st.Chunks.Count(c => c.Cues != null) * 100 / st.Chunks.Count;
        return p == 0 ? null : $"번역 {p}%";
    }

    public static async Task<bool> AcquireAsync(TransJob j, CancellationToken ct)
    {
        if (_running < MaxRunning) { _running++; return true; }
        var tcs = new TaskCompletionSource();
        j.Waiter = tcs; Waiting.Add(j); Raise();
        using var reg = ct.Register(() => { Waiting.Remove(j); tcs.TrySetCanceled(); });
        try { await tcs.Task; return true; }
        catch (OperationCanceledException) { return false; }
    }

    /// <summary>Applies at once to queued jobs; lowering it never stops running ones.</summary>
    public static void SetMax(int n) { MaxRunning = Math.Clamp(n, 1, 8); Pump(); }

    public static void Release() { _running--; Pump(); }

    static void Pump()
    {
        while (_running < MaxRunning)
        {
            var n = Waiting.FirstOrDefault(w => w.Attached) ?? Waiting.FirstOrDefault();
            if (n == null) return;
            Waiting.Remove(n);
            _running++;
            n.Waiter!.TrySetResult();
        }
    }
}
