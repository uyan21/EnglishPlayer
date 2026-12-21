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

/// <summary>MainWindow, part: playback control: lines, 한 문장 반복 / 구간 반복, 연속 재생 and list navigation, speed, volume, the seek bar.</summary>
public partial class MainWindow
{
    // =====================================================================
    //  Playback core (shared by both backends)
    // =====================================================================
    double Now => _media?.Position ?? 0;
    bool Playing => _media?.IsPlaying ?? false;
    void Play() { _autoHold = false; _holdPaused = false; _media?.Play(); }
    void Pause() { _media?.Pause(); SaveHistory(force: true); }

    int IdxAt(double t)
    {
        for (int i = 0; i < _pb.Cues.Count; i++)
            if (t >= _pb.Cues[i].S - 0.05 && t <= _pb.Cues[i].E + 0.05) return i;
        return -1;
    }
    int LastBefore(double t)
    {
        int r = -1;
        for (int i = 0; i < _pb.Cues.Count; i++) if (_pb.Cues[i].S <= t + 0.05) r = i;
        return r;
    }

    void Go(int i)
    {
        if (_pb.Cues.Count == 0 || _media == null) return;
        i = Math.Clamp(i, 0, _pb.Cues.Count - 1);
        _pb.Target = i;
        _media.Seek(Math.Max(0, _pb.Cues[i].S - Pre));
        RespectGapAt(_pb.Cues[i].S);
        Play();
    }

    void Tick()
    {
        if (_media == null) return;
        if (_autoHold && _media == _yt && _yt.Ready && _yt.IsPlaying) _yt.Pause();   // YouTube started on its own
        double t = Now;
        if (AbOn && _pb.AbB < _pb.Cues.Count && t >= _pb.Cues[_pb.AbB].E + Post)   // 구간 반복: back to A
        {
            if (_pb.StopEach && Playing) Pause();   // 문장 멈춤 also stops after the last line of the range
            _pb.Target = -1;
            _media.Seek(Math.Max(0, _pb.Cues[_pb.AbA].S - Pre)); RespectGapAt(_pb.Cues[_pb.AbA].S);
            return;
        }
        if (_pb.Target >= 0 && _pb.Target < _pb.Cues.Count && t >= _pb.Cues[_pb.Target].E + Post)
        {
            if (_pb.Loop) { _media.Seek(Math.Max(0, _pb.Cues[_pb.Target].S - Pre)); return; }
            if (_pb.StopEach) Pause();
            _pb.Target = -1;
        }
        int i = IdxAt(t);
        if (AbOn && i >= 0 && (i < _pb.AbA || i > _pb.AbB)) i = Math.Clamp(i, _pb.AbA, _pb.AbB);   // overlapping neighbours at the edges of 구간 반복
        bool pending = i >= 0 && _pb.Cues[i].Pending;
        bool noise = i >= 0 && _pb.Cues[i].Noise;
        SubEn.Text = i >= 0 && (_showEn || noise) ? _pb.Cues[i].En : "";   // noise: "♪" or sound tags like "[Music]"
        SubKo.Text = i >= 0 && _showKo && (!noise || _pb.Cues[i].Ko != _pb.Cues[i].En) ? _pb.Cues[i].Ko : "";
        SubPanel.Opacity = noise ? 0.5 : 1.0;
        SubKo.Foreground = pending ? DimBrush : KoBrush;
        SubKo.FontSize = pending ? 18 : 26;
        SetCur(i >= 0 ? i : LastBefore(t));
        if ((_pb.StopEach || _pb.Loop) && _pb.Target < 0 && i >= 0 && Playing) _pb.Target = i;
        SkipSilence(t, i);

        if (Environment.GetEnvironmentVariable("EP_DEBUG") is { } dbg)
            try { File.AppendAllText(dbg, $"t={t:F2} dur={_media.Duration:F2} playing={Playing} cues={_pb.Cues.Count} cur={_pb.Cur}\n"); } catch { }

        double dur = _media.Duration;
        if (dur > 0)
        {
            if (!_dragging) { Seek.Maximum = dur; Seek.Value = Math.Min(t, dur); }
            TimeText.Text = $"{Util.Fmt(t)} / {Util.Fmt(dur)}";
        }
        if (Playing && Environment.TickCount64 / 1000.0 - _lastHistSave >= 5) SaveHistory();
    }

