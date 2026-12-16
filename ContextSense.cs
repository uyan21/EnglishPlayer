using System.IO;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace EnglishPlayer;

/// <summary>What a clicked word means in this line: "통행증, 출입증 (명사)" and why. Sense = the dictionary meaning it matches (0-based, -1 = none).</summary>
public sealed record CtxMeaning(string Meaning, string Pos, string Why, int Sense = -1, string Source = "");

/// <summary>
/// 문맥 뜻: first the dictionary meanings are matched against the line's Korean translation (no AI);
/// when none clearly matches, one short call to the fast model. Answers are kept by (word, video, line) in context.json.
/// </summary>
public static class ContextSense
{
    /// <summary>Test hook: replaces the model call (word, context, dictionary meanings).</summary>
    public static Func<string, VocabCtx, IReadOnlyList<string>, CancellationToken, Task<CtxMeaning?>>? Override;

    static readonly object Gate = new();
    static Dictionary<string, CtxMeaning>? _cache;
    static readonly SemaphoreSlim Slots = new(2);   // at most 2 calls at once
    static string FilePath => Path.Combine(Util.LocalData, "context.json");

    public static string Key(string word, VocabCtx c) =>
        word.Trim().ToLowerInvariant() + "|" + (c.VideoId ?? c.Source ?? "") + "|" + (c.Index >= 0 ? c.Index.ToString() : c.En.Trim());

    static Dictionary<string, CtxMeaning> Cache
    {
        get
        {
            lock (Gate) return _cache ??= Util.LoadJson<Dictionary<string, CtxMeaning>>(FilePath, () => new());
        }
    }
    public static CtxMeaning? Cached(string word, VocabCtx c) { lock (Gate) return Cache.GetValueOrDefault(Key(word, c)); }
    static void Put(string word, VocabCtx c, CtxMeaning m)
    {
        lock (Gate)
        {
            Cache[Key(word, c)] = m;
            try { Util.AtomicWrite(FilePath, JsonSerializer.Serialize(Cache, Util.Json)); } catch { }
        }
    }

    // ---------- without AI ----------
    /// <summary>Korean words of one dictionary meaning: "(출입·통행을 허가하는) 출입증, 통행증" → 출입증, 통행증.</summary>
    /// <summary>Words in almost any Korean line: they say nothing about which meaning is meant.</summary>
    static readonly HashSet<string> Plain = ["하다", "되다", "있다", "없다", "이다", "아니다", "시키다", "당하다", "받다", "주다", "가지다", "같은", "어떤", "것을", "사람"];

    public static List<string> Terms(string mean)
    {
        var m = Regex.Replace(mean, @"\([^()]*\)|\[[^\[\]]*\]|\{[^{}]*\}|<[^<>]*>|=\s*[A-Za-z][^,;]*|[A-Za-z]+", " ");
        return Regex.Split(m, @"[,;/·…\.]|\s+")
            .Select(t => Regex.Replace(t, @"[^가-힣]", ""))
            .Where(t => t.Length >= 2 && !Plain.Contains(t)).Distinct().ToList();
    }

    /// <summary>The parts of a term to look for in the Korean line: the word, and its stem when it is a verb or adjective (지나가다 → 지나가, 지나).</summary>
    static IEnumerable<string> Stems(string t)
    {
        yield return t;
        if (t.EndsWith("하다") && t.Length >= 4) { yield return t[..^2]; yield break; }
        if (t.EndsWith("되다") && t.Length >= 4) { yield return t[..^2]; yield break; }
        if (t.EndsWith('다') && t.Length >= 3)
        {
            var r = t[..^1];
            yield return r;
            if (r.Length >= 3) yield return r[..^1];
            yield break;
        }
        if (t.Length >= 3) yield return t[..^1];   // 가벼운 → 가벼(워요), 출입증 → 출입
    }

    /// <summary>How well one meaning fits the Korean line: the longest matching part of any of its words (0 = none).</summary>
    static int Score(string mean, string ko)
    {
        int best = 0;
        foreach (var t in Terms(mean))
            foreach (var s in Stems(t))
                if (s.Length >= 2 && ko.Contains(s)) best = Math.Max(best, s.Length + (s == t ? 1 : 0));
        return best;
    }

