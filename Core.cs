using System.ComponentModel;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Windows;

namespace EnglishPlayer;

public sealed class Cue : INotifyPropertyChanged
{
    public double S { get; init; }
    public double E { get; init; }
    public string En { get; init; } = "";
    public string Ko { get; init; } = "";
    /// <summary>English only for now: the Korean for this range is still being translated.</summary>
    public bool Pending { get; init; }
    public bool Noise { get; init; }
    public double KoOpacity => Pending ? 0.45 : 0.85;
    public double RowOpacity => Noise ? 0.4 : 1.0;
    public string StartText => Util.Fmt(S);

    private Visibility _koVis = Visibility.Visible;
    public Visibility KoVisibility
    {
        get => _koVis;
        set { _koVis = value; PropertyChanged?.Invoke(this, new(nameof(KoVisibility))); }
    }
    private bool _inLoop;
    /// <summary>Inside the 구간 반복 range (drawn with a band in the sentence list).</summary>
    public bool InLoop
    {
        get => _inLoop;
        set { if (_inLoop == value) return; _inLoop = value; PropertyChanged?.Invoke(this, new(nameof(InLoop))); }
    }
    public event PropertyChangedEventHandler? PropertyChanged;
}

/// <summary>A small timed piece of English caption text (caption event, word group or ASR segment).</summary>
public sealed record Fragment(double S, double E, string Text);

/// <summary>Serializable cue for the cache file.</summary>
/// <summary>noise = music / singing / unrecognizable speech in auto captions: shown as a dimmed ♪, skipped by ←/→.</summary>
public sealed record CueRec(double s, double e, string en, string ko, bool noise = false);

public static class Strings
{
    public const string Translating = "번역 중";
}

public static class Util
{
    public static string ExeDir => AppContext.BaseDirectory;

    /// <summary>Portable mode: a `data` folder next to the exe holds settings, history and caches.</summary>
    public static string? PortableData
    {
        get { var d = Path.Combine(ExeDir, "data"); return Directory.Exists(d) ? d : null; }
    }

    public static string AppData => PortableData is { } p ? p : Dir(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "EnglishPlayer");
    public static string LocalData => PortableData is { } p ? p : Dir(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "EnglishPlayer");

    /// <summary>Find a helper exe: tools\ next to the exe, then PATH, then the extra folders given.</summary>
    public static string? FindTool(string exe, params string[] extraRoots)
    {
        var local = Path.Combine(ExeDir, "tools", exe);
        if (File.Exists(local)) return local;
        var onPath = FindOnPath(exe);
        if (onPath != null) return onPath;
        foreach (var root in extraRoots)
            if (Directory.Exists(root))
            {
                var f = Directory.EnumerateFiles(root, exe, SearchOption.AllDirectories).FirstOrDefault();
                if (f != null) return f;
            }
        return null;
    }

    public static string Dir(params string[] parts)
    {
        var d = Path.Combine(parts);
        Directory.CreateDirectory(d);
        return d;
    }

    public static string Fmt(double t)
    {
        if (double.IsNaN(t) || t < 0) t = 0;
        int s = (int)t;
        return s >= 3600 ? $"{s / 3600}:{s % 3600 / 60:00}:{s % 60:00}" : $"{s / 60}:{s % 60:00}";
    }

    public static readonly JsonSerializerOptions Json = new()
    {
        WriteIndented = true,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    /// <summary>Write text atomically: temp file in the same folder, then replace.</summary>
    public static void AtomicWrite(string path, string text)
    {
        lock (Unreadable) if (Unreadable.Contains(path)) return;   // it couldn't be read: writing now would replace it with what's left in memory
        var tmp = $"{path}.{Guid.NewGuid():N}.tmp";   // two writers of one file never share a temp file
        using (var fs = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None))
        {
            var b = new UTF8Encoding(false).GetBytes(text);
            fs.Write(b, 0, b.Length);
            fs.Flush(true);   // on disk before the swap: a power cut leaves the old file or the new one, never zeros
        }
        try { File.Move(tmp, path, overwrite: true); }
        catch { try { File.Delete(tmp); } catch { } throw; }
    }

    static readonly HashSet<string> Unreadable = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Reads a JSON data file (단어장, 번역 기록, lists, settings). Missing → empty. A file that is locked or unreadable →
    /// empty and not written over until it reads again. A damaged file → kept as name.broken-time, then empty.
    /// (Before, any failure gave an empty list that the next save wrote over the whole file.)
    /// </summary>
    public static T LoadJson<T>(string path, Func<T> empty) where T : class
    {
        if (!File.Exists(path)) { lock (Unreadable) Unreadable.Remove(path); return empty(); }
        string text = "";
        for (int i = 0; ; i++)
        {
            try { text = File.ReadAllText(path); break; }
            catch (IOException) when (i < 4) { Thread.Sleep(80); }
            catch { lock (Unreadable) Unreadable.Add(path); return empty(); }
        }
        lock (Unreadable) Unreadable.Remove(path);
        try { return JsonSerializer.Deserialize<T>(text) ?? empty(); }
        catch (JsonException)
        {
            try { File.Copy(path, path + $".broken-{DateTime.Now:yyyyMMdd-HHmmss}", false); } catch { }
            return empty();
        }
    }

