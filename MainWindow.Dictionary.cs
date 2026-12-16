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

/// <summary>MainWindow, part: the dictionary panel: word lookup, 문맥 뜻, AI 풀이, and picking words on the subtitles.</summary>
public partial class MainWindow
{
    // ---------- English dictionary (Naver, shown in our own panel) ----------
    int _dictSeq;
    string? _dictAudio;
    System.Windows.Media.MediaPlayer? _dictPlayer;

    /// <summary>restore: reopening the panel at start (not saved to the 단어장, no AI 풀이).</summary>
    async void LookUp(string word, VocabCtx? ctx = null, bool restore = false)
    {
        word = word.Trim();
        if (word.Length == 0) return;
        if (!_settings.DictOpen || _settings.DictWord != word) { _settings.DictOpen = true; _settings.DictWord = word; _settings.Save(); }
        int seq = ++_dictSeq;
        DictSaved.Visibility = Visibility.Collapsed;
        DictBox.Text = word;
        DictWord.Text = word; DictPhon.Text = ""; DictFreq.Text = ""; BDictAudio.Visibility = Visibility.Collapsed; _dictAudio = null;
        DictBody.Inlines.Clear();
        _ctxCts?.Cancel(); _ctxCts = null; DictCtx.Inlines.Clear(); DictCtx.Visibility = Visibility.Collapsed; _dEntry = null;
        DictPanel.Visibility = Visibility.Visible;
        DictEntry? e;
        try { e = await NaverDict.LookUpBestAsync(word); }
        catch (Exception ex)
        {
            if (seq != _dictSeq) return;
            Log("dictionary: " + ex.Message);
            DictBody.Inlines.Clear(); DictBody.Inlines.Add(new System.Windows.Documents.Run("사전에 연결하지 못했어요") { Foreground = DimBrush });
            return;
        }
        if (seq != _dictSeq) return;   // a newer lookup is on the way
        DictBody.Inlines.Clear();
        if (e == null)
        {
            await NoEntry(word, ctx, seq, save: !restore);   // the panel restored at startup doesn't count as a new lookup   // a phrase or sentence the dictionary doesn't have: each word's meaning + [AI 풀이]
            return;
        }
        // a British spelling found under the American one: "disorganised (= disorganized)"
        bool alias = !string.Equals(e.Word, word, StringComparison.OrdinalIgnoreCase) && !word.Contains(' ')
            && NaverDict.UsVariants(word).Contains(e.Word.ToLowerInvariant());
        DictWord.Text = alias ? $"{word} (= {e.Word})" : e.Word; DictPhon.Text = e.Phonetic ?? ""; DictFreq.Text = "   " + WordFreq.Label(e.Word);
        if (e.EnEn)   // no Korean meaning anywhere: the English definition, marked, with [AI 풀이]
        {
            DictBody.Inlines.Add(new System.Windows.Documents.Run("영영 풀이") { Foreground = OnBg, FontSize = 12 });
            DictBody.Inlines.Add(new System.Windows.Documents.LineBreak());
        }
        // 문맥 뜻: kept from an earlier click, or read off the Korean subtitle — known before the word is saved
        CtxMeaning? cm = null;
        bool inLine = !e.EnEn && ctx is { En.Length: > 0 };
        if (inLine)
        {
            cm = ContextSense.Cached(e.Word, ctx!);
            if (cm == null && ContextSense.FromTranslation(e, ctx!.Ko) is { } h) { cm = h; ContextSense.Remember(e.Word, ctx, h); }
            if (cm != null) ctx!.Sense = cm.Meaning;
        }
        if (!e.EnEn && !restore) try { VocabStore.Add(e, ctx); DictSaved.Visibility = Visibility.Visible; } catch (Exception ex) { Log("vocab: " + ex.Message); }
        _dictAudio = e.Audio; BDictAudio.Visibility = e.Audio != null ? Visibility.Visible : Visibility.Collapsed;
        _dEntry = e; _dOthers = false;
        bool ask = inLine && cm == null && CanAskContext();
        ShowCtx(cm, ask);
        RenderSenses(e, cm?.Sense ?? -1);
        if (e.EnEn) AddAiButton(word, ctx, seq);
        if (ask) _ = AskContextAsync(seq, e.Word, ctx!, e.Senses.SelectMany(x => x.Means).ToList(), e);
    }

