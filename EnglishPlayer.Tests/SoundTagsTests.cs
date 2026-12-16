namespace EnglishPlayer.Tests;

public class SoundTagsTests
{
    static Cue C(double s, double e, string en, string ko = "") => new() { S = s, E = e, En = en, Ko = ko };

    [Theory]
    [InlineData("[Music]", true)]
    [InlineData("[Applause]", true)]
    [InlineData("♪♪", true)]
    [InlineData("[Music] ♪", true)]
    [InlineData("[Laughter].", true)]
    [InlineData("Thank you [Applause]", false)]
    [InlineData("Hello there", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    public void IsSoundOnly(string? text, bool expected) => Assert.Equal(expected, SoundTags.IsSoundOnly(text));

    [Fact]
    public void Tags_are_translated_and_music_note_dropped_next_to_a_tag()
    {
        Assert.Equal(("[Music]", "[음악]"), SoundTags.Join(["[Music] ♪"]));
        Assert.Equal(("[Applause]", "[박수]"), SoundTags.Join(["[Applause]"]));
        Assert.Equal(("♪", "♪"), SoundTags.Join(["♪♪"]));
        Assert.Equal(("[Music] [Applause]", "[음악] [박수]"), SoundTags.Join(["[Music]", "[Applause]", "[MUSIC]", "[applause]"]));
    }

    [Fact]
    public void Runs_of_sound_only_cues_become_one_dimmed_cue()
    {
        var cues = new List<Cue>
        {
            C(0, 2, "[Music]"), C(2, 4, "[Applause]"), C(4, 5, "♪"),
            C(5, 8, "Good morning, everyone.", "좋은 아침이에요."),
            C(8, 9, "[Laughter]"),
            C(9, 12, "Let's begin.", "시작할게요."),
        };
        var m = SoundTags.Merge(cues);
        Assert.Equal(4, m.Count);
        Assert.True(m[0].Noise);
        Assert.Equal((0, 5), (m[0].S, m[0].E));
        Assert.Equal("[Music] [Applause]", m[0].En);
        Assert.Equal("[음악] [박수]", m[0].Ko);
        Assert.Same(cues[3], m[1]);
        Assert.True(m[2].Noise);
        Assert.Equal("[웃음]", m[2].Ko);
        Assert.Same(cues[5], m[3]);
    }

    [Fact]
    public void A_sound_fragment_joins_the_previous_sound_cue()
    {
        var list = new List<CueRec>();
        SoundTags.Add(list, new Fragment(0, 1, "[Music]"));
        SoundTags.Add(list, new Fragment(1, 3, "[Applause]"));
        Assert.Single(list);
        Assert.Equal(0, list[0].s);
        Assert.Equal(3, list[0].e);
        Assert.Equal("[음악] [박수]", list[0].ko);
    }
}
