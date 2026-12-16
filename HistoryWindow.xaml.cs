using System.ComponentModel;
using System.Windows;
using System.Windows.Input;

namespace EnglishPlayer;

/// <summary>A playlist queued with [전부 번역]: one row in the history list; its videos follow it when expanded.</summary>
public sealed class PlaylistRow : INotifyPropertyChanged
{
    public event PropertyChangedEventHandler? PropertyChanged;
    public required Playlist Pl { get; init; }
    public required List<HistoryEntry> Children { get; init; }
    public DateTime Last { get; init; }
    public bool Expanded { get; set; }
    public string Title => Pl.Title;
    public string Arrow => Expanded ? "▾" : "▸";
    public string Sub { get; private set; } = "";
    public string Badge { get; private set; } = "";
    public void Update()
    {
        int n = Children.Count, done = Children.Count(c => c.TransText == "번역 완료");
        int run = Children.Count(c => c.TransText.StartsWith("번역 중") || c.TransText.StartsWith("번역 대기") || c.TransText == "자막 받는 중");
        Sub = $"재생목록 · {n}개" + (Last != default ? $"  ·  {Last.ToLocalTime():yyyy-MM-dd HH:mm}" : "");
        Badge = $"번역 완료 {done}/{n}" + (run > 0 ? $" · 진행 {run}" : "");
        PropertyChanged?.Invoke(this, new(string.Empty));
    }
    public void Toggle() { Expanded = !Expanded; PropertyChanged?.Invoke(this, new(nameof(Arrow))); }
}

public partial class HistoryWindow : Window
{
    public HistoryEntry? Selected { get; private set; }
    readonly List<object> _top = new();
    readonly HashSet<string> _expanded = new();
    readonly Dictionary<string, string?> _disk = new();   // cache status, read once (files are only re-read after a job ends)
    readonly HashSet<string> _wasLive = new();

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

    string? Status(string id, bool noCaps)
    {
        if (TransJobs.LiveStatus(id) is { } live) { _wasLive.Add(id); return live; }
        if (_wasLive.Remove(id)) _disk.Remove(id);
        if (!_disk.TryGetValue(id, out var d)) d = _disk[id] = TransJobs.DiskStatus(id);
        return d ?? (noCaps ? "자막 없음" : null);
    }

    void UpdateStatuses()
    {
        foreach (var o in _top)
        {
            if (o is HistoryEntry e) { if (e.Kind == "youtube" && e.VideoId != null) e.TransText = Status(e.VideoId, false) ?? ""; }
            else if (o is PlaylistRow p)
            {
                for (int i = 0; i < p.Children.Count; i++) p.Children[i].TransText = Status(p.Children[i].VideoId!, p.Pl.Items[i].NoCaps) ?? "";
                p.Update();
            }
        }
    }

    void Refresh()
    {
        var jobs = TransJobs.Snapshot().Where(j => !j.Cts.IsCancellationRequested).ToList();
        JobsList.ItemsSource = jobs.Select(j => new JobRow(j.Title.Length > 0 ? j.Title : j.Id, j.Percent,
            $"{j.DoneChunks}/{j.State.Chunks.Count} ({j.Percent}%)")).ToList();
        JobsHead.Text = jobs.Count == 0 ? "" : $"번역 중 {jobs.Count} · {string.Join(", ", jobs.Select(j => j.EngineText).Distinct())} · 동시 {TransJobs.Running}/{TransJobs.MaxRunning}";
        JobsBox.Visibility = jobs.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        UpdateStatuses();
    }

