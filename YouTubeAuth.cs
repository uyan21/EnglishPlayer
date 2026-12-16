using System.Diagnostics;
using System.IO;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Windows;
using System.Windows.Interop;
using Microsoft.Web.WebView2.Core;

namespace EnglishPlayer;

/// <summary>One WebView2 environment (one profile folder) shared by the player and the YouTube login window,
/// so a sign-in made in the login window is what the embedded player uses, and it survives restarts.</summary>
public static class WebEnv
{
    static Task<CoreWebView2Environment>? _env;
    public static string ProfileDir => Util.Dir(Util.LocalData, "WebView2");

    public static Task<CoreWebView2Environment> GetAsync() =>
        _env ??= CoreWebView2Environment.CreateAsync(null, ProfileDir,
            new CoreWebView2EnvironmentOptions("--autoplay-policy=no-user-gesture-required")
            // Tracking prevention (Edge "Balanced") hides youtube.com cookies from the player iframe inside
            // englishplayer.local, so a YouTube sign-in (Premium) would never reach the embed. Measured: off = cookies visible.
            { EnableTrackingPrevention = false });
}

/// <summary>YouTube sign-in state. Only checks whether the sign-in cookies EXIST; values are never read out or logged.</summary>
public static class YouTubeAuth
{
    public const string LoginUrl = "https://accounts.google.com/ServiceLogin?service=youtube&continue=https://www.youtube.com/";
    static readonly string[] SignedInCookies = ["LOGIN_INFO", "SAPISID", "__Secure-3PAPISID"];

    public static async Task<bool> IsSignedInAsync(CoreWebView2 core)
    {
        var list = await core.CookieManager.GetCookiesAsync("https://www.youtube.com");
        return list.Any(c => SignedInCookies.Contains(c.Name));
    }

    static bool IsYouTubeOrGoogle(string domain)
    {
        var d = domain.TrimStart('.');
        return d.EndsWith("youtube.com") || d.EndsWith("google.com") || d.EndsWith("youtube-nocookie.com");
    }

    public static string CookieFile => Path.Combine(Util.LocalData, "yt-cookies.txt");

    /// <summary>
    /// Write the signed-in YouTube/Google session as a Netscape cookies.txt for yt-dlp (fewer 429s, age-gated videos).
    /// Returns null when not signed in. The file is readable only by the current Windows user, values are never
    /// logged, and callers delete it right after the fetch (DeleteCookieFile).
    /// </summary>
    public static async Task<string?> ExportCookiesAsync(CoreWebView2 core)
    {
        var file = Path.Combine(Util.LocalData, $"yt-cookies-{Guid.NewGuid():N}.txt");   // one file per yt-dlp run: runs may overlap
        if (!await IsSignedInAsync(core)) return null;
        var all = await core.CookieManager.GetCookiesAsync(null);
        var sb = new StringBuilder("# Netscape HTTP Cookie File\n");
        int n = 0;
        foreach (var c in all)
        {
            if (!IsYouTubeOrGoogle(c.Domain)) continue;
            var sub = c.Domain.StartsWith('.') ? "TRUE" : "FALSE";
            long exp = c.IsSession ? 0 : new DateTimeOffset(c.Expires.ToUniversalTime()).ToUnixTimeSeconds();
            sb.Append(c.IsHttpOnly ? "#HttpOnly_" : "").Append(c.Domain).Append('\t').Append(sub).Append('\t')
              .Append(string.IsNullOrEmpty(c.Path) ? "/" : c.Path).Append('\t').Append(c.IsSecure ? "TRUE" : "FALSE").Append('\t')
              .Append(exp).Append('\t').Append(c.Name).Append('\t').Append(c.Value).Append('\n');
            n++;
        }
        if (n == 0) return null;
        var sec = new FileSecurity();
        sec.SetAccessRuleProtection(true, false);   // no inherited ACEs: only this user
        sec.AddAccessRule(new FileSystemAccessRule(WindowsIdentity.GetCurrent().User!, FileSystemRights.FullControl, AccessControlType.Allow));
        using (var fs = new FileInfo(file).Create(FileMode.CreateNew, FileSystemRights.FullControl, FileShare.None, 4096, FileOptions.None, sec))
        {
            var bytes = new UTF8Encoding(false).GetBytes(sb.ToString());
            fs.Write(bytes, 0, bytes.Length);
        }
        return file;
    }

    public static void DeleteCookieFile(string? file)
    {
        try { if (file != null && File.Exists(file)) File.Delete(file); } catch { }
    }

    /// <summary>Leftovers of a crash (any yt-cookies*.txt).</summary>
    public static void DeleteStaleCookieFiles()
    {
        try { foreach (var f in Directory.EnumerateFiles(Util.LocalData, "yt-cookies*.txt")) File.Delete(f); } catch { }
    }

    /// <summary>Delete youtube.com / google.* cookies (sign out of YouTube in this app only).</summary>
    public static async Task<int> SignOutAsync(CoreWebView2 core)
    {
        var all = await core.CookieManager.GetCookiesAsync(null);
        int n = 0;
        foreach (var c in all)
        {
            var d = c.Domain.TrimStart('.');
            if (d.EndsWith("youtube.com") || d.EndsWith("google.com") || d.Contains("google.") || d.EndsWith("youtube-nocookie.com"))
            { core.CookieManager.DeleteCookie(c); n++; }
        }
        return n;
    }

    /// <summary>Run an action against an invisible WebView2 of the shared profile (for windows that have none).</summary>
    public static async Task<T> WithHiddenCoreAsync<T>(Window host, Func<CoreWebView2, Task<T>> f)
    {
        var env = await WebEnv.GetAsync();
        var hwnd = new WindowInteropHelper(host).EnsureHandle();
        var ctl = await env.CreateCoreWebView2ControllerAsync(hwnd);
        try { ctl.IsVisible = false; return await f(ctl.CoreWebView2); }
        finally { ctl.Close(); }
    }

    public static Task<bool> CheckAsync(Window host) => WithHiddenCoreAsync(host, IsSignedInAsync);
    public static Task<int> SignOutAsync(Window host) => WithHiddenCoreAsync(host, SignOutAsync);

    public static void OpenInBrowser(string url) =>
        Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
}
