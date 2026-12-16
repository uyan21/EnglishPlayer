using System.IO;
using System.Text.Json.Nodes;

namespace EnglishPlayer;

/// <summary>Remaining quota of one engine: short text, the smallest remaining %, tooltip with reset times.</summary>
/// <summary>One quota window: "주간 87%", and when it starts over (null = the engine didn't say).</summary>
public sealed record UsageWindow(string Name, int Left, DateTimeOffset? Reset);

/// <summary>An engine's remaining quota. The countdowns are worked out from the reset times whenever the text is drawn
/// (each minute), never by running the CLI again.</summary>
public sealed record EngineUsage(string Engine, IReadOnlyList<UsageWindow> Windows)
{
    public int MinLeft => Windows.Count == 0 ? 100 : Windows.Min(w => w.Left);

    /// <summary>"2h10m", "35m", "3일 5h", "5일" — compact, for the top line.</summary>
    public static string Short(TimeSpan d) => d.TotalMinutes < 1 ? "곧" : d.TotalHours < 1 ? $"{(int)d.TotalMinutes}m"
        : d.TotalDays < 1 ? $"{(int)d.TotalHours}h{(d.Minutes > 0 ? d.Minutes + "m" : "")}" : d.TotalDays < 3 && d.Hours > 0 ? $"{(int)d.TotalDays}일 {d.Hours}h" : $"{(int)d.TotalDays}일";
    /// <summary>"2시간 10분", "35분", "3일 5시간".</summary>
    public static string Long(TimeSpan d) => d.TotalMinutes < 1 ? "곧" : d.TotalHours < 1 ? $"{(int)d.TotalMinutes}분"
        : d.TotalDays < 1 ? $"{(int)d.TotalHours}시간{(d.Minutes > 0 ? $" {d.Minutes}분" : "")}" : $"{(int)d.TotalDays}일{(d.Hours > 0 ? $" {d.Hours}시간" : "")}";
    static string When(DateTimeOffset r) { var l = r.ToLocalTime(); return $"{l.Month}/{l.Day} ({"일월화수목금토"[(int)l.DayOfWeek]}) {l:HH:mm}"; }

