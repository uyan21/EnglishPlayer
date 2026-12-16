using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media;

namespace EnglishPlayer;

/// <summary>Words of an English subtitle TextBlock: which word is under the mouse, and a rounded highlight
/// drawn behind words (the TextBlock's Background, so it sits under the text and goes away with Clear).</summary>
public static class WordPick
{
    static readonly Regex WordRx = new(@"[\p{L}\p{N}][\p{L}\p{N}'’\-]*", RegexOptions.Compiled);
    static readonly Brush Hl = Freeze(new SolidColorBrush(Color.FromArgb(0x70, 0, 0, 0)));
    static T Freeze<T>(T f) where T : Freezable { f.Freeze(); return f; }

    public static List<(int a, int b)> Words(string text) =>
        WordRx.Matches(text).Select(m => (m.Index, m.Index + m.Value.TrimEnd('\'', '’', '-').Length)).ToList();

    /// <summary>Index of the word under p; with nearest, the closest word even off the text (for dragging).</summary>
    public static int IndexAt(TextBlock tb, Point p, bool nearest)
    {
        var words = Words(tb.Text);
        if (words.Count == 0) return -1;
        var pos = tb.GetPositionFromPoint(p, nearest);
        if (pos == null) return -1;
        int ci = pos.GetTextInRun(LogicalDirection.Backward).Length;
        for (int k = 0; k < words.Count; k++)
            if (words[k].a <= ci && ci <= words[k].b) return k;
        if (!nearest) return -1;
        int best = 0, dist = int.MaxValue;
        for (int k = 0; k < words.Count; k++)
        {
            int d = ci < words[k].a ? words[k].a - ci : ci - words[k].b;
            if (d < dist) { dist = d; best = k; }
        }
        return best;
    }

    /// <summary>Words i..j as dictionary text: single spaces, lower-case except "I"; one word drops a trailing 's.</summary>
    public static string? Text(TextBlock tb, int i, int j)
    {
        var words = Words(tb.Text);
        if (i < 0 || j >= words.Count || i > j) return null;
        var list = new List<string>();
        for (int k = i; k <= j; k++)
        {
            var w = tb.Text[words[k].a..words[k].b].Replace('’', '\'').Trim('\'', '-');
            if (w.Length == 0) continue;
            list.Add(w == "I" || w.StartsWith("I'") ? w : w.ToLowerInvariant());
        }
        if (list.Count == 1 && list[0].EndsWith("'s")) list[0] = list[0][..^2];
        if (!list.Any(w => w.Any(char.IsLetter))) return null;
        return string.Join(" ", list);
    }

    static TextPointer? At(TextBlock tb, int ci) =>
        tb.ContentStart.GetInsertionPosition(LogicalDirection.Forward)?.GetPositionAtOffset(ci, LogicalDirection.Forward);

    /// <summary>Highlight words i..j (one rounded box per line).</summary>
    public static void Show(TextBlock tb, int i, int j)
    {
        var words = Words(tb.Text);
        double w = tb.ActualWidth, h = tb.ActualHeight;
        if (i < 0 || j >= words.Count || w <= 0 || h <= 0) { Clear(tb); return; }
        var rects = new List<Rect>();
        for (int k = i; k <= j; k++)
        {
            var pa = At(tb, words[k].a); var pb = At(tb, words[k].b);
            if (pa == null || pb == null) continue;
            var ra = pa.GetCharacterRect(LogicalDirection.Forward); var rb = pb.GetCharacterRect(LogicalDirection.Backward);
            var r = Math.Abs(ra.Top - rb.Top) < 1 ? new Rect(new Point(ra.Left, ra.Top), new Point(rb.Right, ra.Bottom)) : new Rect(ra.Left, ra.Top, Math.Max(1, w - ra.Left), ra.Height);
            if (rects.Count > 0 && Math.Abs(rects[^1].Top - r.Top) < 1) rects[^1] = Rect.Union(rects[^1], r);   // same line: one box
            else rects.Add(r);
        }
        var g = new DrawingGroup();
        using (var dc = g.Open())
        {
            dc.DrawRectangle(Brushes.Transparent, null, new Rect(0, 0, w, h));
            foreach (var r in rects) dc.DrawRoundedRectangle(Hl, null, new Rect(r.Left - 3, r.Top - 1, r.Width + 6, r.Height + 2), 3, 3);
        }
        tb.Background = new DrawingBrush(g)
        {
            Stretch = Stretch.None, AlignmentX = AlignmentX.Left, AlignmentY = AlignmentY.Top,
            ViewboxUnits = BrushMappingMode.Absolute, Viewbox = new Rect(0, 0, w, h),
            ViewportUnits = BrushMappingMode.Absolute, Viewport = new Rect(0, 0, w, h),
        };
    }

    public static void Clear(TextBlock? tb) { if (tb != null && tb.Background != null) tb.Background = null; }
}
