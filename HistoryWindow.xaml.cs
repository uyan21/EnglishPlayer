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
        // live translation progress per entry
        var t = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromSeconds(2) };
        bool hadJobs = false;
        t.Tick += (_, _) => { bool jobs = TransJobs.CountOther(null) > 0; if (!jobs && !hadJobs) return; hadJobs = jobs; var key = (List.SelectedItem as HistoryEntry)?.Key; Reload(key); };
        Loaded += (_, _) => t.Start();
        Closed += (_, _) => t.Stop();
    }

    void Reload(string? keepKey = null)
    {
        var all = HistoryStore.Load().OrderByDescending(e => e.LastWatched).ToList();
        foreach (var e in all) if (e.Kind == "youtube" && e.VideoId != null) e.TransText = TransJobs.StatusFor(e.VideoId) ?? "";
        List.ItemsSource = all;
        if (keepKey != null) { var i = all.FindIndex(e => e.Key == keepKey); if (i >= 0) { List.SelectedIndex = i; return; } }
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
