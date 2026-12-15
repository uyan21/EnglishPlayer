using System.Text.Json.Nodes;

namespace EnglishPlayer;

/// <summary>Remaining quota of one engine: short text, the smallest remaining %, tooltip with reset times.</summary>
public sealed record EngineUsage(string Text, int MinLeft, string? Tip);

/// <summary>Which engines are installed and logged in, and what quota they have left (zero-cost sources only).</summary>
public static class Engines
{
    public static readonly string[] Order = ["cli", "api", "agy", "codex", "grok"];
    static readonly Dictionary<string, (DateTime at, bool ok)> Avail = new();
    static readonly Dictionary<string, (DateTime at, EngineUsage? u)> Usage = new();
    static readonly TimeSpan Ttl = TimeSpan.FromSeconds(60);

    public static bool Installed(string be) => be switch
    {
        "cli" => ClaudeCliBackend.FindClaude() != null,
        "api" => AppSettings.LoadApiKey() != null,
        "agy" => AgyBackend.FindAgy() != null,
        "codex" => CodexBackend.FindCodex() != null,
        "grok" => GrokBackend.FindGrok() != null,
        _ => false,
    };

    /// <summary>Installed, and not known to be logged out (unknown until the first check finishes).</summary>
    public static bool Usable(string be) => Installed(be) && (!Avail.TryGetValue(be, out var a) || a.ok);

    /// <summary>Check the login state (cached about a minute, never throws).</summary>
    public static async Task RefreshAsync(string be, bool force = false)
    {
        if (be == "api" || !Installed(be)) return;
        if (!force && Avail.TryGetValue(be, out var a) && DateTime.UtcNow - a.at < Ttl) return;
        bool ok = true;
        try
        {
            if (be == "cli") ok = (await ClaudeAuth.CheckAsync()).state != ClaudeAuth.State.LoggedOut;
            else if (be == "agy")
            {
                var (u, hardFail) = await FetchAgyAsync();
                if (u != null) Usage[be] = (DateTime.UtcNow, u);
                ok = !hardFail;
            }
            else ok = (await ClaudeAuth.CheckOtherAsync(be)).state != ClaudeAuth.State.LoggedOut;
        }
        catch { }
        Avail[be] = (DateTime.UtcNow, ok);
    }

    public static Task RefreshAllAsync(bool force = false) => Task.WhenAll(Order.Select(b => RefreshAsync(b, force)));

    public static EngineUsage? Cached(string be) => Usage.TryGetValue(be, out var u) ? u.u : null;

    static readonly Dictionary<string, Task<EngineUsage?>> UsageRuns = new();

    /// <summary>Quota of one engine (cached 30 s; a fetch already running is shared). A failed fetch keeps the last known value.</summary>
    public static Task<EngineUsage?> UsageAsync(string be, bool force = false)
    {
        if (!force && Usage.TryGetValue(be, out var c) && DateTime.UtcNow - c.at < TimeSpan.FromSeconds(30)) return Task.FromResult(c.u);
        if (UsageRuns.TryGetValue(be, out var run)) return run;
        return UsageRuns[be] = FetchUsageAsync(be);
    }

    static async Task<EngineUsage?> FetchUsageAsync(string be)
    {
        await Task.Yield();
        EngineUsage? u = null;
        try
        {
            u = be switch { "cli" => await ClaudeUsageAsync(), "agy" => (await FetchAgyAsync()).u, "codex" => await FetchCodexAsync(), _ => null };
        }
        catch { }
        finally { UsageRuns.Remove(be); }
        if (u == null && Usage.TryGetValue(be, out var old) && old.u != null) return old.u;
        Usage[be] = (DateTime.UtcNow, u);
        return u;
    }

    static string Color(int left) => left.ToString();

    static async Task<EngineUsage?> ClaudeUsageAsync()
    {
        var u = await UsageInfo.FetchAsync();
        if (u == null) return null;
        var tip = string.Join("\n", new[] { u.SessionReset != null ? "세션 초기화 " + u.SessionReset : null, u.WeekReset != null ? "주간 초기화 " + u.WeekReset : null }.Where(x => x != null));
        return new EngineUsage($"Claude 세션 {u.SessionLeft}% · 주간 {u.WeekLeft}% 남음", Math.Min(u.SessionLeft, u.WeekLeft), tip.Length > 0 ? tip : null);
    }

    static string WindowName(double mins) => mins switch
    {
        <= 0 => "",
        >= 40000 => "월간",
        >= 9000 => "주간",
        >= 1440 => $"{mins / 1440:0}일",
        _ => $"{mins / 60:0}시간",
    };

