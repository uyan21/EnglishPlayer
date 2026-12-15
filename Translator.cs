using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Anthropic;
using Anthropic.Models.Beta.Messages;

namespace EnglishPlayer;

public sealed record LlmReply(string Text, string UsageNote);

public interface ILlmBackend
{
    string Name { get; }
    int ChunkSize { get; }
    Task<LlmReply> CompleteAsync(string system, string user, CancellationToken ct);
}

/// <summary>Claude Code CLI in headless mode (`claude -p`), using the user's own subscription login.</summary>
public sealed class ClaudeCliBackend(ModelOption model) : ILlmBackend
{
    public string Name => $"Claude Code · {model.Short}";
    public int ChunkSize => 400;   // few, large calls

    public static string? FindClaude()
    {
        var local = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".local", "bin", "claude.exe");
        if (File.Exists(local)) return local;
        var onPath = Util.FindOnPath("claude.exe");
        if (onPath != null) return onPath;
        var npm = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "npm", "claude.cmd");
        return File.Exists(npm) ? npm : Util.FindOnPath("claude.cmd");
    }

    public async Task<LlmReply> CompleteAsync(string system, string user, CancellationToken ct)
    {
        var claude = FindClaude() ?? throw new Exception("Claude Code(claude)를 찾지 못했어요. 설치되어 있고 로그인되어 있는지 확인해 주세요.");
        var args = new List<string>
        {
            "-p", "--output-format", "json",
            "--model", model.CliName,
            "--tools", "",                       // no tools at all
            "--no-session-persistence",          // no session files left behind
            "--strict-mcp-config",               // no --mcp-config given => no MCP servers start
            "--setting-sources", "",             // skip user/project/local settings (hooks, plugins, CLAUDE.md)
            "--system-prompt", system,           // replaces Claude Code's default system prompt
        };
        string exe = claude;
        if (claude.EndsWith(".cmd", StringComparison.OrdinalIgnoreCase)) { args.InsertRange(0, ["/c", claude]); exe = "cmd.exe"; }

        var env = new Dictionary<string, string?> { ["ANTHROPIC_API_KEY"] = null };  // force the subscription login
        var work = Util.Dir(Util.LocalData, "work");
        var r = await Proc.RunAsync(exe, args, stdin: user, workDir: work, timeout: TimeSpan.FromMinutes(15), env: env, ct: ct);

        JsonNode? j = null;
        try { j = JsonNode.Parse(r.Out); } catch { }
        if (j == null)
            throw new Exception($"Claude Code 응답을 읽지 못했어요 (exit {r.Code}): " + Trim(r.Err.Length > 0 ? r.Err : r.Out));
        if (j["is_error"]?.GetValue<bool>() == true)
            throw new Exception("Claude Code 오류: " + Trim(j["result"]?.ToString() ?? r.Out));

        var u = j["usage"];
        string note = u == null ? "" :
            $"in {u["input_tokens"]} + cache_write {u["cache_creation_input_tokens"]} + cache_read {u["cache_read_input_tokens"]}, out {u["output_tokens"]}, {j["duration_ms"]}ms";
        return new LlmReply(j["result"]?.ToString() ?? "", note);
    }

    static string Trim(string s) => s.Length > 300 ? s[..300] + "…" : s.Trim();
}

/// <summary>Claude Messages API via the official C# SDK, with an API key the user entered.</summary>
public sealed class ClaudeApiBackend(ModelOption model, string apiKey) : ILlmBackend
{
    public string Name => $"API · {model.Short}";
    public int ChunkSize => 250;

    static readonly Dictionary<string, JsonElement> Schema = new()
    {
        ["type"] = JsonSerializer.SerializeToElement("object"),
        ["properties"] = JsonSerializer.SerializeToElement(new
        {
            cues = new
            {
                type = "array",
                items = new
                {
                    type = "object",
                    properties = new { f = new { type = "integer" }, t = new { type = "integer" }, en = new { type = "string" }, ko = new { type = "string" } },
                    required = new[] { "f", "t", "en", "ko" },
                    additionalProperties = false,
                },
            },
        }),
        ["required"] = JsonSerializer.SerializeToElement(new[] { "cues" }),
        ["additionalProperties"] = JsonSerializer.SerializeToElement(false),
    };

    public async Task<LlmReply> CompleteAsync(string system, string user, CancellationToken ct)
    {
        var client = new AnthropicClient { ApiKey = apiKey };
        var baseUrl = Environment.GetEnvironmentVariable("EP_ANTHROPIC_BASE_URL");   // test hook: local mock server
        if (!string.IsNullOrEmpty(baseUrl)) client = new AnthropicClient { ApiKey = apiKey, BaseUrl = baseUrl };

        var p = new MessageCreateParams
        {
            Model = model.ApiId,
            MaxTokens = 16000,
            System = system,
            OutputConfig = new BetaOutputConfig
            {
                Effort = Effort.Medium,
                Format = new BetaJsonOutputFormat { Schema = Schema },
            },
            Messages = [new BetaUserMessageParam { Content = user }],
        };
        if (model.Key != "haiku")   // server-side refusal fallback (not offered for Haiku)
        {
            p = p with { Betas = ["server-side-fallback-2026-07-01"], Fallbacks = new Default() };
        }

        BetaMessage msg;
        try { msg = await client.Beta.Messages.Create(p, ct); }
        catch (Anthropic.Exceptions.AnthropicUnauthorizedException) { throw new Exception("API 키가 올바르지 않아요(401). 설정에서 키를 확인해 주세요."); }
        catch (Anthropic.Exceptions.AnthropicRateLimitException) { throw new Exception("API 사용량 한도에 걸렸어요(429). 잠시 후 다시 시도해 주세요."); }
        catch (Anthropic.Exceptions.AnthropicBadRequestException ex) { throw new Exception("API 요청 오류(400): " + ex.Message); }

        if (msg.StopReason == "refusal") throw new Exception("모델이 이 자막의 번역을 거절했어요.");
        if (msg.StopReason == "max_tokens") throw new MaxTokensException();
        var text = string.Concat(msg.Content.Select(b => b.Value).OfType<BetaTextBlock>().Select(t => t.Text));
        var u = msg.Usage;
        return new LlmReply(text, $"in {u.InputTokens}, out {u.OutputTokens}");
    }
}

public sealed class MaxTokensException() : Exception("응답이 길어서 잘렸어요");

