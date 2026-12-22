namespace EnglishPlayer.Tests;

public class CostTests
{
    static void Near(double expected, double actual) => Assert.InRange(actual, expected - 1e-9, expected + 1e-9);

    [Fact]
    public void Prices_per_million_tokens()
    {
        Near(0.009, ApiCost.Of("claude-haiku-5-5", 90_000, 0, 0, 0, 0).usd);
        Near(0.50, ApiCost.Of("claude-haiku-5-5", 0, 0, 0, 0, 1_000_000).usd);
        Near(0.10, ApiCost.Of("claude-sonnet-5-5", 0, 0, 0, 1_000_000, 0).usd);
        Near(5.00, ApiCost.Of("claude-opus-5-5", 0, 1_000_000, 0, 0, 0).usd);
        Near(8.00, ApiCost.Of("claude-opus-5-5", 0, 0, 1_000_000, 0, 0).usd);
    }

    [Theory]
    [InlineData("claude-sonnet-5-6", 2, 2.50, 4, 0.10, 10)]
    [InlineData("claude-opus-5-6", 4, 5, 8, 0.20, 20)]
    public void Claude_5_6_prices(string id, double input, double write5m, double write1h, double read, double output)
    {
        const long M = 1_000_000;
        Near(input, ApiCost.Of(id, M, 0, 0, 0, 0).usd);
        Near(write5m, ApiCost.Of(id, 0, M, 0, 0, 0).usd);
        Near(write1h, ApiCost.Of(id, 0, 0, M, 0, 0).usd);
        Near(read, ApiCost.Of(id, 0, 0, 0, M, 0).usd);
        Near(output, ApiCost.Of(id, 0, 0, 0, 0, M).usd);
        Assert.False(ApiCost.Of(id, 1, 0, 0, 0, 0).approx);
    }

    [Fact]
    public void Saved_model_keys_open_the_current_models_and_every_model_has_a_price()
    {
        Assert.Equal("claude-opus-5-6", new AppSettings { Backend = "api", Model = "opus" }.ModelOption.ApiId);
        Assert.Equal("claude-sonnet-5-6", new AppSettings { Backend = "api", Model = "sonnet" }.ModelOption.ApiId);
        Assert.Equal(["Haiku 5.5", "Sonnet 5.6", "Opus 5.6", "Fable 5.2"], AppSettings.Models.Select(m => m.Label));
        Assert.All(AppSettings.Models, m => { Assert.Equal(m.ApiId, m.CliName); Assert.False(ApiCost.Of(m.ApiId, 1, 0, 0, 0, 0).approx); });
    }

    [Fact]
    public void Haiku_over_100k_prompt_uses_the_long_rate()
    {
        Near(0.50, ApiCost.Of("claude-haiku-5-5", 1_000_000, 0, 0, 0, 0).usd);
        Near(0.10, ApiCost.Of("claude-haiku-5-5", 200_000, 0, 0, 0, 0).usd);
    }

    [Fact]
    public void Unknown_model_is_priced_as_sonnet_and_marked_approximate()
    {
        var (usd, approx) = ApiCost.Of("claude-mystery-9", 1_000_000, 0, 0, 0, 0);
        Near(2.00, usd);
        Assert.True(approx);
        Assert.False(ApiCost.Of("claude-sonnet-5-5", 1, 0, 0, 0, 0).approx);
    }

    [Fact]
    public void Lines()
    {
        Assert.Equal("$0.00", ApiCost.Usd(0));
        Assert.Equal("$1.24", ApiCost.Usd(1.235));
        Assert.Equal("API 사용 $0.49 · 남음 약 $99.06", ApiCost.Line(new ApiCost.Tally { Usd = 0.49 }, 99.55));
        Assert.Equal("API 사용 약 $0.01", ApiCost.Line(new ApiCost.Tally { Usd = 0.006, Approx = true }, null));
        Assert.Equal("API 사용 $120.00 · 남음 약 $0.00", ApiCost.Line(new ApiCost.Tally { Usd = 120 }, 100));
    }

    [Fact]
    public void Fingerprint_is_short_stable_and_not_the_key()
    {
        var f = ApiCost.Fingerprint("sk-test-not-a-real-key");
        Assert.Equal(12, f.Length);
        Assert.Matches("^[0-9a-f]{12}$", f);
        Assert.Equal(f, ApiCost.Fingerprint("  sk-test-not-a-real-key \n"));
        Assert.NotEqual(f, ApiCost.Fingerprint("sk-test-another-key"));
    }

    [Fact]
    public void Tally_adds_per_key_and_resets()
    {
        TestData.AssertIsolated();   // writes go to the test's own data folder only
        var a = ApiCost.Fingerprint("sk-test-tally-a-" + Guid.NewGuid());
        var b = ApiCost.Fingerprint("sk-test-tally-b-" + Guid.NewGuid());
        Assert.Null(ApiCost.For(a));
        ApiCost.Add(a, 0.25, false);
        ApiCost.Add(a, 0.10, true);
        ApiCost.Add(b, 1.00, false);
        var t = ApiCost.For(a)!;
        Near(0.35, t.Usd);
        Assert.True(t.Approx);
        Assert.Equal(2, t.Calls);
        Near(1.00, ApiCost.For(b)!.Usd);
        ApiCost.Reset(a);
        Assert.Equal(0, ApiCost.For(a)!.Usd);
        Assert.Equal(0, ApiCost.For(a)!.Calls);
        Assert.Null(ApiCost.For(null));
    }
}
