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

/// <summary>Common shape of the subscription CLIs (Claude Code, Antigravity agy, Codex): find the executable,
/// run it hidden from a neutral directory with one prompt, read the reply.</summary>
public abstract class CliBackend(ModelOption model) : ILlmBackend
{
    protected ModelOption Model => model;
    public abstract string Name { get; }
    public virtual int ChunkSize => 400;

    protected abstract string? Find();
    protected abstract string NotFoundMessage { get; }
    /// <summary>Arguments, optional stdin, and an optional temp file the CLI writes its answer to.</summary>
    protected abstract (List<string> args, string? stdin, string? outFile) Build(string system, string user);
    protected abstract LlmReply Parse(Proc.Result r, string? outFile);
    protected virtual IDictionary<string, string?>? Env => null;

    /// <summary>Model ids the CLI rejected ("unknown model"): later calls leave the model to the CLI's default.</summary>
    static readonly HashSet<string> Rejected = new();
    protected virtual bool CanDropModel => false;
    protected bool NoModel => Model.CliName.Length == 0 || Rejected.Contains(GetType().Name + ":" + Model.CliName);

    public static bool LooksLikeUnknownModel(string msg) =>
        System.Text.RegularExpressions.Regex.IsMatch(msg, @"unknown model|model not found|invalid model|not a valid model|couldn.t set model|model .{0,40}(does not exist|not available|not supported)|unsupported model", System.Text.RegularExpressions.RegexOptions.IgnoreCase);

    public async Task<LlmReply> CompleteAsync(string system, string user, CancellationToken ct)
    {
        try { return await RunOnceAsync(system, user, ct); }
        catch (Exception ex) when (CanDropModel && !NoModel && LooksLikeUnknownModel(ex.Message))
        {
            lock (Rejected) Rejected.Add(GetType().Name + ":" + Model.CliName);   // stale model id: retry with the CLI's default
            return await RunOnceAsync(system, user, ct);
        }
    }

    async Task<LlmReply> RunOnceAsync(string system, string user, CancellationToken ct)
    {
        var exe0 = Find() ?? throw new Exception(NotFoundMessage);
        var (args, stdin, outFile) = Build(system, user);
        var (exe, full) = ClaudeAuth.Cmd(exe0, args);
        try
        {
            var r = await Proc.RunAsync(exe, full, stdin: stdin, workDir: Util.Dir(Util.LocalData, "work"),
                timeout: TimeSpan.FromMinutes(15), env: Env, ct: ct);
            return Parse(r, outFile);
        }
        finally { if (outFile != null) try { File.Delete(outFile); } catch { } }
    }

    protected static string Trim(string s) => s.Length > 300 ? s[..300] : s.Trim();
}

/// <summary>Claude Code CLI in headless mode (`claude -p`), using the user's own subscription login.</summary>
public sealed class ClaudeCliBackend(ModelOption model) : CliBackend(model)
{
    public override string Name => $"Claude Code · {Model.Short}";

    public static string? FindClaude()
    {
        var local = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".local", "bin", "claude.exe");
        if (File.Exists(local)) return local;
        var onPath = Util.FindOnPath("claude.exe");
        if (onPath != null) return onPath;
        var npm = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "npm", "claude.cmd");
        return File.Exists(npm) ? npm : Util.FindOnPath("claude.cmd");
    }

    protected override string? Find() => FindClaude();
    protected override string NotFoundMessage => "Claude Code(claude)를 찾지 못했어요";
    protected override IDictionary<string, string?>? Env { get; } = new Dictionary<string, string?> { ["ANTHROPIC_API_KEY"] = null };  // force the subscription login

    protected override (List<string>, string?, string?) Build(string system, string user) => (new List<string>
    {
        "-p", "--output-format", "json",
        "--model", Model.CliName,
        "--tools", "",                       // no tools at all
        "--no-session-persistence",          // no session files left behind
        "--strict-mcp-config",               // no --mcp-config given => no MCP servers start
        "--setting-sources", "",             // skip user/project/local settings (hooks, plugins, CLAUDE.md)
        "--system-prompt", system,           // replaces Claude Code's default system prompt
    }, user, null);

    protected override LlmReply Parse(Proc.Result r, string? outFile)
    {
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
}

/// <summary>Google Antigravity CLI (`agy -p`), the user's own Google login. No tool permissions are granted.</summary>
public sealed class AgyBackend(ModelOption model) : CliBackend(model)
{
    public override string Name => $"Antigravity · {Model.Short}";
    public override int ChunkSize => 150;   // the prompt travels on the command line

