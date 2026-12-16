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
    }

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
        var sel = List.SelectedItem;
        var items = Visible().ToList();
        List.ItemsSource = items;
        if (sel != null && items.Contains(sel)) List.SelectedItem = sel;
        CountText.Text = $"{_all.Count}개" + (_all.Count(v => v.Learned) is int n and > 0 ? $" · 외움 {n}" : "");
    }

    void Filter_Changed(object s, RoutedEventArgs e) => Refresh();

    void Learned_Click(object s, RoutedEventArgs e)
    {
        if (s is not CheckBox { DataContext: VocabEntry v } cb) return;
        v.Learned = cb.IsChecked == true;
        VocabStore.SetLearned(v.Word, v.Learned);
        if (HideLearned.IsChecked == true) Refresh(); else CountText.Text = $"{_all.Count}개" + (_all.Count(x => x.Learned) is int n and > 0 ? $" · 외움 {n}" : "");
    }

    void Delete()
    {
        if (List.SelectedItem is not VocabEntry v) return;
        int i = List.SelectedIndex;
        VocabStore.Remove(v.Word);
        _all.Remove(v);
        Refresh();
        if (List.Items.Count > 0) { List.SelectedIndex = Math.Min(i, List.Items.Count - 1); (List.ItemContainerGenerator.ContainerFromIndex(List.SelectedIndex) as ListBoxItem)?.Focus(); }
    }
    // modeless window: IsCancel only closes dialogs shown with ShowDialog
    void Close_Click(object s, RoutedEventArgs e) => Close();
    void Delete_Click(object s, RoutedEventArgs e) => Delete();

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
    void List_MouseDoubleClick(object s, MouseButtonEventArgs e) { if (e.OriginalSource is not CheckBox) OpenSelected(); }

    void Window_PreviewKeyDown(object s, KeyEventArgs e)
    {
        if (e.Key == Key.Escape) { if (SearchBox.IsKeyboardFocusWithin && SearchBox.Text.Length > 0) SearchBox.Clear(); else Close(); e.Handled = true; }
        else if (Keyboard.FocusedElement is TextBox) { if (e.Key == Key.Down && List.Items.Count > 0) { List.SelectedIndex = 0; (List.ItemContainerGenerator.ContainerFromIndex(0) as ListBoxItem)?.Focus(); e.Handled = true; } }
        else if (e.Key == Key.Delete) { Delete(); e.Handled = true; }
        else if (e.Key == Key.Enter) { OpenSelected(); e.Handled = true; }
    }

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
