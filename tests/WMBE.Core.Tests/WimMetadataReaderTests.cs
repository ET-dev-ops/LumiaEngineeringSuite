using Wmbe.Core.Engines;
using Wmbe.Core.Models;
using Xunit;

namespace Wmbe.Core.Tests;

public class WimMetadataReaderTests
{
    [Fact]
    public void Parses_arm64_edition_from_wim_xml()
    {
        const string xml =
            "<WIM><IMAGE INDEX=\"1\"><NAME>Windows 11 Pro</NAME><TOTALBYTES>18036232267</TOTALBYTES>" +
            "<WINDOWS><ARCH>12</ARCH><EDITIONID>Professional</EDITIONID><INSTALLATIONTYPE>Client</INSTALLATIONTYPE>" +
            "<VERSION><MAJOR>10</MAJOR><MINOR>0</MINOR><BUILD>26100</BUILD></VERSION></WINDOWS></IMAGE></WIM>";

        var editions = WimMetadataReader.ParseXml(xml);

        Assert.Single(editions);
        var e = editions[0];
        Assert.Equal(1, e.Index);
        Assert.Equal("Windows 11 Pro", e.Name);
        Assert.Equal(TargetArchitecture.Arm64, e.Architecture);
        Assert.Equal("Professional", e.Edition);
        Assert.Equal("Client", e.InstallationType);
        Assert.Equal("10.0.26100", e.Version);
        Assert.Equal(18036232267L, e.SizeBytes);
    }

    [Fact]
    public void Parses_multiple_x64_editions_without_arm64()
    {
        const string xml =
            "<WIM>" +
            "<IMAGE INDEX=\"1\"><NAME>Home</NAME><WINDOWS><ARCH>9</ARCH></WINDOWS></IMAGE>" +
            "<IMAGE INDEX=\"2\"><NAME>Pro</NAME><WINDOWS><ARCH>9</ARCH></WINDOWS></IMAGE>" +
            "</WIM>";

        var editions = WimMetadataReader.ParseXml(xml);

        Assert.Equal(2, editions.Count);
        Assert.All(editions, e => Assert.Equal(TargetArchitecture.X64, e.Architecture));
        Assert.DoesNotContain(editions, e => e.Architecture == TargetArchitecture.Arm64);
    }

    [Fact]
    public void Orders_editions_by_index()
    {
        const string xml =
            "<WIM>" +
            "<IMAGE INDEX=\"3\"><NAME>C</NAME><WINDOWS><ARCH>12</ARCH></WINDOWS></IMAGE>" +
            "<IMAGE INDEX=\"1\"><NAME>A</NAME><WINDOWS><ARCH>12</ARCH></WINDOWS></IMAGE>" +
            "<IMAGE INDEX=\"2\"><NAME>B</NAME><WINDOWS><ARCH>12</ARCH></WINDOWS></IMAGE>" +
            "</WIM>";

        var editions = WimMetadataReader.ParseXml(xml);
        Assert.Equal(new[] { 1, 2, 3 }, editions.Select(e => e.Index).ToArray());
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("not xml at all")]
    [InlineData("<WIM></WIM>")]
    public void Returns_empty_for_bad_or_empty_xml(string xml)
        => Assert.Empty(WimMetadataReader.ParseXml(xml));

    [Fact]
    public void Missing_file_reports_not_found()
    {
        var r = WimMetadataReader.Read(@"Z:\does\not\exist.wim");
        Assert.False(r.Ok);
        Assert.NotNull(r.Error);
    }
}
