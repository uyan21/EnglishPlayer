using System.IO;
using System.IO.Compression;
using System.Text.RegularExpressions;

namespace EnglishPlayer;

/// <summary>How common a word is in everyday English: rank in the bundled wordfreq list (assets/freq_en.txt.gz, top 50,000, CC BY-SA 4.0).</summary>
public static class WordFreq
{
    static Dictionary<string, int>? _rank;
    static readonly object Gate = new();

    static Dictionary<string, int> Ranks
    {
        get
        {
            lock (Gate)
            {
                if (_rank != null) return _rank;
                var d = new Dictionary<string, int>(51000, StringComparer.Ordinal);
                try
                {
                    using var s = typeof(WordFreq).Assembly.GetManifestResourceStream("freq_en.txt.gz");
                    if (s != null)
                    {
                        using var r = new StreamReader(new GZipStream(s, CompressionMode.Decompress));
                        int i = 0;
                        for (string? l; (l = r.ReadLine()) != null; i++) d.TryAdd(l, i);
                    }
                }
                catch { }
                return _rank = d;
            }
        }
    }

    /// <summary>Base forms to try for an inflected word (gave is in the list itself; running → run, studies → study).</summary>
    static IEnumerable<string> Forms(string w)
    {
        yield return w;
        if (w.EndsWith("'s") || w.EndsWith("’s")) yield return w[..^2];
        if (w.Length > 4 && w.EndsWith("ies")) yield return w[..^3] + "y";
        if (w.Length > 4 && w.EndsWith("ied")) yield return w[..^3] + "y";
        if (w.Length > 3 && w.EndsWith("es")) yield return w[..^2];
        if (w.Length > 3 && w.EndsWith('s')) yield return w[..^1];
        foreach (var suf in new[] { "ing", "ed" })
        {
            if (w.Length <= suf.Length + 2 || !w.EndsWith(suf)) continue;
            var b = w[..^suf.Length];
            yield return b;
            yield return b + "e";
            if (b.Length > 2 && b[^1] == b[^2]) yield return b[..^1];   // running → run
        }
        if (w.Length > 3 && w.EndsWith('d')) yield return w[..^1];      // liked → like
        if (w.Length > 4 && w.EndsWith("ly")) yield return w[..^2];
    }

    static readonly Dictionary<string, string> Irregular = new(StringComparer.OrdinalIgnoreCase)
    {
        ["was"] = "be", ["were"] = "be", ["been"] = "be", ["is"] = "be", ["are"] = "be", ["am"] = "be", ["had"] = "have", ["has"] = "have",
        ["did"] = "do", ["done"] = "do", ["does"] = "do", ["went"] = "go", ["gone"] = "go", ["goes"] = "go", ["gave"] = "give", ["given"] = "give",
        ["took"] = "take", ["taken"] = "take", ["got"] = "get", ["gotten"] = "get", ["made"] = "make", ["came"] = "come", ["saw"] = "see", ["seen"] = "see",
        ["knew"] = "know", ["known"] = "know", ["said"] = "say", ["told"] = "tell", ["thought"] = "think", ["found"] = "find", ["left"] = "leave",
        ["felt"] = "feel", ["brought"] = "bring", ["bought"] = "buy", ["caught"] = "catch", ["taught"] = "teach", ["fought"] = "fight", ["ran"] = "run",
        ["began"] = "begin", ["begun"] = "begin", ["broke"] = "break", ["broken"] = "break", ["chose"] = "choose", ["chosen"] = "choose", ["drove"] = "drive",
        ["ate"] = "eat", ["eaten"] = "eat", ["fell"] = "fall", ["fallen"] = "fall", ["forgot"] = "forget", ["forgotten"] = "forget", ["held"] = "hold",
        ["kept"] = "keep", ["lost"] = "lose", ["met"] = "meet", ["paid"] = "pay", ["sold"] = "sell", ["sent"] = "send", ["sat"] = "sit", ["spoke"] = "speak",
        ["spoken"] = "speak", ["spent"] = "spend", ["stood"] = "stand", ["threw"] = "throw", ["thrown"] = "throw", ["understood"] = "understand",
        ["wore"] = "wear", ["worn"] = "wear", ["won"] = "win", ["wrote"] = "write", ["written"] = "write", ["meant"] = "mean", ["heard"] = "hear",
        ["let"] = "let", ["became"] = "become", ["shot"] = "shoot", ["hid"] = "hide", ["hidden"] = "hide", ["woke"] = "wake", ["led"] = "lead",
    };

    /// <summary>Dictionary form of one word: irregular table, else the most common of its regular base forms (pulling → pull); the word itself if none is better.</summary>
    public static string Lemma(string word)
    {
        var w = word.ToLowerInvariant().Replace('’', '\'');
        if (Irregular.TryGetValue(w, out var irr)) return irr;
        if (w.Length <= 3) return w;
        var r = Ranks;
        int own = r.TryGetValue(w, out var k0) ? k0 : int.MaxValue;
        string best = w; int bestRank = int.MaxValue;
        foreach (var f in Forms(w).Skip(1))
            if (f.Length >= 2 && r.TryGetValue(f, out var k) && k < bestRank) { best = f; bestRank = k; }
        // an inflection is rarer than its base; "news" (base "new" far more common, but news is common itself) stays as it is
        return bestRank < own && (own == int.MaxValue || own > 300) ? best : w;
    }

    /// <summary>0-based rank (smaller = more common); a phrase takes its rarest word; int.MaxValue when unknown.</summary>
    public static int Rank(string text)
    {
        var words = Regex.Matches(text.ToLowerInvariant().Replace('’', '\''), @"[a-z][a-z']*").Select(m => m.Value).ToList();
        if (words.Count == 0) return int.MaxValue;
        var r = Ranks;
        int worst = 0;
        foreach (var w in words)
        {
            int best = int.MaxValue;
            foreach (var f in Forms(w)) if (r.TryGetValue(f, out int k) && k < best) best = k;
            worst = Math.Max(worst, best);
        }
        return worst;
    }

    /// <summary>4 매우 자주 (top 1,000) · 3 자주 (5,000) · 2 가끔 (15,000) · 1 드묾.</summary>
    public static int Tier(int rank) => rank < 1000 ? 4 : rank < 5000 ? 3 : rank < 15000 ? 2 : 1;
    public static string Name(int tier) => tier switch { 4 => "매우 자주", 3 => "자주", 2 => "가끔", _ => "드묾" };
    public static string Label(string text) { int t = Tier(Rank(text)); return $"일상 {new string('●', t)} {Name(t)}"; }
}
