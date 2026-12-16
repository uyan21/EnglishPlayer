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
}

public sealed class VocabEntry : INotifyPropertyChanged
{
    public string Word { get; set; } = "";
    public string Phonetic { get; set; } = "";
    public string Meaning { get; set; } = "";
    public DateTime First { get; set; }
    public DateTime Last { get; set; }
    public int Count { get; set; }
    bool _learned;
    public bool Learned { get => _learned; set { _learned = value; Changed(nameof(Learned)); Changed(nameof(RowOpacity)); } }
    public List<VocabCtx> Contexts { get; set; } = new();

    [JsonIgnore] public double RowOpacity => Learned ? 0.45 : 1;
    [JsonIgnore] public VocabCtx? Ctx => Contexts.LastOrDefault();
    [JsonIgnore] public string Info => $"{Count}번 · {Last.ToLocalTime():yyyy-MM-dd}" + (Ctx is { Title.Length: > 0 } c ? $" · {c.Title}" : "");
    // the context sentence in three parts, so the word can be drawn highlighted
    [JsonIgnore] public string CtxBefore => Split().a;
    [JsonIgnore] public string CtxWord => Split().w;
    [JsonIgnore] public string CtxAfter => Split().b;
    [JsonIgnore] public Visibility CtxVisible => Ctx is { En.Length: > 0 } ? Visibility.Visible : Visibility.Collapsed;
    (string a, string w, string b) Split()
    {
        var en = Ctx?.En ?? "";
        int i = en.IndexOf(Word, StringComparison.OrdinalIgnoreCase);
        return i < 0 ? (en, "", "") : (en[..i], en.Substring(i, Word.Length), en[(i + Word.Length)..]);
    }

    public event PropertyChangedEventHandler? PropertyChanged;
    void Changed(string p) => PropertyChanged?.Invoke(this, new(p));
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
            try { return JsonSerializer.Deserialize<List<VocabEntry>>(File.ReadAllText(FilePath)) ?? new(); } catch { return new(); }
        }
    }
    public static void Save(List<VocabEntry> list) { lock (Gate) Util.AtomicWrite(FilePath, JsonSerializer.Serialize(list, Util.Json)); }

    public static void Add(DictEntry e, VocabCtx? ctx)
    {
        lock (Gate)
        {
            var list = Load();
            var key = e.Word.Trim();
            var v = list.FirstOrDefault(x => string.Equals(x.Word, key, StringComparison.OrdinalIgnoreCase));
            var now = DateTime.UtcNow;
            if (v == null) { v = new VocabEntry { Word = key, First = now }; list.Add(v); }
            v.Phonetic = e.Phonetic ?? v.Phonetic;
            v.Meaning = string.Join("; ", e.Senses.SelectMany(s => s.Means).Take(3));
            v.Last = now; v.Count++;
            if (ctx is { En.Length: > 0 } && !v.Contexts.Any(c => c.En == ctx.En && c.VideoId == ctx.VideoId && c.Source == ctx.Source))
            {
                v.Contexts.Add(ctx);
                if (v.Contexts.Count > 3) v.Contexts.RemoveAt(0);
            }
            Save(list);
        }
    }

    public static void Remove(string word) { lock (Gate) { var l = Load(); if (l.RemoveAll(x => x.Word == word) > 0) Save(l); } }
    public static void SetLearned(string word, bool on) { lock (Gate) { var l = Load(); if (l.FirstOrDefault(x => x.Word == word) is { } v) { v.Learned = on; Save(l); } } }

    /// <summary>CSV for Excel / Anki: UTF-8 with BOM, one row per word with its latest context.</summary>
    public static void ExportCsv(string path, IEnumerable<VocabEntry> list)
    {
        static string Q(string? s) => "\"" + (s ?? "").Replace("\"", "\"\"").Replace("\r", " ").Replace("\n", " ") + "\"";
        var sb = new StringBuilder("word,phonetic,meaning,sentence,sentence_ko,video,time,count,date\r\n");
        foreach (var v in list)
        {
            var c = v.Ctx;
            sb.Append(string.Join(",", Q(v.Word), Q(v.Phonetic), Q(v.Meaning), Q(c?.En), Q(c?.Ko), Q(c?.Title),
                Q(c is { T: >= 0 } ? Util.Fmt(c.T) : ""), v.Count.ToString(), Q(v.Last.ToLocalTime().ToString("yyyy-MM-dd")))).Append("\r\n");
        }
        File.WriteAllText(path, sb.ToString(), new UTF8Encoding(true));
    }
}
