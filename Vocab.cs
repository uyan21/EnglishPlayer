using System.ComponentModel;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Windows;

namespace EnglishPlayer;

/// <summary>Where a word was looked up: the line on screen and the video.</summary>
public sealed class VocabCtx
{
    public string En { get; set; } = "";
    public string Ko { get; set; } = "";
    public string? VideoId { get; set; }
    public string? Source { get; set; }   // local file path or YouTube URL
    public string Title { get; set; } = "";
    public string Kind { get; set; } = "";   // youtube / local
    public double T { get; set; } = -1;
    /// <summary>The line's number in the video (-1 = unknown).</summary>
    public int Index { get; set; } = -1;
    /// <summary>What the word meant in this line (문맥 뜻), "" = not known.</summary>
    public string Sense { get; set; } = "";
    /// <summary>The lines around it, for the 문맥 뜻 question only.</summary>
    [JsonIgnore] public string Prev { get; set; } = "";
    [JsonIgnore] public string Next { get; set; } = "";
}

/// <summary>A context line drawn with the looked-up word or phrase highlighted.</summary>
public sealed class VocabCtxRow
{
    public VocabCtx C { get; }
    public string Before { get; } = "";
    public string Hit { get; } = "";
    public string After { get; } = "";
    public string Ko => C.Ko;
    public string Sense => C.Sense.Length > 0 ? "이 장면: " + C.Sense : "";
    public Visibility SenseVisible => C.Sense.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
    public Visibility KoVisible => C.Ko.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
    public string Where => (C.Title.Length > 0 ? C.Title : C.Kind == "local" ? System.IO.Path.GetFileName(C.Source ?? "") : "") + (C.T >= 0 ? " · " + Util.Fmt(C.T) : "");

