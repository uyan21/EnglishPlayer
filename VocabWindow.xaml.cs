using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;

namespace EnglishPlayer;

/// <summary>단어장: looked-up words, newest or most looked-up first; Enter / double-click opens the line it came from.</summary>
public partial class VocabWindow : Window
{
    readonly MainWindow _main;
    List<VocabEntry> _all = VocabStore.Load();

    public VocabWindow(MainWindow main)
    {
        InitializeComponent();
        _main = main;
        Loaded += (_, _) => { Refresh(); SearchBox.Focus(); };
        VocabStore.Added += OnAdded;   // a word looked up while the 단어장 is open shows up
        Closed += (_, _) => VocabStore.Added -= OnAdded;
    }

    void OnAdded() => Dispatcher.BeginInvoke(() => { _all = VocabStore.Load(); Refresh(); });

    IEnumerable<VocabEntry> Visible()
    {
        var q = SearchBox.Text.Trim();
        IEnumerable<VocabEntry> l = _all;
        if (q.Length > 0) l = l.Where(v => v.Word.Contains(q, StringComparison.OrdinalIgnoreCase) || v.Meaning.Contains(q, StringComparison.OrdinalIgnoreCase)
                                           || (v.Ctx?.En.Contains(q, StringComparison.OrdinalIgnoreCase) ?? false));
        if (HideLearned.IsChecked == true) l = l.Where(v => !v.Learned);
        return SortBox.SelectedIndex switch
        {
            1 => l.OrderByDescending(v => v.Count).ThenByDescending(v => v.Last),
            2 => l.OrderBy(v => v.Rank).ThenByDescending(v => v.Last),
            _ => l.OrderByDescending(v => v.Last),
        };
    }

    void Refresh()
    {
        if (!IsLoaded) return;
        var sel = List.SelectedItems.Cast<VocabEntry>().Select(v => v.Word).ToHashSet();
        var items = Visible().ToList();
        List.ItemsSource = items;
        foreach (var v in items) if (sel.Contains(v.Word)) List.SelectedItems.Add(v);
        ShowCount();
    }

    void ShowCount(string? note = null)
    {
        int n = List.SelectedItems.Count;
        CountText.Text = (note != null ? note + " · " : "") + $"{_all.Count}개" + (_all.Count(v => v.Learned) is int l and > 0 ? $" · 외움 {l}" : "") + (n > 1 ? $" · {n}개 선택" : "");
    }

    void Filter_Changed(object s, RoutedEventArgs e) => Refresh();

    void Learned_Click(object s, RoutedEventArgs e)
    {
        if (s is not System.Windows.Controls.Primitives.ToggleButton { DataContext: VocabEntry v } tb) return;
        v.Learned = tb.IsChecked == true;
        VocabStore.SetLearned(v.Word, v.Learned);
        if (HideLearned.IsChecked == true) Refresh(); else ShowCount();
    }

    List<VocabEntry> _undo = new();
    void Delete() => Delete(List.SelectedItems.Cast<VocabEntry>().ToList());
    void Delete(List<VocabEntry> del)
    {
        if (del.Count == 0) return;
        int i = Math.Max(0, del.Select(v => List.Items.IndexOf(v)).Where(x => x >= 0).DefaultIfEmpty(0).Min());
        var words = del.Select(v => v.Word).ToHashSet();
        VocabStore.RemoveMany(words);
        _all.RemoveAll(x => words.Contains(x.Word));
        _undo = del;
        List.SelectedItems.Clear();
        Refresh();
        if (List.Items.Count > 0) { List.SelectedIndex = Math.Min(i, List.Items.Count - 1); FocusRow(); }
        BUndo.Visibility = Visibility.Visible;
        ShowCount(del.Count == 1 ? $"'{del[0].Word}' 삭제" : $"{del.Count}개 삭제");
    }
    void Undo()
    {
        if (_undo.Count == 0) return;
        VocabStore.Restore(_undo);
        foreach (var v in _undo) if (!_all.Any(x => x.Word == v.Word)) _all.Add(v);
        var back = _undo; _undo = new();
        BUndo.Visibility = Visibility.Collapsed;
        Refresh();
        List.SelectedItems.Clear();
        foreach (var v in back) if (List.Items.Contains(v)) List.SelectedItems.Add(v);
        if (List.SelectedItem != null) List.ScrollIntoView(List.SelectedItem);
        ShowCount(back.Count == 1 ? $"'{back[0].Word}' 되살림" : $"{back.Count}개 되살림");
    }
    void Undo_Click(object s, RoutedEventArgs e) => Undo();
    // modeless window: IsCancel only closes dialogs shown with ShowDialog
    void Close_Click(object s, RoutedEventArgs e) => Close();
    void Delete_Click(object s, RoutedEventArgs e) => Delete();
    void RowDelete_Click(object s, RoutedEventArgs e) { if (s is FrameworkElement { DataContext: VocabEntry v }) Delete([v]); }
    void List_SelectionChanged(object s, SelectionChangedEventArgs e) { BDelete.IsEnabled = List.SelectedItems.Count > 0; ShowCount(); }

