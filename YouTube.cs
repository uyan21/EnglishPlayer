using System.IO;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace EnglishPlayer;

public sealed record VideoMeta(string Id, string Title, double Duration, string CaptionSource);

/// <summary>Per-video translation state, saved after every finished chunk.</summary>
public sealed class TranslationState
{
    public sealed class Chunk
    {
        public int A { get; set; }
        public int B { get; set; }
        public List<CueRec>? Cues { get; set; }   // null = not translated yet
        public string? Model { get; set; }
    }
    public string Model { get; set; } = "";
    public string Backend { get; set; } = "";
    public List<Chunk> Chunks { get; set; } = new();
    public bool Complete => Chunks.Count > 0 && Chunks.All(c => c.Cues != null);
}

/// <summary>yt-dlp failures: the UI suggests updating yt-dlp.</summary>
public sealed class YtDlpException(string msg) : Exception(msg);

public static class YouTube
{
    static readonly Regex IdRx = new(@"(?:youtu\.be/|[?&]v=|/shorts/|/embed/|/live/|/v/)([A-Za-z0-9_-]{11})");

    public static string? ParseId(string input)
    {
        input = input.Trim();
        if (Regex.IsMatch(input, @"^[A-Za-z0-9_-]{11}$")) return input;
        var m = IdRx.Match(input);
        return m.Success ? m.Groups[1].Value : null;
    }

    public static string CacheDir(string id) => Util.Dir(Util.LocalData, "yt", id);
    static string MetaPath(string id) => Path.Combine(CacheDir(id), "meta.json");
    static string FragPath(string id) => Path.Combine(CacheDir(id), "fragments.json");
    static string StatePath(string id) => Path.Combine(CacheDir(id), "cues.json");

    public static VideoMeta? LoadMeta(string id)
    {
        try { return JsonSerializer.Deserialize<VideoMeta>(File.ReadAllText(MetaPath(id))); } catch { return null; }
    }
    public static List<Fragment>? LoadFragments(string id)
    {
        try { return JsonSerializer.Deserialize<List<Fragment>>(File.ReadAllText(FragPath(id))); } catch { return null; }
    }
    public static TranslationState? LoadState(string id)
    {
        try { return JsonSerializer.Deserialize<TranslationState>(File.ReadAllText(StatePath(id))); } catch { return null; }
    }
    public static void SaveState(string id, TranslationState st)
    {
        Util.AtomicWrite(StatePath(id), JsonSerializer.Serialize(st, Util.Json));
        if (st.Complete)
        {
            var all = st.Chunks.SelectMany(c => c.Cues!).ToList();
            Util.AtomicWrite(Path.Combine(CacheDir(id), "en.srt"), Util.ToSrt(all, false));
            Util.AtomicWrite(Path.Combine(CacheDir(id), "ko.srt"), Util.ToSrt(all, true));
        }
    }

    // ---------- yt-dlp ----------
    static string? Python => Util.FindOnPath("python.exe");

    /// <summary>yt-dlp: standalone exe (tools\ or PATH) first, else the pip module through Python.</summary>
    static (string exe, List<string> prefix)? YtDlpCommand()
    {
        var exe = Util.FindTool("yt-dlp.exe");
        if (exe != null) return (exe, new());
        if (Python is { } py) return (py, new() { "-m", "yt_dlp" });
        return null;
    }

    public static string? YtDlpPath => YtDlpCommand()?.exe;

    static async Task<Proc.Result> YtDlp(CancellationToken ct, params string[] args)
    {
        var cmd = YtDlpCommand() ?? throw new YtDlpException("yt-dlp를 찾지 못했어요. 프로그램 폴더의 tools\\yt-dlp.exe가 있는지 확인해 주세요.");
        var a = new List<string>(cmd.prefix) { "--no-warnings", "--no-playlist" };
        if (Util.FindOnPath("node.exe") != null) { a.Add("--js-runtimes"); a.Add("node"); }
        a.AddRange(args);
        var r = await Proc.RunAsync(cmd.exe, a, timeout: TimeSpan.FromMinutes(5), ct: ct);
        if (r.Code != 0 && r.Err.Contains("No module named yt_dlp"))
            throw new YtDlpException("yt-dlp가 설치되어 있지 않아요.");
        return r;
    }

    /// <summary>Self-update the standalone yt-dlp.exe (`-U`), or the pip package.</summary>
    public static async Task<string> UpdateYtDlpAsync()
    {
        var cmd = YtDlpCommand() ?? throw new Exception("yt-dlp를 찾지 못했어요.");
        var args = cmd.prefix.Count == 0 ? new List<string> { "-U" } : new List<string> { "-m", "pip", "install", "-U", "yt-dlp" };
        var r = await Proc.RunAsync(cmd.exe, args, timeout: TimeSpan.FromMinutes(5));
        var text = (r.Out + "\n" + r.Err).Trim();
        return r.Code == 0 ? LastLine(text) : "업데이트 실패: " + LastLine(text);
    }

