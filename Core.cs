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

/// <summary>
/// A Windows job object holding a child process and everything it starts: disposing it ends the whole tree
/// (JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE), so no updater or helper a CLI leaves behind outlives the call.
/// </summary>
public sealed class ChildJob : IDisposable
{
    [System.Runtime.InteropServices.DllImport("kernel32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
    static extern IntPtr CreateJobObject(IntPtr attrs, string? name);
    [System.Runtime.InteropServices.DllImport("kernel32.dll")]
    static extern bool SetInformationJobObject(IntPtr job, int infoClass, ref ExtendedLimits info, int size);
    [System.Runtime.InteropServices.DllImport("kernel32.dll")]
    static extern bool AssignProcessToJobObject(IntPtr job, IntPtr process);
    [System.Runtime.InteropServices.DllImport("kernel32.dll")]
    static extern bool CloseHandle(IntPtr h);

    [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
    struct BasicLimits
    {
        public long PerProcessUserTimeLimit, PerJobUserTimeLimit;
        public uint LimitFlags;
        public UIntPtr MinimumWorkingSetSize, MaximumWorkingSetSize;
        public uint ActiveProcessLimit;
        public UIntPtr Affinity;
        public uint PriorityClass, SchedulingClass;
    }
    [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
    struct ExtendedLimits
    {
        public BasicLimits Basic;
        public ulong ReadOps, WriteOps, OtherOps, ReadBytes, WriteBytes, OtherBytes;   // IO_COUNTERS
        public UIntPtr ProcessMemoryLimit, JobMemoryLimit, PeakProcessMemoryUsed, PeakJobMemoryUsed;
    }
    const uint KillOnJobClose = 0x2000;

    [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
    struct PortInfo { public IntPtr Key, Port; }
    [System.Runtime.InteropServices.DllImport("kernel32.dll", EntryPoint = "SetInformationJobObject")]
    static extern bool SetPort(IntPtr job, int infoClass, ref PortInfo info, int size);
    [System.Runtime.InteropServices.DllImport("kernel32.dll")]
    static extern IntPtr CreateIoCompletionPort(IntPtr file, IntPtr existing, UIntPtr key, uint threads);
    [System.Runtime.InteropServices.DllImport("kernel32.dll")]
    static extern bool GetQueuedCompletionStatus(IntPtr port, out uint msg, out UIntPtr key, out IntPtr overlapped, uint ms);
    [System.Runtime.InteropServices.DllImport("kernel32.dll")]
    static extern IntPtr OpenProcess(uint access, bool inherit, int pid);
    [System.Runtime.InteropServices.DllImport("kernel32.dll")]
    static extern bool TerminateProcess(IntPtr h, uint code);
    [System.Runtime.InteropServices.DllImport("ntdll.dll")]
    static extern int NtSuspendProcess(IntPtr h);
    [System.Runtime.InteropServices.DllImport("ntdll.dll")]
    static extern int NtQueryInformationProcess(IntPtr h, int cls, IntPtr buf, int len, out int ret);
    [System.Runtime.InteropServices.DllImport("ntdll.dll", EntryPoint = "NtQueryInformationProcess")]
    static extern int NtQueryBasic(IntPtr h, int cls, ref BasicInfo buf, int len, out int ret);
    [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
    struct BasicInfo { public IntPtr ExitStatus, Peb, Affinity, BasePriority, Pid, ParentPid; }

    IntPtr _h, _port;
    readonly HashSet<int> _cut = new();

    /// <summary>Background updaters CLIs start on their own; they open a console of their own (a Windows Terminal window here).</summary>
    static readonly string[] Unwanted = ["--bg-updater"];
    /// <summary>Processes stopped as unwanted (tests read it).</summary>
    public static int Stopped;

    /// <summary>Puts a just-started process in a new job (null when Windows refuses: the caller still kills the tree itself).
    /// A process the job gets that is a CLI's own background updater is stopped as soon as it is created, with everything it starts.</summary>
    public static ChildJob? Hold(System.Diagnostics.Process p)
    {
        var h = CreateJobObject(IntPtr.Zero, null);
        if (h == IntPtr.Zero) return null;
        var info = new ExtendedLimits { Basic = new BasicLimits { LimitFlags = KillOnJobClose } };
        if (!SetInformationJobObject(h, 9 /* JobObjectExtendedLimitInformation */, ref info, System.Runtime.InteropServices.Marshal.SizeOf<ExtendedLimits>()))
        { CloseHandle(h); return null; }
        var j = new ChildJob { _h = h };
        var port = CreateIoCompletionPort(new IntPtr(-1), IntPtr.Zero, UIntPtr.Zero, 1);
        if (port != IntPtr.Zero)
        {
            var pi = new PortInfo { Key = h, Port = port };
            if (SetPort(h, 7 /* JobObjectAssociateCompletionPortInformation */, ref pi, System.Runtime.InteropServices.Marshal.SizeOf<PortInfo>()))
            {
                j._port = port;
                new Thread(() => j.Watch(p.Id)) { IsBackground = true, Name = "job watch" }.Start();
            }
            else CloseHandle(port);
        }
        if (!AssignProcessToJobObject(h, p.Handle)) { j.Dispose(); return null; }
        return j;
    }

    /// <summary>Each process created in the job: an updater (or a child of one) is ended at once.</summary>
    void Watch(int root)
    {
        var port = _port;
        while (GetQueuedCompletionStatus(port, out var msg, out _, out var ov, uint.MaxValue))
        {
            if (msg != 6 /* JOB_OBJECT_MSG_NEW_PROCESS */) continue;
            int pid = (int)ov;
            if (pid == root) continue;
            var ph = OpenProcess(0x1000 /* QUERY_LIMITED_INFORMATION */ | 0x0001 /* TERMINATE */ | 0x0800 /* SUSPEND_RESUME */, false, pid);
            if (ph == IntPtr.Zero) continue;
            bool keep = false;
            try
            {
                var bi = new BasicInfo();
                int parent = NtQueryBasic(ph, 0, ref bi, System.Runtime.InteropServices.Marshal.SizeOf<BasicInfo>(), out _) == 0 ? (int)bi.ParentPid : 0;
                bool cut; lock (_cut) cut = _cut.Contains(parent);
                if (!cut && CommandLine(ph) is { } cl) cut = IsUnwanted(cl);
                if (cut)
                {
                    // frozen before it runs a single instruction; ended a moment later, once the CLI's own CreateProcess has
                    // returned (ending it mid-creation made that call fail with "access denied", which could break the CLI)
                    lock (_cut) _cut.Add(pid);
                    NtSuspendProcess(ph);
                    Interlocked.Increment(ref Stopped);
                    keep = true;
                    var h = ph;
                    _ = Task.Delay(1500).ContinueWith(_ => { TerminateProcess(h, 1); CloseHandle(h); });
                }
            }
            finally { if (!keep) CloseHandle(ph); }
        }
    }

    /// <summary>A command line of a CLI's own background updater: one of <see cref="Unwanted"/> as a whole argument.</summary>
    public static bool IsUnwanted(string cl) => Unwanted.Any(u => System.Text.RegularExpressions.Regex.IsMatch(cl, $@"(^|\s){System.Text.RegularExpressions.Regex.Escape(u)}(\s|=|$)", System.Text.RegularExpressions.RegexOptions.IgnoreCase));

    static string? CommandLine(IntPtr ph)
    {
        var buf = System.Runtime.InteropServices.Marshal.AllocHGlobal(8192);
        try
        {
            if (NtQueryInformationProcess(ph, 60 /* ProcessCommandLineInformation */, buf, 8192, out _) != 0) return null;
            int len = System.Runtime.InteropServices.Marshal.ReadInt16(buf);   // UNICODE_STRING { Length, MaxLength, Buffer }
            var ptr = System.Runtime.InteropServices.Marshal.ReadIntPtr(buf, IntPtr.Size);
            return ptr == IntPtr.Zero ? null : System.Runtime.InteropServices.Marshal.PtrToStringUni(ptr, len / 2);
        }
        finally { System.Runtime.InteropServices.Marshal.FreeHGlobal(buf); }
    }

    public void Dispose()
    {
        var h = Interlocked.Exchange(ref _h, IntPtr.Zero); if (h != IntPtr.Zero) CloseHandle(h);
        var port = Interlocked.Exchange(ref _port, IntPtr.Zero); if (port != IntPtr.Zero) CloseHandle(port);   // ends the watch thread
    }
}

/// <summary>Runs a console process without a window, feeding stdin and collecting output.</summary>
public static class Proc
{
    public sealed record Result(int Code, string Out, string Err);

    /// <summary>
    /// Switches every engine CLI's self-update / background updater off for the calls the app makes (an updater starts its
    /// own processes with a new console, which Windows Terminal shows as a window). Harmless for programs that don't read them.
    /// </summary>
    public static void Quiet(System.Diagnostics.ProcessStartInfo psi)
    {
        psi.Environment["DISABLE_AUTOUPDATER"] = "1";                 // Claude Code
        psi.Environment["AGY_CLI_DISABLE_AUTO_UPDATE"] = "1";         // Antigravity (its --bg-updater ran `agy --version` in a console)
        psi.Environment["GROK_DISABLE_AUTOUPDATER"] = "1";            // Grok
        psi.Environment["GROK_TELEMETRY_ENABLED"] = "0";
    }

    public static async Task<Result> RunAsync(string exe, IEnumerable<string> args, string? stdin = null,
        string? workDir = null, TimeSpan? timeout = null, Action<string>? onErrLine = null,
        IDictionary<string, string?>? env = null, CancellationToken ct = default, Action<string>? onOutLine = null, bool contain = true)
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
        Quiet(psi);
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
        // everything it starts stays in its job and ends with the call (returned, timed out or cancelled)
        using var job = contain ? ChildJob.Hold(p) : null;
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