    public static string? FindAgy()
    {
        var local = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "agy", "bin", "agy.exe");
        return File.Exists(local) ? local : Util.FindOnPath("agy.exe");
    }

    protected override bool CanDropModel => true;
    protected override string? Find() => FindAgy();
    protected override string NotFoundMessage => "Antigravity(agy)를 찾지 못했어요";

    protected override (List<string>, string?, string?) Build(string system, string user)
    {
        var prompt = system + "\n\n" + user;
        if (prompt.Length > 28000) throw new MaxTokensException();   // command-line limit: the translator splits the range
        return (
        [
            .. (NoModel ? Array.Empty<string>() : ["--model", Model.CliName]), "--output-format", "json", "--disable-slash-commands",
            "-p=" + prompt,
        ], null, null);
    }

    protected override LlmReply Parse(Proc.Result r, string? outFile)
    {
        JsonNode? j = null;
        try { j = JsonNode.Parse(r.Out); } catch { }
        if (j == null)
            throw new Exception($"Antigravity 응답을 읽지 못했어요 (exit {r.Code}): " + Trim(r.Err.Length > 0 ? r.Err : r.Out));
        if (!string.Equals(j["status"]?.ToString(), "SUCCESS", StringComparison.OrdinalIgnoreCase))
            throw new Exception("Antigravity 오류: " + Trim(j["error"]?.ToString() ?? r.Out));
        var u = j["usage"];
        return new LlmReply(j["response"]?.ToString() ?? "",
            $"in {u?["input_tokens"]}, out {u?["output_tokens"]}, {j["duration_seconds"]}s");
    }
}

/// <summary>OpenAI Codex CLI (`codex exec`), the user's own ChatGPT login. Read-only sandbox, nothing persisted.</summary>
public sealed class CodexBackend(ModelOption model) : CliBackend(model)
{
    public override string Name => $"Codex · {Model.Short}";

    public static string? FindCodex()
    {
        var npm = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "npm", "codex.cmd");
        if (File.Exists(npm)) return npm;
        return Util.FindOnPath("codex.exe") ?? Util.FindOnPath("codex.cmd");
    }

    protected override bool CanDropModel => true;
    protected override string? Find() => FindCodex();
    protected override string NotFoundMessage => "Codex(codex)를 찾지 못했어요";
    protected override IDictionary<string, string?>? Env { get; } = new Dictionary<string, string?> { ["OPENAI_API_KEY"] = null, ["CODEX_API_KEY"] = null };

    protected override (List<string>, string?, string?) Build(string system, string user)
    {
        var outFile = Path.Combine(Path.GetTempPath(), "ep_codex_" + Guid.NewGuid().ToString("N") + ".txt");
        return (
        [
            "exec", .. (NoModel ? Array.Empty<string>() : ["-m", Model.CliName]), "--skip-git-repo-check", "-s", "read-only", "--ephemeral",
            "--ignore-user-config", "--output-last-message", outFile, "-",
        ], system + "\n\n" + user, outFile);
    }

    protected override LlmReply Parse(Proc.Result r, string? outFile)
    {
        string text = "";
        try { if (outFile != null && File.Exists(outFile)) text = File.ReadAllText(outFile, Encoding.UTF8); } catch { }
        if (text.Length == 0)
        {
            var err = r.Err.Split('\n').Select(l => l.Trim()).Where(l => l.StartsWith("ERROR", StringComparison.Ordinal)).LastOrDefault() ?? r.Err;
            throw new Exception($"Codex 오류 (exit {r.Code}): " + Trim(err));
        }
        return new LlmReply(text, "");
    }
}

/// <summary>xAI Grok CLI headless (`grok --prompt-file`), the user's own Grok login. No agent turns beyond one, web search off.</summary>
public sealed class GrokBackend(ModelOption model) : CliBackend(model)
{
    public override string Name => $"Grok · {Model.Short}";

    public static string? FindGrok()
    {
        var npm = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "npm", "grok.cmd");
        if (File.Exists(npm)) return npm;
        var native = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".grok", "bin", "grok.exe");   // x.ai/cli/install.ps1
        if (File.Exists(native)) return native;
        return Util.FindOnPath("grok.exe") ?? Util.FindOnPath("grok.cmd");
    }

    protected override bool CanDropModel => true;
    protected override string? Find() => FindGrok();
    protected override string NotFoundMessage => "Grok(grok)를 찾지 못했어요";
    protected override IDictionary<string, string?>? Env { get; } = new Dictionary<string, string?> { ["XAI_API_KEY"] = null, ["GROK_API_KEY"] = null };

    protected override (List<string>, string?, string?) Build(string system, string user)
    {
        var file = Path.Combine(Path.GetTempPath(), "ep_grok_" + Guid.NewGuid().ToString("N") + ".txt");
        File.WriteAllText(file, system + "\n\n" + user, new UTF8Encoding(false));
        return (
        [
            "--prompt-file", file, "--verbatim", "--output-format", "json", .. (NoModel ? Array.Empty<string>() : ["-m", Model.CliName]),
            "--max-turns", "1", "--disable-web-search", "--no-subagents", "--no-plan", "--permission-mode", "dontAsk",
        ], null, file);
    }

    protected override LlmReply Parse(Proc.Result r, string? outFile)
    {
        var o = r.Out.Trim();
        if (o.Length == 0) throw new Exception($"Grok 오류 (exit {r.Code}): " + Trim(r.Err));
        try
        {
            if (JsonNode.Parse(o) is JsonObject j)
            {
                if (j["type"]?.ToString() == "error") throw new Exception("Grok 오류: " + Trim(j["message"]?.ToString() ?? o));
                if (j["is_error"]?.GetValue<bool>() == true || j["error"] != null) throw new Exception("Grok 오류: " + Trim(j["error"]?.ToString() ?? j["result"]?.ToString() ?? o));
                foreach (var k in new[] { "result", "response", "text", "output", "content", "message" })
                    if (j[k] is JsonValue v && v.TryGetValue<string>(out var t) && t.Length > 0) return new LlmReply(t, "");
            }
        }
        catch (JsonException) { }
        return new LlmReply(o, "");   // plain text: the translator extracts the JSON object itself
    }
}

