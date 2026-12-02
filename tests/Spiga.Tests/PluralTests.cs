using Spiga.Core;
using Xunit;

namespace Spiga.Tests;

// French agreement of the counts shown: 0 and 1 singular, 2 and more plural.
public class PluralTests
{
    [Theory]
    [InlineData(0, "0 machine")]
    [InlineData(1, "1 machine")]
    [InlineData(2, "2 machines")]
    [InlineData(1240, "1 240 machines")]
    public void A_count_agrees_with_its_noun(long n, string expected)
        => Assert.Equal(expected, Plural.Of(n, "machine").Replace(' ', ' ').Replace(' ', ' '));

    [Fact]
    public void Irregular_plurals_and_words_alone()
    {
        Assert.Equal("1 mise à jour appliquée", Plural.Of(1, "mise à jour appliquée", "mises à jour appliquées"));
        Assert.Equal("3 mises à jour appliquées", Plural.Of(3, "mise à jour appliquée", "mises à jour appliquées"));
        Assert.Equal("validée", Plural.Word(1, "validée"));
        Assert.Equal("validées", Plural.Word(4, "validée"));
        Assert.Equal("sac", Plural.Word(1.5, "sac"));
    }
}