    // ---------- 문맥 뜻 ----------
    DictEntry? _dEntry;          // the entry on screen (for 다른 뜻 펼치기)
    int _dSense = -1;            // its meaning that fits the line
    bool _dOthers;               // 다른 뜻 shown
    CancellationTokenSource? _ctxCts;

    bool CanAskContext() => _settings.ContextAi && (ContextSense.Override != null || ExplainBackend() != null);

    /// <summary>"이 문장에서: 통행증, 출입증 (명사)" and why, or "문맥 확인 중" while the AI is asked.</summary>
    void ShowCtx(CtxMeaning? cm, bool pending)
    {
        DictCtx.Inlines.Clear();
        if (cm == null && !pending) { DictCtx.Visibility = Visibility.Collapsed; return; }
        DictCtx.Inlines.Add(new System.Windows.Documents.Run("이 문장에서  ") { Foreground = OnBg, FontSize = 12 });
        if (cm == null) DictCtx.Inlines.Add(new System.Windows.Documents.Run("문맥 확인 중") { Foreground = DimBrush });
        else
        {
            DictCtx.Inlines.Add(new System.Windows.Documents.Run(cm.Meaning) { Foreground = KoBrush, FontWeight = FontWeights.Bold, FontSize = 14 });
            if (cm.Pos.Length > 0) DictCtx.Inlines.Add(new System.Windows.Documents.Run($"  ({cm.Pos})") { Foreground = DimBrush });
            if (cm.Why.Length > 0)
            {
                DictCtx.Inlines.Add(new System.Windows.Documents.LineBreak());
                DictCtx.Inlines.Add(new System.Windows.Documents.Run(cm.Why) { Foreground = DimBrush, FontSize = 12 });
            }
        }
        DictCtx.Visibility = Visibility.Visible;
    }

