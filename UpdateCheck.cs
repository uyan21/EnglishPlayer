using System.Net.Http;
using System.Reflection;
using System.Text.Json.Nodes;
using Velopack;
using Velopack.Sources;

namespace EnglishPlayer;

/// <summary>
/// Update checks.
///  - Installed (Setup.exe / Velopack): download + apply + restart from GitHub Releases.
///  - Portable zip (data\ next to the exe): only a "new release" notice with a link.
///  - Dev build (neither): nothing.
/// Fails silently offline.
/// </summary>
public static class UpdateCheck
{
    public const string Owner = "uyan21";
    public const string Repo = "EnglishPlayer";
    public const string PackId = "EnglishPlayerApp";   // Velopack install root: %LOCALAPPDATA%\EnglishPlayerApp (data lives elsewhere)

    public static Version CurrentVersion
    {
        get
        {
            var v = Assembly.GetExecutingAssembly().GetName().Version ?? new Version(1, 0, 0);
            return new Version(v.Major, v.Minor, Math.Max(0, v.Build));
        }
    }

    static UpdateManager? _mgr;
    static bool _mgrTried;
    static UpdateManager? Manager
    {
        get
        {
            if (_mgrTried) return _mgr;
            _mgrTried = true;
            try
            {
                // EP_UPDATE_URL: test hook — a local folder or URL with a Velopack feed instead of GitHub.
                var over = Environment.GetEnvironmentVariable("EP_UPDATE_URL");
                _mgr = string.IsNullOrWhiteSpace(over)
                    ? new UpdateManager(new GithubSource($"https://github.com/{Owner}/{Repo}", null, false))
                    : new UpdateManager(over);
            }
            catch { _mgr = null; }
            return _mgr;
        }
    }

    public static bool IsInstalled => Manager?.IsInstalled == true;
    public static bool IsPortableZip => !IsInstalled && Util.PortableData != null;

    public static string ModeLabel => IsInstalled ? "설치 버전" : IsPortableZip ? "포터블 모드(data 폴더)" : "개발 빌드";

    public sealed record Release(Version Version, string Url, UpdateInfo? Info);

    /// <summary>Returns a newer release, or null. force = ignore the once-a-day limit and the setting.</summary>
    public static async Task<Release?> CheckAsync(AppSettings s, bool force = false)
    {
        if (!s.CheckUpdates && !force) return null;
        if (!force && DateTime.UtcNow - s.LastUpdateCheck < TimeSpan.FromHours(24)) return null;
        try
        {
            if (IsInstalled)
            {
                var info = await Manager!.CheckForUpdatesAsync();
                Stamp(s);
                if (info == null) return null;
                var sv = info.TargetFullRelease.Version;
                var ver = new Version(sv.Major, sv.Minor, sv.Patch);
                return new Release(ver, $"https://github.com/{Owner}/{Repo}/releases/tag/v{ver}", info);
            }
            if (!IsPortableZip) return null;   // dev build: stay quiet

            using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(8) };
            http.DefaultRequestHeaders.UserAgent.ParseAdd("EnglishPlayer-update-check");
            http.DefaultRequestHeaders.Accept.ParseAdd("application/vnd.github+json");
            var json = await http.GetStringAsync($"https://api.github.com/repos/{Owner}/{Repo}/releases/latest");
            Stamp(s);
            var j = JsonNode.Parse(json);
            var tag = (j?["tag_name"]?.ToString() ?? "").TrimStart('v', 'V');
            if (!Version.TryParse(tag, out var latest)) return null;
            latest = new Version(latest.Major, latest.Minor, Math.Max(0, latest.Build));
            return latest > CurrentVersion ? new Release(latest, j?["html_url"]?.ToString() ?? $"https://github.com/{Owner}/{Repo}/releases/latest", null) : null;
        }
        catch { return null; }
    }

    static void Stamp(AppSettings s)
    {
        s.LastUpdateCheck = DateTime.UtcNow;
        s.Save();
    }

    /// <summary>Installed mode only: download (progress 0-100) then restart into the new version.</summary>
    public static async Task DownloadAndRestartAsync(Release r, Action<int> progress)
    {
        if (Manager == null || r.Info == null) throw new InvalidOperationException("설치 버전에서만 자동 업데이트할 수 있어요.");
        await Manager.DownloadUpdatesAsync(r.Info, progress);
        Manager.ApplyUpdatesAndRestart(r.Info.TargetFullRelease);
    }
}
