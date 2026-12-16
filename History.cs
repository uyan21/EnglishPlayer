using System.IO;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace EnglishPlayer;

public sealed class HistoryEntry : System.ComponentModel.INotifyPropertyChanged
{
    public event System.ComponentModel.PropertyChangedEventHandler? PropertyChanged;
    public string Key { get; set; } = "";          // "yt:<id>" or "file:<full path>"
    public string Kind { get; set; } = "";         // "youtube" | "file"
    public string Title { get; set; } = "";
    public string Source { get; set; } = "";       // URL or file path
    public string? VideoId { get; set; }
    public double Duration { get; set; }
    public double LastPos { get; set; }
    public double MaxPos { get; set; }
    public int LastCue { get; set; } = -1;
    public string LastCueText { get; set; } = "";
    public DateTime LastWatched { get; set; }
    /// <summary>Playlist it was queued from with [전부 번역] (grouped under that playlist in the history window).</summary>
    public string? PlaylistId { get; set; }
    public int PlaylistIndex { get; set; } = -1;

    [JsonIgnore] public bool IsChild { get; set; }
    [JsonIgnore] public System.Windows.Thickness Indent => IsChild ? new(26, 0, 0, 0) : default;
    [JsonIgnore] public System.Windows.Visibility CueVisible => LastCueText.Length > 0 ? System.Windows.Visibility.Visible : System.Windows.Visibility.Collapsed;

    [JsonIgnore] public double Percent => Duration > 0 ? Math.Min(100, MaxPos / Duration * 100) : 0;
    [JsonIgnore] public string ProgressText => LastWatched == default ? (Duration > 0 ? Util.Fmt(Duration) : "") : Duration > 0 ? $"{Util.Fmt(LastPos)} / {Util.Fmt(Duration)} ({Percent:0}%)" : Util.Fmt(LastPos);
    [JsonIgnore] public string WhenSep => LastWatched == default ? "" : "  ·  ";
    [JsonIgnore] public string WhenText => LastWatched == default ? "" : LastWatched.ToLocalTime().ToString("yyyy-MM-dd HH:mm");
    string _trans = "";
    [JsonIgnore] public string TransText { get => _trans; set { if (_trans == value) return; _trans = value; PropertyChanged?.Invoke(this, new(nameof(TransText))); PropertyChanged?.Invoke(this, new(nameof(TransVisible))); PropertyChanged?.Invoke(this, new(nameof(TransFg))); PropertyChanged?.Invoke(this, new(nameof(TransBg))); } }
    [JsonIgnore] public string TransFg => _trans is "자막 없음" or "오류" || _trans.StartsWith("번역 실패") ? "#E07A6F" : _trans is "대기" ? "#8B8F98" : "#7BC47F";
    [JsonIgnore] public string TransBg => _trans is "자막 없음" or "오류" || _trans.StartsWith("번역 실패") ? "#3A2422" : _trans is "대기" ? "#2A2E36" : "#1F2D22";
    [JsonIgnore] public System.Windows.Visibility TransVisible => _trans.Length > 0 ? System.Windows.Visibility.Visible : System.Windows.Visibility.Collapsed;
    [JsonIgnore] public string KindText => Kind == "youtube" ? "유튜브" : "파일";
}

public static class HistoryStore
{
    static string FilePath => Path.Combine(Util.AppData, "history.json");
    static readonly object Gate = new();

    public static List<HistoryEntry> Load()
    {
        lock (Gate)
        {
            return Util.LoadJson<List<HistoryEntry>>(FilePath, () => new());
        }
    }

    public static HistoryEntry? Find(string key) => Load().FirstOrDefault(e => e.Key == key);

    public static void Upsert(HistoryEntry e)
    {
        lock (Gate)
        {
            var all = Load();
            all.RemoveAll(x => x.Key == e.Key);
            all.Insert(0, e);
            Util.AtomicWrite(FilePath, JsonSerializer.Serialize(all.OrderByDescending(x => x.LastWatched).ToList(), Util.Json));
        }
    }

