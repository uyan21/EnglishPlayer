using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace EnglishPlayer;

public sealed record ModelOption(string Key, string CliName, string ApiId, string Label, string Short)
{
    public override string ToString() => Label;
}

/// <summary>One entry of the main window's model list: an engine plus one of its models.</summary>
public sealed record EngineModel(string Backend, ModelOption Model)
{
    public override string ToString() => $"{(Backend == "cli" ? "Claude" : Backend == "api" ? "Claude API" : AppSettings.LabelFor(Backend))} · {Model.Short}";
}

public sealed class AppSettings
{
    // full ids for the CLI too: its aliases ("opus") move to a newer model with a CLI update, and the label would be wrong
    public static readonly ModelOption[] Models =
    [
        new("haiku", "claude-haiku-5-5", "claude-haiku-5-5", "Haiku 5.5", "Haiku 5.5"),
        new("sonnet", "claude-sonnet-5-6", "claude-sonnet-5-6", "Sonnet 5.6", "Sonnet 5.6"),
        new("opus", "claude-opus-5-6", "claude-opus-5-6", "Opus 5.6", "Opus 5.6"),
        new("fable", "claude-fable-5-2", "claude-fable-5-2", "Fable 5.2", "Fable 5.2"),
    ];

    // Antigravity (`agy models`) and Codex (`codex debug models`, listed ones) — the CLI's own default may not be available on every account
    public static readonly ModelOption[] AgyModels =
    [
        new("gemini-4-hydrogen-medium", "gemini-4-hydrogen-medium", "", "Gemini 4 Hydrogen (Medium)", "Gemini 4 H·Medium"),
        new("gemini-4-hydrogen-high", "gemini-4-hydrogen-high", "", "Gemini 4 Hydrogen (High)", "Gemini 4 H·High"),
        new("gemini-4-hydrogen-xhigh", "gemini-4-hydrogen-xhigh", "", "Gemini 4 Hydrogen (XHigh)", "Gemini 4 H·XHigh"),
        new("gemini-4-hydrogen-low", "gemini-4-hydrogen-low", "", "Gemini 4 Hydrogen (Low)", "Gemini 4 H·Low"),
    ];
    public static readonly ModelOption[] CodexModels =
    [
        new("gpt-5.6-luna", "gpt-5.6-luna", "", "GPT-5.6 Luna", "GPT-5.6 Luna"),
        new("gpt-6-luna", "gpt-6-luna", "", "GPT-6 Luna", "GPT-6 Luna"),
    ];

