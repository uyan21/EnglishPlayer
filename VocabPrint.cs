using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media;

namespace EnglishPlayer;

/// <summary>
/// 단어장 print sheet: A4 portrait, four equal columns 단어 | 뜻 | 단어 | 뜻 split by dashed fold lines over faint notebook rules.
/// Filled column-wise per pair: the left pair top to bottom first, then the right pair, so folding a strip hides its meanings.
/// </summary>
public static class VocabPrint
{
    public const double PageW = 793.7, PageH = 1122.5;   // A4 at 96 DIP per inch
    const double Mx = 44, Top = 40, HeadH = 26, Bottom = 44;
    static readonly FontFamily Font = new("Malgun Gothic");
    static readonly Brush Ink = Brushes.Black, Soft = Frozen(0x55), Rule = Frozen(0xC4), Fold = Frozen(0x80);

    static Brush Frozen(byte g) { var b = new SolidColorBrush(Color.FromRgb(g, g, g)); b.Freeze(); return b; }

    /// <summary>Font size in DIP: 작게 9.5 pt, 보통 11 pt, 크게 13 pt.</summary>
    static double Pt(int size) => (size switch { 0 => 9.5, 2 => 13, _ => 11 }) * 96 / 72;

    public static int RowsPerPage(int size) => (int)((PageH - Top - HeadH - Bottom) / RowH(size));
    static double RowH(int size) => Math.Ceiling(Pt(size) * 1.36 * 2 + 10);

    public static FixedDocument Build(IReadOnlyList<VocabEntry> words, int size, string note)
    {
        var doc = new FixedDocument();
        doc.DocumentPaginator.PageSize = new Size(PageW, PageH);
        int rows = RowsPerPage(size), perPage = rows * 2;
        int pages = Math.Max(1, (words.Count + perPage - 1) / perPage);
        for (int p = 0; p < pages; p++)
        {
            var page = Page(words.Skip(p * perPage).Take(perPage).ToList(), rows, size, p + 1, pages, words.Count, note);
            var pc = new PageContent();
            ((System.Windows.Markup.IAddChild)pc).AddChild(page);
            doc.Pages.Add(pc);
        }
        return doc;
    }

    public static FixedPage Page(IReadOnlyList<VocabEntry> words, int rows, int size, int no, int pages, int total, string note)
    {
        var page = new FixedPage { Width = PageW, Height = PageH, Background = Brushes.White };
        double fs = Pt(size), rowH = RowH(size), w = PageW - 2 * Mx, colW = w / 4, y0 = Top + HeadH;
        double small = Math.Round(fs * 0.78, 1);

        // header: date · 기간 · 단어 n개 | 단어 뜻 단어 뜻 labels sit on the first rule
        Add(page, Text($"{DateTime.Now:yyyy-MM-dd}  ·  {note}단어 {total}개", small, Soft), Mx, Top, w, HeadH);
        Add(page, Text($"{no} / {pages}", small, Soft, TextAlignment.Right), Mx, Top, w, HeadH);
        page.Children.Add(Line(Mx, y0, Mx + w, y0, Soft, 0.8));

        // faint notebook rules on every row, dashed fold lines between the columns
        for (int r = 1; r <= rows; r++) page.Children.Add(Line(Mx, y0 + r * rowH, Mx + w, y0 + r * rowH, Rule, 0.5));
        double yEnd = y0 + rows * rowH;
        for (int c = 1; c < 4; c++)
        {
            var l = Line(Mx + c * colW, y0 - 6, Mx + c * colW, yEnd + 6, Fold, c == 2 ? 0.9 : 0.7);
            l.StrokeDashArray = new DoubleCollection { 5, 4 };
            page.Children.Add(l);
        }

        for (int i = 0; i < words.Count; i++)
        {
            int pair = i / rows, r = i % rows;
            double x = Mx + pair * 2 * colW, y = y0 + r * rowH;
            var v = words[i];
            var word = new StackPanel();
            var wt = Text(v.Word, fs, Ink); wt.FontWeight = FontWeights.Bold; wt.TextWrapping = TextWrapping.Wrap;
            wt.MaxHeight = Math.Ceiling(fs * 1.36) * (v.Phonetic.Length > 0 ? 1 : 2) + 1; wt.LineHeight = Math.Ceiling(fs * 1.36); wt.LineStackingStrategy = LineStackingStrategy.BlockLineHeight;
            word.Children.Add(wt);
            if (v.Phonetic.Length > 0) { var ph = Text(v.Phonetic, small, Soft); ph.FontFamily = new FontFamily("Segoe UI, Malgun Gothic"); ph.Margin = new Thickness(0, 1, 0, 0); word.Children.Add(ph); }
            Add(page, word, x + 6, y + 5, colW - 12, rowH - 8);

            var mt = Text(FitMeaning(v.ShortMeaning, fs, colW - 12), fs, Ink); mt.TextWrapping = TextWrapping.Wrap;
            mt.LineHeight = Math.Ceiling(fs * 1.36); mt.LineStackingStrategy = LineStackingStrategy.BlockLineHeight; mt.MaxHeight = mt.LineHeight * 2 + 1;
            Add(page, mt, x + colW + 6, y + 5, colW - 12, rowH - 8);
        }

        page.Measure(new Size(PageW, PageH)); page.Arrange(new Rect(0, 0, PageW, PageH)); page.UpdateLayout();
        return page;
    }

    /// <summary>Drop trailing senses ("a, b, c" → "a, b") until the meaning fits two lines, so the sheet shows whole senses, not a cut one.</summary>
    static string FitMeaning(string m, double fs, double w)
    {
        var parts = m.Split(", ").ToList();
        while (parts.Count > 1)
        {
            var t = new TextBlock { Text = string.Join(", ", parts), FontFamily = Font, FontSize = fs, TextWrapping = TextWrapping.Wrap, LineHeight = Math.Ceiling(fs * 1.36), LineStackingStrategy = LineStackingStrategy.BlockLineHeight };
            t.Measure(new Size(w, double.PositiveInfinity));
            if (t.DesiredSize.Height <= t.LineHeight * 2 + 1) break;
            parts.RemoveAt(parts.Count - 1);
        }
        return string.Join(", ", parts);
    }

    static TextBlock Text(string s, double size, Brush fg, TextAlignment a = TextAlignment.Left) =>
        new() { Text = s, FontFamily = Font, FontSize = size, Foreground = fg, TextAlignment = a, TextTrimming = TextTrimming.CharacterEllipsis };

    static void Add(FixedPage page, FrameworkElement el, double x, double y, double w, double h)
    {
        el.Width = w; el.MaxHeight = Math.Min(el.MaxHeight, h);
        FixedPage.SetLeft(el, x); FixedPage.SetTop(el, y);
        if (el is StackPanel) el.ClipToBounds = true;
        page.Children.Add(el);
    }

    static System.Windows.Shapes.Line Line(double x1, double y1, double x2, double y2, Brush b, double t) =>
        new() { X1 = x1, Y1 = y1, X2 = x2, Y2 = y2, Stroke = b, StrokeThickness = t, SnapsToDevicePixels = true };
}
