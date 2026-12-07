using Wmbe.Core.Engines;
using Xunit;

namespace Wmbe.Core.Tests;

public class PhysicalDiskReaderTests
{
    [Theory]
    [InlineData(0, @"\\.\PhysicalDrive0")]
    [InlineData(2, @"\\.\PhysicalDrive2")]
    public void Device_path_is_well_formed(int n, string expected)
        => Assert.Equal(expected, PhysicalDiskReader.DevicePath(n));

    [Fact]
    public void Negative_disk_number_fails_cleanly()
    {
        var r = PhysicalDiskReader.ReadGpt(-1);
        Assert.False(r.IsValid);
        Assert.NotNull(r.Error);
    }

    [Fact]
    public void Nonexistent_disk_fails_with_an_error_not_an_exception()
    {
        // A disk number that cannot exist: must return a failed layout, never throw.
        var r = PhysicalDiskReader.ReadGpt(99999);
        Assert.False(r.IsValid);
        Assert.NotNull(r.Error);
    }
}
