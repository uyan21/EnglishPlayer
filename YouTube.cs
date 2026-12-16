using System.IO;
using System.Net.Http;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace EnglishPlayer;

/// <summary>Channel: uploader name (kept since 1.3.0 for the library; "" for older caches).</summary>
public sealed record VideoMeta(string Id, string Title, double Duration, string CaptionSource, string Channel = "");

/// <summary>Per-video translation state, saved after every finished chunk.</summary>
public sealed class TranslationState
{
    public sealed class Chunk
    {
        public int A { get; set; }
        public int B { get; set; }
        public List<CueRec>? Cues { get; set; }   // null = not translated yet
        public string? Model { get; set; }
        /// <summary>Gave up on this chunk in the last run (English only); retried by the next run.</summary>
        public bool? Failed { get; set; }
    }
    public string Model { get; set; } = "";
    public string Backend { get; set; } = "";
    public List<Chunk> Chunks { get; set; } = new();
    public bool Complete => Chunks.Count > 0 && Chunks.All(c => c.Cues != null);
    [System.Text.Json.Serialization.JsonIgnore] public int FailedCount => Chunks.Count(c => c.Cues == null && c.Failed == true);
}

/// <summary>yt-dlp looks broken against the current YouTube (extractor/signature errors): the UI suggests updating yt-dlp.</summary>
public sealed class YtDlpException(string msg, string detail = "") : Exception(msg) { public string Detail { get; } = detail; }

/// <summary>YouTube is rate-limiting this IP (HTTP 429 / bot check). Retry later; updating yt-dlp won't help.</summary>
public sealed class YtRateLimitException(string detail) : Exception("유튜브가 잠시 요청을 막았어요(429)") { public string Detail { get; } = detail; }

/// <summary>The video's audio isn't English (e.g. a Japanese movie with burned-in subs): play it without subtitles.</summary>
public sealed class NotEnglishException(string langName, string code) : Exception($"이 영상은 영어 음성이 아니에요 ({langName}). 영어 더빙 영상을 열어 주세요")
{ public string Code { get; } = code; }