    /// <summary>The dictionary meanings: the one that fits the line first (lit), the rest under "다른 뜻"; all of them when none is known.</summary>
    void RenderSenses(DictEntry e, int fit)
    {
        _dSense = fit;
        var keep = DictBody.Inlines.FirstOrDefault() is System.Windows.Documents.Run { Text: "영영 풀이" };
        DictBody.Inlines.Clear();
        if (keep) { DictBody.Inlines.Add(new System.Windows.Documents.Run("영영 풀이") { Foreground = OnBg, FontSize = 12 }); DictBody.Inlines.Add(new System.Windows.Documents.LineBreak()); }
        var flat = e.Senses.SelectMany(x => x.Means.Select(m => (x.Pos, m))).ToList();
        void Line(IEnumerable<(string pos, string m, int n)> items)
        {
            foreach (var g in items.GroupBy(x => x.pos))
            {
                if (DictBody.Inlines.Count > 0 && DictBody.Inlines.LastInline is not System.Windows.Documents.LineBreak) DictBody.Inlines.Add(new System.Windows.Documents.LineBreak());
                if (g.Key.Length > 0) DictBody.Inlines.Add(new System.Windows.Documents.Run(g.Key + "  ") { Foreground = OnBg });
                DictBody.Inlines.Add(new System.Windows.Documents.Run(string.Join("  ", g.Select(x => $"{x.n}. {x.m}"))));
            }
        }
        var all = flat.Select((x, i) => (x.Pos, x.m, n: i + 1)).ToList();
        if (fit >= 0 && fit < all.Count && all.Count > 1)
        {
            var (pos, m, n) = all[fit];
            if (DictBody.Inlines.Count > 0 && DictBody.Inlines.LastInline is not System.Windows.Documents.LineBreak) DictBody.Inlines.Add(new System.Windows.Documents.LineBreak());
            if (pos.Length > 0) DictBody.Inlines.Add(new System.Windows.Documents.Run(pos + "  ") { Foreground = OnBg });
            DictBody.Inlines.Add(new System.Windows.Documents.Run($"{n}. {m}") { Background = new SolidColorBrush(Color.FromRgb(0x3A, 0x33, 0x18)), Foreground = KoBrush });
            DictBody.Inlines.Add(new System.Windows.Documents.LineBreak());
            var more = new System.Windows.Documents.Hyperlink(new System.Windows.Documents.Run(_dOthers ? "다른 뜻 접기 ▴" : $"다른 뜻 {all.Count - 1}개 ▾"))
                { Foreground = DimBrush, TextDecorations = null, Cursor = Cursors.Hand, FontSize = 12 };
            more.Click += (_, _) => { _dOthers = !_dOthers; if (_dEntry is { } d) RenderSenses(d, _dSense); };
            DictBody.Inlines.Add(more);
            if (_dOthers) { DictBody.Inlines.Add(new System.Windows.Documents.LineBreak()); Line(all.Where((_, i) => i != fit)); }
        }
        else Line(all);
        if (e.Example != null && (fit < 0 || _dOthers))
        {
            DictBody.Inlines.Add(new System.Windows.Documents.LineBreak());
            DictBody.Inlines.Add(new System.Windows.Documents.Run(e.Example) { FontFamily = new FontFamily("Arial"), FontStyle = FontStyles.Italic, Foreground = DimBrush });
            if (e.ExampleKo != null) { DictBody.Inlines.Add(new System.Windows.Documents.LineBreak()); DictBody.Inlines.Add(new System.Windows.Documents.Run(e.ExampleKo) { Foreground = KoBrush }); }
        }
    }

    /// <summary>
    /// The AI's 문맥 뜻 for a word whose meaning the Korean subtitle doesn't show. Waits a moment first (a quick next click
    /// asks for that word instead), and a newer click cancels the question. The answer is kept: a second click never asks again.
    /// </summary>
    async Task AskContextAsync(int seq, string word, VocabCtx ctx, List<string> means, DictEntry? e)
    {
        _ctxCts?.Cancel();
        var cts = _ctxCts = new CancellationTokenSource();
        CtxMeaning? cm = null;
        try
        {
            await Task.Delay(ContextDebounceMs, cts.Token);
            if (seq != _dictSeq) return;
            var be = ContextSense.Override == null ? ExplainBackend() : null;
            var sw = Stopwatch.StartNew();
            cm = await ContextSense.AskAsync(be, word, ctx, means, cts.Token);
            if (cm != null) Log($"문맥 뜻 \"{word}\" in {sw.Elapsed.TotalSeconds:F1}s{(be != null ? " (" + be.Name + ")" : "")}{(be is ClaudeApiBackend a ? $" ${a.Total:0.0000}" : "")}");
        }
        catch (OperationCanceledException) { return; }
        catch (Exception ex) { Log("문맥 뜻: " + ex.Message); }
        if (cm != null) try { VocabStore.SetSense(word, ctx, cm.Meaning); } catch (Exception ex) { Log("vocab: " + ex.Message); }
        if (seq != _dictSeq || cts.IsCancellationRequested) return;
        ShowCtx(cm, false);
        if (e != null && cm != null) RenderSenses(e, cm.Sense);
    }
    internal static int ContextDebounceMs = 250;

    void DictAudio_Click(object s, RoutedEventArgs e)
    {
        if (_dictAudio == null) return;
        _dictPlayer ??= new System.Windows.Media.MediaPlayer();
        _dictPlayer.Open(new Uri(_dictAudio));
        _dictPlayer.Play();
    }

    void DictSearch_Click(object s, RoutedEventArgs e) => LookUp(DictBox.Text);

