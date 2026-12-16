using System.IO;
using System.Net.Http;
using System.Reflection;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace EnglishPlayer;

/// <summary>패치 노트: CHANGELOG.md bundled in the app (this version and older), the newer ones fetched from GitHub when an update is offered.</summary>
public static class PatchNotes
{
    public sealed record Section(Version Version, string Date, List<string> Items);

    static List<Section>? _bundled;
    public static List<Section> Bundled
    {
        get
        {
            if (_bundled != null) return _bundled;
            try
            {
                using var s = Assembly.GetExecutingAssembly().GetManifestResourceStream("CHANGELOG.md");
                _bundled = s == null ? new() : Parse(new StreamReader(s).ReadToEnd());
            }
            catch { _bundled = new(); }
            return _bundled;
        }
    }

    public static List<Section> Parse(string md)
    {
        var list = new List<Section>();
        Section? cur = null;
        foreach (var raw in md.Split('\n'))
        {
            var line = raw.TrimEnd('\r');
            var h = Regex.Match(line, @"^##\s+v?(\d+\.\d+(?:\.\d+)?)\s*(?:[—-]\s*(.+))?$");
            if (h.Success && Version.TryParse(h.Groups[1].Value, out var v))
            {
                cur = new Section(new Version(v.Major, v.Minor, Math.Max(0, v.Build)), h.Groups[2].Value.Trim(), new());
                list.Add(cur);
            }
            else if (cur != null && line.StartsWith("- ")) cur.Items.Add(line[2..].Trim());
            else if (cur != null && line.StartsWith("  ") && cur.Items.Count > 0 && line.Trim().Length > 0) cur.Items[^1] += " " + line.Trim();
        }
        return list;
    }

    /// <summary>Sections after <paramref name="from"/> up to <paramref name="to"/>, newest first; the CHANGELOG at the new tag on GitHub, else what is bundled.</summary>
    public static async Task<List<Section>> BetweenAsync(Version from, Version to)
    {
        List<Section> all;
        try
        {
            using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(8) };
            http.DefaultRequestHeaders.UserAgent.ParseAdd("EnglishPlayer-update-check");
            all = Parse(await http.GetStringAsync($"https://raw.githubusercontent.com/{UpdateCheck.Owner}/{UpdateCheck.Repo}/v{to}/CHANGELOG.md"));
        }
        catch { all = Bundled; }
        return Between(all, from, to);
    }

    public static List<Section> Between(IEnumerable<Section> all, Version from, Version to) =>
        all.Where(s => s.Version > from && s.Version <= to).OrderByDescending(s => s.Version).ToList();

    /// <summary>Version headings with their bullets, for a dark panel.</summary>
    public static FrameworkElement Render(IEnumerable<Section> secs, double size = 13)
    {
        var sp = new StackPanel();
        bool first = true;
        foreach (var s in secs)
        {
            var head = new TextBlock { Margin = new Thickness(0, first ? 0 : 14, 0, 4), FontSize = size + 1, FontWeight = FontWeights.SemiBold, Foreground = (Brush)Application.Current.FindResource("Text") };
            head.Inlines.Add(new System.Windows.Documents.Run($"v{s.Version}"));
            if (s.Date.Length > 0) head.Inlines.Add(new System.Windows.Documents.Run("  " + s.Date) { FontSize = size - 1, FontWeight = FontWeights.Normal, Foreground = (Brush)Application.Current.FindResource("Dim") });
            sp.Children.Add(head);
            foreach (var it in s.Items)
            {
                var row = new DockPanel { Margin = new Thickness(2, 3, 0, 0) };
                var dot = new TextBlock { Text = "•", FontSize = size, Foreground = (Brush)Application.Current.FindResource("Acc"), Margin = new Thickness(0, 0, 8, 0) };
                DockPanel.SetDock(dot, Dock.Left);
                row.Children.Add(dot);
                row.Children.Add(new TextBlock { Text = it, FontSize = size, TextWrapping = TextWrapping.Wrap, Foreground = (Brush)Application.Current.FindResource("Text") });
                sp.Children.Add(row);
            }
            first = false;
        }
        if (sp.Children.Count == 0) sp.Children.Add(new TextBlock { Text = "바뀐 점을 불러오지 못했어요", FontSize = size, Foreground = (Brush)Application.Current.FindResource("Dim") });
        return sp;
    }
}
