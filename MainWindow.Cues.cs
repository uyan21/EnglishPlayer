using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using Microsoft.Win32;

namespace EnglishPlayer;

/// <summary>MainWindow, part: the subtitle line list: building it from the translation, keeping the current line centred.</summary>
public partial class MainWindow
{
    /// <summary>Translated chunks as cues; untranslated chunks as English-only fragments marked "번역 중".</summary>
    void RebuildCues()
    {
        if (_state == null || _frags == null) return;
        var list = new List<Cue>();
        bool translating = _pb.YtId != null && TransJobs.Find(_pb.YtId) is { } run && !run.Cts.IsCancellationRequested;
        foreach (var c in _state.Chunks)
        {
            if (c.Cues != null) list.AddRange(c.Cues.Select(r => new Cue { S = r.s, E = r.e, En = r.en, Ko = r.ko, Noise = r.noise }));
            else if (c.Failed == true || !translating)   // not translated (yet): English only
                for (int i = c.A; i < c.B; i++) list.Add(new Cue { S = _frags[i].S, E = _frags[i].E, En = _frags[i].Text });
            else for (int i = c.A; i < c.B; i++) list.Add(new Cue { S = _frags[i].S, E = _frags[i].E, En = _frags[i].Text, Ko = Strings.Translating, Pending = true });
        }
        list = SoundTags.Merge(list);
        double targetS = _pb.Target >= 0 && _pb.Target < _pb.Cues.Count ? _pb.Cues[_pb.Target].S : -1;
        // 구간 반복 is kept by time: a translated chunk has other lines than its English fragments
        double abS = _pb.AbA >= 0 && _pb.AbA < _pb.Cues.Count ? _pb.Cues[_pb.AbA].S : -1, abE = _pb.AbB >= 0 && _pb.AbB < _pb.Cues.Count ? _pb.Cues[_pb.AbB].E : -1;
        SetCues(list);
        if (targetS >= 0) _pb.Target = Math.Max(0, LastBefore(targetS + 0.01));
        if (abS >= 0 && _pb.Cues.Count > 0)
        {
            int a = Math.Max(0, LastBefore(abS + 0.01));
            int b = -1;
            if (abE >= 0) { b = a; for (int k = a; k < _pb.Cues.Count && _pb.Cues[k].E <= abE + 0.05; k++) b = k; }   // the last line that ends by B
            _pb.AbA = a; _pb.AbB = b; ShowAb();
        }
        _lastCueClick = -1;
        int done = _state.Chunks.Count(c => c.Cues != null);
        var m = HeaderModel();
        ListHeader.Text = $"대사 {_pb.Cues.Count}개 · " + (done == _state.Chunks.Count ? $"번역: {m}" : $"번역 {done}/{_state.Chunks.Count}" + (m != "" ? $" · {m}" : ""));
    }

    void SetCues(List<Cue> list)
    {
        if (_dragTb != null && _dragTb != SubEn) CancelWordDrag();
        else if (_hlTb != null && _hlTb != SubEn) Highlight(null, -1, -1);
        foreach (var c in list) c.KoVisibility = _showKo ? Visibility.Visible : Visibility.Hidden;
        _pb.Cues = list;
        _pb.Cur = -1;
        if (_pb.AbA >= _pb.Cues.Count || _pb.AbB >= _pb.Cues.Count) { _pb.AbA = _pb.AbB = -1; }   // a different set of lines (RebuildCues maps the range by time)
        ShowAb();
        CueList.ItemsSource = _pb.Cues;
    }

    ScrollViewer? _cueSv;
    void CenterCue(int i)
    {
        _cueSv ??= FindChild<ScrollViewer>(CueList);
        CueList.ScrollIntoView(_pb.Cues[i]);
        if (_cueSv == null) return;
        CueList.UpdateLayout();
        if (CueList.ItemContainerGenerator.ContainerFromIndex(i) is not FrameworkElement c || !c.IsDescendantOf(_cueSv)) return;
        double y = c.TransformToAncestor(_cueSv).Transform(new Point(0, 0)).Y;
        _cueSv.ScrollToVerticalOffset(_cueSv.VerticalOffset + y + c.ActualHeight / 2 - _cueSv.ViewportHeight / 2);
    }

    static T? FindChild<T>(DependencyObject d) where T : DependencyObject
    {
        for (int k = 0; k < VisualTreeHelper.GetChildrenCount(d); k++)
        {
            var ch = VisualTreeHelper.GetChild(d, k);
            if (ch is T t) return t;
            if (FindChild<T>(ch) is { } r) return r;
        }
        return null;
    }

    void CueList_Click(object s, MouseButtonEventArgs e)
    {
        if (WordUp(e)) return;   // a word or a dragged phrase of the English line: looked up, no seek
        if (ItemsControl.ContainerFromElement(CueList, (DependencyObject)e.OriginalSource) is ListBoxItem item)
        {
            int i = CueList.ItemContainerGenerator.IndexFromContainer(item);
            if (Mods() == ModifierKeys.Shift && _pb.Cues.Count > 0)   // Shift+click: from the line clicked before (or on screen) to this one
            {
                int from = _lastCueClick >= 0 && _lastCueClick < _pb.Cues.Count ? _lastCueClick : Math.Max(0, Ref());
                SetAb(Math.Min(from, i), Math.Max(from, i));
                Go(_pb.AbA);
            }
            else
            {
                if (AbOn && (i < _pb.AbA || i > _pb.AbB)) ClearAb();
                _lastCueClick = i;
                Go(i);
            }
        }
        e.Handled = true;
    }
    void CueList_Scrolled(object s, ScrollChangedEventArgs e)
    {
        if (e.VerticalChange == 0 && e.ExtentHeightChange == 0) return;
        if (_dragTb != null && _dragTb != SubEn) CancelWordDrag();   // rows get recycled under the mouse
        else if (_hlTb != null && _hlTb != SubEn) Highlight(null, -1, -1);
    }
}
