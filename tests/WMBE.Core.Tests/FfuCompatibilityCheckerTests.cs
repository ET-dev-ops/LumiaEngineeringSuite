using Wmbe.Core.Engines;
using Wmbe.Core.Models;
using Xunit;

namespace Wmbe.Core.Tests;

public class FfuCompatibilityCheckerTests
{
    private static FfuInfo Ffu(params string[] platformIds)
        => new() { IsFfu = true, PlatformIds = platformIds.ToList() };

    [Fact]
    public void Xl_ffu_is_compatible_with_950_xl()
    {
        var r = FfuCompatibilityChecker.Check(Ffu("Microsoft.MSM8994.P6211"), LumiaModelId.Lumia950Xl);
        Assert.Equal(FfuCompatibility.Compatible, r.Result);
        Assert.True(r.IsCompatible);
        Assert.Equal("MSM8994", r.DetectedSocPlatform);
        Assert.Equal(LumiaModelId.Lumia950Xl, r.CheckedAgainst!.Id);
    }

    [Fact]
    public void Xl_ffu_is_incompatible_with_950()
    {
        var r = FfuCompatibilityChecker.Check(Ffu("Microsoft.MSM8994.P6211"), LumiaModelId.Lumia950);
        Assert.Equal(FfuCompatibility.Incompatible, r.Result);
        Assert.Equal("MSM8994", r.DetectedSocPlatform);
        Assert.Equal(LumiaModelId.Lumia950Xl, r.FfuTargetsModel!.Id); // reverse lookup identifies the real target
        Assert.Contains("NOT compatible", r.Summary);
    }

    [Fact]
    public void Plain_950_ffu_is_compatible_with_950()
    {
        var r = FfuCompatibilityChecker.Check(Ffu("Microsoft.MSM8992.P6075"), LumiaModelId.Lumia950);
        Assert.Equal(FfuCompatibility.Compatible, r.Result);
        Assert.Equal("MSM8992", r.DetectedSocPlatform);
    }

    [Fact]
    public void Ffu_without_platform_id_is_unknown()
    {
        var r = FfuCompatibilityChecker.Check(Ffu(), LumiaModelId.Lumia950Xl);
        Assert.Equal(FfuCompatibility.Unknown, r.Result);
        Assert.Null(r.DetectedSocPlatform);
    }

    [Fact]
    public void Non_ffu_is_unknown()
    {
        var r = FfuCompatibilityChecker.Check(new FfuInfo { IsFfu = false }, LumiaModelId.Lumia950Xl);
        Assert.Equal(FfuCompatibility.Unknown, r.Result);
    }

    [Fact]
    public void Unknown_target_id_is_unknown()
    {
        var r = FfuCompatibilityChecker.Check(Ffu("Microsoft.MSM8994.P6211"), LumiaModelId.Unknown);
        Assert.Equal(FfuCompatibility.Unknown, r.Result);
    }

    [Theory]
    [InlineData("Microsoft.MSM8994.P6211", "MSM8994")]
    [InlineData("Qualcomm.APQ8094.Generic", "APQ8094")]
    [InlineData("Microsoft.MSM8992.P6075", "MSM8992")]
    public void Extracts_soc_token(string platformId, string expected)
        => Assert.Equal(expected, FfuCompatibilityChecker.ExtractSocPlatform(new[] { platformId }));

    [Fact]
    public void Extract_returns_null_when_no_soc_token()
        => Assert.Null(FfuCompatibilityChecker.ExtractSocPlatform(new[] { "SomeVendor.Thing.Xyz" }));
}
