using System.Collections.ObjectModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;

namespace EnglishPlayer;

/// <summary>옮겨 적기: words not yet copied into the notebook, big type; 적음 takes a word off the list (되돌리기 puts it back).</summary>
public partial class CopyWindow : Window
{
    readonly MainWindow _main;
    readonly List<VocabEntry> _all;
    readonly SheetOptions _o;
    readonly ObservableCollection<VocabEntry> _items = new();
    readonly Stack<(VocabEntry V, int Index)> _undo = new();
    bool _ready;

    public CopyWindow(MainWindow main, List<VocabEntry> all)
    {
        InitializeComponent();
        _main = main; _all = all; _o = main.Settings.CopySheet;
        _o.Copied = 1;
        PeriodBox.SelectedIndex = Math.Clamp(_o.Period, 0, 2);
        SortBox.SelectedIndex = Math.Clamp(_o.Sort, 0, 2);
        LearnedChk.IsChecked = _o.ExcludeLearned;
        ExampleChk.IsChecked = _o.Example;
        List.ItemsSource = _items;
        _ready = true;
        Loaded += (_, _) => Refresh();
    }

    void Opt_Changed(object s, RoutedEventArgs e)
    {
        if (!_ready) return;
        _o.Period = PeriodBox.SelectedIndex; _o.Sort = SortBox.SelectedIndex;
        _o.ExcludeLearned = LearnedChk.IsChecked == true; _o.Example = ExampleChk.IsChecked == true;
        try { _main.Settings.Save(); } catch { }
        Refresh();
    }

    void Refresh()
    {
        if (!IsLoaded) return;
        List.Tag = _o.Example;
        _items.Clear();
        foreach (var v in _o.Apply(_all)) _items.Add(v);
        ShowCount();
    }

    void ShowCount()
    {
        int today = _all.Count(v => v.CopiedAt is { } t && t.ToLocalTime() >= DateTime.Today);
        CountText.Text = $"남은 단어 {_items.Count}개" + (today > 0 ? $" · 오늘 적은 단어 {today}개" : "");
        EmptyText.Visibility = _items.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        UndoBtn.IsEnabled = _undo.Count > 0;
        UndoBtn.Content = _undo.Count > 0 ? $"되돌리기 ({_undo.Peek().V.Word})" : "되돌리기";
    }

    void Copied_Click(object s, RoutedEventArgs e)
    {
        if (s is not CheckBox { DataContext: VocabEntry v } cb) return;
        cb.IsChecked = false;   // the row goes away; a recycled container must not keep the tick
        MarkCopied(v);
    }

    public void MarkCopied(VocabEntry v)
    {
        int i = _items.IndexOf(v);
        if (i < 0) return;
        v.CopiedAt = DateTime.UtcNow;
        VocabStore.SetCopied(v.Word, v.CopiedAt);
        _items.RemoveAt(i);
        _undo.Push((v, i));
        ShowCount();
    }

    public void Undo()
    {
        if (_undo.Count == 0) return;
        var (v, i) = _undo.Pop();
        v.CopiedAt = null;
        VocabStore.SetCopied(v.Word, null);
        if (!_items.Contains(v)) _items.Insert(Math.Min(i, _items.Count), v);
        List.SelectedItem = v; List.ScrollIntoView(v);
        ShowCount();
    }
    void Undo_Click(object s, RoutedEventArgs e) => Undo();

    void Close_Click(object s, RoutedEventArgs e) => Close();   // modeless: IsCancel would do nothing

    void Window_PreviewKeyDown(object s, KeyEventArgs e)
    {
        if (e.Key == Key.Escape) { Close(); e.Handled = true; }
        else if (e.Key == Key.Z && Keyboard.Modifiers == ModifierKeys.Control) { Undo(); e.Handled = true; }
    }
}