/// <summary>Any other caption failure: short message for the status line, full text in Detail.</summary>
public sealed class YtFetchException(string msg, string detail) : Exception(msg) { public string Detail { get; } = detail; }
/// <summary>A batch run stopped (YouTube pushed back) before reaching this video: not a result, fetch it again later.</summary>
public sealed class YtNotReachedException() : Exception("batch stopped before this video");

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

    /// <summary>Path inside the cache folder without creating the folder (reads must not leave empty folders behind).</summary>
    static string Peek(string id, string file) => Path.Combine(Util.LocalData, "yt", id, file);
    public static VideoMeta? LoadMeta(string id)
    {
        try { return JsonSerializer.Deserialize<VideoMeta>(File.ReadAllText(Peek(id, "meta.json"))); } catch { return null; }
    }
    public static List<Fragment>? LoadFragments(string id)
    {
        try { return JsonSerializer.Deserialize<List<Fragment>>(File.ReadAllText(Peek(id, "fragments.json"))); } catch { return null; }
    }
    public static TranslationState? LoadState(string id)
    {
        try { return JsonSerializer.Deserialize<TranslationState>(File.ReadAllText(Peek(id, "cues.json"))); } catch { return null; }
    }
    /// <summary>Fully translated in the cache (checked without creating the cache folder).</summary>
    public static bool IsTranslated(string id) => File.Exists(Path.Combine(Util.LocalData, "yt", id, "cues.json")) && LoadState(id)?.Complete == true;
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

    /// <summary>Two lanes: the video on screen (YtLock) never waits behind playlist batches and checks (BgLock);
    /// the self-update takes every slot of both, so the exe is never replaced while a fetch uses it.</summary>
    const int YtSlots = 2, BgSlots = 4;
    static readonly SemaphoreSlim YtLock = new(YtSlots, YtSlots), BgLock = new(BgSlots, BgSlots);

    static Task<Proc.Result> YtDlp(CancellationToken ct, params string[] args) => YtDlp(ct, null, false, args);
    static Task<Proc.Result> YtDlp(CancellationToken ct, Action<string>? onOutLine, bool background, params string[] args) => YtDlp(ct, onOutLine, null, background, args);
    static async Task<Proc.Result> YtDlp(CancellationToken ct, Action<string>? onOutLine, Action<string>? onErrLine, bool background, params string[] args)
    {
        var cmd = YtDlpCommand() ?? throw new YtDlpException("yt-dlp를 찾지 못했어요");
        var a = new List<string>(cmd.prefix) { "--no-warnings", "--no-playlist", "--sleep-requests", background ? "0.5" : "1" };
        if (Util.FindOnPath("node.exe") != null) { a.Add("--js-runtimes"); a.Add("node"); }
        a.AddRange(args);
        Proc.Result r;
        var lane = background ? BgLock : YtLock;
        await lane.WaitAsync(ct);
        try { r = await Proc.RunAsync(cmd.exe, a, timeout: TimeSpan.FromMinutes(background ? 15 : 5), ct: ct, onOutLine: onOutLine, onErrLine: onErrLine); }
        finally { lane.Release(); }
        if (r.Code != 0 && r.Err.Contains("No module named yt_dlp"))
            throw new YtDlpException("yt-dlp가 설치되어 있지 않아요.");
        return r;
    }

    static readonly Regex ListRx = new(@"[?&]list=([A-Za-z0-9_-]+)");
    /// <summary>Playlist id of a link with list=, else null.</summary>
    public static string? ParseList(string input) { var m = ListRx.Match(input); return m.Success ? m.Groups[1].Value : null; }

    /// <summary>A playlist in order (one flat listing, no per-video requests).</summary>
    public static async Task<Playlist> PlaylistAsync(string url, CancellationToken ct, string? cookiesFile = null)
    {
        var auth = cookiesFile != null ? new[] { "--cookies", cookiesFile } : Array.Empty<string>();
        var r = await YtDlp(ct, [.. auth, "--yes-playlist", "--flat-playlist", "-J", url]);
        JsonNode? j = null;
        try { j = JsonNode.Parse(r.Out); } catch { }
        if (j == null) throw Classify("재생목록을 가져오지 못했어요", r.Err);
        var pl = new Playlist { Id = j["id"]?.ToString() ?? ParseList(url) ?? "", Title = j["title"]?.ToString() ?? "재생목록", AddedAt = DateTime.UtcNow };
        if (j["entries"] is JsonArray es)
            foreach (var e in es)
            {
                var id = e?["id"]?.ToString();
                if (id == null || !Regex.IsMatch(id, "^[A-Za-z0-9_-]{11}$") || pl.Items.Any(x => x.Id == id)) continue;
                double dur = 0; try { dur = e!["duration"]?.GetValue<double>() ?? 0; } catch { }
                pl.Items.Add(new PlItem { Id = id, Title = e!["title"]?.ToString() ?? id, Duration = dur });
            }
        return pl;
    }

    /// <summary>Installed yt-dlp version (set once known), e.g. "2026.12.12".</summary>
    public static string? YtDlpVersion { get; private set; }

    static async Task<string?> VersionAsync((string exe, List<string> prefix) cmd)
    {
        try
        {
            var r = await Proc.RunAsync(cmd.exe, [.. cmd.prefix, "--version"], timeout: TimeSpan.FromSeconds(60));
            var v = LastLine(r.Out);
            return r.Code == 0 && v.Length > 0 ? v : null;
        }
        catch { return null; }
    }

    static readonly TimeSpan UpdateGap = TimeSpan.FromHours(6);

    /// <summary>
    /// Self-update the standalone yt-dlp.exe (`-U`), or the pip package. Skipped when the last successful check was under 6 h ago
    /// (unless force). Returns "old → new" only if the version changed; failures (offline, read-only folder) are only logged.
    /// </summary>
    public static async Task<string?> UpdateYtDlpAsync(AppSettings settings, bool force, Action<string> log)
    {
        var cmd = YtDlpCommand();
        if (cmd == null) { log("yt-dlp update: yt-dlp not found"); return null; }
        if (!force && DateTime.UtcNow - settings.LastYtDlpCheck < UpdateGap)
        {
            YtDlpVersion ??= await VersionAsync(cmd.Value);
            log($"yt-dlp update skipped (checked < 6 h ago), version {YtDlpVersion}");
            return null;
        }
        for (int i = 0; i < YtSlots; i++) await YtLock.WaitAsync();
        for (int i = 0; i < BgSlots; i++) await BgLock.WaitAsync();
        try
        {
            var before = await VersionAsync(cmd.Value);
            var args = cmd.Value.prefix.Count == 0 ? new List<string> { "-U" } : new List<string> { "-m", "pip", "install", "-U", "yt-dlp" };
            var r = await Proc.RunAsync(cmd.Value.exe, args, timeout: TimeSpan.FromMinutes(5), contain: false);   // a self-update may finish in a helper
            var after = await VersionAsync(cmd.Value) ?? before;
            if (after != null) YtDlpVersion = after;
            log($"yt-dlp update (force={force}) exit={r.Code} {before} → {after}: {LastLine((r.Out + "\n" + r.Err).Trim())}");
            if (r.Code != 0) return null;
            settings.LastYtDlpCheck = DateTime.UtcNow;
            try { settings.Save(); } catch { }
            return before != null && after != null && before != after ? $"yt-dlp {before} → {after}" : null;
        }
        catch (Exception ex) { log("yt-dlp update failed: " + ex.Message); return null; }
        finally { YtLock.Release(YtSlots); BgLock.Release(BgSlots); }
    }

    /// <summary>True for extractor/format breakage that a newer yt-dlp may fix (not rate limits, offline, unavailable/private videos).</summary>
    public static bool LooksFixableByUpdate(string detail) =>
        !Regex.IsMatch(detail, @"unavailable|private|members-only|age|copyright|removed|deleted|getaddrinfo|Unable to download webpage|Temporary failure|timed out|Connection|network|Name or service", RegexOptions.IgnoreCase);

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

    /// <summary>
    /// Title + English captions, using only NATIVE English tracks:
    ///  1) one yt-dlp extraction: info.json + manual English subtitles (creator-made, never translated);
    ///  2) else, if the audio is English, the original-language auto captions (a track without "tlang" — never YouTube's
    ///     auto-translated tracks, which are heavily rate-limited and wrong for non-English audio);
    ///  3) else, English audio without captions → whisper; non-English audio → NotEnglishException.
    /// cookiesFile = the user's YouTube session (optional).
    /// </summary>
    public static async Task<(VideoMeta meta, List<Fragment> frags)> GetCaptionsAsync(string id, Action<string> status, CancellationToken ct, string? cookiesFile = null, bool whisper = true, bool background = false)
    {
        var cached = LoadFragments(id);
        var cachedMeta = LoadMeta(id);
        if (cached is { Count: > 0 } && cachedMeta != null) return (cachedMeta, cached);

        var url = "https://www.youtube.com/watch?v=" + id;
        var dir = CacheDir(id);
        // captions/metadata only: don't fail when the (signed-in) client exposes no downloadable formats
        var auth = (cookiesFile != null ? new[] { "--cookies", cookiesFile } : Array.Empty<string>())
            .Append("--ignore-no-formats-error").ToArray();
        foreach (var old in Directory.EnumerateFiles(dir, "cap.*")) File.Delete(old);

        status("영어 자막 받는 중");
        SimulateRateLimit();   // test hook, before any network request
        bool testAuto = Environment.GetEnvironmentVariable("EP_TEST_AUTO_CAPTIONS") == "1";   // test hook: skip manual subs
        var r = await YtDlp(ct, null, background, [.. auth, "--skip-download", "--write-info-json",
            .. (testAuto ? Array.Empty<string>() : new[] { "--write-subs", "--sub-langs", "en,en-.*", "--sub-format", "json3" }),
            "-o", Path.Combine(dir, "cap.%(ext)s"), url]);
        ct.ThrowIfCancellationRequested();   // cancelled (or deleted from the library) while yt-dlp ran: write nothing
        var infoFile = Path.Combine(dir, "cap.info.json");
        if (!File.Exists(infoFile)) throw Classify("영상 정보를 가져오지 못했어요", r.Err);
        var j = JsonNode.Parse(File.ReadAllText(infoFile))!;
        try { File.Delete(infoFile); } catch { }   // big (all formats); title/duration go to meta.json
        string title = j["title"]?.ToString() ?? id;
        double dur = j["duration"]?.GetValue<double>() ?? 0;
        string ch = j["channel"]?.ToString() ?? j["uploader"]?.ToString() ?? "";

        // 1) manual English subtitles
        var file = Directory.EnumerateFiles(dir, "cap.*.json3").OrderBy(f => f.EndsWith(".en.json3") ? 0 : 1).FirstOrDefault();
        if (file != null) return Finish(id, title, dur, ch, "manual", ParseJson3(File.ReadAllText(file), false));
        if (!testAuto && HasError(r.Err) && (j["subtitles"] as JsonObject)?.Any(p => p.Key == "en" || p.Key.StartsWith("en-")) == true)
            throw Classify("자막 파일을 받지 못했어요", r.Err);

        // 2) audio language
        var autos = j["automatic_captions"] as JsonObject;
        string? audio = j["language"]?.ToString();
        audio ??= autos?.Select(p => p.Key).FirstOrDefault(k => k.EndsWith("-orig"))?[..^5];
        if (audio != null && !audio.StartsWith("en", StringComparison.OrdinalIgnoreCase))
            throw new NotEnglishException(LanguageName(audio), audio);

        // 3) native English auto captions (no tlang)
        string? native = new[] { "en-orig", "en" }.Concat(autos?.Select(p => p.Key).Where(k => k.StartsWith("en-")) ?? [])
            .Distinct().FirstOrDefault(k => autos != null && autos[k] is JsonArray fmts && fmts.Count > 0 &&
                fmts.All(f => !(f?["url"]?.ToString() ?? "").Contains("tlang=")));
        if (native != null)
        {
            status("자동 생성 영어 자막 받는 중");
            r = await YtDlp(ct, null, background, [.. auth, "--skip-download", "--write-auto-subs", "--sub-langs", native,
                "--sub-format", "json3", "-o", Path.Combine(dir, "cap.%(ext)s"), url]);
            file = Directory.EnumerateFiles(dir, "cap.*.json3").FirstOrDefault();
            if (file == null) throw Classify("자막 파일을 받지 못했어요", r.Err);
            return Finish(id, title, dur, ch, "auto", ParseJson3(File.ReadAllText(file), true));
        }

        // 4) English audio, no captions → whisper
        if (!whisper || !await WhisperAvailableAsync())
            throw new YtFetchException("이 영상엔 영어 자막이 없어요", "No native English captions; whisper (Python + faster-whisper) not available on this PC.");
        return Finish(id, title, dur, ch, "whisper", await WhisperAsync(id, url, dir, status, ct));
    }

    static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(30) };

    /// <summary>Playlist items: one yt-dlp run reads the player data of many videos (no formats, no JS challenge, no files);
    /// each video's English json3 track is then fetched directly, as soon as its line arrives. onResult gets, per id,
    /// (VideoMeta, List&lt;Fragment&gt;) (also cached to disk) or an Exception (NotEnglish / no captions / 429 / other).</summary>
    public static async Task BatchCaptionsAsync(IReadOnlyList<string> ids, string? cookiesFile, Action<string, object> onResult, CancellationToken ct)
    {
        var todo = new List<string>();
        foreach (var id in ids)
        {
            if (LoadFragments(id) is { Count: > 0 } f && LoadMeta(id) is { } m) onResult(id, (m, f));
            else todo.Add(id);
        }
        if (todo.Count == 0) return;
        try { SimulateRateLimit(); }
        catch (Exception ex) { foreach (var id in todo) onResult(id, ex); return; }
        var seen = new HashSet<string>();
        var work = new List<Task>();
        void OnLine(string line)
        {
            if (!line.TrimStart().StartsWith('{')) return;
            JsonNode? j = null;
            try { j = JsonNode.Parse(line); } catch { }
            if (j?["id"]?.ToString() is not { } id || !todo.Contains(id)) return;
            lock (seen)
            {
                if (!seen.Add(id)) return;
                work.Add(Task.Run(async () =>
                {
                    object res;
                    try { res = await FromInfoAsync(id, j, ct); }
                    catch (Exception ex) { res = ex; }
                    onResult(id, res);
                }));
            }
        }
        var auth = cookiesFile != null ? new[] { "--cookies", cookiesFile } : Array.Empty<string>();
        // one video after another in a single run; YouTube pushing back stops the run at once (the rest are fetched after the pause)
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var errs = new System.Text.StringBuilder();
        bool limited = false;
        void OnErr(string l)
        {
            lock (errs) errs.Append(l).Append('\n');
            if (Regex.IsMatch(l, @"HTTP Error 429|Too Many Requests|confirm you.re not a bot", RegexOptions.IgnoreCase)) { limited = true; try { stop.Cancel(); } catch { } }
        }
        try
        {
            await YtDlp(stop.Token, OnLine, OnErr, true, [.. auth, "--ignore-no-formats-error", "--skip-download", "--extractor-args", "youtube:player_skip=js;skip=hls,dash",
                "-j", .. todo.Select(id => "https://www.youtube.com/watch?v=" + id)]);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested && limited) { }
        Task[] pending; lock (seen) pending = work.ToArray();
        await Task.WhenAll(pending);
        string err; lock (errs) err = errs.ToString();
        foreach (var id in todo)
        {
            lock (seen) if (seen.Contains(id)) continue;
            var mine = string.Join("\n", err.Split('\n').Where(l => l.Contains(id)));
            if (mine.Length > 0) onResult(id, Classify("영상 정보를 가져오지 못했어요", mine));
            else if (limited) onResult(id, new YtNotReachedException());   // the run stopped before this one
            else onResult(id, Classify("영상 정보를 가져오지 못했어요", err));
        }
    }

    /// <summary>Same choice as GetCaptionsAsync, from a -j info object: manual English, else native English auto captions.</summary>
    static async Task<(VideoMeta, List<Fragment>)> FromInfoAsync(string id, JsonNode j, CancellationToken ct)
    {
        string title = j["title"]?.ToString() ?? id;
        double dur = 0; try { dur = j["duration"]?.GetValue<double>() ?? 0; } catch { }
        string ch = j["channel"]?.ToString() ?? j["uploader"]?.ToString() ?? "";
        static string? Json3(JsonNode? fmts) => (fmts as JsonArray)?.FirstOrDefault(f => f?["ext"]?.ToString() == "json3")?["url"]?.ToString();
        var subs = j["subtitles"] as JsonObject;
        var manual = subs?.Where(p => p.Key == "en" || p.Key.StartsWith("en-")).OrderBy(p => p.Key == "en" ? 0 : 1).Select(p => Json3(p.Value)).FirstOrDefault(u => u != null);
        if (manual != null) return Finish(id, title, dur, ch, "manual", ParseJson3(await GetSubAsync(manual, ct), false));
        var autos = j["automatic_captions"] as JsonObject;
        string? audio = j["language"]?.ToString();
        audio ??= autos?.Select(p => p.Key).FirstOrDefault(k => k.EndsWith("-orig"))?[..^5];
        if (audio != null && !audio.StartsWith("en", StringComparison.OrdinalIgnoreCase))
            throw new NotEnglishException(LanguageName(audio), audio);
        var native = new[] { "en-orig", "en" }.Concat(autos?.Select(p => p.Key).Where(k => k.StartsWith("en-")) ?? [])
            .Distinct().Select(k => autos?[k] is JsonArray fmts && fmts.Count > 0 && fmts.All(f => !(f?["url"]?.ToString() ?? "").Contains("tlang=")) ? Json3(fmts) : null)
            .FirstOrDefault(u => u != null);
        // a light (no-JS) read can come back without caption tracks when YouTube is busy: not proof, the caller checks again
        if (native == null || SimulateNoCaps()) throw new YtFetchException("이 영상엔 영어 자막이 없어요", BatchNoCaps);
        return Finish(id, title, dur, ch, "auto", ParseJson3(await GetSubAsync(native, ct), true));
    }

    /// <summary>Detail of a batch result without caption tracks (unconfirmed).</summary>
    public const string BatchNoCaps = "batch: no caption tracks in the light read";

    static async Task<string> GetSubAsync(string url, CancellationToken ct)
    {
        using var resp = await Http.GetAsync(url, ct);
        if ((int)resp.StatusCode == 429) throw new YtRateLimitException("subtitle download: HTTP Error 429");
        if (!resp.IsSuccessStatusCode) throw new YtFetchException("자막 파일을 받지 못했어요", $"subtitle download: HTTP {(int)resp.StatusCode}");
        return await resp.Content.ReadAsStringAsync(ct);
    }

    static string LanguageName(string code) => code.Split('-')[0].ToLowerInvariant() switch
    {
        "ja" => "일본어", "ko" => "한국어", "zh" => "중국어", "es" => "스페인어", "fr" => "프랑스어", "de" => "독일어",
        "ru" => "러시아어", "pt" => "포르투갈어", "it" => "이탈리아어", "hi" => "힌디어", "th" => "태국어", "vi" => "베트남어",
        "id" => "인도네시아어", "ar" => "아랍어", "tr" => "터키어",
        _ => code,
    };

    static (VideoMeta, List<Fragment>) Finish(string id, string title, double dur, string channel, string source, List<Fragment> frags)
    {
        if (frags.Count == 0) throw new YtFetchException("영어 대사를 찾지 못했어요", "caption track was empty");
        var meta = new VideoMeta(id, title, dur, source, channel);
        Util.AtomicWrite(FragPath(id), JsonSerializer.Serialize(frags, Util.Json));   // cache immediately
        Util.AtomicWrite(MetaPath(id), JsonSerializer.Serialize(meta, Util.Json));
        return (meta, frags);
    }

    static bool HasError(string err) => err.Contains("ERROR", StringComparison.OrdinalIgnoreCase);

    /// <summary>Map yt-dlp stderr to: rate limit (retry later) / extractor breakage (update yt-dlp) / other.</summary>
    public static Exception Classify(string shortMsg, string err)
    {
        var detail = string.Join(" | ", err.Split('\n').Select(l => l.Trim()).Where(l => l.Length > 0).TakeLast(3));
        if (Regex.IsMatch(err, @"HTTP Error 429|Too Many Requests|rate.?limit|Sign in to confirm you.re not a bot|confirm you are not a bot", RegexOptions.IgnoreCase))
            return new YtRateLimitException(detail);
        if (Regex.IsMatch(err, @"Unsupported URL|Unable to extract|nsig|n-sig|signature|Unable to decode|Failed to parse JSON|player response|extractor", RegexOptions.IgnoreCase))
            return new YtDlpException(shortMsg, detail);
        return new YtFetchException(shortMsg, detail);
    }

    /// <summary>Test hook: EP_TEST_YT_429=N makes the first N caption fetches of this process fail with a 429.</summary>
    static int _simulated;
    static void SimulateRateLimit()
    {
        if (int.TryParse(Environment.GetEnvironmentVariable("EP_TEST_YT_429"), out var n) && _simulated < n)
        {
            _simulated++;
            throw Classify("자막 파일을 받지 못했어요", "ERROR: Unable to download video subtitles for 'en': HTTP Error 429: Too Many Requests (simulated)");
        }
    }

    /// <summary>Test hook: EP_TEST_BATCH_NOCAPS=N makes the first N batch reads come back without caption tracks.</summary>
    static int _simNoCaps;
    static bool SimulateNoCaps() => int.TryParse(Environment.GetEnvironmentVariable("EP_TEST_BATCH_NOCAPS"), out var n) && Interlocked.Increment(ref _simNoCaps) <= n;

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
        status("영어 자막이 없어서 음성을 받는 중");
        foreach (var old in Directory.EnumerateFiles(dir, "audio.*")) File.Delete(old);
        var r = await YtDlp(ct, "-f", "bestaudio", "-o", Path.Combine(dir, "audio.%(ext)s"), url);
        var audio = Directory.EnumerateFiles(dir, "audio.*").FirstOrDefault() ?? throw new Exception("음성을 받지 못했어요: " + LastLine(r.Err));

        var tools = Util.Dir(Util.LocalData, "scripts");
        var script = Path.Combine(tools, "transcribe.py");
        File.WriteAllText(script, WhisperScript);
        var outFile = Path.Combine(dir, "whisper.json");
        status("음성 받아쓰는 중 (CPU라 영상 길이만큼 걸릴 수 있어요)");
        r = await Proc.RunAsync(Python!,["-I", script, audio, outFile, Util.FindFfmpeg() ?? "ffmpeg"], workDir: tools,
            timeout: TimeSpan.FromHours(3), ct: ct,
            onErrLine: line =>
            {
                var m = Regex.Match(line, @"^PROGRESS (\d+) (\d+)");
                if (m.Success && int.Parse(m.Groups[2].Value) > 0)
                    status($"음성 받아쓰는 중 {Util.Fmt(int.Parse(m.Groups[1].Value))} / {Util.Fmt(int.Parse(m.Groups[2].Value))}");
            });
        if (r.Code != 0 || !File.Exists(outFile)) throw new Exception("받아쓰기 실패: " + LastLine(r.Err));
        try { File.Delete(audio); } catch { }
        return JsonSerializer.Deserialize<List<Fragment>>(File.ReadAllText(outFile)) ?? new();
    }
}