    // ---------- AI 풀이 ----------
    /// <summary>A fast model of an engine that is installed and signed in: Claude Code Haiku, else Antigravity's light model, else the chosen engine's first model.</summary>
    ILlmBackend? ExplainBackend()
    {
        string? p;
        if (Engines.Usable("cli")) return MakeBackend("cli", AppSettings.Models[0], out p);
        if (Engines.Usable("agy")) return MakeBackend("agy", AppSettings.AgyModels.FirstOrDefault(m => m.Key.EndsWith("-low")) ?? AppSettings.AgyModels[0], out p);
        var be = _settings.Backend;
        if (!Engines.Usable(be)) return null;
        return MakeBackend(be, be == "api" ? AppSettings.Models[0] : AppSettings.ModelsFor(be)[0], out p, structured: false);
    }

    /// <summary>
    /// No dictionary entry: each word's short meaning (particular → 특정한 · occasion → 경우, 때) and an [AI 풀이] button.
    /// The AI is only called on that button (an explanation already made for this line is shown right away).
    /// </summary>
    async Task NoEntry(string text, VocabCtx? ctx, int seq, string? note = null, bool save = true)
    {
        DictBody.Inlines.Clear();
        if (note != null) { DictBody.Inlines.Add(new System.Windows.Documents.Run(note) { Foreground = DimBrush }); DictBody.Inlines.Add(new System.Windows.Documents.LineBreak()); }
        if (Explainer.Cached(text, ctx?.En) != null && note == null) { await ExplainInPanel(text, ctx, seq, save); return; }
        var words = System.Text.RegularExpressions.Regex.Matches(text, @"[A-Za-z][A-Za-z'’\-]*").Select(m => m.Value)
            .Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        var shown = words.Count > 1 ? words.Where(w => !NaverDict.IsFiller(w)).Take(8).ToList() : [];
        var parts = new List<(string w, string mean)>();
        // a dragged phrase in a line: its 문맥 뜻 too (kept, or asked once the words' meanings are in)
        bool inLine = note == null && save && ctx is { En.Length: > 0 } && words.Count > 0 && (text.Trim().Contains(' ') || WordFreq.Rank(text) != int.MaxValue);
        CtxMeaning? pcm = inLine ? ContextSense.Cached(text, ctx!) : null;
        bool ask = inLine && pcm == null && CanAskContext();
        if (inLine) ShowCtx(pcm, ask);
        if (shown.Count > 0)
        {
            var found = await Task.WhenAll(shown.Select(async w =>
            {
                try
                {
                    var lw = w.ToLowerInvariant();
                    foreach (var v in new[] { WordFreq.Lemma(lw), lw.EndsWith('s') && !lw.EndsWith("ss") ? lw[..^1] : lw, lw }.Distinct())
                        if (await NaverDict.LookUpBestAsync(v) is { EnEn: false } hit && hit.Senses.SelectMany(x => x.Means).Any(x => ShortMeaning(x).Length > 0)) return hit;
                    return null;
                }
                catch { return null; }
            }));
            if (seq != _dictSeq) return;
            for (int i = 0; i < shown.Count; i++)
                if (found[i] is { EnEn: false } f && f.Senses.SelectMany(x => x.Means).Select(ShortMeaning).Where(x => x.Length > 0).Distinct().Take(2).ToList() is { Count: > 0 } ms)
                    parts.Add((f.Word, string.Join(", ", ms)));
        }
        if (parts.Count > 0)
        {
            for (int i = 0; i < parts.Count; i++)
            {
                if (i > 0) DictBody.Inlines.Add(new System.Windows.Documents.LineBreak());
                var link = new System.Windows.Documents.Hyperlink(new System.Windows.Documents.Run(parts[i].w)) { Foreground = OnBg, TextDecorations = null, Cursor = Cursors.Hand, ToolTip = parts[i].w + " 찾기" };
                string w = parts[i].w;
                link.Click += (_, _) => LookUp(w, ctx);
                DictBody.Inlines.Add(link);
                DictBody.Inlines.Add(new System.Windows.Documents.Run(" → " + parts[i].mean));
            }
        }
        else if (note == null) DictBody.Inlines.Add(new System.Windows.Documents.Run("사전에 없는 말이에요") { Foreground = DimBrush });
        if (ask && seq == _dictSeq) _ = AskContextAsync(seq, text, ctx!, parts.Select(x => $"{x.w}: {x.mean}").ToList(), null);
        // [AI 풀이]: a phrase, or a single word that is English (not a typo or a name)
        bool worth = text.Trim().Contains(' ') || WordFreq.Rank(text) != int.MaxValue;
        if (!worth) return;
        AddAiButton(text, ctx, seq);
    }

