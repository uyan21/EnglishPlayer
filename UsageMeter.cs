using System.Text.RegularExpressions;

namespace EnglishPlayer;

/// <summary>Remaining Claude subscription usage, read from the free `claude -p "/usage"` slash command (no tokens spent).</summary>
public sealed record UsageInfo(int SessionLeft, int WeekLeft, string? SessionReset, string? WeekReset)
{
    // "resets 3pm (Asia/Seoul)" — group 2 is the time, kept with its zone: "3pm (Asia/Seoul)"
    static readonly Regex Session = new(@"Current session:\s*(\d+)%\s*used[^\r\n]*?resets\s+(.*?\s*\([^)\r\n]*\))", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    static readonly Regex SessionNoReset = new(@"Current session:\s*(\d+)%\s*used", RegexOptions.Compiled);
    static readonly Regex Week = new(@"Current week \(all models\):\s*(\d+)%\s*used[^\r\n]*?resets\s+(.*?\s*\([^)\r\n]*\))", RegexOptions.Compiled | RegexOptions.IgnoreCase);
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

    /// <summary>
    /// When a "resets …" text comes round next: "3pm (Asia/Seoul)", "3:30pm (UTC)", "Dec 19, 3pm (Asia/Seoul)", "Dec 19 at 3pm",
    /// "in 2h 10m". null when it can't be read for sure (no countdown is better than a wrong one).
    /// </summary>
    public static DateTimeOffset? ResetAt(string? text, DateTimeOffset now)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        var t = text.Trim();
        var rel = Regex.Match(t, @"^in\s+(?:(\d+)\s*d(?:ays?)?)?\s*(?:(\d+)\s*h(?:ours?|rs?)?)?\s*(?:(\d+)\s*m(?:in(?:utes?|s)?)?)?\s*$", RegexOptions.IgnoreCase);
        if (rel.Success && (rel.Groups[1].Success || rel.Groups[2].Success || rel.Groups[3].Success))
            return now + new TimeSpan(rel.Groups[1].Success ? int.Parse(rel.Groups[1].Value) : 0, rel.Groups[2].Success ? int.Parse(rel.Groups[2].Value) : 0, rel.Groups[3].Success ? int.Parse(rel.Groups[3].Value) : 0, 0);
        // the zone in brackets (an IANA name such as Asia/Seoul, or UTC); none = this PC's zone
        var tz = TimeZoneInfo.Local;
        var zm = Regex.Match(t, @"\(([^)]*)\)\s*$");
        if (zm.Success)
        {
            var id = zm.Groups[1].Value.Trim();
            t = t[..zm.Index].Trim();
            if (id is "UTC" or "GMT") tz = TimeZoneInfo.Utc;
            else if (id.Length > 0)
                try { tz = TimeZoneInfo.FindSystemTimeZoneById(id); }
                catch { if (TimeZoneInfo.TryConvertIanaIdToWindowsId(id, out var win)) try { tz = TimeZoneInfo.FindSystemTimeZoneById(win); } catch { return null; } else return null; }
        }
        var m = Regex.Match(t, @"^(?:(?<mon>[A-Za-z]{3,9})\.?\s+(?<day>\d{1,2})(?:st|nd|rd|th)?,?\s*(?:at\s+)?)?(?<h>\d{1,2})(?::(?<mi>\d{2}))?\s*(?<ap>am|pm)?$", RegexOptions.IgnoreCase);
        if (!m.Success) return null;
        int h = int.Parse(m.Groups["h"].Value), mi = m.Groups["mi"].Success ? int.Parse(m.Groups["mi"].Value) : 0;
        if (m.Groups["ap"].Success)
        {
            if (h is < 1 or > 12) return null;
            bool pm = m.Groups["ap"].Value.Equals("pm", StringComparison.OrdinalIgnoreCase);
            h = h % 12 + (pm ? 12 : 0);
        }
        else if (!m.Groups["mi"].Success || h > 23) return null;   // a bare number isn't a time
        var zNow = TimeZoneInfo.ConvertTime(now, tz);
        DateTime local;
        if (m.Groups["mon"].Success)
        {
            if (!DateTime.TryParseExact(m.Groups["mon"].Value[..3], "MMM", System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.None, out var mon)) return null;
            int day = int.Parse(m.Groups["day"].Value);
            int year = zNow.Year;
            if (day > DateTime.DaysInMonth(year, mon.Month)) return null;
            local = new DateTime(year, mon.Month, day, h, mi, 0);
            if (local < zNow.DateTime.AddDays(-1)) local = local.AddYears(1);   // "Jan 2" seen in late December
        }
        else
        {
            local = new DateTime(zNow.Year, zNow.Month, zNow.Day, h, mi, 0);
            if (local <= zNow.DateTime) local = local.AddDays(1);   // the time has passed today: tomorrow's
        }
        return new DateTimeOffset(local, tz.GetUtcOffset(local));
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
