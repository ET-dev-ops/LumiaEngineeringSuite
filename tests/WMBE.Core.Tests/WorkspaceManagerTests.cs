using Wmbe.Core.Engines;
using Wmbe.Core.Logging;
using Xunit;

namespace Wmbe.Core.Tests;

/// <summary>Tests for workspace configuration persistence and relocation (Workspace feature).</summary>
public class WorkspaceManagerTests : IDisposable
{
    private readonly string _tmp;
    private readonly string _configPath;

    public WorkspaceManagerTests()
    {
        _tmp = Path.Combine(Path.GetTempPath(), "wmbe-wm-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tmp);
        _configPath = Path.Combine(_tmp, "config", "workspace.json");
    }

    private WorkspaceManager NewManager(string defaultLocation)
        => new(new StorageEngine(new ActivityLog()), new ActivityLog(), _configPath, defaultLocation);

    [Fact]
    public void Config_persists_and_reloads()
    {
        var loc = Path.Combine(_tmp, "ws1");
        var m1 = NewManager(loc);
        m1.SetLocation(loc);
        m1.UpdateConfig(c => { c.MinimumFreeSpaceGB = 42; c.PreserveSourceImages = false; });

        // A fresh manager with a different default must still load the saved config.
        var m2 = NewManager(Path.Combine(_tmp, "ignored-default"));
        Assert.Equal(Path.GetFullPath(loc), Path.GetFullPath(m2.Location));
        Assert.Equal(42, m2.Config.MinimumFreeSpaceGB);
        Assert.False(m2.Config.PreserveSourceImages);
    }

    [Fact]
    public void SeedIfUnset_only_applies_before_a_config_exists()
    {
        var m1 = NewManager(Path.Combine(_tmp, "defaultA"));
        m1.SeedIfUnset(Path.Combine(_tmp, "legacy"));   // writes config
        Assert.Equal(Path.GetFullPath(Path.Combine(_tmp, "legacy")), Path.GetFullPath(m1.Location));

        var m2 = NewManager(Path.Combine(_tmp, "defaultB"));
        m2.SeedIfUnset(Path.Combine(_tmp, "legacy2"));  // config already exists → ignored
        Assert.Equal(Path.GetFullPath(Path.Combine(_tmp, "legacy")), Path.GetFullPath(m2.Location));
    }

    [Fact]
    public void EnsureLayout_creates_subfolders_at_location()
    {
        var loc = Path.Combine(_tmp, "ws-layout");
        var m = NewManager(loc);
        m.SetLocation(loc);
        Assert.True(Directory.Exists(Path.Combine(loc, "Builds")));
        Assert.True(Directory.Exists(Path.Combine(loc, "Mounts")));
    }

    [Fact]
    public async Task Relocate_copies_files_and_updates_location()
    {
        var oldLoc = Path.Combine(_tmp, "old");
        var newLoc = Path.Combine(_tmp, "new");
        var m = NewManager(oldLoc);
        m.SetLocation(oldLoc);

        // Put a file in the old workspace.
        var srcFile = Path.Combine(oldLoc, "Source", "marker.txt");
        Directory.CreateDirectory(Path.GetDirectoryName(srcFile)!);
        await File.WriteAllTextAsync(srcFile, "hello");

        var result = await m.RelocateAsync(newLoc, copyExisting: true);

        Assert.True(result.Success, result.Message);
        Assert.Equal(Path.GetFullPath(newLoc), Path.GetFullPath(m.Location));
        Assert.True(File.Exists(Path.Combine(newLoc, "Source", "marker.txt")));
        Assert.True(Directory.Exists(oldLoc)); // original preserved (never auto-deleted)
    }

    [Fact]
    public async Task Relocate_to_same_location_is_a_noop()
    {
        var loc = Path.Combine(_tmp, "same");
        var m = NewManager(loc);
        m.SetLocation(loc);
        var result = await m.RelocateAsync(loc, copyExisting: true);
        Assert.False(result.Success);
    }

    public void Dispose()
    {
        try { Directory.Delete(_tmp, true); } catch { }
    }
}