    /// <summary>Tags the history rows of these videos with their playlist (one write).</summary>
    public static void TagPlaylist(string playlistId, IReadOnlyList<string> videoIds)
    {
        lock (Gate)
        {
            var all = Load(); bool any = false;
            var pos = videoIds.Select((v, i) => (v, i)).GroupBy(x => x.v).ToDictionary(g => g.Key, g => g.First().i);
            foreach (var e in all)
                if (e.VideoId != null && pos.TryGetValue(e.VideoId, out var i)) { e.PlaylistId = playlistId; e.PlaylistIndex = i; any = true; }
            if (any) Util.AtomicWrite(FilePath, JsonSerializer.Serialize(all, Util.Json));
        }
    }

    public static void DeleteMany(IEnumerable<string> keys)
    {
        var set = keys.ToHashSet();
        lock (Gate)
        {
            var all = Load();
            if (all.RemoveAll(x => set.Contains(x.Key)) > 0) Util.AtomicWrite(FilePath, JsonSerializer.Serialize(all, Util.Json));
        }
    }

    public static void Delete(string key)
    {
        lock (Gate)
        {
            var all = Load();
            all.RemoveAll(x => x.Key == key);
            Util.AtomicWrite(FilePath, JsonSerializer.Serialize(all, Util.Json));
        }
    }
}

/// <summary>Claude Code login state, checked only through the CLI (`claude auth status`); credential files are never touched.</summary>
public static class ClaudeAuth
{
    public enum State { LoggedIn, LoggedOut, NotInstalled, Unknown }

    internal static Dictionary<string, string?> Env()
    {
        var env = new Dictionary<string, string?> { ["ANTHROPIC_API_KEY"] = null };
        // test hook: point the status check at an empty config dir to simulate "logged out" without touching the real login
        var fake = Environment.GetEnvironmentVariable("EP_TEST_CLAUDE_CONFIG_DIR");
        if (!string.IsNullOrEmpty(fake)) env["CLAUDE_CONFIG_DIR"] = fake;
        return env;
    }

    public static async Task<(State state, string detail)> CheckAsync(CancellationToken ct = default)
    {
        var claude = ClaudeCliBackend.FindClaude();
        if (claude == null) return (State.NotInstalled, "");
        try
        {
            var (exe, args) = Cmd(claude, ["auth", "status"]);
            var r = await Proc.RunAsync(exe, args, workDir: Util.Dir(Util.LocalData, "work"), timeout: TimeSpan.FromSeconds(30), env: Env(), ct: ct);
            var j = JsonNode.Parse(r.Out);
            if (j?["loggedIn"]?.GetValue<bool>() == true)
                return (State.LoggedIn, j["subscriptionType"]?.ToString() ?? j["authMethod"]?.ToString() ?? "");
            if (j?["loggedIn"] != null) return (State.LoggedOut, "");
            return (State.Unknown, r.Err.Trim());
        }
        catch (Exception ex) { return (State.Unknown, ex.Message); }
    }

    public static bool LooksLikeAuthError(string msg) =>
        msg.Contains("/login", StringComparison.OrdinalIgnoreCase) || msg.Contains("Invalid API key", StringComparison.OrdinalIgnoreCase)
        || msg.Contains("401") || msg.Contains("not logged in", StringComparison.OrdinalIgnoreCase)
        || msg.Contains("OAuth", StringComparison.OrdinalIgnoreCase) || msg.Contains("not signed in", StringComparison.OrdinalIgnoreCase) || msg.Contains("not authenticated", StringComparison.OrdinalIgnoreCase) || msg.Contains("authentication", StringComparison.OrdinalIgnoreCase);

    /// <summary>`claude -p` started but saw no prompt within its 3 s wait: a one-off, worth a quick retry (not a rate limit, not a bad reply).</summary>
    public static bool LooksLikeNoInput(string msg) =>
        msg.Contains("no stdin data received", StringComparison.OrdinalIgnoreCase) || msg.Contains("Input must be provided", StringComparison.OrdinalIgnoreCase);

    public static bool LooksLikeRateLimit(string msg) =>
        msg.Contains("429") || msg.Contains("rate limit", StringComparison.OrdinalIgnoreCase) || msg.Contains("rate_limit", StringComparison.OrdinalIgnoreCase)
        || msg.Contains("overloaded", StringComparison.OrdinalIgnoreCase) || msg.Contains("usage limit", StringComparison.OrdinalIgnoreCase)
        || msg.Contains("too many requests", StringComparison.OrdinalIgnoreCase) || msg.Contains("quota", StringComparison.OrdinalIgnoreCase)
        || msg.Contains("한도");

