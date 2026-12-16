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