    /// <summary>[AI 풀이] under the dictionary text: the AI is only called when it is pressed.</summary>
    void AddAiButton(string text, VocabCtx? ctx, int seq)
    {
        bool can = Explainer.Override != null || ExplainBackend() != null;
        var b = new Button
        {
            Content = "AI 풀이", Padding = new Thickness(10, 1, 10, 1), Margin = new Thickness(0, 6, 0, 0), FontSize = 12, Focusable = false,
            IsEnabled = can, ToolTip = can ? "이 대사 속 뜻을 AI가 짧게 풀이 (설정의 번역 엔진 사용)" : "쓸 수 있는 AI 엔진이 없어요 (설정에서 로그인)",
        };
        ToolTipService.SetShowOnDisabled(b, true);
        b.Click += async (_, _) => { if (seq == _dictSeq) await ExplainInPanel(text, ctx, seq); };
        DictBody.Inlines.Add(new System.Windows.Documents.LineBreak());
        DictBody.Inlines.Add(new System.Windows.Documents.InlineUIContainer(b) { BaselineAlignment = BaselineAlignment.Center });
    }

    /// <summary>A dictionary meaning cut to its core: "(어떤 일이 일어나는 특정한) 때, 경우" → "때".</summary>
    static string ShortMeaning(string m)
    {
        m = System.Text.RegularExpressions.Regex.Replace(m, @"\([^)]*\)|\[[^\]]*\]|\{[^}]*\}|=\S+|\.\.\.|…", " ");
        m = m.Split([',', ';', '/', '.'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).FirstOrDefault(x => x.Any(char.IsLetter)) ?? "";
        m = System.Text.RegularExpressions.Regex.Replace(m, @"\s+", " ").Trim(' ', '·', '-', '~');
        return m.Length > 12 ? m[..12] + "…" : m;
    }

    async Task ExplainInPanel(string phrase, VocabCtx? ctx, int seq, bool save = true)
    {
        var label = new System.Windows.Documents.Run("AI 풀이") { Foreground = OnBg, FontSize = 12 };
        DictBody.Inlines.Clear();
        DictBody.Inlines.Add(label); DictBody.Inlines.Add(new System.Windows.Documents.LineBreak());
        DictBody.Inlines.Add(new System.Windows.Documents.Run("풀이 중") { Foreground = DimBrush });
        Explanation? x = null;
        try
        {
            var be = Explainer.Override == null && Explainer.Cached(phrase, ctx?.En) == null ? ExplainBackend() : null;
            if (be == null && Explainer.Override == null && Explainer.Cached(phrase, ctx?.En) == null)
            {
                if (seq == _dictSeq) await NoEntry(phrase, ctx, seq, "쓸 수 있는 AI 엔진이 없어요 (설정에서 로그인)");
                return;
            }
            var sw = Stopwatch.StartNew();
            x = await Explainer.ExplainAsync(be, phrase, ctx?.En, CancellationToken.None);
            Log($"AI 풀이 \"{phrase}\" in {sw.Elapsed.TotalSeconds:F1}s{(be != null ? " (" + be.Name + ")" : "")}{(be is ClaudeApiBackend a ? $" ${a.Total:0.0000}" : "")}");
        }
        catch (Exception ex) { Log("AI 풀이: " + ex.Message); }
        if (seq != _dictSeq) return;
        if (x == null) { await NoEntry(phrase, ctx, seq, "AI 풀이를 받지 못했어요. 잠시 뒤 다시 눌러 보세요"); return; }
        DictBody.Inlines.Clear();
        DictBody.Inlines.Add(label); DictBody.Inlines.Add(new System.Windows.Documents.LineBreak());
        DictBody.Inlines.Add(new System.Windows.Documents.Run(x.Meaning));
        if (x.Nuance.Length > 0) { DictBody.Inlines.Add(new System.Windows.Documents.LineBreak()); DictBody.Inlines.Add(new System.Windows.Documents.Run(x.Nuance) { Foreground = DimBrush }); }
        if (x.Literal.Length > 0) { DictBody.Inlines.Add(new System.Windows.Documents.LineBreak()); DictBody.Inlines.Add(new System.Windows.Documents.Run("직역: " + x.Literal) { Foreground = DimBrush }); }
        if (ctx is { En.Length: > 0 })
        {
            DictBody.Inlines.Add(new System.Windows.Documents.LineBreak());
            DictBody.Inlines.Add(new System.Windows.Documents.Run(ctx.En) { FontFamily = new FontFamily("Arial"), FontStyle = FontStyles.Italic, Foreground = DimBrush });
        }
        if (x.Ko.Length > 0) { DictBody.Inlines.Add(new System.Windows.Documents.LineBreak()); DictBody.Inlines.Add(new System.Windows.Documents.Run(x.Ko) { Foreground = KoBrush }); }
        DictFreq.Text = "   " + WordFreq.Label(phrase);
        if (save) try { VocabStore.AddAi(phrase, x, ctx); DictSaved.Visibility = Visibility.Visible; } catch (Exception ex) { Log("vocab: " + ex.Message); }
    }

    // ---------- 단어장 ----------
    VocabCtx CtxFor(Cue c)
    {
        int i = _pb.Cues.IndexOf(c);
        return new()
        {
            En = c.En, Ko = c.Pending ? "" : c.Ko, T = c.S, Index = i,
            Prev = i > 0 ? _pb.Cues[i - 1].En : "", Next = i >= 0 && i + 1 < _pb.Cues.Count ? _pb.Cues[i + 1].En : "",
            VideoId = _pb.YtId, Source = _hist?.Source, Title = _hist?.Title ?? "", Kind = _hist?.Kind ?? (_pb.YtId != null ? "youtube" : "local"),
        };
    }
    void DictClose_Click(object s, RoutedEventArgs e) { DictPanel.Visibility = Visibility.Collapsed; _settings.DictOpen = false; _settings.Save(); }
    void DictBox_KeyDown(object s, KeyEventArgs e)
    {
        if (e.Key == Key.Enter) { LookUp(DictBox.Text); e.Handled = true; }
        else if (e.Key == Key.Escape) { Keyboard.ClearFocus(); FocusManager.SetFocusedElement(this, this); e.Handled = true; }
    }

    // ---------- words of the English lines: hover highlight, click = word, drag = phrase ----------
    TextBlock? _hlTb; int _hlA = -1, _hlB = -1;
    TextBlock? _dragTb; int _dragFrom, _dragTo;

    void Highlight(TextBlock? tb, int a, int b)
    {
        if (tb == null || a < 0) { WordPick.Clear(_hlTb); _hlTb = null; _hlA = _hlB = -1; return; }
        if (tb == _hlTb && a == _hlA && b == _hlB) return;
        if (_hlTb != tb) WordPick.Clear(_hlTb);
        _hlTb = tb; _hlA = a; _hlB = b;
        WordPick.Show(tb, a, b);
    }

    void CancelWordDrag()
    {
        var tb = _dragTb; _dragTb = null;
        tb?.ReleaseMouseCapture();
        Highlight(null, -1, -1);
    }

    static TextBlock? EnLineFrom(object src, DependencyObject stop)
    {
        for (var d = src as DependencyObject; d != null && d != stop; d = d is Visual ? VisualTreeHelper.GetParent(d) : LogicalTreeHelper.GetParent(d))
            if (d is TextBlock { Tag: "en" } tb) return tb;
        return null;
    }

    bool WordDown(TextBlock tb, MouseButtonEventArgs e)
    {
        if (!WordDownAt(tb, e.GetPosition(tb))) return false;
        e.Handled = true;   // no item selection, no list drag-scrolling
        return true;
    }
    bool WordDownAt(TextBlock tb, Point p)
    {
        int k = WordPick.IndexAt(tb, p, false);
        if (k < 0) return false;
        _dragTb = tb; _dragFrom = _dragTo = k;
        tb.LostMouseCapture -= WordCaptureLost; tb.LostMouseCapture += WordCaptureLost;
        tb.CaptureMouse();
        Highlight(tb, k, k);
        return true;
    }
    void WordCaptureLost(object s, MouseEventArgs e) { if (_dragTb == s) { _dragTb = null; Highlight(null, -1, -1); } }

    void WordMove(TextBlock? over, MouseEventArgs e) => WordMoveAt(over, tb => e.GetPosition(tb));
    void WordMoveAt(TextBlock? over, Func<TextBlock, Point> pos)
    {
        if (_dragTb is { } d)
        {
            int k = WordPick.IndexAt(d, pos(d), true);
            if (k >= 0) { _dragTo = k; Highlight(d, Math.Min(_dragFrom, k), Math.Max(_dragFrom, k)); }
            return;
        }
        int w = over != null ? WordPick.IndexAt(over, pos(over), false) : -1;
        Highlight(w >= 0 ? over : null, w, w);
    }

    /// <summary>End of a press that started on a word: look up the word or the dragged phrase (the selection stays lit).</summary>
    bool WordUp(MouseButtonEventArgs e)
    {
        if (!WordUpCore()) return false;
        e.Handled = true;
        return true;
    }
    bool WordUpCore()
    {
        if (_dragTb is not { } tb) return false;
        _dragTb = null;
        tb.ReleaseMouseCapture();
        int a = Math.Min(_dragFrom, _dragTo), b = Math.Max(_dragFrom, _dragTo);
        var cue = tb == SubEn ? (IdxAt(Now) is int ci && ci >= 0 ? _pb.Cues[ci] : null) : tb.DataContext as Cue;
        if (WordPick.Text(tb, a, b) is { } text) LookUp(text, cue != null ? CtxFor(cue) : null);
        Highlight(tb, a, b);
        return true;
    }

    void CueList_Down(object s, MouseButtonEventArgs e) { if (EnLineFrom(e.OriginalSource, CueList) is { } tb) WordDown(tb, e); }
    void CueList_Move(object s, MouseEventArgs e) => WordMove(EnLineFrom(e.OriginalSource, CueList), e);
    void CueList_Leave(object s, MouseEventArgs e) { if (_dragTb == null && _hlTb != SubEn) Highlight(null, -1, -1); }

    void SubEn_Down(object s, MouseButtonEventArgs e) => WordDown(SubEn, e);
    void SubEn_Move(object s, MouseEventArgs e) => WordMove(SubEn, e);
    void SubEn_Up(object s, MouseButtonEventArgs e) => WordUp(e);
    void SubEn_Leave(object s, MouseEventArgs e) { if (_dragTb == null && _hlTb == SubEn) Highlight(null, -1, -1); }
    void SubEn_TextChanged(object? s, EventArgs e)
    {
        if (_dragTb == SubEn) CancelWordDrag();
        else if (_hlTb == SubEn) Highlight(null, -1, -1);
    }
}
