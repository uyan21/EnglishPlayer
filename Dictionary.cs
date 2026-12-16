using System.Net;
using System.Net.Http;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace EnglishPlayer;

public sealed record DictSense(string Pos, List<string> Means);
public sealed record DictEntry(string Word, string? Phonetic, string? Audio, List<DictSense> Senses, string? Example, string? ExampleKo);

/// <summary>Naver English–Korean dictionary, read from the JSON its own search page uses (no page shown).</summary>
public static class NaverDict
{
    static readonly HttpClient Http = CreateClient();
    static readonly Dictionary<string, DictEntry?> Cache = new(StringComparer.OrdinalIgnoreCase);
    static readonly Queue<string> Order = new();

    static HttpClient CreateClient()
    {
        var h = new HttpClient { Timeout = TimeSpan.FromSeconds(8) };
        h.DefaultRequestHeaders.Referrer = new Uri("https://en.dict.naver.com/");
        h.DefaultRequestHeaders.UserAgent.ParseAdd("Mozilla/5.0 (Windows NT 10.0; Win64; x64)");
        return h;
    }

    static string Clean(string? html) => html == null ? "" :
        Regex.Replace(WebUtility.HtmlDecode(Regex.Replace(html, "<[^>]+>", "")), @"\s+", " ").Trim();

    static readonly HashSet<string> Fillers = new(StringComparer.OrdinalIgnoreCase)
        { "this", "that", "these", "those", "the", "a", "an", "my", "your", "his", "her", "its", "our", "their", "it", "him", "them", "me", "us", "some", "any" };
    static readonly HashSet<string> Small = new(StringComparer.OrdinalIgnoreCase)
        { "to", "of", "in", "on", "at", "for", "with", "by", "from", "and", "or", "but", "so", "is", "are", "was", "were", "be", "been", "am",
          "i", "you", "he", "she", "we", "they", "do", "does", "did", "not", "no", "'s", "s" };
    /// <summary>Words not worth their own line when a phrase is split into words (the, a, to, of, you…).</summary>
    public static bool IsFiller(string w) => Fillers.Contains(w) || Small.Contains(w);

    /// <summary>Forms to look up: as written, dictionary forms (pulling this crap → pull this crap), without object words (→ pull crap).</summary>
    public static List<string> Variants(string text)
    {
        var words = Regex.Matches(text.Trim(), @"[A-Za-z][A-Za-z'’\-]*").Select(m => m.Value).ToList();
        var res = new List<string> { Regex.Replace(text.Trim(), @"\s+", " ") };
        if (words.Count == 0) return res;
        var lem = words.Select(WordFreq.Lemma).ToList();
        res.Add(string.Join(" ", words).ToLowerInvariant());
        res.Add(string.Join(" ", lem));
        if (words.Count > 1)
        {
            var kept = Enumerable.Range(0, words.Count).Where(i => !Fillers.Contains(words[i])).ToList();
            if (kept.Count > 0 && kept.Count < words.Count) res.Add(string.Join(" ", kept.Select(i => lem[i])));
        }
        return res.Select(x => x.Trim()).Where(x => x.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
    }

    /// <summary>The first variant with an entry. A phrase's entry must be exactly one of its variants (no loosely related phrase).</summary>
    public static async Task<DictEntry?> LookUpBestAsync(string text, CancellationToken ct = default)
    {
        var vs = Variants(text);
        foreach (var v in vs.Take(4))
        {
            var e = await LookUpAsync(v, ct);
            if (e == null) continue;
            if (!v.Contains(' ') || vs.Any(x => string.Equals(x, e.Word, StringComparison.OrdinalIgnoreCase))) return e;
        }
        return null;
    }

    /// <summary>null = no entry. Throws on network errors. Recent lookups are cached.</summary>
    public static async Task<DictEntry?> LookUpAsync(string word, CancellationToken ct = default)
    {
        lock (Cache) if (Cache.TryGetValue(word, out var hit)) return hit;
        var url = "https://en.dict.naver.com/api3/enko/search?query=" + Uri.EscapeDataString(word) + "&m=pc&range=word";
        var json = await Http.GetStringAsync(url, ct);
        var e = Parse(json, word);
        lock (Cache)
        {
            if (Cache.TryAdd(word, e)) { Order.Enqueue(word); if (Order.Count > 200) Cache.Remove(Order.Dequeue()); }
        }
        return e;
    }

    static DictEntry? Parse(string json, string query)
    {
        var items = JsonNode.Parse(json)?["searchResultMap"]?["searchResultListMap"]?["WORD"]?["items"] as JsonArray;
        if (items == null || items.Count == 0) return null;
        var exact = items.Where(x => x?["matchType"]?.ToString().StartsWith("exact") == true).ToList();
        var it = exact.FirstOrDefault(x => string.Equals(Clean(x!["expEntry"]?.ToString()), query, StringComparison.OrdinalIgnoreCase)) ?? exact.FirstOrDefault();
        if (it == null)
        {
            if (query.Contains(' ')) return null;   // a phrase: a loosely related other phrase would mislead
            it = items[0];
        }
        var word = Clean(it!["expEntry"]?.ToString());
        if (word.Length == 0) return null;
        string? phon = null, audio = null;
        if (it["searchPhoneticSymbolList"] is JsonArray ph && ph.Count > 0)
        {
            var p = ph.FirstOrDefault(x => x?["symbolTypeCode"]?.ToString() == "US") ?? ph[0]!;
            var v = Clean(p!["symbolValue"]?.ToString()).Replace("│", "ˈ");   // Naver marks stress with a box-drawing bar
            if (v.Length > 0) phon = v.StartsWith('[') ? v : $"[{v}]";
            var f = p["symbolFile"]?.ToString();
            if (!string.IsNullOrEmpty(f) && f.StartsWith("https://")) audio = f;
        }
        var senses = new List<DictSense>(); int n = 0; string? ex = null, exKo = null;
        foreach (var mc in it["meansCollector"] as JsonArray ?? [])
        {
            var means = new List<string>();
            foreach (var m in mc?["means"] as JsonArray ?? [])
            {
                var v = Clean(m?["value"]?.ToString());
                if (v.Length == 0 || n >= 5) continue;
                means.Add(v); n++;
                var eo = Clean(m!["exampleOri"]?.ToString());
                if (ex == null && eo.Length is > 0 and <= 110) { ex = eo; exKo = Clean(m["exampleTrans"]?.ToString()); }
            }
            if (means.Count > 0) senses.Add(new DictSense(Clean(mc!["partOfSpeech"]?.ToString()), means));
        }
        return senses.Count == 0 ? null : new DictEntry(word, phon, audio, senses, ex, string.IsNullOrEmpty(exKo) ? null : exKo);
    }
}
