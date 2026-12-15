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
        // live translation progress: jobs panel + per-entry badge, refreshed every second
        var t = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        t.Tick += (_, _) => Refresh();
        Loaded += (_, _) => { Refresh(); t.Start(); };
        Closed += (_, _) => t.Stop();
    }

    public sealed record JobRow(string Title, int Percent, string Text);

    void Refresh()
    {
        var jobs = TransJobs.Snapshot().Where(j => !j.Cts.IsCancellationRequested).ToList();
        JobsList.ItemsSource = jobs.Select(j => new JobRow(j.Title.Length > 0 ? j.Title : j.Id, j.Percent,
            $"{j.DoneChunks}/{j.State.Chunks.Count} ({j.Percent}%)")).ToList();
        JobsHead.Text = jobs.Count == 0 ? "" : $"번역 중 {jobs.Count} · {string.Join(", ", jobs.Select(j => j.EngineText).Distinct())} · 동시 {TransJobs.Running}/{TransJobs.MaxRunning}";
        JobsBox.Visibility = jobs.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        if (List.ItemsSource is IEnumerable<HistoryEntry> es)
            foreach (var e in es) if (e.Kind == "youtube" && e.VideoId != null) e.TransText = TransJobs.StatusFor(e.VideoId) ?? "";
    }

    void Reload(string? keepKey = null)
    {
        var all = HistoryStore.Load().OrderByDescending(e => e.LastWatched).ToList();
        foreach (var e in all) if (e.Kind == "youtube" && e.VideoId != null) e.TransText = TransJobs.StatusFor(e.VideoId) ?? "";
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