    void SetCur(int i)
    {
        if (i == _pb.Cur) return;
        _pb.Cur = i;
        CueList.SelectedIndex = i;
        if (i >= 0 && _settings.AutoScroll && (_dragTb == null || _dragTb == SubEn)) CenterCue(i);   // not under a phrase being dragged
    }

    int Ref() => LastBefore(Now);
    void Prev() { int c = Ref(); int k = SkipNoise(IdxAt(Now) >= 0 || _pb.Target == c ? c - 1 : c, -1); Go(AbOn && (k < _pb.AbA || k > _pb.AbB) ? _pb.AbB : k); }
    void Next() { int k = SkipNoise(Ref() + 1, +1); Go(AbOn && (k > _pb.AbB || k < _pb.AbA) ? _pb.AbA : k); }   // 구간 반복: ←/→ go round inside the range

    /// <summary>←/→ jump over ♪ (music/noise) cues.</summary>
    int SkipNoise(int k, int dir)
    {
        int start = k;
        while (k >= 0 && k < _pb.Cues.Count && _pb.Cues[k].Noise) k += dir;
        return k >= 0 && k < _pb.Cues.Count ? k : start;
    }
    void Rep() => Go(Math.Max(0, Ref()));
    void TogglePlay() { if (Playing) Pause(); else Play(); }
    void FromStart() { ClearAb(); NoticeBar.Visibility = Visibility.Collapsed; _resumeAt = -1; _pb.Target = -1; _media?.Seek(0); RespectGapAt(0); Play(); }

    void Prev_Click(object s, RoutedEventArgs e) => Prev();
    void Next_Click(object s, RoutedEventArgs e) => Next();
    void Rep_Click(object s, RoutedEventArgs e) => Rep();
    void Play_Click(object s, RoutedEventArgs e) => TogglePlay();
    // ---------- 구간 반복 (A-B) ----------
    static readonly string[] AbLabels = ["구간 반복", "구간 A", "구간 반복"];   // on = the same label, lit (keeps the button narrow enough for the shortcut letters)
    int _lastCueClick = -1;
    bool AbOn => _pb.AbOn;

