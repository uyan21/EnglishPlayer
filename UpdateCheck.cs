using System.Net.Http;
using System.Reflection;
using System.Text.Json.Nodes;

namespace EnglishPlayer;

/// <summary>Once-a-day check of the latest GitHub release. Never installs anything; fails silently offline.</summary>
public static class UpdateCheck
{
    public const string Owner = "uyan21";
    public const string Repo = "EnglishPlayer";

    public static Version CurrentVersion
    {
        get
        {
            var v = Assembly.GetExecutingAssembly().GetName().Version ?? new Version(1, 0, 0);
            return new Version(v.Major, v.Minor, Math.Max(0, v.Build));
        }
    }

    public sealed record Release(Version Version, string Url);

    public static async Task<Release?> CheckAsync(AppSettings s, bool force = false)
    {
        if (!s.CheckUpdates && !force) return null;
        if (!force && DateTime.UtcNow - s.LastUpdateCheck < TimeSpan.FromHours(24)) return null;
        try
        {
            using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(8) };
            http.DefaultRequestHeaders.UserAgent.ParseAdd("EnglishPlayer-update-check");
            http.DefaultRequestHeaders.Accept.ParseAdd("application/vnd.github+json");
            var json = await http.GetStringAsync($"https://api.github.com/repos/{Owner}/{Repo}/releases/latest");
            s.LastUpdateCheck = DateTime.UtcNow;
            s.Save();
            var j = JsonNode.Parse(json);
            var tag = (j?["tag_name"]?.ToString() ?? "").TrimStart('v', 'V');
            if (!Version.TryParse(tag, out var latest)) return null;
            latest = new Version(latest.Major, latest.Minor, Math.Max(0, latest.Build));
            return latest > CurrentVersion ? new Release(latest, j?["html_url"]?.ToString() ?? $"https://github.com/{Owner}/{Repo}/releases/latest") : null;
        }
        catch { return null; }
    }
}
