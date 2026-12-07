using Wmbe.Core.Engines;
using Xunit;

namespace Wmbe.Core.Tests;

public class ProgressParsingTests
{
    [Theory]
    [InlineData("[==========                 42.0% ]", 42)]
    [InlineData("50.0%", 50)]
    [InlineData("Applying image 7.5%", 8)]     // rounds to nearest
    [InlineData("100.0%", 100)]
    [InlineData("12,5%", 13)]                   // comma decimal separator
    [InlineData("no percentage here", null)]
    [InlineData("", null)]
    public void ParsePercent_extracts_the_last_percentage(string segment, int? expected)
        => Assert.Equal(expected, DeploymentEngine.ParsePercent(segment));

    [Fact]
    public void ParsePercent_takes_the_last_of_several()
        => Assert.Equal(90, DeploymentEngine.ParsePercent("10% ... 50% ... 90%"));
}