    /// <summary>Whisper fallback needs Python with faster-whisper (not bundled with the portable release).</summary>
    public static async Task<bool> WhisperAvailableAsync()
    {
        if (Python is not { } py) return false;
        try
        {
            var r = await Proc.RunAsync(py, ["-I", "-c", "import faster_whisper, numpy"], timeout: TimeSpan.FromSeconds(60));
            return r.Code == 0;
        }
        catch { return false; }
    }

    /// <summary>Fetch title + English captions (manual first, then auto). Falls back to whisper when none exist.</summary>
    public static async Task<(VideoMeta meta, List<Fragment> frags)> GetCaptionsAsync(string id, Action<string> status, CancellationToken ct)
    {
        var cached = LoadFragments(id);
        var cachedMeta = LoadMeta(id);
        if (cached is { Count: > 0 } && cachedMeta != null) return (cachedMeta, cached);

        var url = "https://www.youtube.com/watch?v=" + id;
        status("영상 정보 확인 중…");
        var r = await YtDlp(ct, "-J", "--skip-download", url);
        if (r.Code != 0) throw new YtDlpException("영상 정보를 가져오지 못했어요: " + LastLine(r.Err));
        var j = JsonNode.Parse(r.Out)!;
        string title = j["title"]?.ToString() ?? id;
        double dur = j["duration"]?.GetValue<double>() ?? 0;

        string? lang = null; bool auto = false;
        bool testAuto = Environment.GetEnvironmentVariable("EP_TEST_AUTO_CAPTIONS") == "1";   // test hook
        if (!testAuto && j["subtitles"] is JsonObject subs)
            lang = subs.Select(p => p.Key).Where(k => k == "en" || k.StartsWith("en-")).OrderBy(k => k == "en" ? 0 : 1).FirstOrDefault();
        if (lang == null && j["automatic_captions"] is JsonObject autos)
        {
            foreach (var k in new[] { "en-orig", "en" }) if (autos.ContainsKey(k)) { lang = k; break; }
            auto = lang != null;
        }

        var dir = CacheDir(id);
        List<Fragment> frags;
        string source;
        if (lang != null)
        {
            status(auto ? "자동 생성 영어 자막 받는 중…" : "영어 자막 받는 중…");
            foreach (var old in Directory.EnumerateFiles(dir, "cap.*")) File.Delete(old);
            r = await YtDlp(ct, "--skip-download", auto ? "--write-auto-subs" : "--write-subs", "--sub-langs", lang,
                "--sub-format", "json3", "-o", Path.Combine(dir, "cap.%(ext)s"), url);
            var file = Directory.EnumerateFiles(dir, "cap.*.json3").FirstOrDefault()
                       ?? throw new YtDlpException("자막 파일을 받지 못했어요: " + LastLine(r.Err));
            frags = ParseJson3(File.ReadAllText(file), auto);
            source = auto ? "auto" : "manual";
        }
        else
        {
            if (!await WhisperAvailableAsync())
                throw new Exception("이 영상엔 영어 자막이 없어요. 이 PC에선 자막 없는 영상 번역 불가 (영어 자막 있는 영상은 가능)");
            frags = await WhisperAsync(id, url, dir, status, ct);
            source = "whisper";
        }
        if (frags.Count == 0) throw new Exception("영어 대사를 찾지 못했어요.");
        var meta = new VideoMeta(id, title, dur, source);
        Util.AtomicWrite(FragPath(id), JsonSerializer.Serialize(frags, Util.Json));
        Util.AtomicWrite(MetaPath(id), JsonSerializer.Serialize(meta, Util.Json));
        return (meta, frags);
    }

    static string LastLine(string s) => s.Trim().Split('\n').LastOrDefault()?.Trim() ?? "";

