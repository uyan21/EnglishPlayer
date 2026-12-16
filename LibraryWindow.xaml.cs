using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;

namespace EnglishPlayer;

/// <summary>
/// 라이브러리: finished translations organized for watching — 학습 코스, 내 목록, 재생목록, 채널별, 내 파일.
/// One flat virtualized list with header rows (no CollectionView grouping, which turns virtualization off).
/// Opening a video passes its section's order, so 연속 재생 and Shift+←/→ follow it.
/// </summary>
public partial class LibraryWindow : Window
{
    readonly MainWindow _main;
    public string? SelectedItem { get; private set; }
    public PlayCtx? SelectedCtx { get; private set; }
    public double LoadMs { get; private set; }
    public double ScanMs { get; private set; }
    static readonly HashSet<string> Open = ["sec:course", "sec:lists", "sec:pl", "sec:ch", "sec:files"];   // expanded rows, kept for the session
    static readonly HashSet<string> Folded = new();   // groups the user folded that start open (courses, lists)
    Dictionary<string, LibVideo> _yt = new();
    List<LibVideo> _files = new();
    List<Playlist> _pls = new();
    bool _loaded;

    public LibraryWindow(MainWindow main)
    {
        InitializeComponent();
        _main = main;
        Loaded += async (_, _) =>
        {
            var sw = Stopwatch.StartNew();
            CountText.Text = "불러오는 중";
            var (yt, files) = await Task.Run(LibraryData.Scan);
            ScanMs = sw.Elapsed.TotalMilliseconds;
            _yt = yt; _files = files; _pls = PlaylistStore.Load();
            _loaded = true;
            Build();
            LoadMs = sw.Elapsed.TotalMilliseconds;
            SearchBox.Focus();
        };
    }

    // ---------------------------------------------------------------- building the rows
    bool Searching => SearchBox.Text.Trim().Length > 0;
    bool Match(LibVideo v)
    {
        var q = SearchBox.Text.Trim();
        if (UnwatchedChk.IsChecked == true && v.Watched) return false;
        return q.Length == 0 || v.Title.Contains(q, StringComparison.OrdinalIgnoreCase) || v.Channel.Contains(q, StringComparison.OrdinalIgnoreCase);
    }
    IEnumerable<LibVideo> Sorted(IEnumerable<LibVideo> l) => SortBox.SelectedIndex switch
    {
        1 => l.OrderByDescending(v => v.Added),
        2 => l.OrderBy(v => v.Title, StringComparer.CurrentCultureIgnoreCase),
        _ => l.OrderByDescending(v => v.LastWatched).ThenByDescending(v => v.Added),
    };
    DateTime GroupWhen(IEnumerable<LibVideo> l, DateTime added) => SortBox.SelectedIndex == 1 ? added : l.Select(v => v.LastWatched).Append(added).Max();

    LibVideo Video(string id, string title = "", double dur = 0, string ch = "") => _yt.TryGetValue(id, out var v) ? v : LibraryData.Missing(id, title, dur, ch);
    static string StatusOf(LibVideo v) => v.Translated ? "" : TransJobs.LiveStatus(v.Item) ?? (TransJobs.DiskStatus(v.Item) is { } d && d != "번역 완료" ? d : "번역 안 됨");

    readonly List<SectionRow> _sections = new();