    /// <summary>The meaning the Korean line uses, when exactly one sense clearly fits; else null.</summary>
    public static CtxMeaning? FromTranslation(DictEntry e, string ko)
    {
        ko = Regex.Replace(ko ?? "", @"\s+", "");
        if (ko.Length == 0) return null;
        var flat = e.Senses.SelectMany(s => s.Means.Select(m => (pos: s.Pos, mean: m))).ToList();
        var scored = flat.Select((x, i) => (x.pos, x.mean, i, score: Score(x.mean, ko))).Where(x => x.score > 0).OrderByDescending(x => x.score).ToList();
        if (scored.Count == 0) return null;
        var top = scored[0];
        if (scored.Count > 1 && scored[1].score == top.score && scored[1].pos != top.pos) return null;   // two kinds of word fit equally: let the AI decide
        var hit = Terms(top.mean).Where(t => Stems(t).Any(s => s.Length >= 2 && ko.Contains(s))).ToList();
        var meaning = string.Join(", ", hit.Concat(Terms(top.mean)).Distinct().Take(2));   // the word in the subtitle first
        if (meaning.Length == 0) return null;
        return new CtxMeaning(meaning, top.pos, $"한글 자막에 나온 뜻 ({hit.FirstOrDefault() ?? meaning})", top.i, "dict");
    }

    // ---------- AI ----------
    const string System = """
        You tell Korean learners what one English word or phrase means in the line they are watching.
        Reply with ONLY one JSON object, no markdown, no other text:
        {"meaning": "...", "pos": "...", "why": "...", "sense": 0}
        - meaning: the Korean meaning in THIS line, 1 to 3 short words separated by ", " (e.g. "통행증, 출입증")
        - pos: Korean part of speech (명사, 동사, 형용사, 부사, 구동사, 표현 ...)
        - why: one short Korean sentence on why it means this here, from the line and the lines around it
        - sense: the number of the dictionary meaning that matches, or 0 if none does
        Keep every field under 50 Korean characters. No ellipses.
        """;

    /// <summary>A cached or new answer; null when none comes (no engine, error, cancelled).</summary>
    public static async Task<CtxMeaning?> AskAsync(ILlmBackend? backend, string word, VocabCtx c, IReadOnlyList<string> means, CancellationToken ct)
    {
        if (Cached(word, c) is { } hit) return hit;
        if (Override == null && backend == null) return null;
        await Slots.WaitAsync(ct);
        try
        {
            if (Cached(word, c) is { } again) return again;
            ct.ThrowIfCancellationRequested();
            CtxMeaning? m;
            if (Override != null) m = await Override(word, c, means, ct);
            else
            {
                var user = $"Word: {word}\nLine: {c.En}\nKorean subtitle of the line: {(c.Ko.Length > 0 ? c.Ko : "(none)")}\n" +
                           $"Line before: {(c.Prev.Length > 0 ? c.Prev : "(none)")}\nLine after: {(c.Next.Length > 0 ? c.Next : "(none)")}\n" +
                           "Dictionary meanings:\n" + (means.Count > 0 ? string.Join("\n", means.Take(8).Select((x, i) => $"{i + 1}. {x}")) : "(none)");
                var r = await backend!.CompleteAsync(System, user, ct);
                m = Parse(r.Text, means.Count);
            }
            if (m == null || m.Meaning.Length == 0) return null;
            ct.ThrowIfCancellationRequested();
            m = m with { Source = "ai" };
            Put(word, c, m);
            return m;
        }
        finally { Slots.Release(); }
    }

    public static CtxMeaning? Parse(string text, int means)
    {
        int a = text.IndexOf('{'), b = text.LastIndexOf('}');
        if (a < 0 || b <= a) return null;
        JsonNode? j = null;
        try { j = JsonNode.Parse(text[a..(b + 1)]); } catch { }
        if (j is not JsonObject o) return null;
        string F(string k) => (o[k] is JsonValue v ? v.ToString() : "").Replace("…", "").Trim();
        int n = int.TryParse(F("sense"), out var x) ? x : 0;
        return new CtxMeaning(F("meaning"), F("pos"), F("why"), n >= 1 && n <= means ? n - 1 : -1);
    }

    /// <summary>The heuristic's answer is kept too, so the 단어장 and a second click see the same thing.</summary>
    public static void Remember(string word, VocabCtx c, CtxMeaning m) { if (Cached(word, c) == null) Put(word, c, m); }
}