    /// <summary>Q / [구간 반복]: 1st = A at the start of the sentence on screen, 2nd = B at the end of the sentence on screen, 3rd = off.</summary>
    void Ab_Click(object s, RoutedEventArgs e)
    {
        if (_pb.Cues.Count == 0 || _media == null) return;
        int c = Math.Clamp(Ref(), 0, _pb.Cues.Count - 1);
        if (AbOn) { ClearAb(); SetStatus("구간 반복 끔"); return; }
        if (_pb.AbA < 0)
        {
            _pb.AbA = c; _pb.AbB = -1;
            if (_pb.Loop) { _pb.Loop = false; SetOn(BLoop, false); _settings.LoopLine = false; _settings.Save(); _pb.Target = -1; }
            ShowAb();
            SetStatus($"구간 A: {Util.Fmt(_pb.Cues[c].S)}. 끝낼 문장에서 한 번 더 누르세요");
            return;
        }
        SetAb(Math.Min(_pb.AbA, c), Math.Max(_pb.AbA, c));
        if (IdxAt(Now) is int i && (i < _pb.AbA || i > _pb.AbB)) Go(_pb.AbA);
    }
    void SetAb(int a, int b)
    {
        _pb.AbA = a; _pb.AbB = b;
        if (_pb.Loop) { _pb.Loop = false; SetOn(BLoop, false); _settings.LoopLine = false; _settings.Save(); }
        _pb.Target = -1;
        ShowAb();
        SetStatus($"구간 반복: {Util.Fmt(_pb.Cues[a].S)} ~ {Util.Fmt(_pb.Cues[b].E)} (문장 {b - a + 1}개)");
    }
    void ClearAb()
    {
        if (_pb.AbA < 0 && _pb.AbB < 0) return;
        _pb.AbA = _pb.AbB = -1;
        ShowAb();
    }
    void ShowAb()
    {
        AbText.Text = AbOn ? AbLabels[2] : _pb.AbA >= 0 ? AbLabels[1] : AbLabels[0];
        SetOn(BAb, _pb.AbA >= 0);
        for (int k = 0; k < _pb.Cues.Count; k++) _pb.Cues[k].InLoop = AbOn && k >= _pb.AbA && k <= _pb.AbB || !AbOn && k == _pb.AbA;
        PlaceAbMarks();
    }
    /// <summary>A and B on the seek bar (the track runs between the thumb's half widths).</summary>
    void PlaceAbMarks()
    {
        double dur = _media?.Duration ?? 0;
        if (_pb.AbA < 0 || _pb.AbA >= _pb.Cues.Count || dur <= 0 || Seek.ActualWidth <= 0) { AbMarks.Visibility = Visibility.Collapsed; return; }
        const double inset = 5.5;
        double w = Seek.ActualWidth - 2 * inset, y = Seek.ActualHeight / 2;
        double X(double t) => inset + Math.Clamp(t / dur, 0, 1) * w;
        double xa = X(_pb.Cues[_pb.AbA].S), xb = AbOn ? X(_pb.Cues[_pb.AbB].E) : xa;
        Canvas.SetLeft(AbBand, xa); Canvas.SetTop(AbBand, y - 3); AbBand.Width = Math.Max(2, xb - xa);
        Canvas.SetLeft(AbMarkA, xa - 3); Canvas.SetTop(AbMarkA, y - 18);
        Canvas.SetLeft(AbMarkB, xb - 3); Canvas.SetTop(AbMarkB, y - 18);
        AbMarkB.Visibility = AbOn ? Visibility.Visible : Visibility.Collapsed;
        AbMarks.Visibility = Visibility.Visible;
    }

    void Loop_Click(object s, RoutedEventArgs e)
    {
        _pb.Loop = !_pb.Loop; SetOn(BLoop, _pb.Loop);
        if (_pb.Loop) ClearAb();   // 한 문장 반복 and 구간 반복 are one or the other
        _settings.LoopLine = _pb.Loop; _settings.Save();
        if (_pb.Loop && _pb.Target < 0 && _pb.Cues.Count > 0) _pb.Target = Math.Max(0, Ref());
    }
    void Stop_Click(object s, RoutedEventArgs e) { _pb.StopEach = !_pb.StopEach; SetOn(BStop, _pb.StopEach); _settings.StopEach = _pb.StopEach; _settings.Save(); }
    // ---------- 대사 없는 부분 건너뛰기 ----------
    int _respectNext = -1;   // the next speech cue after a manual seek into a gap: that gap is left alone

    int NextSpeech(double t)
    {
        for (int k = 0; k < _pb.Cues.Count; k++) if (!_pb.Cues[k].Noise && _pb.Cues[k].S > t + 0.05) return k;
        return -1;
    }
    void RespectGapAt(double t) => _respectNext = IdxAt(t) is int i && i >= 0 && !_pb.Cues[i].Noise ? -1 : NextSpeech(t);

    /// <summary>While playing: from a ≥ 3 s stretch without dialogue, or a music / sound-tag row, to 0.3 s before the next line.</summary>
    void SkipSilence(double t, int i)
    {
        if (!_settings.SkipSilence || _media == null || !Playing || _dragging || _autoHold || _pb.Loop || AbOn || _pb.Cues.Count == 0) return;
        if (_pb.StopEach && _pb.Target >= 0) return;   // waiting at the end of a line
        if (i >= 0 && !_pb.Cues[i].Noise) { _respectNext = -1; return; }   // dialogue
        int n = NextSpeech(t);
        if (n < 0 || n == _respectNext) return;   // the end, or a gap the user chose
        if (i < 0)
        {
            if (_pb.Cues[n].S - t < 3) return;
            int p = n - 1; while (p >= 0 && _pb.Cues[p].Noise) p--;
            if (p >= 0 && t - _pb.Cues[p].E < 0.5) return;   // let the line finish
        }
        double to = Math.Max(0, _pb.Cues[n].S - 0.3);
        if (to <= t + 0.5) return;
        _media.Seek(to);
    }