    public static string SrtTime(double x)
    {
        var ts = TimeSpan.FromSeconds(Math.Max(0, x));
        return $"{(int)ts.TotalHours:00}:{ts.Minutes:00}:{ts.Seconds:00},{ts.Milliseconds:000}";
    }

    public static string ToSrt(IEnumerable<CueRec> cues, bool korean)
    {
        var sb = new StringBuilder();
        int i = 1;
        foreach (var c in cues)
            sb.Append(i++).Append('\n').Append(SrtTime(c.s)).Append(" --> ").Append(SrtTime(c.e)).Append('\n')
              .Append(korean ? c.ko : c.en).Append("\n\n");
        return sb.ToString();
    }

    public static string? FindOnPath(string exe)
    {
        foreach (var dir in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(';'))
        {
            try { var f = Path.Combine(dir.Trim(), exe); if (File.Exists(f)) return f; } catch { }
        }
        return null;
    }

    public static string? FindFfmpeg() => FindTool("ffmpeg.exe", @"C:\ffmpeg");
}

/// <summary>Runs a console process without a window, feeding stdin and collecting output.</summary>
public static class Proc
{
    public sealed record Result(int Code, string Out, string Err);

    public static async Task<Result> RunAsync(string exe, IEnumerable<string> args, string? stdin = null,
        string? workDir = null, TimeSpan? timeout = null, Action<string>? onErrLine = null,
        IDictionary<string, string?>? env = null, CancellationToken ct = default, Action<string>? onOutLine = null)
    {
        var psi = new System.Diagnostics.ProcessStartInfo(exe)
        {
            UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardOutput = true, RedirectStandardError = true, RedirectStandardInput = stdin != null,
            StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8,
            WorkingDirectory = workDir ?? Util.LocalData,
        };
        if (stdin != null) psi.StandardInputEncoding = new UTF8Encoding(false);
        foreach (var a in args) psi.ArgumentList.Add(a);
        psi.Environment["PYTHONUTF8"] = "1";
        psi.Environment["PYTHONIOENCODING"] = "utf-8";
        if (env != null)
            foreach (var (k, v) in env)
                if (v == null) psi.Environment.Remove(k); else psi.Environment[k] = v;

        using var p = new System.Diagnostics.Process { StartInfo = psi };
        var outSb = new StringBuilder();
        var errSb = new StringBuilder();
        var outDone = new TaskCompletionSource();
        var errDone = new TaskCompletionSource();
        p.OutputDataReceived += (_, e) => { if (e.Data == null) outDone.TrySetResult(); else { outSb.Append(e.Data).Append('\n'); onOutLine?.Invoke(e.Data); } };
        p.ErrorDataReceived += (_, e) =>
        {
            if (e.Data == null) { errDone.TrySetResult(); return; }
            errSb.Append(e.Data).Append('\n');
            onErrLine?.Invoke(e.Data);
        };
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        if (timeout is { } to) cts.CancelAfter(to);
        p.Start();
        // cancel / time-out kills the process tree right away, even while the prompt is still being written
        using var kill = cts.Token.Register(() => { try { p.Kill(true); } catch { } });
        // the prompt goes in at once on its own thread: `claude -p` gives up when no input arrives within 3 s, and an
        // async write waits in the thread pool queue, which is long when many translations run at once
        Thread? writer = null;
        if (stdin != null)
        {
            var sin = p.StandardInput;
            writer = new Thread(() =>
            {
                try { sin.Write(stdin); sin.Close(); }
                catch (IOException) { }               // the process exited without reading it all (its own error says why)
                catch (ObjectDisposedException) { }
            }) { IsBackground = true, Name = "stdin " + Path.GetFileName(exe) };
            writer.Start();
        }
        p.BeginOutputReadLine();
        p.BeginErrorReadLine();
        try
        {
            await p.WaitForExitAsync(cts.Token);
            await Task.WhenAll(outDone.Task, errDone.Task).WaitAsync(TimeSpan.FromSeconds(5));
        }
        catch (Exception x) when (x is OperationCanceledException || x is IOException && cts.IsCancellationRequested)   // an IOException: the pipe closed by the kill
        {
            try { p.Kill(true); } catch { }
            if (ct.IsCancellationRequested) throw new OperationCanceledException(ct);
            throw new TimeoutException($"{Path.GetFileName(exe)} 시간 초과({timeout?.TotalSeconds:F0}초)");
        }
        return new Result(p.ExitCode, outSb.ToString(), errSb.ToString());
    }
}