    void Build()
    {
        if (!_loaded) return;
        var keep = List.SelectedItems.Cast<LibRow>().Select(KeyOf).ToHashSet();
        _sections.Clear();
        var inPlaylist = new HashSet<string>(Courses.All.SelectMany(c => c.Videos).Select(v => v.Id));   // course videos live in 학습 코스, not again under 채널별

        // 학습 코스
        var course = new SectionRow { Key = "sec:course", Title = "학습 코스" };
        int cw = 0, ct = 0;
        foreach (var c in Courses.All)
        {
            var all = c.Videos.Select(x => Video(x.Id, x.Title, x.Duration, x.Channel)).ToList();
            var ctx = new PlayCtx("course:" + c.Id, "학습 코스", all.Select(v => v.Item).ToList());
            int watched = all.Count(v => v.Watched);
            cw += watched; ct += all.Count;
            var g = new GroupRow { Key = "course:" + c.Id, Title = c.Title, IsCourse = true, Level = 1, Badge = $"{watched}/{all.Count}", Sub = $"{c.Steps.Count}단계 · 영상 {all.Count}개" };
            var next = all.FirstOrDefault(v => !v.Watched);
            foreach (var st in c.Steps)
            {
                var vids = st.Videos.Select(x => all.First(v => v.Item == x.Id)).ToList();
                var pending = vids.Where(v => !v.Translated && TransJobs.LiveStatus(v.Item) == null).Select(v => v.Item).ToList();
                var step = new StepRow { Title = $"{c.Steps.IndexOf(st) + 1}단계  {st.Title}", Tip = st.Tip, Pending = pending, Level = 2 };
                var rows = new List<LibRow>();
                foreach (var v in vids.Where(Match)) rows.Add(new VideoRow { V = v, Ctx = ctx, InCourse = true, Level = 2, IsNext = v == next, Status = StatusOf(v) });
                if (st.MyPlaylists)
                    foreach (var p in _pls.Where(p => !p.IsLocal))
                    {
                        int n = p.Items.Count(x => _yt.ContainsKey(x.Id));
                        if (n == 0) continue;
                        rows.Add(new LinkRow { Title = p.Title, Sub = $"재생목록 · 번역 {n}/{p.Items.Count}", TargetKey = "pl:" + p.Id, Level = 2 });
                    }
                if (rows.Count == 0 && Searching) continue;
                g.Children.Add(step); g.Children.AddRange(rows);
            }
            if (g.Children.Count > 0 || !Searching) course.Children.Add(g);
        }
        course.Sub = ct > 0 ? $"{cw}/{ct}" : "";
        _sections.Add(course);

        // 내 목록
        var lists = new SectionRow { Key = "sec:lists", Title = "내 목록" };
        foreach (var p in _pls.Where(p => p.IsLocal))
        {
            var all = p.Items.Select(x => Video(x.Id, x.Title, x.Duration)).ToList();
            foreach (var v in all) inPlaylist.Add(v.Item);   // a video put in 내 목록 lives there, not again under 채널별
            var ctx = new PlayCtx(p.Id, p.Title, all.Select(v => v.Item).ToList());
            int tr = all.Count(v => v.Translated);
            var g = new GroupRow { Key = "list:" + p.Id, ListId = p.Id, Title = p.Title, Level = 1, Sub = $"영상 {all.Count}개" + (tr < all.Count ? $" · 번역 {tr}/{all.Count}" : "") + $" · 본 영상 {all.Count(v => v.Watched)}" };
            foreach (var v in all.Where(Match)) g.Children.Add(new VideoRow { V = v, Ctx = ctx, ListId = p.Id, Level = 2, Status = StatusOf(v) });
            if (g.Children.Count > 0 || !Searching) lists.Children.Add(g);
        }
        lists.Sub = lists.Children.Count > 0 ? $"{lists.Children.Count}개" : "";
        _sections.Add(lists);

        // 재생목록 (YouTube): translated videos only, in playlist order
        var pls = new SectionRow { Key = "sec:pl", Title = "재생목록" };
        var plGroups = new List<(DateTime when, string title, GroupRow g)>();
        foreach (var p in _pls.Where(p => !p.IsLocal))
        {
            var tr = p.Items.Where(x => _yt.ContainsKey(x.Id)).Select(x => _yt[x.Id]).ToList();
            foreach (var v in tr) inPlaylist.Add(v.Item);
            if (tr.Count == 0) continue;
            var ctx = new PlayCtx(p.Id, "재생목록", tr.Select(v => v.Item).ToList());
            var g = new GroupRow { Key = "pl:" + p.Id, Title = p.Title, Level = 1, Badge = $"번역 {tr.Count}/{p.Items.Count}", Sub = $"본 영상 {tr.Count(v => v.Watched)}" };
            foreach (var v in tr.Where(Match)) g.Children.Add(new VideoRow { V = v, Ctx = ctx, Level = 2 });
            if (g.Children.Count > 0 || !Searching) plGroups.Add((GroupWhen(tr, p.AddedAt), p.Title, g));
        }
        foreach (var x in SortBox.SelectedIndex == 2 ? plGroups.OrderBy(x => x.title, StringComparer.CurrentCultureIgnoreCase) : plGroups.OrderByDescending(x => x.when)) pls.Children.Add(x.g);
        pls.Sub = pls.Children.Count > 0 ? $"{pls.Children.Count}개" : "";
        _sections.Add(pls);

        // 채널별: the other YouTube videos, by uploader (older caches don't know it: 기타)
        var chs = new SectionRow { Key = "sec:ch", Title = "채널별" };
        var chGroups = new List<(DateTime when, string title, GroupRow g)>();
        foreach (var grp in _yt.Values.Where(v => !inPlaylist.Contains(v.Item)).GroupBy(v => v.Channel.Length > 0 ? v.Channel : "기타"))
        {
            var shown = Sorted(grp.Where(Match)).ToList();
            if (shown.Count == 0) continue;
            var ctx = new PlayCtx("ch:" + grp.Key, grp.Key, shown.Select(v => v.Item).ToList());
            var g = new GroupRow { Key = "ch:" + grp.Key, Title = grp.Key, Level = 1, Sub = $"영상 {grp.Count()}개 · 본 영상 {grp.Count(v => v.Watched)}" };
            foreach (var v in shown) g.Children.Add(new VideoRow { V = v, Ctx = ctx, Level = 2 });
            chGroups.Add((grp.Key == "기타" ? DateTime.MinValue : GroupWhen(grp, grp.Max(v => v.Added)), grp.Key, g));
        }
        foreach (var x in SortBox.SelectedIndex == 2 ? chGroups.OrderBy(x => x.title == "기타" ? 1 : 0).ThenBy(x => x.title, StringComparer.CurrentCultureIgnoreCase) : chGroups.OrderByDescending(x => x.when)) chs.Children.Add(x.g);
        chs.Sub = chs.Children.Count > 0 ? $"{chs.Children.Count}개" : "";
        _sections.Add(chs);

        // 내 파일
        var files = new SectionRow { Key = "sec:files", Title = "내 파일" };
        var fshown = Sorted(_files.Where(Match)).ToList();
        var fctx = new PlayCtx("files", "내 파일", fshown.Select(v => v.Item).ToList());
        foreach (var v in fshown) files.Children.Add(new VideoRow { V = v, Ctx = fctx, Level = 1 });
        files.Sub = files.Children.Count > 0 ? $"{files.Children.Count}개" : "";
        _sections.Add(files);

        Flatten(keep);
        int total = _yt.Count + _files.Count;
        CountText.Text = $"번역된 영상 {total}개" + (ct > 0 ? $" · 학습 코스 {cw}/{ct}" : "");
        EmptyText.Visibility = total == 0 && Courses.All.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    static string KeyOf(LibRow r) => r switch { SectionRow s => s.Key, GroupRow g => g.Key, VideoRow v => v.Key, StepRow st => "step:" + st.Title, LinkRow l => "link:" + l.TargetKey, _ => "" };
    bool IsOpen(string key, bool defaultOpen) => Searching || Open.Contains(key) || defaultOpen && !Folded.Contains(key);

    void Flatten(HashSet<string>? keep = null)
    {
        var flat = new List<LibRow>();
        foreach (var s in _sections)
        {
            if (s.Children.Count == 0 && s.Key != "sec:course") continue;
            s.Expanded = IsOpen(s.Key, false);
            flat.Add(s);
            if (!s.Expanded) continue;
            foreach (var c in s.Children)
            {
                flat.Add(c);
                if (c is GroupRow g)
                {
                    g.Expanded = IsOpen(g.Key, g.IsCourse || g.ListId != null);
                    if (g.Expanded) flat.AddRange(g.Children);
                }
            }
        }
        List.ItemsSource = flat;
        if (keep is { Count: > 0 }) foreach (var r in flat) if (keep.Contains(KeyOf(r))) List.SelectedItems.Add(r);
    }

    void Toggle(LibRow r)
    {
        string key; bool open;
        if (r is SectionRow s) { key = s.Key; open = !s.Expanded; if (open) Open.Add(key); else Open.Remove(key); }
        else if (r is GroupRow g)
        {
            key = g.Key; open = !g.Expanded;
            bool defOpen = g.IsCourse || g.ListId != null;
            if (open) { Open.Add(key); Folded.Remove(key); } else { Open.Remove(key); if (defOpen) Folded.Add(key); }
        }
        else return;
        Flatten();
        var row = ((List<LibRow>)List.ItemsSource).FirstOrDefault(x => KeyOf(x) == key);
        if (row != null) { List.SelectedItem = row; List.ScrollIntoView(row); }
    }

    void Jump(string key)
    {
        Open.Add("sec:pl"); Open.Add(key);
        Flatten();
        var row = ((List<LibRow>)List.ItemsSource).FirstOrDefault(x => KeyOf(x) == key);
        if (row != null) { List.SelectedItem = row; List.ScrollIntoView(row); }
    }

    // ---------------------------------------------------------------- open
    void OpenRow(LibRow? r)
    {
        switch (r)
        {
            case VideoRow v: SelectedItem = v.V.Item; SelectedCtx = v.Ctx; DialogResult = true; break;
            case LinkRow l: Jump(l.TargetKey); break;
            case SectionRow or GroupRow: Toggle(r); break;
        }
    }
    void Open_Click(object s, RoutedEventArgs e) => OpenRow(List.SelectedItem as LibRow);
    void List_MouseDoubleClick(object s, MouseButtonEventArgs e)
    {
        if (e.OriginalSource is DependencyObject d && FindUp<ButtonBase>(d) == null && FindUp<ListBoxItem>(d) is { DataContext: LibRow r }) OpenRow(r);
    }
    void Close_Click(object s, RoutedEventArgs e) => Close();
    void Filter_Changed(object s, RoutedEventArgs e) => Build();

    void Row_PreviewMouseDown(object s, MouseButtonEventArgs e)
    {
        if (s is not ListBoxItem item) return;
        bool onButton = e.OriginalSource is DependencyObject d && FindUp<ButtonBase>(d) != null;
        if (Keyboard.Modifiers == ModifierKeys.None && !(item.IsSelected && List.SelectedItems.Count == 1)) { List.SelectedItems.Clear(); item.IsSelected = true; }
        if (!onButton) item.Focus();
    }
    static T? FindUp<T>(DependencyObject? d) where T : DependencyObject
    {
        for (; d != null; d = d is System.Windows.Media.Visual ? System.Windows.Media.VisualTreeHelper.GetParent(d) : LogicalTreeHelper.GetParent(d))
            if (d is T t) return t;
        return null;
    }

    List<VideoRow> SelectedVideos => List.SelectedItems.OfType<VideoRow>().Where(v => !v.V.IsFile).ToList();
    void List_SelectionChanged(object s, SelectionChangedEventArgs e)
    {
        int n = SelectedVideos.Count;
        BNewList.IsEnabled = BAddList.IsEnabled = n > 0;
        var vids = List.SelectedItems.OfType<VideoRow>().ToList();
        bool onlyList = vids.Count > 0 && vids.All(v => v.ListId != null);
        BDelete.Content = onlyList ? "목록에서 빼기 (Del)" : "삭제 (Del)";
        BDelete.IsEnabled = onlyList || vids.Any(v => v.ListId == null && v.V.Translated) || List.SelectedItem is GroupRow { ListId: not null };
        if (List.SelectedItems.Count > 1) CountText.Text = $"{List.SelectedItems.Count}개 선택";
    }

    // ---------------------------------------------------------------- 내 목록
    public Playlist? CreateList(string name, IEnumerable<string> ids)
    {
        var items = ids.Distinct().Select(id => { var v = Video(id); return new PlItem { Id = id, Title = v.Title, Duration = v.Duration }; }).ToList();
        if (name.Trim().Length == 0 || items.Count == 0) return null;
        var p = new Playlist { Id = "my:" + Guid.NewGuid().ToString("N")[..10], Kind = "local", Title = name.Trim(), AddedAt = DateTime.UtcNow, Items = items };
        PlaylistStore.Save(p);
        _pls = PlaylistStore.Load();
        Open.Add("sec:lists");
        Build();
        Jump2("list:" + p.Id);
        return p;
    }
    void Jump2(string key)
    {
        var row = ((List<LibRow>)List.ItemsSource).FirstOrDefault(x => KeyOf(x) == key);
        if (row != null) { List.SelectedItems.Clear(); List.SelectedItem = row; List.ScrollIntoView(row); }
    }

    void NewList_Click(object s, RoutedEventArgs e)
    {
        var ids = SelectedVideos.Select(v => v.V.Item).ToList();
        if (ids.Count == 0) return;
        var name = Ask("목록 만들기", $"영상 {ids.Count}개로 새 목록을 만들어요. 이름:", $"내 목록 {_pls.Count(p => p.IsLocal) + 1}");
        if (name != null) CreateList(name, ids);
    }

    void AddToList_Click(object s, RoutedEventArgs e)
    {
        var ids = SelectedVideos.Select(v => v.V.Item).ToList();
        var lists = _pls.Where(p => p.IsLocal).ToList();
        if (ids.Count == 0) return;
        if (lists.Count == 0) { NewList_Click(s, e); return; }
        var menu = new ContextMenu { PlacementTarget = BAddList, Placement = PlacementMode.Top };
        foreach (var p in lists)
        {
            var mi = new MenuItem { Header = $"{p.Title} ({p.Items.Count}개)" };
            mi.Click += (_, _) => AddTo(p.Id, ids);
            menu.Items.Add(mi);
        }
        menu.IsOpen = true;
    }
    public void AddTo(string listId, List<string> ids)
    {
        var p = PlaylistStore.Load().FirstOrDefault(x => x.Id == listId);
        if (p == null) return;
        int added = 0;
        foreach (var id in ids) if (!p.Items.Any(x => x.Id == id)) { var v = Video(id); p.Items.Add(new PlItem { Id = id, Title = v.Title, Duration = v.Duration }); added++; }
        PlaylistStore.Update(p);
        _pls = PlaylistStore.Load();
        Open.Add("sec:lists"); Folded.Remove("list:" + listId);
        Build();
        CountText.Text = $"'{p.Title}'에 {added}개 추가";
    }

    void MoveInList(VideoRow r, int dir)
    {
        var p = PlaylistStore.Load().FirstOrDefault(x => x.Id == r.ListId);
        if (p == null) return;
        int i = p.Items.FindIndex(x => x.Id == r.V.Item), j = i + dir;
        if (i < 0 || j < 0 || j >= p.Items.Count) return;
        (p.Items[i], p.Items[j]) = (p.Items[j], p.Items[i]);
        PlaylistStore.Update(p);
        _pls = PlaylistStore.Load();
        List.SelectedItems.Clear();
        Build();
        Jump2(r.Key);
    }
    public void RemoveFromList(IEnumerable<VideoRow> rows)
    {
        foreach (var g in rows.Where(r => r.ListId != null).GroupBy(r => r.ListId!))
        {
            var p = PlaylistStore.Load().FirstOrDefault(x => x.Id == g.Key);
            if (p == null) continue;
            var ids = g.Select(r => r.V.Item).ToHashSet();
            p.Items.RemoveAll(x => ids.Contains(x.Id));
            PlaylistStore.Update(p);
        }
        _pls = PlaylistStore.Load();
        List.SelectedItems.Clear();
        Build();
    }
    public void DeleteList(string listId)
    {
        PlaylistStore.Remove(listId);
        _pls = PlaylistStore.Load();
        Build();
    }
    void Delete_Click(object s, RoutedEventArgs e) => DeleteSelected();

    /// <summary>Del / [삭제]: inside 내 목록 only takes videos out of the list; elsewhere deletes them from 라이브러리, 번역 기록 and the cache (asks once).</summary>
    void DeleteSelected()
    {
        var vids = List.SelectedItems.OfType<VideoRow>().ToList();
        var outside = vids.Where(v => v.ListId == null && v.V.Translated).GroupBy(v => v.V.Item).Select(g => g.First().V).ToList();
        if (outside.Count > 0)
        {
            // a local file only leaves the library and 번역 기록: the video and its .srt files stay where they are
            int files = outside.Count(v => v.IsFile);
            var ask = files == 0 ? $"{outside.Count}개 영상을 라이브러리에서 지울까요? 번역도 함께 지워져요"
                : files == outside.Count ? $"{outside.Count}개 파일을 라이브러리에서 뺄까요? 영상 파일과 자막 파일은 그대로 남아요"
                : $"{outside.Count}개 영상을 라이브러리에서 지울까요? 유튜브 영상은 번역도 함께 지워지고, 내 파일은 목록에서만 빠져요";
            if (Confirm == null
                ? MessageBox.Show(this, ask, "라이브러리", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes
                : !Confirm(ask)) return;
            DeleteVideos(outside);
            return;
        }
        var inList = vids.Where(v => v.ListId != null).ToList();
        if (inList.Count > 0) { RemoveFromList(inList); return; }
        if (List.SelectedItem is GroupRow { ListId: { } id } g && MessageBox.Show(this, $"'{g.Title}' 목록을 지울까요? 영상과 번역은 그대로 남아요.", "내 목록", MessageBoxButton.YesNo, MessageBoxImage.Question) == MessageBoxResult.Yes) DeleteList(id);
    }
    /// <summary>Test seam for the confirm box.</summary>
    public static Func<string, bool>? Confirm;

    public void DeleteVideos(List<LibVideo> vids)
    {
        var ids = vids.Where(v => !v.IsFile).Select(v => v.Item).ToList();
        var keys = vids.Where(v => v.IsFile && v.H != null).Select(v => v.H!.Key).ToList();
        _main.DeleteVideos(ids, keys);
        foreach (var id in ids) _yt.Remove(id);
        var gone = vids.Where(v => v.IsFile).Select(v => v.Item).ToHashSet();
        _files.RemoveAll(f => gone.Contains(f.Item));
        List.SelectedItems.Clear();
        Build();
        CountText.Text = $"영상 {vids.Count}개를 지웠어요";
    }

    static VideoRow? RowOf(object s) => (s as FrameworkElement)?.DataContext as VideoRow;
    void Up_Click(object s, RoutedEventArgs e) { if (RowOf(s) is { } r) MoveInList(r, -1); }
    void Down_Click(object s, RoutedEventArgs e) { if (RowOf(s) is { } r) MoveInList(r, 1); }
    void RemoveFromList_Click(object s, RoutedEventArgs e) { if (RowOf(s) is { } r) RemoveFromList([r]); }

    void StepTranslate_Click(object s, RoutedEventArgs e)
    {
        if ((s as FrameworkElement)?.DataContext is not StepRow st || st.Pending.Count == 0) return;
        _main.AddLinks(string.Join("\n", st.Pending));
        CountText.Text = $"영상 {st.Pending.Count}개를 백그라운드 번역에 넣었어요";
        Dispatcher.BeginInvoke(Build, System.Windows.Threading.DispatcherPriority.Background);
    }

    /// <summary>A one-line text prompt (dark, small).</summary>
    string? Ask(string title, string label, string value)
    {
        var w = new Window { Title = title, Owner = this, Width = 420, SizeToContent = SizeToContent.Height, ResizeMode = ResizeMode.NoResize, WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Background = (System.Windows.Media.Brush)FindResource("Bg"), FontFamily = FontFamily, Icon = Icon, ShowInTaskbar = false };
        var sp = new StackPanel { Margin = new Thickness(18) };
        sp.Children.Add(new TextBlock { Text = label, Foreground = (System.Windows.Media.Brush)FindResource("Text"), FontSize = 14, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 8) });
        var tb = new TextBox { Text = value, FontSize = 14, Padding = new Thickness(8, 5, 8, 5), Background = (System.Windows.Media.Brush)FindResource("Panel"), Foreground = (System.Windows.Media.Brush)FindResource("Text"), CaretBrush = (System.Windows.Media.Brush)FindResource("Text"), BorderBrush = (System.Windows.Media.Brush)FindResource("Line") };
        sp.Children.Add(tb);
        var row = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 14, 0, 0) };
        var ok = new Button { Content = "만들기", IsDefault = true, Padding = new Thickness(18, 6, 18, 6), Margin = new Thickness(0, 0, 6, 0) };
        ok.Click += (_, _) => w.DialogResult = true;
        row.Children.Add(ok);
        row.Children.Add(new Button { Content = "취소", IsCancel = true, Padding = new Thickness(18, 6, 18, 6) });
        sp.Children.Add(row);
        w.Content = sp;
        w.Loaded += (_, _) => { tb.Focus(); tb.SelectAll(); };
        return w.ShowDialog() == true && tb.Text.Trim().Length > 0 ? tb.Text.Trim() : null;
    }

    // ---------------------------------------------------------------- keys
    void Window_PreviewKeyDown(object s, KeyEventArgs e)
    {
        var r = List.SelectedItem as LibRow;
        bool inBox = Keyboard.FocusedElement is TextBox;
        if (e.Key == Key.Escape)
        {
            if (inBox && SearchBox.Text.Length > 0) SearchBox.Clear(); else Close();
            e.Handled = true;
        }
        else if (e.Key == Key.Enter) { OpenRow(r); e.Handled = true; }
        else if (inBox) { if (e.Key == Key.Down && List.Items.Count > 0) { if (List.SelectedIndex < 0) List.SelectedIndex = 0; (List.ItemContainerGenerator.ContainerFromIndex(List.SelectedIndex) as ListBoxItem)?.Focus(); e.Handled = true; } }
        else if (Keyboard.Modifiers == ModifierKeys.Alt && e.SystemKey is Key.Up or Key.Down && r is VideoRow { ListId: not null } vr) { MoveInList(vr, e.SystemKey == Key.Up ? -1 : 1); e.Handled = true; }
        else if (e.Key == Key.Delete) { DeleteSelected(); e.Handled = true; }
        else if (r is SectionRow or GroupRow && (e.Key == Key.Right && !IsExpanded(r) || e.Key == Key.Left && IsExpanded(r))) { Toggle(r!); e.Handled = true; }
    }
    static bool IsExpanded(LibRow? r) => r is SectionRow { Expanded: true } or GroupRow { Expanded: true };
}