    void ToggleSkipSilence()
    {
        _settings.SkipSilence = !_settings.SkipSilence; _settings.Save();
        SetStatus(_settings.SkipSilence ? "대사 없는 부분 건너뛰기 켬" : "대사 없는 부분 건너뛰기 끔");
    }

    // ---------- 반복 / 연속 재생 ----------
    static readonly string[] RepeatLabels = ["반복 끔", "연속 재생", "영상 반복", "목록 반복"];
    static readonly string[] RepeatIcons = ["\uE8EE", "\uE8E4", "\uE8ED", "\uE8EE"];

    void ShowRepeat()
    {
        int m = Math.Clamp(_pb.RepeatMode, 0, 3);
        RepeatText.Text = RepeatLabels[m]; RepeatIcon.Text = RepeatIcons[m];
        SetOn(BRepeat, m != 0);
    }
    void Repeat_Click(object s, RoutedEventArgs e)
    {
        _pb.RepeatMode = (Math.Clamp(_pb.RepeatMode, 0, 3) + 1) % 4; _settings.Save();
        ShowRepeat();
        UpdatePlPos();
        SetStatus(RepeatLabels[_pb.RepeatMode] + (_pb.RepeatMode is 1 or 3 && _pb.PlCtx == null ? " (재생목록 영상에서)" : ""));
    }


    /// <summary>The ordered set the video on screen is played from: a library section, else a stored playlist.</summary>
    PlayCtx? CurrentCtx()
    {
        if (_pb.PlCtx == null) return null;
        if (_pb.CtxOverride?.Id == _pb.PlCtx) return _pb.CtxOverride;
        var pl = PlaylistStore.Load().FirstOrDefault(p => p.Id == _pb.PlCtx);
        return pl == null ? null : new PlayCtx(pl.Id, pl.IsLocal ? pl.Title : "재생목록", pl.Items.Select(x => x.Id).ToList());
    }
    /// <summary>YouTube id, or the full path of a local file.</summary>
    string? CurrentItem => _pb.YtId ?? (_hist?.Kind == "file" ? _hist.Source : null);

    void UpdatePlPos()
    {
        var c = CurrentCtx();
        int i = c != null && CurrentItem is { } cur ? c.IndexOf(cur) : -1;
        PlPosText.Text = c != null && i >= 0 ? $"{c.Label} {i + 1}/{c.Items.Count}" : "";
        PlPosText.Visibility = PlPosText.Text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        BPrevVideo.Visibility = BNextVideo.Visibility = PlPosText.Visibility;
        BPrevVideo.IsEnabled = PlaybackState.CanStep(c, i, -1, ListWraps);
        BNextVideo.IsEnabled = PlaybackState.CanStep(c, i, +1, ListWraps);
    }

    /// <summary>Opens a library item (YouTube id or file path) as part of its section, so 연속 재생 and Shift+←/→ follow that order.</summary>
    public void OpenInContext(string item, PlayCtx ctx)
    {
        _pb.CtxOverride = ctx;
        if (PlayCtx.IsPath(item))
        {
            if (!File.Exists(item)) { MessageBox.Show(this, "파일을 찾을 수 없어요:\n" + item, "라이브러리", MessageBoxButton.OK, MessageBoxImage.Warning); return; }
            LoadVideo(item); _pb.PlCtx = ctx.Id; UpdatePlPos();
        }
        else _ = OpenYouTubeAsync(item, ctx.Id);
    }

