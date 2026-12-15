using System.Text;
using System.Text.Json;

namespace EnglishPlayer;

/// <summary>Turns a range of timed English fragments into sentence-level EN/KO cues with one LLM call.</summary>
public static class SubtitleTranslator
{
    public const string SystemPrompt =
        "You turn timed English caption fragments into bilingual (English + Korean) subtitles for an English-learning video player. " +
        "Reply with one JSON object only: no prose, no code fences.";

    sealed record OutCue(int f, int t, string? en, string? ko);
    sealed record OutDoc(List<OutCue>? cues);

    /// <summary>Time-based chunks: a short first chunk so playback can start fast, then longer ones.
    /// Boundaries fall on the longest pause near each cut. Returns [a,b) fragment index ranges.</summary>
    public static List<(int a, int b)> PlanChunks(IReadOnlyList<Fragment> f, double firstSec = 120, double restSec = 300)
    {
        var list = new List<(int, int)>();
        int a = 0;
        while (a < f.Count)
        {
            double span = list.Count == 0 ? firstSec : restSec;
            double limit = f[a].S + span;
            int b = a + 1;
            while (b < f.Count && f[b].S < limit) b++;
            if (b < f.Count)
            {
                // don't leave a tiny tail
                if (f[^1].E - f[b].S < span * 0.3) b = f.Count;
                else
                {
                    double from = f[a].S + span * 0.75, gap = -1; int best = b;
                    for (int k = b; k > a + 1 && f[k].S >= from; k--)
                    {
                        double g = f[k].S - f[k - 1].E;
                        if (g > gap) { gap = g; best = k; }
                    }
                    b = best;
                }
            }
            list.Add((a, b));
            a = b;
        }
        return list;
    }

    public static async Task<List<CueRec>> TranslateRangeAsync(string title, IReadOnlyList<Fragment> frags, int a, int b,
        IReadOnlyList<CueRec> context, ILlmBackend llm, Action<string>? log, CancellationToken ct)
    {
        // Models sometimes stop early on a long range. Keep the contiguous part they did cover and
        // ask again only for the rest (with the new cues as context), instead of redoing the whole range.
        var acc = new List<CueRec>();
        int cur = a, failures = 0, calls = 0;
        Exception? last = null;
        while (cur < b)
        {
            ct.ThrowIfCancellationRequested();
            if (failures >= 2 || calls >= 8) throw last ?? new Exception("번역 실패");
            calls++;
            try
            {
                var ctx = acc.Count > 0 ? acc : context;
                var prompt = BuildPrompt(title, frags, cur, b, ctx, failures > 0);
                var reply = await llm.CompleteAsync(SystemPrompt, prompt, ct);
                if (Environment.GetEnvironmentVariable("EP_DUMP_REPLIES") is { Length: > 0 } dump)   // debug hook
                    System.IO.File.WriteAllText(System.IO.Path.Combine(dump, $"call_{DateTime.Now:HHmmss_fff}_{cur}-{b - 1}.txt"), prompt + "\n\n===== REPLY =====\n" + reply.Text);
                var (cues, next) = ParsePrefix(reply.Text, frags, cur, b);
                log?.Invoke($"[{llm.Name}] frags {cur}-{b - 1} ({frags[cur].S:F0}s-{frags[b - 1].E:F0}s): {reply.UsageNote}; covered {cur}-{next - 1}");
                if (cues == null) { failures++; last = new Exception("응답 JSON을 읽지 못했어요"); continue; }
                if (next <= cur) { failures++; last = new Exception("응답에 자막이 없어요"); continue; }
                acc.AddRange(cues);
                cur = next;
                failures = 0;
            }
            catch (MaxTokensException) when (b - cur > 20)
            {
                int mid = cur + (b - cur) / 2;
                var first = await TranslateRangeAsync(title, frags, cur, mid, acc.Count > 0 ? acc : context, llm, log, ct);
                acc.AddRange(first);
                cur = mid;
            }
            catch (OperationCanceledException) { throw; }
            catch (TimeoutException) { throw; }
            catch (Exception ex) { failures++; last = ex; log?.Invoke("  error: " + ex.Message); }
        }
        return acc;
    }

    /// <summary>Parse the reply and return the cues that cover fragments contiguously from `a`
    /// (a gap of 1–2 skipped fragments is filled with untranslated text), and the first index not covered.</summary>
    static (List<CueRec>? cues, int next) ParsePrefix(string text, IReadOnlyList<Fragment> f, int a, int b)
    {
        var s = text.Trim();
        if (s.StartsWith("```")) { s = s[(s.IndexOf('\n') + 1)..]; if (s.EndsWith("```")) s = s[..^3]; }
        int i0 = s.IndexOf('{'), i1 = s.LastIndexOf('}');
        if (i0 < 0 || i1 <= i0) return (null, a);
        OutDoc? doc;
        try { doc = JsonSerializer.Deserialize<OutDoc>(s[i0..(i1 + 1)]); } catch { return (null, a); }
        if (doc?.cues == null) return (null, a);

        var list = new List<CueRec>();
        int expected = a;
        foreach (var c in doc.cues.OrderBy(c => c.f))
        {
            int from = Math.Max(c.f, expected), to = Math.Min(c.t, b - 1);
            if (to < from || from >= b) continue;
            if (from - expected > 2) break;                     // a real hole: stop, the rest gets re-requested
            for (; expected < from; expected++) list.Add(new(f[expected].S, f[expected].E, f[expected].Text, ""));
            list.Add(new(f[from].S, f[to].E, (c.en ?? "").Trim(), (c.ko ?? "").Trim()));
            expected = to + 1;
        }
        return (list, expected);
    }

    static string BuildPrompt(string title, IReadOnlyList<Fragment> f, int a, int b, IReadOnlyList<CueRec> context, bool strict)
    {
        var inv = System.Globalization.CultureInfo.InvariantCulture;
        var sb = new StringBuilder();
        if (!string.IsNullOrWhiteSpace(title)) sb.Append("Video title: ").Append(title).Append('\n');
        if (context.Count > 0)
        {
            sb.Append("Previous subtitles (context only, for consistent names and terms; do not output them):\n");
            foreach (var c in context.TakeLast(8)) sb.Append(c.en).Append(" => ").Append(c.ko).Append('\n');
        }
        sb.Append("\nFragments (id|start_seconds|text):\n");
        for (int i = a; i < b; i++)
            sb.Append(i).Append('|').Append(f[i].S.ToString("0.0", inv)).Append('|').Append(f[i].Text.Replace('\n', ' ')).Append('\n');
        sb.Append($$"""

            Return {"cues":[{"f":first_id,"t":last_id,"en":"...","ko":"..."}]} where:
            - Cues cover every fragment id from {{a}} to {{b - 1}} in order, exactly once: each cue is a contiguous id range f..t, with no gaps and no overlaps.
            - Merge fragments into natural sentence-level subtitles. Split a long sentence at fragment boundaries so a cue stays under about 90 English characters or 7 seconds.
            - en: the spoken English with proper capitalization and punctuation. Keep the speaker's words; fix only obvious transcription errors. Remove music-note symbols (♪). Keep sound tags like [Music] as their own cue.
            - ko: a natural spoken Korean subtitle matching the speaker's tone and register. Keep names and terms consistent; use the established Korean names for well-known works and characters. Sound tags become Korean ones like [음악].
            """);
        if (strict) sb.Append("\nYour previous reply was not valid JSON or skipped fragments. Output only the JSON object and cover every id.");
        return sb.ToString();
    }
}
