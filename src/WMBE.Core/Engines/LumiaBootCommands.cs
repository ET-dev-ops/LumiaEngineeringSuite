namespace Wmbe.Core.Engines;

/// <summary>
/// One bcdedit invocation. When <see cref="SkipIfProbeSucceeds"/> is set, the engine first runs
/// bcdedit with those arguments and skips this step if that exits 0 (used for "create the entry only
/// if it does not exist yet"). <see cref="MayFail"/> marks steps whose failure is expected and harmless
/// (e.g. deleting a value that is not present).
/// </summary>
public sealed record BcdStep(string Purpose, IReadOnlyList<string> Args, bool MayFail = false,
    IReadOnlyList<string>? SkipIfProbeSucceeds = null);

/// <summary>
/// Builds the bcdedit command lines for a Lumia Windows-on-ARM deployment. Pure: it only produces
/// argument lists. Two stores are involved:
/// <list type="bullet">
/// <item>The phone's own boot store on EFIESP (<c>EFI\Microsoft\Boot\BCD</c>). The Lumia boot manager
/// reads it; the commands point its first entry at BootShim.efi, which starts the WOA UEFI (UEFI.elf)
/// — the same edits WOA Deployer makes. The Developer Menu entry is optional.</item>
/// <item>The new Windows ESP's store, written by hand when bcdboot cannot be used (bcdboot exits 193 on
/// an x64 host for an ARM64 image).</item>
/// </list>
/// </summary>
public static class LumiaBootCommands
{
    /// <summary>The Lumia boot manager's first boot application; WOA repoints it to BootShim.</summary>
    public const string BootShimEntry = "{7619dcca-fafe-11d9-b411-000476eba25f}";

    /// <summary>The Windows 10 Mobile loader entry; neutralised once MainOS is gone.</summary>
    public const string MobileLoaderEntry = "{7619dcc9-fafe-11d9-b411-000476eba25f}";

    /// <summary>The Developer Menu boot application (mass-storage mode and other tools).</summary>
    public const string DeveloperMenuEntry = "{7619dccc-fafe-11d9-b411-000476eba25f}";

    /// <summary>
    /// Fixed identifier for the Windows loader in a hand-written store. A fixed GUID means the commands
    /// never depend on parsing bcdedit's localised "created successfully" output.
    /// </summary>
    public const string WindowsLoaderEntry = "{6c8a2b1e-4f3d-4a57-9b0e-1d2c3e4f5a60}";

    public const string BootShimPath = @"\EFI\boot\BootShim.efi";
    public const string DeveloperMenuPath = @"\Windows\System32\BOOT\developermenu.efi";

    private static string[] Store(string store, params string[] rest) => new[] { "/store", store }.Concat(rest).ToArray();

    /// <summary>
    /// Commands for the phone's EFIESP store at <paramref name="storePath"/>, with EFIESP mounted at
    /// <paramref name="efiEspDrive"/> (e.g. "E:"). Mirrors WOA Deployer's ConfigureBCD + InstallDevMenu.
    /// </summary>
    public static IReadOnlyList<BcdStep> EfiEspCommands(string storePath, string efiEspDrive, bool installDeveloperMenu)
    {
        var dev = "partition=" + NormalizeDrive(efiEspDrive);
        var steps = new List<BcdStep>
        {
            new("Create the BootShim entry if missing",
                Store(storePath, "/create", BootShimEntry, "/d", "Windows 10", "/application", "BOOTAPP"),
                SkipIfProbeSucceeds: Store(storePath, "/enum", BootShimEntry)),
            new("Point it at BootShim.efi", Store(storePath, "/set", BootShimEntry, "path", BootShimPath)),
            new("BootShim lives on EFIESP", Store(storePath, "/set", BootShimEntry, "device", dev)),
            new("Allow the unsigned chain-loader", Store(storePath, "/set", BootShimEntry, "nointegritychecks", "on")),
            new("Retire the Windows 10 Mobile loader", Store(storePath, "/set", MobileLoaderEntry, "path", "dummy"), MayFail: true),
            new("Label it", Store(storePath, "/set", MobileLoaderEntry, "description", "Dummy, please ignore"), MayFail: true),
            new("Show the boot menu", Store(storePath, "/set", "{bootmgr}", "displaybootmenu", "on")),
            new("Drop the mobile custom actions", Store(storePath, "/deletevalue", "{bootmgr}", "customactions"), MayFail: true),
            new("Drop the custom-actions-first flag", Store(storePath, "/deletevalue", "{bootmgr}", "processcustomactionsfirst"), MayFail: true),
            new("BootShim first in the menu", Store(storePath, "/set", "{bootmgr}", "displayorder", BootShimEntry)),
            new("Keep the old entry last", Store(storePath, "/set", "{bootmgr}", "displayorder", MobileLoaderEntry, "/addlast"), MayFail: true),
            new("Boot BootShim by default", Store(storePath, "/set", "{bootmgr}", "default", BootShimEntry)),
            new("Menu timeout", Store(storePath, "/set", "{bootmgr}", "timeout", "30")),
        };
        if (installDeveloperMenu)
        {
            steps.Add(new("Create the Developer Menu entry if missing",
                Store(storePath, "/create", DeveloperMenuEntry, "/d", "Developer Menu", "/application", "BOOTAPP"),
                SkipIfProbeSucceeds: Store(storePath, "/enum", DeveloperMenuEntry)));
            steps.Add(new("Developer Menu path", Store(storePath, "/set", DeveloperMenuEntry, "path", DeveloperMenuPath)));
            steps.Add(new("Developer Menu device", Store(storePath, "/set", DeveloperMenuEntry, "device", dev)));
            steps.Add(new("Allow the Developer Menu", Store(storePath, "/set", DeveloperMenuEntry, "nointegritychecks", "on")));
            steps.Add(new("Add it to the menu", Store(storePath, "/set", "{bootmgr}", "displayorder", DeveloperMenuEntry, "/addlast")));
        }
        return steps;
    }

