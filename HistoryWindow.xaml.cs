using System.Windows;
using System.Windows.Input;

namespace EnglishPlayer;

public partial class HistoryWindow : Window
{
    public HistoryEntry? Selected { get; private set; }

    public HistoryWindow()
    {
        InitializeComponent();
        Reload();
    }

    void Reload()
    {
        var all = HistoryStore.Load().OrderByDescending(e => e.LastWatched).ToList();
        List.ItemsSource = all;
        Header.Text = all.Count == 0 ? "아직 본 영상이 없어요." : $"최근 본 순서 · {all.Count}개 · 두 번 누르면 이어서 재생";
        if (all.Count > 0) List.SelectedIndex = 0;
    }

    void Open()
    {
        if (List.SelectedItem is HistoryEntry e) { Selected = e; DialogResult = true; }
    }

    void Delete()
    {
        if (List.SelectedItem is not HistoryEntry e) return;
        int i = List.SelectedIndex;
        HistoryStore.Delete(e.Key);
        Reload();
        if (List.Items.Count > 0) List.SelectedIndex = Math.Min(i, List.Items.Count - 1);
    }

    void Open_Click(object s, RoutedEventArgs e) => Open();
    void Delete_Click(object s, RoutedEventArgs e) => Delete();
    void List_MouseDoubleClick(object s, MouseButtonEventArgs e) => Open();
    void Window_PreviewKeyDown(object s, KeyEventArgs e)
    {
        if (e.Key == Key.Enter) { Open(); e.Handled = true; }
        else if (e.Key == Key.Delete) { Delete(); e.Handled = true; }
    }
}
