namespace EnglishPlayer.Tests;

public class UsageTests
{
    // a Wednesday noon in Seoul, given as an instant so the test machine's own zone doesn't matter
    static readonly DateTimeOffset Now = new(2026, 12, 16, 12, 50, 0, TimeSpan.FromHours(9));
    static DateTimeOffset Kst(int mo, int d, int h, int mi = 0, int y = 2026) => new(y, mo, d, h, mi, 0, TimeSpan.FromHours(9));

    [Fact]
    public void Reads_session_and_week_with_their_reset_text()
    {
        var u = UsageInfo.Parse("Current session: 88% used · resets 3pm (Asia/Seoul)\nCurrent week (all models): 13% used · resets Dec 19, 3pm (Asia/Seoul)\n");
        Assert.NotNull(u);
        Assert.Equal(12, u!.SessionLeft);
        Assert.Equal(87, u.WeekLeft);
        Assert.Equal("3pm (Asia/Seoul)", u.SessionReset);
        Assert.Equal("Dec 19, 3pm (Asia/Seoul)", u.WeekReset);
    }

    [Fact]
    public void Missing_numbers_mean_no_reading() => Assert.Null(UsageInfo.Parse("Usage unavailable"));

    [Fact]
    public void Times_in_a_named_zone()
    {
        Assert.Equal(Kst(12, 16, 15), UsageInfo.ResetAt("3pm (Asia/Seoul)", Now));
        Assert.Equal(Kst(12, 16, 15, 30), UsageInfo.ResetAt("3:30pm (Asia/Seoul)", Now));
        Assert.Equal(Kst(12, 17, 11), UsageInfo.ResetAt("11am (Asia/Seoul)", Now));          // passed today: tomorrow
        Assert.Equal(Kst(12, 19, 15), UsageInfo.ResetAt("Dec 19, 3pm (Asia/Seoul)", Now));
        Assert.Equal(Kst(12, 19, 15), UsageInfo.ResetAt("Dec 19 at 3pm (Asia/Seoul)", Now));
        Assert.Equal(Kst(1, 2, 9, 0, 2027), UsageInfo.ResetAt("Jan 2, 9am (Asia/Seoul)", Now));   // next year
    }

    [Fact]
    public void Times_in_other_zones_are_the_same_instant()
    {
        Assert.Equal(Kst(12, 17, 0), UsageInfo.ResetAt("3pm (UTC)", Now));
        Assert.Equal(Kst(12, 17, 8), UsageInfo.ResetAt("3pm (America/Los_Angeles)", Now));   // PST = UTC-8
    }

    [Fact]
    public void Relative_times()
    {
        Assert.Equal(Now.AddHours(2).AddMinutes(10), UsageInfo.ResetAt("in 2h 10m", Now));
        Assert.Equal(Now.AddMinutes(45), UsageInfo.ResetAt("in 45m", Now));
    }

    [Fact]
    public void No_zone_means_this_PCs_zone()
    {
        var local = TimeZoneInfo.ConvertTime(Now, TimeZoneInfo.Local);
        var r = UsageInfo.ResetAt("11:15pm", Now);
        Assert.NotNull(r);
        var l = TimeZoneInfo.ConvertTime(r!.Value, TimeZoneInfo.Local);
        Assert.Equal((23, 15), (l.Hour, l.Minute));
        Assert.True(r > Now && r <= Now.AddDays(1));
        _ = local;
    }

    [Theory]
    [InlineData("soon (Asia/Seoul)")]
    [InlineData("15 (Asia/Seoul)")]
    [InlineData("3pm (Mars/Olympus)")]
    [InlineData("13pm (Asia/Seoul)")]
    [InlineData("")]
    [InlineData(null)]
    public void Unreadable_text_gives_no_time(string? text) => Assert.Null(UsageInfo.ResetAt(text, Now));
}

public class CountdownTests
{
    static readonly DateTimeOffset Now = new(2026, 12, 16, 12, 50, 0, TimeSpan.FromHours(9));

    [Theory]
    [InlineData(0, 0, 30, "곧")]
    [InlineData(0, 35, 0, "35m")]
    [InlineData(2, 10, 0, "2h10m")]
    [InlineData(5, 0, 0, "5h")]
    [InlineData(29, 0, 0, "1일 5h")]
    [InlineData(72, 0, 0, "3일")]
    [InlineData(297, 36, 0, "12일")]
    public void Short(int h, int m, int s, string expected) => Assert.Equal(expected, EngineUsage.Short(new TimeSpan(h, m, s)));

    [Theory]
    [InlineData(0, 35, "35분")]
    [InlineData(2, 10, "2시간 10분")]
    [InlineData(3, 0, "3시간")]
    [InlineData(77, 0, "3일 5시간")]
    [InlineData(48, 0, "2일")]
    public void Long(int h, int m, string expected) => Assert.Equal(expected, EngineUsage.Long(new TimeSpan(h, m, 0)));

    [Fact]
    public void Top_line_and_settings_text()
    {
        var u = new EngineUsage("Claude", [new("세션", 12, Now.AddHours(2).AddMinutes(10)), new("주간", 87, Now.AddDays(3).AddHours(5)), new("월간", 20, null)]);
        Assert.Equal("Claude 세션 12% (2h10m) · 주간 87% (3일) · 월간 20% 남음", u.Compact(Now));
        Assert.Equal("세션 12% 남음 · 2시간 10분 후 초기화 / 주간 87% 남음 · 3일 5시간 후 초기화 / 월간 20% 남음", u.Full(Now));
        Assert.Equal(12, u.MinLeft);
    }

    [Fact]
    public void A_reset_already_past_shows_no_countdown()
    {
        var u = new EngineUsage("Codex", [new("월간", 20, Now.AddMinutes(-1))]);
        Assert.Equal("Codex 월간 20% 남음", u.Compact(Now));
        Assert.Equal("월간 20% 남음", u.Full(Now));
    }

    [Fact]
    public void Countdown_goes_down_with_the_clock_alone()
    {
        var u = new EngineUsage("Codex", [new("월간", 20, Now.AddMinutes(62))]);
        Assert.Equal("Codex 월간 20% (1h2m) 남음", u.Compact(Now));
        Assert.Equal("Codex 월간 20% (1h) 남음", u.Compact(Now.AddMinutes(2)));
        Assert.Equal("Codex 월간 20% (59m) 남음", u.Compact(Now.AddMinutes(3)));
    }
}