    /// <summary>The next (dir 1) or previous (-1) video of the list on screen; false when there is none.</summary>
    /// <summary>play: start the opened video (end of video, or moving while playing); false opens it paused.</summary>
    bool NextVideo(int dir, bool wrap, bool? play = null)
    {
        if (CurrentCtx() is not { } c || CurrentItem is not { } cur) return false;
        int i = c.IndexOf(cur);
        if (i < 0) return false;
        int n = PlaybackState.Step(i, c.Items.Count, dir, wrap);
        if (n < 0) return false;
        var next = c.Items[n];
        if (PlayCtx.IsPath(next) && !File.Exists(next)) return false;
        bool go = play ?? (Playing || _media == _yt && _autoHold && !_holdPaused);   // a YouTube video still waiting to start counts as playing
        Log($"{c.Label} {(dir > 0 ? "next" : "previous")}: {n + 1}/{c.Items.Count} {(go ? "play" : "paused")}");
        SaveHistory(force: true);
        _pb.Next = go;
        if (PlayCtx.IsPath(next)) { LoadVideo(next); _pb.PlCtx = c.Id; UpdatePlPos(); }
        else _ = OpenYouTubeAsync(next, c.Id);
        return true;
    }
    bool ListWraps => _pb.RepeatMode == 3;
    void PrevVideo_Click(object s, RoutedEventArgs e) => NextVideo(-1, ListWraps);
    void NextVideo_Click(object s, RoutedEventArgs e) => NextVideo(1, ListWraps);

    /// <summary>The video reached its end (YouTube state 0 / MediaEnded).</summary>
    void VideoEnded()
    {
        if (_media == null) return;
        if (_pb.Loop && _pb.Target >= 0 && _pb.Target < _pb.Cues.Count) { Go(_pb.Target); return; }   // 한 문장 반복 on the last line
        if (AbOn) { Go(_pb.AbA); return; }   // 구간 반복 that runs to the end of the video: no next video
        switch (_pb.RepeatMode)
        {
            case 2: _pb.Target = -1; _media.Seek(0); RespectGapAt(0); Play(); return;
            case 1 or 3: NextVideo(1, wrap: _pb.RepeatMode == 3, play: true); return;
        }
    }

    void Slow_Click(object s, RoutedEventArgs e) => SetRateIdx((_rateIdx + 1) % Rates.Length);
    void SetRateIdx(int i, bool save = true)
    {
        _rateIdx = i;
        if (save) { _settings.RateIdx = i; _settings.Save(); }
        double r = Rates[i];
        _media?.SetRate(r);
        SlowText.Text = i == 0 ? "느리게" : $"느리게 {r:0.##}×";
        SetOn(BSlow, i != 0);
    }
    void En_Click(object s, RoutedEventArgs e) { _showEn = !_showEn; SetOn(BEn, _showEn); _settings.ShowEn = _showEn; _settings.Save(); }
    void Ko_Click(object s, RoutedEventArgs e)
    {
        _showKo = !_showKo; SetOn(BKo, _showKo); _settings.ShowKo = _showKo; _settings.Save();
        foreach (var c in _pb.Cues) c.KoVisibility = _showKo ? Visibility.Visible : Visibility.Hidden;
    }
    void NoticeClose_Click(object s, RoutedEventArgs e) => NoticeBar.Visibility = Visibility.Collapsed;
    void FromStart_Click(object s, RoutedEventArgs e) => FromStart();
    void Video_Click(object s, MouseButtonEventArgs e) => TogglePlay();

    // ---------- volume ----------
    bool _loadingVol;
    readonly DispatcherTimer _volHide = new() { Interval = TimeSpan.FromSeconds(1.5) };