    /// <summary>Grok's models change with the account: read from `grok models` (default first) and cached.
    /// Until known, one entry with no model id = the CLI's own default.</summary>
    public static readonly ModelOption GrokDefault = new("default", "", "", "Grok 기본 모델", "기본");
    public static ModelOption[] GrokModels { get; private set; } = LoadGrokModels();
    static string GrokCache => Path.Combine(Util.LocalData, "grok-models.json");
    static ModelOption[] LoadGrokModels()
    {
        try { if (JsonSerializer.Deserialize<ModelOption[]>(File.ReadAllText(GrokCache)) is { Length: > 0 } c) return c; } catch { }
        return [GrokDefault];
    }
    /// <summary>Parses `grok models` ("Default model: x", "Available models:" then one id per line, "(default)" marked).</summary>
    public static void SetGrokModels(string modelsOutput)
    {
        var ids = new List<string>(); string? def = null; bool list = false;
        foreach (var raw in modelsOutput.Replace("\r", "").Split('\n'))
        {
            var line = raw.Trim();
            var dm = System.Text.RegularExpressions.Regex.Match(line, @"^Default model:\s*(\S+)", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
            if (dm.Success) { def = dm.Groups[1].Value; continue; }
            if (line.StartsWith("Available models", StringComparison.OrdinalIgnoreCase)) { list = true; continue; }
            if (!list) continue;
            var m = System.Text.RegularExpressions.Regex.Match(line, @"^[*\-•]?\s*([A-Za-z0-9][\w.\-:/]*)\s*(\(default\))?\s*$");
            if (!m.Success) continue;
            ids.Add(m.Groups[1].Value);
            if (m.Groups[2].Success) def ??= m.Groups[1].Value;
        }
        if (ids.Count == 0) return;
        if (def != null && ids.Remove(def)) ids.Insert(0, def);
        var models = ids.Distinct().Select(id =>
        {
            var label = id.StartsWith("grok-", StringComparison.OrdinalIgnoreCase) ? "Grok " + id[5..] : id;
            return new ModelOption(id, id, "", label, label);
        }).ToArray();
        if (models.SequenceEqual(GrokModels)) return;
        GrokModels = models;
        try { Util.AtomicWrite(GrokCache, JsonSerializer.Serialize(models, Util.Json)); } catch { }
    }

    /// <summary>"cli" = Claude Code (subscription), "api" = Claude Messages API (API key), "agy" = Google Antigravity CLI, "codex" = OpenAI Codex CLI, "grok" = xAI Grok CLI.</summary>
    public string Backend { get; set; } = "cli";
    public string Model { get; set; } = "opus";
    public string AgyModel { get; set; } = "gemini-4-hydrogen-medium";
    public string CodexModel { get; set; } = "gpt-5.6-luna";
    public string GrokModel { get; set; } = "default";

    public static ModelOption[] ModelsFor(string backend) => backend switch { "agy" => AgyModels, "codex" => CodexModels, "grok" => GrokModels, _ => Models };
    [JsonIgnore] public string CurrentModelKey
    {
        get => Backend switch { "agy" => AgyModel, "codex" => CodexModel, "grok" => GrokModel, _ => Model };
        set { switch (Backend) { case "agy": AgyModel = value; break; case "codex": CodexModel = value; break; case "grok": GrokModel = value; break; default: Model = value; break; } }
    }
    /// <summary>Engines with a zero-cost usage source (Claude, Antigravity, Codex, Grok).</summary>
    [JsonIgnore] public bool ShowsUsage => Backend is "cli" or "agy" or "codex" or "grok";
    public bool CheckUpdates { get; set; } = true;
    public bool AutoScroll { get; set; } = true;
    /// <summary>Jump over stretches without dialogue (≥ 3 s gaps, music / sound-tag rows) while playing.</summary>
    public bool SkipSilence { get; set; }
    /// <summary>1.1.15's unconfirmed "no captions" marks were re-queued once.</summary>
    public bool NoCapsRechecked { get; set; }
    /// <summary>At the end of a video: 0 stop, 1 next in the playlist, 2 this video again, 3 next and wrap around.</summary>
    public int RepeatMode { get; set; }
    /// <summary>How many translation chunks may run at the same time (1–16).</summary>
    public int MaxConcurrent { get; set; } = 3;
    public DateTime LastUpdateCheck { get; set; }
    /// <summary>Last successful yt-dlp self-update check (UTC); the automatic check runs at most every 6 h.</summary>
    public DateTime LastYtDlpCheck { get; set; }
    /// <summary>Last known YouTube sign-in state of the app's WebView2 profile (display only; the cookies are the truth).</summary>
    public bool YouTubeSignedIn { get; set; }
    /// <summary>Player volume 0–100 and mute, applied to every video.</summary>
    public int Volume { get; set; } = 100;
    public bool Muted { get; set; }
    /// <summary>소리 키우기 for YouTube videos: 0 = off, 6, 12, 18, 24 or 30 dB (limited so it does not clip).</summary>
    public int BoostDb { get; set; }
    /// <summary>Player toggles, kept on and off across videos and restarts.</summary>
    public bool ShowEn { get; set; } = true;
    public bool ShowKo { get; set; } = true;
    public bool LoopLine { get; set; }
    public bool StopEach { get; set; }
    /// <summary>느리게: index into 1×, 0.75×, 0.5×, 0.25×.</summary>
    public int RateIdx { get; set; }
    /// <summary>Dictionary panel left open, with its word (reopened at start without saving to the 단어장).</summary>
    /// <summary>단어 클릭 시 문맥 뜻 (AI): off = only the dictionary-vs-subtitle match, never a call.</summary>
    public bool ContextAi { get; set; } = true;
    /// <summary>Claude API credit when the count started (US$), for "남음 약 $x"; null = not given.</summary>
    public double? ApiCredit { get; set; }
    public bool DictOpen { get; set; }
    public string DictWord { get; set; } = "";
    /// <summary>단어장 print sheet and 옮겨 적기 options, remembered.</summary>
    public SheetOptions PrintSheet { get; set; } = new();
    /// <summary>The newest version whose "바뀐 점" was shown (first start after an update).</summary>
    public string LastSeenVersion { get; set; } = "";
    /// <summary>No settings file yet: a fresh install.</summary>
    [JsonIgnore] public bool IsNew { get; private set; }
    public SheetOptions CopySheet { get; set; } = new() { Copied = 1, Size = 2 };

    [JsonIgnore] public ModelOption ModelOption => ModelsFor(Backend).FirstOrDefault(m => m.Key == CurrentModelKey) ?? (Backend is "agy" or "codex" or "grok" ? ModelsFor(Backend)[0] : Models[2]);
    public static string LabelFor(string backend) => backend switch { "api" => "API", "agy" => "Antigravity", "codex" => "Codex", "grok" => "Grok", _ => "Claude Code" };
    [JsonIgnore] public string BackendLabel => LabelFor(Backend);

    static string FilePath => Path.Combine(Util.AppData, "settings.json");
    static string KeyPath => Path.Combine(Util.AppData, "apikey.bin");

    public static AppSettings Load()
    {
        if (!File.Exists(FilePath)) return new() { IsNew = true };
        return Util.LoadJson<AppSettings>(FilePath, () => new());
    }

    /// <summary>A locked or read-only settings file is skipped (the change stays for this run) instead of a crash box.</summary>
    public void Save() { try { Util.AtomicWrite(FilePath, JsonSerializer.Serialize(this, Util.Json)); } catch (IOException) { } catch (UnauthorizedAccessException) { } }

    // ---- API key: DPAPI (current user) at rest; never logged ----
    public static string? LoadApiKey()
    {
        try
        {
            if (File.Exists(KeyPath))
                return Encoding.UTF8.GetString(ProtectedData.Unprotect(File.ReadAllBytes(KeyPath), null, DataProtectionScope.CurrentUser));
        }
        catch { }
        var env = Environment.GetEnvironmentVariable("ANTHROPIC_API_KEY");
        return string.IsNullOrWhiteSpace(env) ? null : env;
    }

    public static bool HasSavedKey => File.Exists(KeyPath);

    public static void SaveApiKey(string? key)
    {
        if (string.IsNullOrWhiteSpace(key)) { if (File.Exists(KeyPath)) File.Delete(KeyPath); return; }
        File.WriteAllBytes(KeyPath, ProtectedData.Protect(Encoding.UTF8.GetBytes(key.Trim()), null, DataProtectionScope.CurrentUser));
    }
}