    /// <summary>Open a visible console running the engine's own login (`claude auth login`, `agy login`, `codex login`, `grok login`; Windows Terminal if present).</summary>
    public static void OpenLoginConsole(string backend = "cli")
    {
        var exe = backend switch
        {
            "agy" => AgyBackend.FindAgy() ?? throw new Exception("Antigravity(agy)를 찾지 못했어요"),
            "codex" => CodexBackend.FindCodex() ?? throw new Exception("Codex(codex)를 찾지 못했어요"),
            "grok" => GrokBackend.FindGrok() ?? throw new Exception("Grok(grok)를 찾지 못했어요"),
            _ => ClaudeCliBackend.FindClaude() ?? throw new Exception("Claude Code가 설치되어 있지 않아요."),
        };
        var cmdLine = backend == "cli" ? $"\"{exe}\" auth login" : $"\"{exe}\" login";
        var title = $"{AppSettings.LabelFor(backend)} 로그인";
        var wt = Util.FindOnPath("wt.exe")
                 ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Microsoft", "WindowsApps", "wt.exe");
        var psi = File.Exists(wt)
            ? new System.Diagnostics.ProcessStartInfo(wt) { UseShellExecute = true, ArgumentList = { "-w", "new", "--size", "100,28", "--title", title, "cmd", "/k", cmdLine } }
            : new System.Diagnostics.ProcessStartInfo("cmd.exe") { UseShellExecute = true, ArgumentList = { "/k", cmdLine } };
        psi.WorkingDirectory = Util.Dir(Util.LocalData, "work");
        System.Diagnostics.Process.Start(psi);
    }

    /// <summary>One-line status for the other subscription CLIs. Credentials are never read; Codex answers `login status`,
    /// Antigravity has no free status command, so only its presence is known (a real failure shows up on the first call).</summary>
    public static async Task<(State state, string detail)> CheckOtherAsync(string backend, CancellationToken ct = default)
    {
        try
        {
            if (backend == "agy")
            {
                if (AgyBackend.FindAgy() == null) return (State.NotInstalled, "");
                var (inOk, outOk) = await Engines.AgySignInAsync();   // its quota answers only when signed in
                return inOk ? (State.LoggedIn, "") : outOk ? (State.LoggedOut, "") : (State.Unknown, "확인 실패");
            }
            if (backend == "grok")
            {
                var grok = GrokBackend.FindGrok();
                if (grok == null) return (State.NotInstalled, "");
                var (gx, ga) = Cmd(grok, ["models"]);
                var gr = await Proc.RunAsync(gx, ga, workDir: Util.Dir(Util.LocalData, "work"), timeout: TimeSpan.FromSeconds(30), ct: ct);
                var gt = (gr.Out + " " + gr.Err).Trim();
                if (gt.Contains("not authenticated", StringComparison.OrdinalIgnoreCase)) return (State.LoggedOut, gt);
                if (gr.Code == 0) AppSettings.SetGrokModels(gr.Out);   // the account's model list
                return gr.Code == 0 ? (State.LoggedIn, "") : (State.Unknown, gt);
            }
            var codex = CodexBackend.FindCodex();
            if (codex == null) return (State.NotInstalled, "");
            var (exe, args) = Cmd(codex, ["login", "status"]);
            var r = await Proc.RunAsync(exe, args, workDir: Util.Dir(Util.LocalData, "work"), timeout: TimeSpan.FromSeconds(30), ct: ct);
            var text = (r.Out + " " + r.Err).Trim();
            if (r.Code == 0 && text.StartsWith("Logged in", StringComparison.OrdinalIgnoreCase)) return (State.LoggedIn, text);
            return (State.LoggedOut, text);
        }
        catch (Exception ex) { return (State.Unknown, ex.Message); }
    }

    internal static (string exe, List<string> args) Cmd(string claude, List<string> args)
    {
        if (claude.EndsWith(".cmd", StringComparison.OrdinalIgnoreCase)) { args.InsertRange(0, ["/c", claude]); return ("cmd.exe", args); }
        return (claude, args);
    }
}
