namespace EnglishPlayer.Tests;

public class SpellingTests
{
    [Theory]
    [InlineData("disorganised", "disorganized")]
    [InlineData("colour", "color")]
    [InlineData("centre", "center")]
    [InlineData("travelled", "traveled")]
    [InlineData("catalogue", "catalog")]
    [InlineData("jewellery", "jewelry")]
    [InlineData("pyjamas", "pajamas")]
    [InlineData("Colour", "color")]
    public void British_spelling_has_the_American_one_first(string british, string american) =>
        Assert.Equal(american, Assert.IsType<List<string>>(NaverDict.UsVariants(british)).FirstOrDefault());

    [Theory]
    [InlineData("color")]
    [InlineData("run")]
    [InlineData("pass")]
    public void American_or_plain_words_have_no_variant(string word) => Assert.Empty(NaverDict.UsVariants(word));
}