    // ---------- json3 ----------
    public static List<Fragment> ParseJson3(string json, bool auto)
    {
        var events = JsonNode.Parse(json)!["events"]!.AsArray();
        var list = new List<Fragment>();
        if (!auto)
        {
            foreach (var e in events)
            {
                if (e?["segs"] is not JsonArray segs) continue;
                var text = string.Concat(segs.Select(s => s?["utf8"]?.ToString() ?? "")).Replace('\n', ' ').Trim();
                text = Regex.Replace(text, @"\s+", " ");
                if (text.Length == 0) continue;
                double s0 = e["tStartMs"]!.GetValue<double>() / 1000, d = (e["dDurationMs"]?.GetValue<double>() ?? 2000) / 1000;
                list.Add(new(s0, s0 + d, text));
            }
            for (int i = 0; i + 1 < list.Count; i++)   // trim overlaps
                if (list[i].E > list[i + 1].S) list[i] = list[i] with { E = Math.Max(list[i].S + 0.3, list[i + 1].S) };
            return list;
        }

        // auto captions: collect words with their own start times, then regroup
        var words = new List<(double t, string w)>();
        foreach (var e in events)
        {
            if (e?["segs"] is not JsonArray segs || e["aAppend"] != null) continue;
            double s0 = e["tStartMs"]!.GetValue<double>();
            foreach (var s in segs)
            {
                var w = (s?["utf8"]?.ToString() ?? "").Trim();
                if (w.Length == 0) continue;
                words.Add(((s0 + (s!["tOffsetMs"]?.GetValue<double>() ?? 0)) / 1000, w));
            }
        }
        int k = 0;
        while (k < words.Count)
        {
            int start = k;
            var sb = new List<string> { words[k].w };
            k++;
            while (k < words.Count && sb.Count < 7 && words[k].t - words[k - 1].t < 0.8 && !Regex.IsMatch(words[k - 1].w, @"[.?!]$") && !words[k].w.StartsWith('['))
            { sb.Add(words[k].w); k++; }
            double end = k < words.Count ? Math.Min(words[k].t, words[k - 1].t + 1.2) : words[k - 1].t + 1.0;
            list.Add(new(words[start].t, Math.Max(end, words[start].t + 0.3), string.Join(' ', sb)));
        }
        return list;
    }

    // ---------- whisper fallback (no English captions) ----------
    const string WhisperScript = """
        import sys, json, subprocess
        import numpy as np
        from faster_whisper import WhisperModel
        src, out = sys.argv[1], sys.argv[2]
        ffmpeg = sys.argv[3] if len(sys.argv) > 3 else 'ffmpeg'
        raw = subprocess.run([ffmpeg, '-v', 'error', '-i', src, '-ac', '1', '-ar', '16000', '-f', 'f32le', '-'], capture_output=True, check=True).stdout
        audio = np.frombuffer(raw, np.float32)
        total = len(audio) / 16000
        m = WhisperModel('medium.en', device='cpu', compute_type='int8')
        segs, _ = m.transcribe(audio, language='en', beam_size=5, word_timestamps=True, vad_filter=True)
        frags = []
        for s in segs:
            words = s.words or []
            cur = []
            for w in words:
                if cur and (len(cur) >= 7 or w.start - cur[-1].end > 0.6 or cur[-1].word.strip().endswith(('.', '?', '!'))):
                    frags.append({'S': cur[0].start, 'E': cur[-1].end, 'Text': ''.join(x.word for x in cur).strip()}); cur = []
                cur.append(w)
            if cur:
                frags.append({'S': cur[0].start, 'E': cur[-1].end, 'Text': ''.join(x.word for x in cur).strip()})
            print(f'PROGRESS {s.end:.0f} {total:.0f}', file=sys.stderr, flush=True)
        json.dump(frags, open(out, 'w', encoding='utf-8'), ensure_ascii=False)
        """;

    static async Task<List<Fragment>> WhisperAsync(string id, string url, string dir, Action<string> status, CancellationToken ct)
    {
        status("영어 자막이 없어서 음성을 받는 중…");
        foreach (var old in Directory.EnumerateFiles(dir, "audio.*")) File.Delete(old);
        var r = await YtDlp(ct, "-f", "bestaudio", "-o", Path.Combine(dir, "audio.%(ext)s"), url);
        var audio = Directory.EnumerateFiles(dir, "audio.*").FirstOrDefault() ?? throw new Exception("음성을 받지 못했어요: " + LastLine(r.Err));

        var tools = Util.Dir(Util.LocalData, "scripts");
        var script = Path.Combine(tools, "transcribe.py");
        File.WriteAllText(script, WhisperScript);
        var outFile = Path.Combine(dir, "whisper.json");
        status("음성 받아쓰는 중… (CPU라 영상 길이만큼 걸릴 수 있어요)");
        r = await Proc.RunAsync(Python!,["-I", script, audio, outFile, Util.FindFfmpeg() ?? "ffmpeg"], workDir: tools,
            timeout: TimeSpan.FromHours(3), ct: ct,
            onErrLine: line =>
            {
                var m = Regex.Match(line, @"^PROGRESS (\d+) (\d+)");
                if (m.Success && int.Parse(m.Groups[2].Value) > 0)
                    status($"음성 받아쓰는 중… {Util.Fmt(int.Parse(m.Groups[1].Value))} / {Util.Fmt(int.Parse(m.Groups[2].Value))}");
            });
        if (r.Code != 0 || !File.Exists(outFile)) throw new Exception("받아쓰기 실패: " + LastLine(r.Err));
        try { File.Delete(audio); } catch { }
        return JsonSerializer.Deserialize<List<Fragment>>(File.ReadAllText(outFile)) ?? new();
    }
}
