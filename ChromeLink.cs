using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows.Automation;
using Microsoft.Win32;

namespace EnglishPlayer;

/// <summary>YouTube is browsed in Chrome; back in the app the link of Chrome's front tab is offered.
/// Only the address bar of the front Chrome window is read (UI Automation), nothing else.</summary>
public static class ChromeLink
{
    public static string? FindChrome()
    {
        foreach (var hive in new[] { Registry.CurrentUser, Registry.LocalMachine })
            try
            {
                using var k = hive.OpenSubKey(@"SOFTWARE\Microsoft\Windows\CurrentVersion\App Paths\chrome.exe");
                if (k?.GetValue(null) is string p && File.Exists(p.Trim('"'))) return p.Trim('"');
            }
            catch { }
        foreach (var root in new[] { Environment.SpecialFolder.ProgramFiles, Environment.SpecialFolder.ProgramFilesX86, Environment.SpecialFolder.LocalApplicationData })
        {
            var p = Path.Combine(Environment.GetFolderPath(root), "Google", "Chrome", "Application", "chrome.exe");
            if (File.Exists(p)) return p;
        }
        return null;
    }

    /// <summary>youtube.com in Chrome (default browser if Chrome isn't installed).</summary>
    public static void OpenYouTube() => Open("https://www.youtube.com/");

    /// <summary>A page in Chrome (default browser if Chrome isn't installed).</summary>
    public static void Open(string url)
    {
        try
        {
            if (FindChrome() is { } chrome) { Process.Start(new ProcessStartInfo(chrome, url) { UseShellExecute = true }); return; }
        }
        catch { }   // fall through to the default browser
        try { Process.Start(new ProcessStartInfo(url) { UseShellExecute = true }); } catch { }
    }

    /// <summary>A YouTube video / shorts / playlist link in the text (first token that is one), normalized to https://.</summary>
    public static string? YouTubeUrl(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        foreach (var raw in text.Split([' ', '\n', '\r', '\t'], StringSplitOptions.RemoveEmptyEntries).Take(20))
        {
            var t = raw.Trim('<', '>', '"', '\'');
            if (!t.StartsWith("http", StringComparison.OrdinalIgnoreCase)) t = "https://" + t;
            if (!Uri.TryCreate(t, UriKind.Absolute, out var u)) continue;
            var host = u.Host.ToLowerInvariant();
            if (!(host == "youtu.be" || host == "youtube.com" || host.EndsWith(".youtube.com"))) continue;
            if (YouTube.ParseId(t) != null || YouTube.ParseList(t) != null) return t;
        }
        return null;
    }

    /// <summary>Address bar text of the front-most Chrome window, or null (no Chrome window, timeout, anything odd). Runs off the UI thread.</summary>
    public static async Task<string?> FrontTabUrlAsync(TimeSpan timeout)
    {
        var task = Task.Run(() =>
        {
            try
            {
                var h = FrontChromeWindow();
                if (h == IntPtr.Zero) return null;
                var win = AutomationElement.FromHandle(h);
                // the omnibox is the first Edit of the window (its name is localized, so don't match on it)
                var edit = win.FindFirst(TreeScope.Descendants, new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Edit));
                if (edit?.TryGetCurrentPattern(ValuePattern.Pattern, out var vp) == true) return ((ValuePattern)vp).Current.Value;
            }
            catch { }
            return null;
        });
        try { return await task.WaitAsync(timeout); } catch { return null; }
    }

    delegate bool EnumProc(IntPtr h, IntPtr l);
    [DllImport("user32.dll")] static extern bool EnumWindows(EnumProc p, IntPtr l);
    [DllImport("user32.dll")] static extern bool IsWindowVisible(IntPtr h);
    [DllImport("user32.dll")] static extern int GetClassName(IntPtr h, StringBuilder s, int n);
    [DllImport("user32.dll")] static extern int GetWindowTextLength(IntPtr h);
    [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(IntPtr h, out uint pid);

    /// <summary>Top-level windows come in z-order: the first visible titled Chrome browser window is the last one used.</summary>
    static IntPtr FrontChromeWindow()
    {
        IntPtr found = IntPtr.Zero;
        EnumWindows((h, _) =>
        {
            if (!IsWindowVisible(h) || GetWindowTextLength(h) == 0) return true;
            var sb = new StringBuilder(64); GetClassName(h, sb, 64);
            if (sb.ToString() != "Chrome_WidgetWin_1") return true;
            GetWindowThreadProcessId(h, out var pid);
            try { using var p = Process.GetProcessById((int)pid); if (!p.ProcessName.Equals("chrome", StringComparison.OrdinalIgnoreCase)) return true; }
            catch { return true; }
            found = h; return false;
        }, IntPtr.Zero);
        return found;
    }
}