    /// <summary>
    /// Commands that build a Windows boot store from scratch at <paramref name="storePath"/> (on the new
    /// ESP mounted at <paramref name="espDrive"/>) booting <c>\Windows</c> on <paramref name="windowsDrive"/>.
    /// The boot manager files must already be copied to the ESP.
    /// </summary>
    public static IReadOnlyList<BcdStep> WindowsStoreCommands(string storePath, string espDrive, string windowsDrive,
        string locale = "en-us")
    {
        var esp = "partition=" + NormalizeDrive(espDrive);
        var win = "partition=" + NormalizeDrive(windowsDrive);
        var id = WindowsLoaderEntry;
        return new List<BcdStep>
        {
            new("Create the store", new[] { "/createstore", storePath }),
            new("Create the boot manager", Store(storePath, "/create", "{bootmgr}", "/d", "Windows Boot Manager")),
            new("Boot manager device", Store(storePath, "/set", "{bootmgr}", "device", esp)),
            new("Boot manager path", Store(storePath, "/set", "{bootmgr}", "path", @"\EFI\Microsoft\Boot\bootmgfw.efi")),
            new("Boot manager locale", Store(storePath, "/set", "{bootmgr}", "locale", locale)),
            new("Boot manager timeout", Store(storePath, "/set", "{bootmgr}", "timeout", "0")),
            new("Create the Windows loader", Store(storePath, "/create", id, "/d", "Windows", "/application", "osloader")),
            new("Loader device", Store(storePath, "/set", id, "device", win)),
            new("Loader OS device", Store(storePath, "/set", id, "osdevice", win)),
            new("Loader path", Store(storePath, "/set", id, "path", @"\Windows\system32\winload.efi")),
            new("System root", Store(storePath, "/set", id, "systemroot", @"\Windows")),
            new("Loader locale", Store(storePath, "/set", id, "locale", locale)),
            new("Default entry", Store(storePath, "/set", "{bootmgr}", "default", id)),
            new("Display order", Store(storePath, "/set", "{bootmgr}", "displayorder", id)),
        };
    }

    /// <summary>
    /// The WOA drivers are test-signed, so the Windows loader must allow test signing and skip integrity
    /// checks (WOA Deployer's MakeWindowsBootable does the same after bcdboot).
    /// </summary>
    public static IReadOnlyList<BcdStep> WoaLoaderOptions(string storePath) => new List<BcdStep>
    {
        new("Allow test-signed drivers", Store(storePath, "/set", "{default}", "testsigning", "on")),
        new("Skip integrity checks", Store(storePath, "/set", "{default}", "nointegritychecks", "on")),
    };

    /// <summary>"E" / "E:" / "E:\" → "E:".</summary>
    public static string NormalizeDrive(string drive)
    {
        var d = (drive ?? "").Trim().TrimEnd('\\');
        if (d.Length == 1) d += ":";
        if (d.Length != 2 || d[1] != ':' || !char.IsLetter(d[0]))
            throw new ArgumentException($"Not a drive letter: '{drive}'.", nameof(drive));
        return char.ToUpperInvariant(d[0]) + ":";
    }
}