    void ApplyVolume(bool save = true)
    {
        _local.SetVolume(_settings.Volume, _settings.Muted);
        if (_yt.Ready) _yt.SetVolume(_settings.Volume, _settings.Muted);
        ShowMute();
        VolText.Text = _settings.Muted ? "0%" : $"{_settings.Volume}%";
        _volHide.Stop(); _volHide.Tick -= HideVol; _volHide.Tick += HideVol; _volHide.Start();
        if (save) { try { var f = AppSettings.Load(); f.Volume = _settings.Volume; f.Muted = _settings.Muted; f.Save(); } catch { } }
    }
    static readonly int[] BoostSteps = [0, 6, 12, 18, 24, 30];
    void ShowBoost() => BBoost.Content = _settings.BoostDb > 0 ? $"키우기 +{_settings.BoostDb}dB" : "키우기 끔";
    void Boost_Click(object s, RoutedEventArgs e)
    {
        var i = Array.IndexOf(BoostSteps, _settings.BoostDb);
        _settings.BoostDb = BoostSteps[(i + 1) % BoostSteps.Length];
        ShowBoost();
        _yt.SetBoost(_settings.BoostDb);
        try { var f = AppSettings.Load(); f.BoostDb = _settings.BoostDb; f.Save(); } catch { }
    }
    void HideVol(object? s, EventArgs e) { _volHide.Stop(); VolText.Text = ""; }
    void ShowMute() => MuteIcon.Text = _settings.Muted || _settings.Volume == 0 ? "\uE74F" : "\uE767";