    /// <summary>Top line: "Claude 세션 12% (2h10m) · 주간 87% (3일) 남음".</summary>
    public string Text => Compact(DateTimeOffset.Now);
    public string Compact(DateTimeOffset now) =>
        $"{Engine} " + string.Join(" · ", Windows.Select(w => $"{w.Name} {w.Left}%".Trim() + (w.Reset is { } r && r > now ? $" ({Short(r - now)})" : ""))) + " 남음";
    /// <summary>설정: "세션 12% 남음 · 2시간 10분 후 초기화 / 주간 87% 남음 · 3일 5시간 후 초기화".</summary>
    public string Full(DateTimeOffset now) =>
        string.Join(" / ", Windows.Select(w => $"{w.Name} {w.Left}% 남음".Trim() + (w.Reset is { } r && r > now ? $" · {Long(r - now)} 후 초기화" : "")));
    /// <summary>Tooltip: each window's reset as a date ("주간 초기화 12/19 (금) 15:00").</summary>
    public string? Tip => Windows.Any(w => w.Reset != null) ? string.Join("\n", Windows.Where(w => w.Reset != null).Select(w => $"{w.Name} 초기화 {When(w.Reset!.Value)}".Trim())) : null;
}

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
            u = be switch { "cli" => await ClaudeUsageAsync(), "agy" => await AgyUsageAsync(), "codex" => await FetchCodexAsync(), "grok" => await FetchGrokAsync(), _ => null };
        }
        catch { }
        finally { UsageRuns.Remove(be); }
        if (u == null && Usage.TryGetValue(be, out var old) && old.u != null) return old.u;
        Usage[be] = (DateTime.UtcNow, u);
        return u;
    }

    static string Color(int left) => left.ToString();

    static async Task<EngineUsage?> AgyUsageAsync()
    {
        var (u, signedOut) = await FetchAgyAsync();
        _agySignedOut = signedOut;
        return u;
    }

    static async Task<EngineUsage?> ClaudeUsageAsync()
    {
        var u = await UsageInfo.FetchAsync();
        if (u == null) return null;
        return new EngineUsage("Claude", [new("세션", u.SessionLeft, UsageInfo.ResetAt(u.SessionReset, DateTimeOffset.Now)), new("주간", u.WeekLeft, UsageInfo.ResetAt(u.WeekReset, DateTimeOffset.Now))]);
    }

    static string WindowName(double mins) => mins switch
    {
        <= 0 => "",
        >= 40000 => "월간",
        >= 9000 => "주간",
        >= 1440 => $"{mins / 1440:0}일",
        _ => $"{mins / 60:0}시간",
    };

    /// <summary>Antigravity's sign-in, read from `agy usage --json` (it has no status command): quota back = signed in.</summary>
    public static async Task<(bool signedIn, bool signedOut)> AgySignInAsync()
    {
        var u = await UsageAsync("agy");   // shares the run 설정 starts for the quota line
        return (u != null && !_agySignedOut, _agySignedOut);
    }
    static bool _agySignedOut;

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
        var wins = new List<UsageWindow>(); int min = 100;
        foreach (var g in j["command"]?["data"]?["groups"]?.AsArray() ?? [])
            foreach (var b in g?["buckets"]?.AsArray() ?? [])
            {
                if (b?["remaining_fraction"] is not JsonNode f) continue;
                int left = Math.Clamp((int)Math.Round(f.GetValue<double>() * 100), 0, 100);
                min = Math.Min(min, left);
                var w = b["window"]?.ToString() switch { "weekly" => "주간", "daily" => "일간", "monthly" => "월간", var x => x ?? "" };
                DateTimeOffset? at = DateTimeOffset.TryParse(b["reset_time"]?.ToString(), null, System.Globalization.DateTimeStyles.AssumeUniversal, out var rt) ? rt : null;
                wins.Add(new UsageWindow(w, left, at));
            }
        return wins.Count == 0 ? (null, false) : (new EngineUsage("Antigravity", wins), false);
    }

    /// <summary>`grok usage --json` (free; needs Grok's background service). The JSON shape isn't documented, so any object with
    /// used/limit/percent fields counts; anything unexpected → null (nothing shown).</summary>
    static async Task<EngineUsage?> FetchGrokAsync()
    {
        var grok = GrokBackend.FindGrok();
        if (grok == null) return null;
        var (exe, args) = ClaudeAuth.Cmd(grok, ["usage", "--json"]);
        var r = await Proc.RunAsync(exe, args, workDir: Util.Dir(Util.LocalData, "work"), timeout: TimeSpan.FromSeconds(15),
            env: new Dictionary<string, string?> { ["XAI_API_KEY"] = null, ["GROK_API_KEY"] = null });
        JsonNode? j = null;
        if (r.Code == 0) try { j = JsonNode.Parse(r.Out); } catch { }
        if (Environment.GetEnvironmentVariable("EP_DEBUG") == "1")
            try { File.AppendAllText(Path.Combine(Util.LocalData, "translate.log"), $"{DateTime.Now:yyyy-MM-dd HH:mm:ss} grok usage: exit {r.Code}, json={(j != null)}\n"); } catch { }
        if (j == null) return null;
        var wins = new List<UsageWindow>(); int min = 100;
        void Visit(JsonNode? n, string name)
        {
            if (n is JsonArray a) { foreach (var x in a) Visit(x, name); return; }
            if (n is not JsonObject o) return;
            double? Num(params string[] keys)
            {
                foreach (var (k, v) in o)
                    if (keys.Any(x => string.Equals(k.Replace("_", ""), x, StringComparison.OrdinalIgnoreCase)) && v is JsonValue jv && jv.TryGetValue<double>(out var d)) return d;
                return null;
            }
            int? left = null;
            if (Num("remainingfraction") is { } rf) left = (int)Math.Round(rf * 100);
            else if (Num("remainingpercent", "percentremaining", "percentleft") is { } rp) left = (int)Math.Round(rp);
            else if (Num("usedpercent", "percentused", "usagepercent", "utilization", "percent") is { } up) left = 100 - (int)Math.Round(up <= 1 && up > 0 && Num("percent") == null ? up * 100 : up);
            else if (Num("limit", "max", "quota", "total") is { } lim && lim > 0)
            {
                if (Num("used", "usage", "consumed") is { } used) left = (int)Math.Round((lim - used) / lim * 100);
                else if (Num("remaining", "left") is { } rem) left = (int)Math.Round(rem / lim * 100);
            }
            if (left is { } l)
            {
                l = Math.Clamp(l, 0, 100); min = Math.Min(min, l);
                var label = (o["window"] ?? o["period"] ?? o["name"])?.ToString() ?? name;
                label = label switch { "weekly" or "week" => "주간", "daily" or "day" => "일간", "monthly" or "month" => "월간", _ => label.Length <= 12 ? label : "" };
                DateTimeOffset? at = null;
                foreach (var (k, v) in o)
                {
                    if (!k.Contains("reset", StringComparison.OrdinalIgnoreCase) || v is not JsonValue rv) continue;
                    if (rv.TryGetValue<double>(out var secs)) at = secs > 1e12 ? DateTimeOffset.FromUnixTimeMilliseconds((long)secs) : secs > 1e9 ? DateTimeOffset.FromUnixTimeSeconds((long)secs) : null;
                    else if (DateTimeOffset.TryParse(rv.ToString(), null, System.Globalization.DateTimeStyles.AssumeUniversal, out var d)) at = d;
                    if (at != null) break;
                }
                if (!wins.Any(x => x.Name == label && x.Left == l)) wins.Add(new UsageWindow(label, l, at));
                return;
            }
            foreach (var (k, v) in o) Visit(v, k);
        }
        Visit(j, "");
        return wins.Count == 0 ? null : new EngineUsage("Grok", wins);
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
        Proc.Quiet(psi);
        using var p = System.Diagnostics.Process.Start(psi)!;
        using var job = ChildJob.Hold(p);   // the app server and anything it starts end with this check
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
                var wins = new List<UsageWindow>(); int min = 100;
                foreach (var k in new[] { "primary", "secondary" })
                {
                    if (rl[k] is not JsonObject w || w["usedPercent"] == null) continue;
                    int left = Math.Clamp(100 - (int)Math.Round(w["usedPercent"]!.GetValue<double>()), 0, 100);
                    min = Math.Min(min, left);
                    double mins = w["windowDurationMins"]?.GetValue<double>() ?? 0;
                    wins.Add(new UsageWindow(WindowName(mins), left, w["resetsAt"] is JsonValue ra && ra.TryGetValue<long>(out var rs) && rs > 1e9 ? DateTimeOffset.FromUnixTimeSeconds(rs) : null));
                }
                return wins.Count == 0 ? null : new EngineUsage("Codex", wins);
            }
        }
        catch { }
        finally { try { if (!p.HasExited) p.Kill(true); } catch { } }
        return null;
    }
}