/// <summary>Claude Messages API via the official C# SDK, with an API key the user entered.</summary>
/// <param name="structured">false = a plain reply (AI 풀이, 문맥 뜻), true = the translation's cue list.</param>
public sealed class ClaudeApiBackend(ModelOption model, string apiKey, bool structured = true) : ILlmBackend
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
                    properties = new { f = new { type = "integer" }, t = new { type = "integer" }, en = new { type = "string" }, ko = new { type = "string" }, noise = new { type = "boolean" } },
                    required = new[] { "f", "t", "en", "ko", "noise" },
                    additionalProperties = false,
                },
            },
        }),
        ["required"] = JsonSerializer.SerializeToElement(new[] { "cues" }),
        ["additionalProperties"] = JsonSerializer.SerializeToElement(false),
    };

    /// <summary>US$ of the last reply.</summary>
    public double LastCost { get; private set; }
    /// <summary>US$ of every reply of this backend object.</summary>
    public double Total { get; private set; }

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
            OutputConfig = structured
                ? new BetaOutputConfig { Effort = Effort.Medium, Format = new BetaJsonOutputFormat { Schema = Schema } }
                : new BetaOutputConfig { Effort = Effort.Low },
            Messages = [new BetaUserMessageParam { Content = user }],
        };
        if (!structured) p = p with { MaxTokens = 1000 };
        if (structured && model.Key != "haiku")   // server-side refusal fallback (not offered for Haiku)
        {
            p = p with { Betas = ["server-side-fallback-2026-07-01"], Fallbacks = new Default() };
        }

        BetaMessage msg;
        try { msg = await client.Beta.Messages.Create(p, ct); }
        catch (Anthropic.Exceptions.AnthropicUnauthorizedException) { throw new Exception("API 키가 올바르지 않아요(401)"); }
        catch (Anthropic.Exceptions.AnthropicRateLimitException) { throw new Exception("API 사용량 한도(429)"); }
        catch (Anthropic.Exceptions.AnthropicBadRequestException ex) { throw new Exception("API 요청 오류(400): " + ex.Message); }

        if (msg.StopReason == "refusal") throw new Exception("모델이 이 자막의 번역을 거절했어요.");
        var text = string.Concat(msg.Content.Select(b => b.Value).OfType<BetaTextBlock>().Select(t => t.Text));
        var u = msg.Usage;
        // what this call cost (counted here: an ordinary key can't read the balance)
        long w1h = u.CacheCreation?.Ephemeral1hInputTokens ?? 0, wAll = u.CacheCreationInputTokens ?? 0, rd = u.CacheReadInputTokens ?? 0;
        string used = model.ApiId;
        try { var raw = msg.Model.Raw().ToString(); if (!string.IsNullOrWhiteSpace(raw)) used = raw.Trim('"'); } catch { }
        var (usd, approx) = ApiCost.Of(used, u.InputTokens, Math.Max(0, wAll - w1h), w1h, rd, u.OutputTokens);
        ApiCost.Add(ApiCost.Fingerprint(apiKey), usd, approx);
        LastCost = usd; Total += usd;
        // after the count: these replies are billed too
        if (msg.StopReason == "max_tokens") throw new MaxTokensException();
        // Claude 5.6: the output never matched the schema and may be cut short → drop it, the translator asks again
        if (msg.StopReason == "schema_enforcement_failed") throw new Exception("응답이 자막 형식에 맞지 않아요");
        return new LlmReply(text, $"in {u.InputTokens}, out {u.OutputTokens}" + (wAll + rd > 0 ? $", cache w{wAll} r{rd}" : "") +
                                  $", {(approx ? "약 " : "")}${usd:0.0000}{(used != model.ApiId ? " (" + used + ")" : "")}");
    }
}

public sealed class MaxTokensException() : Exception("응답이 길어서 잘렸어요");

