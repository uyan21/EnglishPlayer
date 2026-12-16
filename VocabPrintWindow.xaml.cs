using System.Printing;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;

namespace EnglishPlayer;

/// <summary>단어장 인쇄: options on the left, a live A4 preview on the right, then the Windows print dialog (Microsoft Print to PDF makes a PDF).</summary>
public partial class VocabPrintWindow : Window
{
    static readonly int[] Maxes = [0, 20, 40, 60, 100, 200];
    readonly MainWindow _main;
    readonly List<VocabEntry> _all;
    readonly SheetOptions _o;
    bool _ready;
    public FixedDocument? Doc { get; private set; }
    public List<VocabEntry> Words { get; private set; } = new();

    public VocabPrintWindow(MainWindow main, List<VocabEntry> all)
    {
        InitializeComponent();
        _main = main; _all = all; _o = main.Settings.PrintSheet;
        foreach (var m in Maxes) MaxBox.Items.Add(new ComboBoxItem { Content = m == 0 ? "전체" : $"{m}개" });
        LearnedChk.IsChecked = _o.ExcludeLearned;
        PeriodBox.SelectedIndex = Math.Clamp(_o.Period, 0, 2);
        SortBox.SelectedIndex = Math.Clamp(_o.Sort, 0, 2);
        CopiedBox.SelectedIndex = Math.Clamp(_o.Copied, 0, 2);
        MaxBox.SelectedIndex = Math.Max(0, Array.IndexOf(Maxes, _o.Max));
        SizeBox.SelectedIndex = Math.Clamp(_o.Size, 0, 2);
        _ready = true;
        Loaded += (_, _) => Rebuild();
    }

    void Opt_Changed(object s, RoutedEventArgs e)
    {
        if (!_ready) return;
        _o.ExcludeLearned = LearnedChk.IsChecked == true;
        _o.Period = PeriodBox.SelectedIndex; _o.Sort = SortBox.SelectedIndex; _o.Copied = CopiedBox.SelectedIndex;
        _o.Max = Maxes[Math.Max(0, MaxBox.SelectedIndex)]; _o.Size = SizeBox.SelectedIndex;
        try { _main.Settings.Save(); } catch { }
        Rebuild();
    }

    void Rebuild()
    {
        if (!IsLoaded) return;
        Words = _o.Apply(_all).ToList();
        var note = _o.Period is >= 0 and < 2 ? SheetOptions.PeriodNames[_o.Period] + "  ·  " : "";
        Doc = VocabPrint.Build(Words, _o.Size, note);
        Viewer.Document = Doc;
        int per = VocabPrint.RowsPerPage(_o.Size) * 2;
        InfoText.Text = Words.Count == 0 ? "인쇄할 단어가 없어요" : $"단어 {Words.Count}개 · {Doc.Pages.Count}쪽 (한 쪽에 {per}개)";
        PrintBtn.IsEnabled = Words.Count > 0;
        Dispatcher.BeginInvoke(() => Viewer.FitToWidth(), System.Windows.Threading.DispatcherPriority.Loaded);
    }

    void Print_Click(object s, RoutedEventArgs e)
    {
        if (Doc == null || Words.Count == 0) return;
        var pd = new PrintDialog();
        try { pd.PrintTicket.PageMediaSize = new PageMediaSize(PageMediaSizeName.ISOA4); pd.PrintTicket.PageOrientation = PageOrientation.Portrait; } catch { }
        if (pd.ShowDialog() != true) return;
        try { pd.PrintDocument(Doc.DocumentPaginator, $"단어장 {DateTime.Now:yyyy-MM-dd}"); }
        catch (Exception ex) { MessageBox.Show(this, ex.Message, "단어장 인쇄", MessageBoxButton.OK, MessageBoxImage.Warning); }
    }

    void Close_Click(object s, RoutedEventArgs e) => Close();   // modeless: IsCancel would do nothing

    void Window_PreviewKeyDown(object s, KeyEventArgs e)
    {
        if (e.Key == Key.Escape) { Close(); e.Handled = true; }
        else if (e.Key == Key.P && Keyboard.Modifiers == ModifierKeys.Control) { Print_Click(this, e); e.Handled = true; }
    }
}