    void Vol_ValueChanged(object s, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_loadingVol) return;
        _settings.Volume = (int)Math.Round(e.NewValue);
        if (_settings.Muted && _settings.Volume > 0) _settings.Muted = false;   // moving the slider unmutes
        ApplyVolume();
    }
    void StepVolume(int d)
    {
        _settings.Muted = false;
        VolSlider.Value = Math.Clamp(_settings.Volume + d, 0, 100);   // → Vol_ValueChanged
        ApplyVolume();
    }
    void ToggleMute() { _settings.Muted = !_settings.Muted; ApplyVolume(); }
    void Mute_Click(object s, RoutedEventArgs e) => ToggleMute();

    double _openAt = -1;   // next open: start paused here (a 단어장 line)
    /// <summary>Open the video a 단어장 line came from, paused at that line. False when the file is gone.</summary>
    public bool OpenContext(VocabCtx c)
    {
        if (c.VideoId != null) { _openAt = c.T; _ = OpenYouTubeAsync(c.VideoId); return true; }
        if (c.Source != null && File.Exists(c.Source)) { _openAt = c.T; LoadVideo(c.Source); return true; }
        MessageBox.Show(this, "영상을 찾을 수 없어요", "단어장", MessageBoxButton.OK, MessageBoxImage.Warning);
        return false;
    }
    void ApplyOpenAt()
    {
        if (_pb.Next is { } play)   // 연속 재생 / 이전·다음 영상: keep playing, or stay paused if it was paused
        {
            _pb.Next = null;
            if (play) { _holdPaused = false; _pb.PlayNext = true; }
            else { _holdPaused = true; _pb.PlayNext = false; if (_resumeAt < 0) _resumeAt = 0; }
        }
        if (_openAt < 0) return;
        _resumeAt = Math.Max(0, _openAt - 0.5); _holdPaused = true; _openAt = -1;
    }
    /// <summary>Modifier keys for the window's key handler (a test seam: Keyboard.Modifiers reads the physical keyboard).</summary>
    internal static Func<ModifierKeys> Mods = () => Keyboard.Modifiers;

    // ---------- seek bar ----------
    // The Slider marks track clicks as handled before ordinary handlers run, so its mouse events are hooked with
    // handledEventsToo and the bar is driven by hand: press anywhere → jump there, drag → follow, release → seek.
    void HookSeekBar()
    {
        Seek.AddHandler(PreviewMouseLeftButtonDownEvent, new MouseButtonEventHandler(Seek_Down), true);
        Seek.AddHandler(PreviewMouseMoveEvent, new MouseEventHandler(Seek_Move), true);
        Seek.AddHandler(PreviewMouseLeftButtonUpEvent, new MouseButtonEventHandler(Seek_Up), true);
        Seek.LostMouseCapture += (_, _) => { if (_dragging) EndSeekDrag(); };
    }
    double SeekValueAt(MouseEventArgs e)
    {
        if (Seek.Template.FindName("PART_Track", Seek) is System.Windows.Controls.Primitives.Track tr && tr.ActualWidth > 0)
            return Math.Clamp(tr.ValueFromPoint(e.GetPosition(tr)), Seek.Minimum, Seek.Maximum);
        return Math.Clamp(e.GetPosition(Seek).X / Math.Max(1, Seek.ActualWidth) * Seek.Maximum, Seek.Minimum, Seek.Maximum);
    }
    void Seek_Down(object s, MouseButtonEventArgs e)
    {
        if (_media == null || Seek.Maximum <= 1) return;
        _dragging = true;
        Seek.Value = SeekValueAt(e);
        Seek.CaptureMouse();
        e.Handled = true;
    }
    void Seek_Move(object s, MouseEventArgs e)
    {
        if (_dragging && e.LeftButton == MouseButtonState.Pressed) Seek.Value = SeekValueAt(e);
    }
    void Seek_Up(object s, MouseButtonEventArgs e)
    {
        if (!_dragging) return;
        Seek.Value = SeekValueAt(e);
        e.Handled = true;
        EndSeekDrag();
    }
    void EndSeekDrag()
    {
        _dragging = false; _pb.Target = -1;
        if (AbOn && (Seek.Value < _pb.Cues[_pb.AbA].S - Pre - 0.5 || Seek.Value > _pb.Cues[_pb.AbB].E + Post + 0.5)) ClearAb();   // left the range
        if (Seek.IsMouseCaptured) Seek.ReleaseMouseCapture();
        _media?.Seek(Seek.Value);
        RespectGapAt(Seek.Value);
    }
    void Seek_ValueChanged(object s, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_dragging) TimeText.Text = $"{Util.Fmt(Seek.Value)} / {Util.Fmt(Seek.Maximum)}";
    }

    // ---------- local media events ----------
    void Player_MediaOpened(object s, RoutedEventArgs e)
    {
        _local.SetVolume(_settings.Volume, _settings.Muted);
        if (_rateIdx != 0) _local.SetRate(Rates[_rateIdx]);
        if (Player.NaturalDuration.HasTimeSpan) _local.Duration = Player.NaturalDuration.TimeSpan.TotalSeconds;
        if (_hist != null && _local.Duration > 0) _hist.Duration = _local.Duration;
        if (_pauseOnOpen)
        {
            _pauseOnOpen = false;
            if (_resumeAt >= 0 && _holdPaused) { _holdPaused = false; ShowResumeNotice(_resumeAt); Player.Pause(); _local.MarkPaused(); _local.Seek(_resumeAt); }
            else if (_resumeAt >= 0) { ShowResumeNotice(_resumeAt); _local.Seek(_resumeAt); _local.Play(); }
            else if (_pb.PlayNext) { _pb.PlayNext = false; _local.Seek(0); _local.Play(); }
            else { Player.Pause(); _local.MarkPaused(); _local.Seek(0); }
        }
        if (Environment.GetEnvironmentVariable("EP_AUTOTEST") == "1")
            new DispatcherTimer(TimeSpan.FromSeconds(1), DispatcherPriority.Normal, (t, _) =>
            {
                ((DispatcherTimer)t!).Stop();
                if (_pb.Cues.Count > 8) Go(8);   // like clicking a sentence in the list
                new DispatcherTimer(TimeSpan.FromSeconds(5), DispatcherPriority.Normal, (t2, _) => { ((DispatcherTimer)t2!).Stop(); Close(); }, Dispatcher).Start();
            }, Dispatcher).Start();
    }
    void Player_MediaEnded(object s, RoutedEventArgs e)
    {
        SaveHistory(force: true);
        if (_pb.Loop && _pb.Target >= 0 || AbOn || _pb.RepeatMode == 2) { VideoEnded(); return; }
        if (_pb.RepeatMode is 1 or 3 && NextVideo(1, wrap: _pb.RepeatMode == 3, play: true)) return;   // a file in a library list
        _local.Pause(); _local.Seek(0); _pb.Target = -1;
    }
    void Player_MediaFailed(object s, ExceptionRoutedEventArgs e)
    {
        EmptyText.Text = "영상을 열지 못했어요: " + e.ErrorException.Message;
        EmptyText.Visibility = Visibility.Visible;
    }
}
