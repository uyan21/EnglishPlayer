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

public sealed class AppSettings
{
    public static readonly ModelOption[] Models =
    [
        new("haiku", "haiku", "claude-haiku-5-5", "Haiku 5.5", "Haiku 5.5"),
        new("sonnet", "sonnet", "claude-sonnet-5-5", "Sonnet 5.5", "Sonnet 5.5"),
        new("opus", "opus", "claude-opus-5-5", "Opus 5.5", "Opus 5.5"),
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

    /// <summary>"cli" = Claude Code (subscription), "api" = Claude Messages API (API key), "agy" = Google Antigravity CLI, "codex" = OpenAI Codex CLI.</summary>
    public string Backend { get; set; } = "cli";
    public string Model { get; set; } = "opus";
    public string AgyModel { get; set; } = "gemini-4-hydrogen-medium";
    public string CodexModel { get; set; } = "gpt-5.6-luna";

    public static ModelOption[] ModelsFor(string backend) => backend switch { "agy" => AgyModels, "codex" => CodexModels, _ => Models };
    [JsonIgnore] public string CurrentModelKey
    {
        get => Backend switch { "agy" => AgyModel, "codex" => CodexModel, _ => Model };
        set { switch (Backend) { case "agy": AgyModel = value; break; case "codex": CodexModel = value; break; default: Model = value; break; } }
    }
    /// <summary>Claude Code is the only backend with a subscription usage meter.</summary>
    [JsonIgnore] public bool ShowsUsage => Backend == "cli";
    public bool CheckUpdates { get; set; } = true;
    /// <summary>How many translation jobs may run at the same time (1–8).</summary>
    public int MaxConcurrent { get; set; } = 3;
    public DateTime LastUpdateCheck { get; set; }
    /// <summary>Last known YouTube sign-in state of the app's WebView2 profile (display only; the cookies are the truth).</summary>
    public bool YouTubeSignedIn { get; set; }

    [JsonIgnore] public ModelOption ModelOption => ModelsFor(Backend).FirstOrDefault(m => m.Key == CurrentModelKey) ?? (Backend is "agy" or "codex" ? ModelsFor(Backend)[0] : Models[2]);
    public static string LabelFor(string backend) => backend switch { "api" => "API", "agy" => "Antigravity", "codex" => "Codex", _ => "Claude Code" };
    [JsonIgnore] public string BackendLabel => LabelFor(Backend);

    static string FilePath => Path.Combine(Util.AppData, "settings.json");
    static string KeyPath => Path.Combine(Util.AppData, "apikey.bin");

    public static AppSettings Load()
    {
        try { return JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(FilePath)) ?? new(); }
        catch { return new(); }
    }

    public void Save() => Util.AtomicWrite(FilePath, JsonSerializer.Serialize(this, Util.Json));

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
