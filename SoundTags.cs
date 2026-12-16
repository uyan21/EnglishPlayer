using System.Text.RegularExpressions;

namespace EnglishPlayer;

/// <summary>Caption lines that are only sound tags ("[Music]", "[Applause]", "♪", "[ __ ]"): translated locally,
/// never sent to a model, and shown merged as one dimmed cue.</summary>
public static class SoundTags
{
    static readonly Regex Token = new(@"\[[^\[\]]*\]|[♪♫]+", RegexOptions.Compiled);
    static readonly Dictionary<string, string> Ko = new(StringComparer.OrdinalIgnoreCase)
    {
        ["music"] = "[음악]", ["applause"] = "[박수]", ["laughter"] = "[웃음]", ["laughs"] = "[웃음]", ["laughing"] = "[웃음]",
        ["cheering"] = "[환호]", ["cheers"] = "[환호]", ["silence"] = "[정적]",
    };

    /// <summary>Only tags / music notes (and stray punctuation), at least one of them.</summary>
    public static bool IsSoundOnly(string? text)
    {
        if (string.IsNullOrWhiteSpace(text) || !Token.IsMatch(text)) return false;
        return Token.Replace(text, "").Trim().Trim('.', ',', '!', '?', '-', '–', '—', ' ').Length == 0;
    }

    static IEnumerable<string> Tags(string text) =>
        Token.Matches(text).Select(m => m.Value[0] is '♪' or '♫' ? "♪" : m.Value.Trim());

    public static string KoOf(string tag) =>
        tag == "♪" ? "♪" : Ko.TryGetValue(tag.Trim('[', ']').Trim(), out var k) ? k : tag;

    /// <summary>The distinct tags of several sound-only texts, in order: English and Korean lines.</summary>
    public static (string en, string ko) Join(IEnumerable<string> texts)
    {
        var tags = new List<string>();
        foreach (var t in texts) foreach (var g in Tags(t)) if (!tags.Contains(g, StringComparer.OrdinalIgnoreCase)) tags.Add(g);
        if (tags.Count > 1) tags.Remove("♪");   // "[Music] ♪" says nothing more than "[Music]"
        return (string.Join(" ", tags), string.Join(" ", tags.Select(KoOf)));
    }

    /// <summary>A sound-only fragment as a cue; merged into the previous cue when that is one too.</summary>
    public static void Add(List<CueRec> list, Fragment f)
    {
        if (list.Count > 0 && list[^1].noise && IsSoundOnly(list[^1].en))
        {
            var p = list[^1];
            var (en, ko) = Join([p.en, f.Text]);
            list[^1] = new CueRec(p.s, Math.Max(p.e, f.E), en, ko, true);
            return;
        }
        var (e1, k1) = Join([f.Text]);
        list.Add(new CueRec(f.S, f.E, e1, k1, true));
    }

    /// <summary>Display: runs of sound-only cues (also from older caches, where the model made one cue per tag)
    /// become one dimmed cue; ←/→ skip it like ♪.</summary>
    public static List<Cue> Merge(List<Cue> cues)
    {
        var o = new List<Cue>(cues.Count);
        for (int i = 0; i < cues.Count; i++)
        {
            if (!IsSoundOnly(cues[i].En)) { o.Add(cues[i]); continue; }
            int j = i;
            while (j + 1 < cues.Count && IsSoundOnly(cues[j + 1].En)) j++;
            var (en, ko) = Join(cues.Skip(i).Take(j - i + 1).Select(c => c.En));
            o.Add(new Cue { S = cues[i].S, E = cues.Skip(i).Take(j - i + 1).Max(c => c.E), En = en, Ko = ko, Noise = true });
            i = j;
        }
        return o;
    }
}
