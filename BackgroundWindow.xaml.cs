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
        if (e.Fetch.Length > 0) { Status = e.Fetch; StatusBrush = Dim; }
        else if (j != null)
        {
            if (j.Aborted) { Status = "오류: " + j.Status; StatusBrush = Red; }
            else if (TransJobs.IsPaused(j.Backend)) { int s = TransJobs.PausedSeconds(j.Backend); Status = $"한도 대기 {s / 60}:{s % 60:00}"; StatusBrush = Amber; }
            else if (j.InFlight.Count > 0) { Status = j.State.FailedCount > 0 ? $"번역 중 · 실패 {j.State.FailedCount}" : "번역 중"; StatusBrush = Blue; }
            else { Status = "대기"; StatusBrush = Dim; }
        }
        else { Status = e.Final; StatusBrush = e.Final == "완료" ? Green : e.Final.StartsWith("오류") || e.Final.StartsWith("번역 실패") ? Red : Dim; }
        CanCancel = j != null || e.Fetch.Length > 0;
        CanRetranslate = e.Fetch.Length == 0 && (j != null || e.Total > 0);
        PropertyChanged?.Invoke(this, new(string.Empty));
    }
}

public partial class BackgroundWindow : Window
{
    readonly MainWindow _main;
    readonly ObservableCollection<BgRow> _rows = new();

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
        for (int i = _rows.Count - 1; i >= 0; i--) if (!entries.Contains(_rows[i].Entry)) _rows.RemoveAt(i);
        foreach (var e in entries)
        {
            var row = _rows.FirstOrDefault(r => r.Entry == e);
            if (row == null) _rows.Add(new BgRow(e)); else row.Update();
        }
    }

    void Add()
    {
        var text = LinkBox.Text;
        if (string.IsNullOrWhiteSpace(text)) return;
        LinkBox.Clear();
        _main.AddLinks(text);
        Dispatcher.BeginInvoke(Refresh);
    }

    void Add_Click(object s, RoutedEventArgs e) => Add();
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

    void ClearDone_Click(object s, RoutedEventArgs e)
    {
        TransJobs.Entries.RemoveAll(x => x.Job == null && x.Fetch.Length == 0 && x.FetchCts == null);
        Refresh();
    }
}
