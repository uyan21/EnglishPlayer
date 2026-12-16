using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;

namespace EnglishPlayer;

/// <summary>Row view-model: reads a BgEntry once a second and notifies the bindings.</summary>
public sealed class BgRow : INotifyPropertyChanged
{
    public BgEntry Entry { get; }
    public BgRow(BgEntry e) { Entry = e; Update(); }
    public event PropertyChangedEventHandler? PropertyChanged;

    public string Title { get; private set; } = "";
    public string Engine { get; private set; } = "";
    public int Percent { get; private set; }
    public string Count { get; private set; } = "";
    public string Status { get; private set; } = "";
    public Brush StatusBrush { get; private set; } = Brushes.Gray;
    public bool CanCancel { get; private set; }
    public bool CanRetranslate { get; private set; }

    static readonly Brush Dim = (Brush)new BrushConverter().ConvertFrom("#8B8F98")!;
    static readonly Brush Blue = (Brush)new BrushConverter().ConvertFrom("#5AA9E6")!;
    static readonly Brush Green = (Brush)new BrushConverter().ConvertFrom("#7BC47F")!;
    static readonly Brush Red = (Brush)new BrushConverter().ConvertFrom("#E07A6F")!;
    static readonly Brush Amber = (Brush)new BrushConverter().ConvertFrom("#E0A84F")!;

    public void Update()
    {
        var e = Entry; var j = e.Job;
        Title = e.Title.Length > 0 ? e.Title : e.Id;
        Engine = e.Engine;
        int done = j?.DoneChunks ?? e.Done, total = j?.State.Chunks.Count ?? e.Total;
        Percent = total > 0 ? done * 100 / total : 0;
        Count = total > 0 ? $"{done}/{total}" : "";
        if (e.Queued)
        {
            int s = (int)(TransJobs.BulkPauseUntil - DateTime.UtcNow).TotalSeconds;
            Status = s > 0 ? $"대기 · 429 {s / 60}:{s % 60:00}" : "대기"; StatusBrush = s > 0 ? Amber : Dim;
        }
        else if (e.Fetch.Length > 0) { Status = e.Fetch; StatusBrush = Dim; }
        else if (j != null)
        {
            if (j.Aborted) { Status = "오류: " + j.Status; StatusBrush = Red; }
            else if (TransJobs.IsPaused(j.Backend)) { int s = TransJobs.PausedSeconds(j.Backend); Status = $"한도 대기 {s / 60}:{s % 60:00}"; StatusBrush = Amber; }
            else if (j.InFlight.Count > 0) { Status = j.State.FailedCount > 0 ? $"번역 중 · 실패 {j.State.FailedCount}" : "번역 중"; StatusBrush = Blue; }
            else { Status = "대기"; StatusBrush = Dim; }
        }
        else { Status = e.Final; StatusBrush = e.Final == "완료" ? Green : e.IsFailed ? Red : Dim; }
        CanCancel = j != null || e.Fetch.Length > 0 || e.Queued;
        CanRetranslate = e.Fetch.Length == 0 && (j != null || e.Total > 0);
        var sig = (Title, Engine, Percent, Count, Status, StatusBrush, CanCancel, CanRetranslate);
        if (sig.Equals(_sig)) return;   // 265 rows: notify only what changed
        _sig = sig;
        PropertyChanged?.Invoke(this, new(string.Empty));
    }
    (string, string, int, string, string, Brush, bool, bool) _sig;
}

public partial class BackgroundWindow : Window
{
    readonly MainWindow _main;
    readonly ObservableCollection<BgRow> _rows = new();
    readonly Dictionary<BgEntry, BgRow> _byEntry = new();

    public BackgroundWindow(MainWindow main)
    {
        InitializeComponent();
        _main = main;
        Rows.ItemsSource = _rows;
        var t = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        t.Tick += (_, _) => Refresh();
        Loaded += (_, _) => { Refresh(); t.Start(); LinkBox.Focus(); };
        Closed += (_, _) => t.Stop();
    }

    void Refresh()
    {
        EngineText.Text = _main.CurrentEngineText;
        var entries = TransJobs.Entries.ToList();
        var set = entries.ToHashSet();
        for (int i = _rows.Count - 1; i >= 0; i--) if (!set.Contains(_rows[i].Entry)) { _byEntry.Remove(_rows[i].Entry); _rows.RemoveAt(i); }
        for (int i = 0; i < entries.Count; i++)
        {
            var e = entries[i];
            if (!_byEntry.TryGetValue(e, out var row)) { row = _byEntry[e] = new BgRow(e); _rows.Insert(Math.Min(i, _rows.Count), row); }
            else
            {
                row.Update();
                if (i < _rows.Count && _rows[i] != row) _rows.Move(_rows.IndexOf(row), i);   // a 429 put it back at the head of the queue
            }
        }
        int wait = entries.Count(x => x.Queued), run = entries.Count(x => !x.Queued && (x.FetchCts != null || x.Job != null));
        int done = entries.Count(x => !x.Active && x.Final == "완료"), fail = entries.Count(x => !x.Active && x.IsFailed);
        var lim = TransJobs.LimitText();
        CountText.Text = (entries.Count == 0 ? "" : $"대기 {wait} · 진행 {run} · 완료 {done} · 실패 {fail} · ") + $"동시 {TransJobs.MaxRunning}" + (lim.Length > 0 ? $" ({lim})" : "");
        BCancelAll.IsEnabled = wait + run > 0;
    }

    void Add()
    {
        var text = LinkBox.Text;
        if (string.IsNullOrWhiteSpace(text)) return;
        LinkBox.Clear();
        var name = ListNameBox.Text.Trim();
        ListNameBox.Clear();
        _main.AddLinks(text, name.Length > 0 ? name : null);
        Dispatcher.BeginInvoke(Refresh);
    }

    void Add_Click(object s, RoutedEventArgs e) => Add();
    /// <summary>One line of feedback under the link box (e.g. "재생목록 265개 추가").</summary>
    public void Note(string text) { NoteText.Text = text; NoteText.Visibility = string.IsNullOrEmpty(text) ? Visibility.Collapsed : Visibility.Visible; }
    void Close_Click(object s, RoutedEventArgs e) => Close();
    protected override void OnPreviewKeyDown(KeyEventArgs e)
    {
        if (e.Key == Key.Escape) { Close(); e.Handled = true; return; }
        base.OnPreviewKeyDown(e);
    }
    void LinkBox_PreviewKeyDown(object s, KeyEventArgs e)
    {
        if (e.Key == Key.Enter && Keyboard.Modifiers == ModifierKeys.None) { Add(); e.Handled = true; }
    }

    static BgEntry? Of(object s) => ((s as FrameworkElement)?.DataContext as BgRow)?.Entry;
    void Play_Click(object s, RoutedEventArgs e) { if (Of(s) is { } en) _main.BgPlay(en); }
    void Cancel_Click(object s, RoutedEventArgs e) { if (Of(s) is { } en) _main.BgCancel(en); }
    void Retr_Click(object s, RoutedEventArgs e) { if (Of(s) is { } en) _main.BgRetranslate(en); }
    void CancelAll_Click(object s, RoutedEventArgs e) { _main.BgCancelAll(); Refresh(); }

    void ClearDone_Click(object s, RoutedEventArgs e)
    {
        TransJobs.Entries.RemoveAll(x => !x.Active && x.Fetch.Length == 0);
        Refresh();
    }
}
