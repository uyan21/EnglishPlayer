namespace EnglishPlayer.Tests;

public class PlaybackTests
{
    static PlayCtx List(int n) => new("pl-test", "재생목록", Enumerable.Range(1, n).Select(i => $"vid{i:00}").ToList());

    [Theory]
    [InlineData(0, 3, 1, false, 1)]
    [InlineData(2, 3, 1, false, -1)]   // last, no wrap: none
    [InlineData(2, 3, 1, true, 0)]     // 목록 반복: round to the first
    [InlineData(0, 3, -1, false, -1)]
    [InlineData(0, 3, -1, true, 2)]
    [InlineData(1, 3, -1, true, 0)]
    [InlineData(0, 1, 1, true, 0)]     // a one-video list wraps onto itself
    [InlineData(0, 1, 1, false, -1)]
    public void Step(int i, int count, int dir, bool wrap, int expected) => Assert.Equal(expected, PlaybackState.Step(i, count, dir, wrap));

    [Fact]
    public void Buttons_without_a_list_are_off_and_do_not_throw()   // v1.3.2: 목록 반복 on a video opened without a list crashed
    {
        foreach (var wrap in new[] { false, true })
        {
            Assert.False(PlaybackState.CanStep(null, -1, -1, wrap));
            Assert.False(PlaybackState.CanStep(null, -1, +1, wrap));
            Assert.False(PlaybackState.CanStep(null, 0, +1, wrap));
        }
    }

    [Fact]
    public void Buttons_at_the_ends_of_a_list()
    {
        var c = List(3);
        Assert.False(PlaybackState.CanStep(c, 0, -1, false));
        Assert.True(PlaybackState.CanStep(c, 0, +1, false));
        Assert.False(PlaybackState.CanStep(c, 2, +1, false));
        Assert.True(PlaybackState.CanStep(c, 2, +1, true));
        Assert.True(PlaybackState.CanStep(c, 0, -1, true));
        Assert.False(PlaybackState.CanStep(c, -1, +1, true));   // the video on screen isn't in the list
        Assert.False(PlaybackState.CanStep(List(1), 0, +1, true));   // nothing else to go to
    }

    [Fact]
    public void List_index_ignores_case_only_for_files()
    {
        var c = new PlayCtx("files", "파일", [@"C:\Clips\A.mp4", "AbCdEfGhIjK"]);
        Assert.Equal(0, c.IndexOf(@"c:\clips\a.mp4"));
        Assert.Equal(1, c.IndexOf("AbCdEfGhIjK"));
        Assert.Equal(-1, c.IndexOf("abcdefghijk"));
    }

    [Fact]
    public void Ab_range_and_repeat_mode_live_in_one_state()
    {
        var settings = new AppSettings { RepeatMode = 0 };
        var pb = new PlaybackState(() => settings);
        Assert.Equal((-1, -1, -1, -1), (pb.Cur, pb.Target, pb.AbA, pb.AbB));
        Assert.False(pb.AbOn);
        pb.Cues = Enumerable.Range(0, 6).Select(i => new Cue { S = i, E = i + 1, En = $"line {i}" }).ToList();
        pb.AbA = 3; pb.AbB = 5;
        Assert.True(pb.AbOn);
        pb.Cues = pb.Cues.Take(2).ToList();   // a shorter list after a rebuild: the range no longer applies
        Assert.False(pb.AbOn);
        pb.RepeatMode = 3;
        Assert.Equal(3, settings.RepeatMode);
        settings = new AppSettings { RepeatMode = 2 };   // settings reloaded: the state reads the new one
        Assert.Equal(2, pb.RepeatMode);
    }
}

public class UpdaterMatchTests
{
    [Theory]
    [InlineData(@"C:\Users\someone\AppData\Local\agy\bin\agy.exe --bg-updater --app_data_dir=antigravity-cli --gemini_dir=.gemini", true)]
    [InlineData(@"""C:\Program Files\x\agy.exe"" --bg-updater", true)]
    [InlineData("agy --BG-UPDATER", true)]
    [InlineData("agy --bg-updater=1", true)]
    [InlineData(@"""C:\Users\someone\AppData\Local\agy\bin\agy.exe"" usage --json", false)]
    [InlineData("agy --version", false)]
    [InlineData("python fake.py --bg-updaters", false)]
    [InlineData("python fake.py x--bg-updater", false)]
    [InlineData("", false)]
    public void Only_the_background_updater_argument(string cmdLine, bool expected) => Assert.Equal(expected, ChildJob.IsUnwanted(cmdLine));
}
