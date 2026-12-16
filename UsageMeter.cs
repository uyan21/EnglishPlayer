using System.Text.RegularExpressions;

namespace EnglishPlayer;

/// <summary>Remaining Claude subscription usage, read from the free `claude -p "/usage"` slash command (no tokens spent).</summary>
public sealed record UsageInfo(int SessionLeft, int WeekLeft, string? SessionReset, string? WeekReset)
{
    static readonly Regex Session = new(@"Current session:\s*(\d+)%\s*used[^\r\n]*?resets\s+(.*?)\s*\(", RegexOptions.Compiled);
    static readonly Regex SessionNoReset = new(@"Current session:\s*(\d+)%\s*used", RegexOptions.Compiled);
    static readonly Regex Week = new(@"Current week \(all models\):\s*(\d+)%\s*used[^\r\n]*?resets\s+(.*?)\s*\(", RegexOptions.Compiled);
    static readonly Regex WeekNoReset = new(@"Current week \(all models\):\s*(\d+)%\s*used", RegexOptions.Compiled);

    public static UsageInfo? Parse(string text)
    {
        var s = SessionNoReset.Match(text); var w = WeekNoReset.Match(text);
        if (!s.Success || !w.Success) return null;
        var sr = Session.Match(text); var wr = Week.Match(text);
        return new UsageInfo(
            Math.Clamp(100 - int.Parse(s.Groups[1].Value), 0, 100),
            Math.Clamp(100 - int.Parse(w.Groups[1].Value), 0, 100),
            sr.Success ? sr.Groups[2].Value : null,
            wr.Success ? wr.Groups[2].Value : null);
    }

    public static async Task<UsageInfo?> FetchAsync(CancellationToken ct = default)
    {
        try
        {
            var claude = ClaudeCliBackend.FindClaude();
            if (claude == null) return null;
            var (exe, args) = ClaudeAuth.Cmd(claude, ["-p", "/usage", "--output-format", "json",
                "--strict-mcp-config", "--setting-sources", "", "--no-session-persistence"]);   // no MCP servers, hooks or plugins start
            var r = await Proc.RunAsync(exe, args, workDir: Util.Dir(Util.LocalData, "work"),
                timeout: TimeSpan.FromSeconds(45), env: ClaudeAuth.Env(), ct: ct);
            var j = System.Text.Json.Nodes.JsonNode.Parse(r.Out);
            return Parse(j?["result"]?.ToString() ?? "");
        }
        catch { return null; }
    }
}
