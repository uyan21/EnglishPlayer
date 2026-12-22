using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace EnglishPlayer;

/// <summary>
/// Claude API spend counted on this PC from each response's token usage (an ordinary API key can't read the
/// account balance). Kept per key fingerprint (a hash, never the key) in apicost.json.
/// </summary>
public static class ApiCost
{
    /// <summary>US$ per million tokens: input, 5-minute cache write, 1-hour cache write, cache read, output.</summary>
    public sealed record Price(double In, double Write5m, double Write1h, double Read, double Out);

    /// <summary>Checked 2026-12-22 at platform.claude.com/docs/en/about-claude/pricing.</summary>
    public const string PricesChecked = "2026-12-22";
    static readonly Dictionary<string, Price> Prices = new()
    {
        ["claude-haiku-5-5"] = new(0.10, 0.125, 0.20, 0.01, 0.50),
        ["claude-sonnet-5-6"] = new(2, 2.50, 4, 0.10, 10),
        ["claude-opus-5-6"] = new(4, 5, 8, 0.20, 20),
        ["claude-sonnet-5-5"] = new(2, 2.50, 4, 0.10, 10),
        ["claude-opus-5-5"] = new(4, 5, 8, 0.20, 20),
        ["claude-fable-5-2"] = new(8, 10, 16, 0.20, 40),
        ["claude-sonnet-5"] = new(2, 2.50, 4, 0.20, 10),
        ["claude-opus-5"] = new(5, 6.25, 10, 0.50, 25),
        ["claude-fable-5-1"] = new(10, 12.50, 20, 0.25, 50),
        ["claude-haiku-4-5"] = new(1, 1.25, 2, 0.10, 5),
    };
    /// <summary>Haiku 5.5 on a prompt over 100,000 tokens (all input, cache included).</summary>
    static readonly Price HaikuLong = new(0.50, 0.625, 1, 0.05, 2.50);

    /// <summary>The cost of one response; approx = the model isn't in the table (priced as Sonnet 5.6).</summary>
    public static (double usd, bool approx) Of(string model, long input, long write5m, long write1h, long read, long output)
    {
        var id = model.Trim().ToLowerInvariant();
        var p = Prices.FirstOrDefault(x => id == x.Key || id.StartsWith(x.Key + "-")).Value;   // "claude-haiku-5-5-20261101" too
        bool approx = p == null;
        p ??= Prices["claude-sonnet-5-6"];
        if (!approx && id.StartsWith("claude-haiku-5-5") && input + write5m + write1h + read > 100_000) p = HaikuLong;
        double usd = (input * p.In + write5m * p.Write5m + write1h * p.Write1h + read * p.Read + output * p.Out) / 1_000_000;
        return (usd, approx);
    }

    public sealed class Tally
    {
        public double Usd { get; set; }
        public bool Approx { get; set; }
        public long Calls { get; set; }
        public DateTime Since { get; set; } = DateTime.UtcNow;
    }

    static readonly object Gate = new();
    static string FilePath => Path.Combine(Util.AppData, "apicost.json");
    static Dictionary<string, Tally>? _all;
    static Dictionary<string, Tally> All { get { lock (Gate) return _all ??= Util.LoadJson<Dictionary<string, Tally>>(FilePath, () => new()); } }

    /// <summary>A short hash of the key: which key the spend belongs to, without keeping the key.</summary>
    public static string Fingerprint(string key) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key.Trim())))[..12].ToLowerInvariant();

    /// <summary>Spend was added (the status line refreshes).</summary>
    public static event Action? Changed;

    public static void Add(string fingerprint, double usd, bool approx)
    {
        lock (Gate)
        {
            var t = All.TryGetValue(fingerprint, out var x) ? x : All[fingerprint] = new Tally();
            t.Usd += usd; t.Approx |= approx; t.Calls++;
            try { Util.AtomicWrite(FilePath, JsonSerializer.Serialize(All, Util.Json)); } catch { }
        }
        Changed?.Invoke();
    }

    public static Tally? For(string? fingerprint) { if (fingerprint == null) return null; lock (Gate) return All.GetValueOrDefault(fingerprint); }

    public static void Reset(string fingerprint)
    {
        lock (Gate)
        {
            All[fingerprint] = new Tally();
            try { Util.AtomicWrite(FilePath, JsonSerializer.Serialize(All, Util.Json)); } catch { }
        }
        Changed?.Invoke();
    }

    /// <summary>The saved key's spend, or null when no key is saved.</summary>
    public static Tally? Current() => AppSettings.LoadApiKey() is { } k ? For(Fingerprint(k)) ?? new Tally() : null;

    public static string Usd(double v) => "$" + v.ToString("0.00", System.Globalization.CultureInfo.InvariantCulture);

    /// <summary>"API 사용 $1.23 · 남음 약 $98.77" (남음 only with a starting credit).</summary>
    public static string Line(Tally t, double? credit)
    {
        var s = $"API 사용 {(t.Approx ? "약 " : "")}{Usd(t.Usd)}";
        if (credit is > 0) s += $" · 남음 약 {Usd(Math.Max(0, credit.Value - t.Usd))}";
        return s;
    }
}
