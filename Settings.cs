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
        new("haiku", "haiku", "claude-haiku-5-5", "Haiku 5.5 (빠름·사용량 적음)", "Haiku 5.5"),
        new("sonnet", "sonnet", "claude-sonnet-5-5", "Sonnet 5.5 (기본·균형)", "Sonnet 5.5"),
        new("opus", "opus", "claude-opus-5-5", "Opus 5.5 (최고 품질·사용량 많음)", "Opus 5.5"),
        new("fable", "claude-fable-5-2", "claude-fable-5-2", "Fable 5.2", "Fable 5.2"),
    ];

    /// <summary>"cli" = Claude Code (subscription, `claude -p`), "api" = Messages API with an API key.</summary>
    public string Backend { get; set; } = "cli";
    public string Model { get; set; } = "opus";
    public bool CheckUpdates { get; set; } = true;
    public DateTime LastUpdateCheck { get; set; }
    /// <summary>Last known YouTube sign-in state of the app's WebView2 profile (display only; the cookies are the truth).</summary>
    public bool YouTubeSignedIn { get; set; }

    [JsonIgnore] public ModelOption ModelOption => Models.FirstOrDefault(m => m.Key == Model) ?? Models[2];
    [JsonIgnore] public string BackendLabel => Backend == "api" ? "API" : "Claude Code";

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