/// <summary>Installs / logs in a CLI engine in a visible PowerShell window (official install commands only).
/// The process is our child, so the app re-checks when the window closes.</summary>
public static class EngineSetup
{
    static string Home => Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
    static string Roaming => Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
    static string Local => Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);

    public static bool NeedsNode(string be) => be is "codex" or "grok";
    public static string? FindNpm() => Util.FindOnPath("npm.cmd")
        ?? new[] { Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "nodejs", "npm.cmd") }.FirstOrDefault(File.Exists);

    /// <summary>Install command (vendor docs), then the login with the full installed path (the new PATH isn't visible yet).</summary>
    public static string Script(string be, bool install)
    {
        var lines = new List<string> { "$ErrorActionPreference = 'Continue'", "[Net.ServicePointManager]::SecurityProtocol = [Net.ServicePointManager]::SecurityProtocol -bor [Net.SecurityProtocolType]::Tls12" };
        if (install)
        {
            switch (be)
            {
                case "cli":   // code.claude.com/docs/en/setup
                    lines.Add("irm https://claude.ai/install.ps1 | iex");
                    break;
                case "agy":   // antigravity.google/docs/cli/install
                    lines.Add("Set-Location $env:TEMP; irm https://antigravity.google/cli/install.ps1 -OutFile agy-install.ps1; powershell -ExecutionPolicy Bypass -File .\\agy-install.ps1; del agy-install.ps1");
                    break;
                default:      // npm: @openai/codex (github.com/openai/codex), @xai-official/grok (published by xAI)
                    var pkg = be == "codex" ? "@openai/codex" : "@xai-official/grok";
                    lines.Add("$npm = (Get-Command npm.cmd -ErrorAction SilentlyContinue).Source");
                    lines.Add("if (-not $npm) { $npm = Join-Path $env:ProgramFiles 'nodejs\\npm.cmd' }");
                    lines.Add("if (-not (Test-Path $npm)) {");
                    lines.Add("  if (-not (Get-Command winget -ErrorAction SilentlyContinue)) { Write-Host 'Node.js를 먼저 설치해 주세요: https://nodejs.org'; Read-Host 'Enter'; exit 1 }");
                    lines.Add("  winget install -e --id OpenJS.NodeJS.LTS --accept-source-agreements --accept-package-agreements");
                    lines.Add("  $npm = Join-Path $env:ProgramFiles 'nodejs\\npm.cmd'");
                    lines.Add("  $env:PATH = (Join-Path $env:ProgramFiles 'nodejs') + ';' + $env:PATH");
                    lines.Add("}");
                    lines.Add($"& $npm install -g {pkg}");
                    break;
            }
        }
        var exe = be switch
        {
            "cli" => Path.Combine(Home, ".local", "bin", "claude.exe"),
            "agy" => Path.Combine(Local, "agy", "bin", "agy.exe"),
            "codex" => Path.Combine(Roaming, "npm", "codex.cmd"),
            _ => Path.Combine(Roaming, "npm", "grok.cmd"),
        };
        // an existing install (possibly elsewhere) wins for a plain login
        if (!install && (be switch { "cli" => ClaudeCliBackend.FindClaude(), "agy" => AgyBackend.FindAgy(), "codex" => CodexBackend.FindCodex(), _ => GrokBackend.FindGrok() }) is { } found) exe = found;
        lines.Add($"$exe = '{exe.Replace("'", "''")}'");
        lines.Add("if (Test-Path $exe) { & $exe " + (be == "cli" ? "auth login" : "login") + " } else { Write-Host '설치를 마치지 못했어요' }");
        lines.Add("Read-Host '끝나면 Enter'");
        return string.Join("\n", lines);
    }

    /// <summary>Runs the script in its own console window; onExit fires (on a pool thread) when the window closes.
    /// EP_TEST_DRYRUN=1 writes the script to data\setup-&lt;engine&gt;.ps1 instead of running it.</summary>
    public static void Run(string be, bool install, Action onExit)
    {
        var script = Script(be, install);
        if (Environment.GetEnvironmentVariable("EP_TEST_DRYRUN") == "1")
        {
            File.WriteAllText(Path.Combine(Util.LocalData, $"setup-{be}.ps1"), script);
            return;
        }
        var title = $"{AppSettings.LabelFor(be)} {(install ? "설치" : "로그인")}";
        var enc = Convert.ToBase64String(System.Text.Encoding.Unicode.GetBytes($"$Host.UI.RawUI.WindowTitle = '{title}'\n" + script));
        var psi = new System.Diagnostics.ProcessStartInfo("powershell.exe") { UseShellExecute = false, CreateNoWindow = false, WorkingDirectory = Home };
        foreach (var a in new[] { "-NoProfile", "-ExecutionPolicy", "Bypass", "-EncodedCommand", enc }) psi.ArgumentList.Add(a);
        var p = System.Diagnostics.Process.Start(psi);
        if (p == null) return;
        p.EnableRaisingEvents = true;
        p.Exited += (_, _) => { p.Dispose(); onExit(); };
    }

    /// <summary>The app's PATH as it is now in the registry (a fresh install added folders the running process can't see).</summary>
    public static void RefreshPath()
    {
        try
        {
            var m = Environment.GetEnvironmentVariable("PATH", EnvironmentVariableTarget.Machine) ?? "";
            var u = Environment.GetEnvironmentVariable("PATH", EnvironmentVariableTarget.User) ?? "";
            var cur = (Environment.GetEnvironmentVariable("PATH") ?? "").Split(';', StringSplitOptions.RemoveEmptyEntries);
            var add = (m + ";" + u).Split(';', StringSplitOptions.RemoveEmptyEntries).Select(Environment.ExpandEnvironmentVariables)
                .Where(x => !cur.Contains(x, StringComparer.OrdinalIgnoreCase)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            if (add.Count > 0) Environment.SetEnvironmentVariable("PATH", string.Join(";", cur.Concat(add)));   // this process only
        }
        catch { }
    }
}