    /// <summary>A plain click anywhere on a row selects just that row, also on the 외움 chip, the delete button or a scene
    /// (those keep their own action). Ctrl / Shift clicks are the list's own multi-select; on the chip, Ctrl adds the row.</summary>
    void Row_PreviewMouseDown(object s, MouseButtonEventArgs e)
    {
        if (s is not ListBoxItem item) return;
        bool onButton = e.OriginalSource is DependencyObject d && FindUp<System.Windows.Controls.Primitives.ButtonBase>(d) != null;
        var mods = Keyboard.Modifiers;
        if (mods == ModifierKeys.None) { if (!(item.IsSelected && List.SelectedItems.Count == 1)) { List.SelectedItems.Clear(); item.IsSelected = true; } }
        else if (onButton && mods.HasFlag(ModifierKeys.Control)) item.IsSelected = true;
        if (!onButton) item.Focus();
    }
    static T? FindUp<T>(DependencyObject? d) where T : DependencyObject
    {
        for (; d != null; d = d is System.Windows.Media.Visual ? System.Windows.Media.VisualTreeHelper.GetParent(d) : LogicalTreeHelper.GetParent(d))
            if (d is T t) return t;
        return null;
    }
    void FocusRow() { List.UpdateLayout(); (List.ItemContainerGenerator.ContainerFromIndex(List.SelectedIndex) as ListBoxItem)?.Focus(); }

    void OpenSelected()
    {
        if (List.SelectedItem is not VocabEntry { Ctx: { } c }) return;
        if (_main.OpenContext(c)) Close();
    }
    void Ctx_Click(object s, MouseButtonEventArgs e)
    {
        if (s is not FrameworkElement { DataContext: VocabCtxRow r }) return;
        e.Handled = true;
        if (_main.OpenContext(r.C)) Close();
    }
    void List_MouseDoubleClick(object s, MouseButtonEventArgs e) { if (e.OriginalSource is DependencyObject d && FindUp<System.Windows.Controls.Primitives.ButtonBase>(d) == null && FindUp<ListBoxItem>(d) != null) OpenSelected(); }

    void Window_PreviewKeyDown(object s, KeyEventArgs e)
    {
        if (e.Key == Key.Escape) { if (SearchBox.IsKeyboardFocusWithin && SearchBox.Text.Length > 0) SearchBox.Clear(); else Close(); e.Handled = true; }
        else if (Keyboard.FocusedElement is TextBox tb)
        {
            if (e.Key == Key.Down && List.Items.Count > 0) { if (List.SelectedIndex < 0) List.SelectedIndex = 0; FocusRow(); e.Handled = true; }
            else if (e.Key == Key.Delete && tb.Text.Length == 0 && List.SelectedItem != null) { Delete(); e.Handled = true; }   // empty search box: Del still deletes the row
        }
        else if (e.Key == Key.Delete) { Delete(); e.Handled = true; }
        else if (e.Key == Key.Z && Keyboard.Modifiers == ModifierKeys.Control) { Undo(); e.Handled = true; }
        else if (e.Key == Key.Enter) { OpenSelected(); e.Handled = true; }
    }

    void Copy_Click(object s, RoutedEventArgs e) => ShowCopy();
    public CopyWindow ShowCopy() { var w = new CopyWindow(_main, _all) { Owner = this }; w.Show(); return w; }
    void Print_Click(object s, RoutedEventArgs e) => ShowPrint();
    public VocabPrintWindow ShowPrint() { var w = new VocabPrintWindow(_main, _all) { Owner = this }; w.Show(); return w; }

    void Export_Click(object s, RoutedEventArgs e)
    {
        var dlg = new Microsoft.Win32.SaveFileDialog { Filter = "CSV (*.csv)|*.csv", FileName = $"단어장_{DateTime.Now:yyyyMMdd}.csv" };
        if (dlg.ShowDialog(this) != true) return;
        Export(dlg.FileName);
    }
    public void Export(string path)
    {
        try { VocabStore.ExportCsv(path, Visible()); CountText.Text = $"{Visible().Count()}개 내보냄"; }
        catch (Exception ex) { MessageBox.Show(this, ex.Message, "단어장", MessageBoxButton.OK, MessageBoxImage.Warning); }
    }
}