    /// <summary>Plain videos sorted by last watched; videos of a queued playlist sit under one playlist row, in playlist order.</summary>
    void Reload()
    {
        var all = HistoryStore.Load();
        var byKey = all.GroupBy(e => e.Key).ToDictionary(g => g.Key, g => g.First());
        var pls = PlaylistStore.Load().Where(p => !p.IsLocal).ToList();   // 내 목록 lives in the library
        var owner = new Dictionary<string, string>();   // video id → playlist id (its tag if that playlist holds it, else the most recent one)
        foreach (var p in pls) foreach (var it in p.Items) owner.TryAdd(it.Id, p.Id);
        foreach (var e in all)
            if (e.VideoId != null && e.PlaylistId != null && pls.FirstOrDefault(p => p.Id == e.PlaylistId) is { } tp && tp.Items.Any(x => x.Id == e.VideoId))
                owner[e.VideoId] = e.PlaylistId;

        var top = new List<(DateTime when, object row)>();
        foreach (var e in all) if (e.VideoId == null || !owner.ContainsKey(e.VideoId)) top.Add((e.LastWatched, e));
        foreach (var p in pls)
        {
            var kids = new List<HistoryEntry>(); var items = new List<PlItem>();
            foreach (var it in p.Items)
            {
                if (owner.GetValueOrDefault(it.Id) != p.Id) continue;
                var e = byKey.GetValueOrDefault("yt:" + it.Id) ?? new HistoryEntry
                {
                    Key = "yt:" + it.Id, Kind = "youtube", VideoId = it.Id, Title = it.Title, Duration = it.Duration,
                    Source = "https://www.youtube.com/watch?v=" + it.Id,
                };
                e.IsChild = true; kids.Add(e); items.Add(it);
            }
            if (kids.Count == 0) continue;
            var last = kids.Select(k => k.LastWatched).Append(p.AddedAt).Max();
            var row = new PlaylistRow { Pl = new Playlist { Id = p.Id, Title = p.Title, AddedAt = p.AddedAt, Items = items }, Children = kids, Last = last, Expanded = _expanded.Contains(p.Id) };
            top.Add((last, row));
        }
        _top.Clear();
        _top.AddRange(top.OrderByDescending(x => x.when).Select(x => x.row));
        UpdateStatuses();
        Rebuild();
        int videos = _top.Sum(o => o is PlaylistRow p ? p.Children.Count : 1);
        Header.Text = _top.Count == 0 ? "아직 본 영상이 없어요." : $"최근 본 순서 · {videos}개 · 두 번 누르면 이어서 재생";
        if (List.Items.Count > 0) List.SelectedIndex = 0;
    }

    /// <summary>Flat list for the (virtualized) ListBox: each expanded playlist row is followed by its videos.</summary>
    void Rebuild()
    {
        var flat = new List<object>();
        foreach (var o in _top)
        {
            flat.Add(o);
            if (o is PlaylistRow { Expanded: true } p) flat.AddRange(p.Children);
        }
        List.ItemsSource = flat;
    }

    void Toggle(PlaylistRow p)
    {
        p.Toggle();
        if (p.Expanded) _expanded.Add(p.Pl.Id); else _expanded.Remove(p.Pl.Id);
        Rebuild();
        List.SelectedItem = p;
        List.ScrollIntoView(p);
    }

    void Open()
    {
        if (List.SelectedItem is PlaylistRow p) { Toggle(p); return; }
        if (List.SelectedItem is HistoryEntry e) { Selected = e; DialogResult = true; }
    }

    void Delete()
    {
        int i = List.SelectedIndex;
        if (List.SelectedItem is PlaylistRow p)
        {
            // the whole group: its history rows and the grouping (translations stay in the cache)
            HistoryStore.DeleteMany(p.Children.Select(c => c.Key));
            PlaylistStore.Remove(p.Pl.Id);
        }
        else if (List.SelectedItem is HistoryEntry e) HistoryStore.Delete(e.Key);
        else return;
        Reload();
        if (List.Items.Count > 0) List.SelectedIndex = Math.Min(Math.Max(i, 0), List.Items.Count - 1);
    }

    void Open_Click(object s, RoutedEventArgs e) => Open();
    void Delete_Click(object s, RoutedEventArgs e) => Delete();
    void List_MouseDoubleClick(object s, MouseButtonEventArgs e) => Open();
    void Window_PreviewKeyDown(object s, KeyEventArgs e)
    {
        if (e.Key == Key.Enter) { Open(); e.Handled = true; }
        else if (e.Key == Key.Delete) { Delete(); e.Handled = true; }
        else if (List.SelectedItem is PlaylistRow p && (e.Key == Key.Right && !p.Expanded || e.Key == Key.Left && p.Expanded)) { Toggle(p); e.Handled = true; }
    }
}