    public VocabCtxRow(VocabCtx c, string word)
    {
        C = c;
        var m = Find(c.En, word);
        if (m == null) { Before = c.En; return; }
        Before = c.En[..m.Index]; Hit = m.Value; After = c.En[(m.Index + m.Length)..];
    }
    /// <summary>The phrase as written, else with inflected words (gave up → give up keeps "ga"): each word's stem followed by letters.</summary>
    static System.Text.RegularExpressions.Match? Find(string en, string word)
    {
        var words = word.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (words.Length == 0) return null;
        var exact = System.Text.RegularExpressions.Regex.Match(en, @"\b" + string.Join(@"\W+", words.Select(System.Text.RegularExpressions.Regex.Escape)) + @"\b", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        if (exact.Success) return exact;
        var loose = System.Text.RegularExpressions.Regex.Match(en, @"\b" + string.Join(@"\W+", words.Select(w => System.Text.RegularExpressions.Regex.Escape(w.Length > 4 ? w[..^2] : w.Length > 2 ? w[..^1] : w) + @"[\w'’]*")),
            System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        return loose.Success ? loose : null;
    }
}

public sealed class VocabEntry : INotifyPropertyChanged
{
    public string Word { get; set; } = "";
    public string Phonetic { get; set; } = "";
    public string Meaning { get; set; } = "";
    /// <summary>"" = dictionary, "AI" = AI 풀이.</summary>
    public string Source { get; set; } = "";
    public DateTime First { get; set; }
    public DateTime Last { get; set; }
    public int Count { get; set; }
    bool _learned;
    public bool Learned { get => _learned; set { _learned = value; Changed(nameof(Learned)); Changed(nameof(RowOpacity)); } }
    public List<VocabCtx> Contexts { get; set; } = new();
    DateTime? _copiedAt;
    /// <summary>When it was hand-copied into a notebook (옮겨 적기), UTC; null = not yet.</summary>
    public DateTime? CopiedAt { get => _copiedAt; set { _copiedAt = value; Changed(nameof(CopiedAt)); Changed(nameof(CopiedVisible)); } }

    [JsonIgnore] public Visibility CopiedVisible => CopiedAt != null ? Visibility.Visible : Visibility.Collapsed;
    /// <summary>Up to 3 short meanings for paper: dictionary senses split on ';' / ',', AI notes without the bracketed nuance.</summary>
    [JsonIgnore] public string ShortMeaning
    {
        get
        {
            if (Contexts.LastOrDefault(c => c.Sense.Length > 0) is { } sc) return sc.Sense;   // what it meant where it was looked up
            var m = Source == "AI" ? System.Text.RegularExpressions.Regex.Replace(Meaning, @"\s*\([^()]*\)\s*$", "") : Meaning;
            var parts = m.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList();
            if (parts.Count == 1) parts = parts[0].Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList();
            return string.Join(", ", parts.Take(3));
        }
    }
    /// <summary>The latest line it was looked up in, word highlighted (옮겨 적기 예문).</summary>
    [JsonIgnore] public VocabCtxRow? Example => Ctx is { En.Length: > 0 } c ? new VocabCtxRow(c, Word) : null;
    [JsonIgnore] public bool HasExample => Ctx is { En.Length: > 0 };

    /// <summary>"pass — 통행증 (이 장면)" for the latest line with a 문맥 뜻.</summary>
    [JsonIgnore] public string SceneText => Contexts.LastOrDefault(c => c.Sense.Length > 0) is { } sc ? $"{Word} — {sc.Sense} (이 장면)" : "";
    [JsonIgnore] public Visibility SceneVisible => SceneText.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
    [JsonIgnore] public double RowOpacity => Learned ? 0.45 : 1;
    [JsonIgnore] public VocabCtx? Ctx => Contexts.LastOrDefault();
    [JsonIgnore] public string Info => (Source == "AI" ? "AI 풀이 · " : "") + $"{Count}번 · {Last.ToLocalTime():yyyy-MM-dd}";
    int _rank = -1;
    [JsonIgnore] public int Rank => _rank >= 0 ? _rank : _rank = WordFreq.Rank(Word);
    [JsonIgnore] public int Tier => WordFreq.Tier(Rank);
    [JsonIgnore] public string TierText => $"일상 {new string('●', Tier)} {WordFreq.Name(Tier)}";
    /// <summary>Where it was looked up, newest first (up to 3).</summary>
    [JsonIgnore] public List<VocabCtxRow> CtxRows => Contexts.Where(c => c.En.Length > 0).Reverse().Select(c => new VocabCtxRow(c, Word)).ToList();

    public event PropertyChangedEventHandler? PropertyChanged;
    void Changed(string p) => PropertyChanged?.Invoke(this, new(p));
}

/// <summary>Which words a print sheet / 옮겨 적기 shows (remembered in settings).</summary>
public sealed class SheetOptions
{
    public bool ExcludeLearned { get; set; } = true;
    /// <summary>0 오늘, 1 최근 7일, 2 전체 (by the last lookup).</summary>
    public int Period { get; set; } = 2;
    /// <summary>0 찾은 순 (first lookup, oldest first), 1 많이 찾은 순, 2 알파벳 순.</summary>
    public int Sort { get; set; }
    /// <summary>0 전체, 1 안 적은 단어만, 2 적은 단어만.</summary>
    public int Copied { get; set; }
    /// <summary>0 = no limit.</summary>
    public int Max { get; set; }
    /// <summary>0 작게, 1 보통, 2 크게.</summary>
    public int Size { get; set; } = 1;
    public bool Example { get; set; }

    public static readonly string[] PeriodNames = ["오늘", "최근 7일", "전체"];

    public IEnumerable<VocabEntry> Apply(IEnumerable<VocabEntry> all)
    {
        var today = DateTime.Today;
        var l = all.Where(v => Period switch { 0 => v.Last.ToLocalTime() >= today, 1 => v.Last.ToLocalTime() >= today.AddDays(-6), _ => true });
        if (ExcludeLearned) l = l.Where(v => !v.Learned);
        if (Copied == 1) l = l.Where(v => v.CopiedAt == null); else if (Copied == 2) l = l.Where(v => v.CopiedAt != null);
        l = Sort switch
        {
            1 => l.OrderByDescending(v => v.Count).ThenBy(v => v.First),
            2 => l.OrderBy(v => v.Word, StringComparer.OrdinalIgnoreCase),
            _ => l.OrderBy(v => v.First),
        };
        return Max > 0 ? l.Take(Max) : l;
    }
}

/// <summary>단어장: every successful dictionary lookup, merged by word (vocab.json).</summary>
public static class VocabStore
{
    static readonly object Gate = new();
    static string FilePath => Path.Combine(Util.LocalData, "vocab.json");

    public static List<VocabEntry> Load()
    {
        lock (Gate)
        {
            return Util.LoadJson<List<VocabEntry>>(FilePath, () => new());
        }
    }
    public static void Save(List<VocabEntry> list) { lock (Gate) try { Util.AtomicWrite(FilePath, JsonSerializer.Serialize(list, Util.Json)); } catch (IOException) { } catch (UnauthorizedAccessException) { } }

    public static void Add(DictEntry e, VocabCtx? ctx) =>
        Add(e.Word, e.Phonetic, string.Join("; ", e.Senses.SelectMany(s => s.Means).Take(3)), "", ctx);

    public static void AddAi(string phrase, Explanation x, VocabCtx? ctx) =>
        Add(phrase.Trim().ToLowerInvariant(), null, x.Nuance.Length > 0 ? $"{x.Meaning} ({x.Nuance})" : x.Meaning, "AI", ctx);

    static void Add(string word, string? phonetic, string meaning, string source, VocabCtx? ctx)
    {
        lock (Gate)
        {
            var list = Load();
            var key = word.Trim();
            var v = list.FirstOrDefault(x => string.Equals(x.Word, key, StringComparison.OrdinalIgnoreCase));
            var now = DateTime.UtcNow;
            if (v == null) { v = new VocabEntry { Word = key, First = now }; list.Add(v); }
            v.Phonetic = phonetic ?? v.Phonetic;
            v.Meaning = meaning;
            v.Source = source;
            v.Last = now; v.Count++;
            if (ctx is { En.Length: > 0, Sense.Length: > 0 } && v.Contexts.FirstOrDefault(c => c.En == ctx.En && c.VideoId == ctx.VideoId && c.Source == ctx.Source) is { } same)
                same.Sense = ctx.Sense;
            else if (ctx is { En.Length: > 0 } && !v.Contexts.Any(c => c.En == ctx.En && c.VideoId == ctx.VideoId && c.Source == ctx.Source))
            {
                v.Contexts.Add(ctx);
                if (v.Contexts.Count > 3) v.Contexts.RemoveAt(0);
            }
            Save(list);
        }
        Added?.Invoke();
    }
    /// <summary>A word was looked up and saved (an open 단어장 reloads).</summary>
    public static event Action? Added;

    /// <summary>The 문맥 뜻 arrived after the word was saved: keep it with that line.</summary>
    public static void SetSense(string word, VocabCtx ctx, string sense)
    {
        bool hit = false;
        lock (Gate)
        {
            var l = Load();
            if (l.FirstOrDefault(x => string.Equals(x.Word, word.Trim(), StringComparison.OrdinalIgnoreCase)) is { } v
                && v.Contexts.LastOrDefault(c => c.En == ctx.En && c.VideoId == ctx.VideoId && c.Source == ctx.Source) is { } c && c.Sense != sense)
            { c.Sense = sense; Save(l); hit = true; }
        }
        if (hit) Added?.Invoke();
    }

    public static void Remove(string word) => RemoveMany([word]);
    public static void RemoveMany(IReadOnlyCollection<string> words) { lock (Gate) { var l = Load(); if (l.RemoveAll(x => words.Contains(x.Word)) > 0) Save(l); } }
    /// <summary>Puts deleted words back as they were (되돌리기); a word saved again meanwhile is kept.</summary>
    public static void Restore(IEnumerable<VocabEntry> entries)
    {
        lock (Gate)
        {
            var l = Load();
            foreach (var v in entries) if (!l.Any(x => string.Equals(x.Word, v.Word, StringComparison.OrdinalIgnoreCase))) l.Add(v);
            Save(l);
        }
    }
    public static void SetCopied(string word, DateTime? at) { lock (Gate) { var l = Load(); if (l.FirstOrDefault(x => x.Word == word) is { } v) { v.CopiedAt = at; Save(l); } } }
    public static void SetLearned(string word, bool on) { lock (Gate) { var l = Load(); if (l.FirstOrDefault(x => x.Word == word) is { } v) { v.Learned = on; Save(l); } } }

    /// <summary>CSV for Excel / Anki: UTF-8 with BOM, one row per word with its latest context.</summary>
    public static void ExportCsv(string path, IEnumerable<VocabEntry> list)
    {
        static string Q(string? s) => "\"" + (s ?? "").Replace("\"", "\"\"").Replace("\r", " ").Replace("\n", " ") + "\"";
        var sb = new StringBuilder("word,phonetic,meaning,sentence,sentence_ko,video,time,count,date,frequency\r\n");
        foreach (var v in list)
        {
            var c = v.Ctx;
            sb.Append(string.Join(",", Q(v.Word), Q(v.Phonetic), Q(v.Meaning), Q(c?.En), Q(c?.Ko), Q(c?.Title),
                Q(c is { T: >= 0 } ? Util.Fmt(c.T) : ""), v.Count.ToString(), Q(v.Last.ToLocalTime().ToString("yyyy-MM-dd")), Q(WordFreq.Name(v.Tier)))).Append("\r\n");
        }
        File.WriteAllText(path, sb.ToString(), new UTF8Encoding(true));
    }
}
