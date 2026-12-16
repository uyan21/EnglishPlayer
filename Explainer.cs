using System.IO;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace EnglishPlayer;

/// <summary>A short Korean explanation of an expression the dictionary doesn't have.</summary>
public sealed record Explanation(string Meaning, string Nuance, string Literal, string Ko);

/// <summary>"AI 풀이": one short call to a fast model for phrases and sentences, cached by phrase + context line (explain.json).</summary>
public static class Explainer
{
    /// <summary>Test hook: replaces the model call.</summary>
    public static Func<string, string?, CancellationToken, Task<Explanation?>>? Override;

    static readonly object Gate = new();
    static Dictionary<string, Explanation>? _cache;
    static string FilePath => Path.Combine(Util.LocalData, "explain.json");
    static string Key(string phrase, string? context) => phrase.Trim().ToLowerInvariant() + "|" + (context ?? "").Trim();

    static Dictionary<string, Explanation> Cache
    {
        get
        {
            lock (Gate)
            {
                if (_cache != null) return _cache;
                try { _cache = JsonSerializer.Deserialize<Dictionary<string, Explanation>>(File.ReadAllText(FilePath)); } catch { }
                return _cache ??= new();
            }
        }
    }

    public static Explanation? Cached(string phrase, string? context) { lock (Gate) return Cache.GetValueOrDefault(Key(phrase, context)); }

    const string System = """
        You explain English expressions to Korean learners who are watching an English video.
        Reply with ONLY one JSON object, no markdown, no other text:
        {"meaning": "...", "nuance": "...", "literal": "...", "ko": "..."}
        - meaning: what the expression means in this context, in Korean, one short line
        - nuance: register / feeling in Korean, one short line (e.g. 구어, 비속어, 비꼼, 격식); "" if plain
        - literal: a word-by-word Korean gloss only if it helps; otherwise ""
        - ko: one natural Korean rendering of the whole context sentence (or of the expression if there is no sentence)
        Keep every field under 60 Korean characters. No ellipses.
        """;

    public static async Task<Explanation?> ExplainAsync(ILlmBackend? backend, string phrase, string? context, CancellationToken ct)
    {
        if (Cached(phrase, context) is { } hit) return hit;
        Explanation? ex;
        if (Override != null) ex = await Override(phrase, context, ct);
        else
        {
            if (backend == null) return null;
            var user = $"Expression: {phrase}\nContext sentence: {(string.IsNullOrWhiteSpace(context) ? "(none)" : context)}";
            var r = await backend.CompleteAsync(System, user, ct);
            ex = Parse(r.Text);
        }
        if (ex == null || ex.Meaning.Length == 0) return null;
        lock (Gate)
        {
            Cache[Key(phrase, context)] = ex;
            try { Util.AtomicWrite(FilePath, JsonSerializer.Serialize(Cache, Util.Json)); } catch { }
        }
        return ex;
    }

    /// <summary>Lenient: the first {...} in the reply, fields read as strings (missing = "").</summary>
    public static Explanation? Parse(string text)
    {
        int a = text.IndexOf('{'), b = text.LastIndexOf('}');
        if (a < 0 || b <= a) return null;
        JsonNode? j = null;
        try { j = JsonNode.Parse(text[a..(b + 1)]); } catch { }
        if (j is not JsonObject o) return null;
        string F(string k) => (o[k] is JsonValue v ? v.ToString() : "").Replace("…", "").Trim();
        return new Explanation(F("meaning"), F("nuance"), F("literal"), F("ko"));
    }
}