    /// <summary>`agy usage --json` (free). hardFail = the CLI answered but said it isn't signed in.</summary>
    static async Task<(EngineUsage? u, bool hardFail)> FetchAgyAsync()
    {
        var agy = AgyBackend.FindAgy();
        if (agy == null) return (null, false);
        var r = await Proc.RunAsync(agy, ["usage", "--json"], workDir: Util.Dir(Util.LocalData, "work"), timeout: TimeSpan.FromSeconds(30));
        JsonNode? j = null;
        try { j = JsonNode.Parse(r.Out); } catch { }
        if (j == null) return (null, false);
        if (!string.Equals(j["status"]?.ToString(), "SUCCESS", StringComparison.OrdinalIgnoreCase))
        {
            var t = (j["error"]?.ToString() ?? r.Out + r.Err);
            return (null, ClaudeAuth.LooksLikeAuthError(t) || t.Contains("login", StringComparison.OrdinalIgnoreCase) || t.Contains("sign in", StringComparison.OrdinalIgnoreCase));
        }
        var parts = new List<string>(); var tips = new List<string>(); int min = 100;
        foreach (var g in j["command"]?["data"]?["groups"]?.AsArray() ?? [])
            foreach (var b in g?["buckets"]?.AsArray() ?? [])
            {
                if (b?["remaining_fraction"] is not JsonNode f) continue;
                int left = Math.Clamp((int)Math.Round(f.GetValue<double>() * 100), 0, 100);
                min = Math.Min(min, left);
                var w = b["window"]?.ToString() == "weekly" ? "주간" : b["window"]?.ToString() ?? "";
                parts.Add($"{w} {left}%".Trim());
                if (DateTime.TryParse(b["reset_time"]?.ToString(), null, System.Globalization.DateTimeStyles.AdjustToUniversal | System.Globalization.DateTimeStyles.AssumeUniversal, out var rt))
                    tips.Add($"{g?["name"]} 초기화 {rt.ToLocalTime():M/d HH:mm}");
            }
        return parts.Count == 0 ? (null, false) : (new EngineUsage("Antigravity " + string.Join(" · ", parts) + " 남음", min, string.Join("\n", tips)), false);
    }

    /// <summary>Codex quota through its own app-server protocol (`account/rateLimits/read`): no tokens, no credential files read.</summary>
    static async Task<EngineUsage?> FetchCodexAsync()
    {
        var codex = CodexBackend.FindCodex();
        if (codex == null) return null;
        var (exe, args) = ClaudeAuth.Cmd(codex, ["app-server"]);
        var psi = new System.Diagnostics.ProcessStartInfo(exe)
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
            StandardOutputEncoding = System.Text.Encoding.UTF8, WorkingDirectory = Util.Dir(Util.LocalData, "work"),
        };
        foreach (var a in args) psi.ArgumentList.Add(a);
        psi.Environment.Remove("OPENAI_API_KEY"); psi.Environment.Remove("CODEX_API_KEY");
        using var p = System.Diagnostics.Process.Start(psi)!;
        _ = p.StandardError.ReadToEndAsync();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(25));
        try
        {
            await p.StandardInput.WriteLineAsync("{\"id\":1,\"method\":\"initialize\",\"params\":{\"clientInfo\":{\"name\":\"EnglishPlayer\",\"version\":\"1\"}}}");
            await p.StandardInput.WriteLineAsync("{\"method\":\"initialized\"}");
            await p.StandardInput.WriteLineAsync("{\"id\":2,\"method\":\"account/rateLimits/read\"}");
            await p.StandardInput.FlushAsync();
            while (await p.StandardOutput.ReadLineAsync(cts.Token) is { } line)
            {
                if (!line.Contains("\"id\":2")) continue;
                var rl = JsonNode.Parse(line)?["result"]?["rateLimits"];
                if (rl == null) return null;
                var parts = new List<string>(); var tips = new List<string>(); int min = 100;
                foreach (var k in new[] { "primary", "secondary" })
                {
                    if (rl[k] is not JsonObject w || w["usedPercent"] == null) continue;
                    int left = Math.Clamp(100 - (int)Math.Round(w["usedPercent"]!.GetValue<double>()), 0, 100);
                    min = Math.Min(min, left);
                    double mins = w["windowDurationMins"]?.GetValue<double>() ?? 0;
                    parts.Add($"{WindowName(mins)} {left}%".Trim());
                    if (w["resetsAt"] is JsonNode ra) tips.Add($"{WindowName(mins)} 초기화 {DateTimeOffset.FromUnixTimeSeconds(ra.GetValue<long>()).ToLocalTime():M/d HH:mm}".Trim());
                }
                return parts.Count == 0 ? null : new EngineUsage("Codex " + string.Join(" · ", parts) + " 남음", min, string.Join("\n", tips));
            }
        }
        catch { }
        finally { try { if (!p.HasExited) p.Kill(true); } catch { } }
        return null;
    }
}
