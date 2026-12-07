using Wmbe.Core.Models;

namespace Wmbe.Core.Engines;

/// <summary>
/// Locates and checks the WOA files for a Lumia model in a WOA-Deployer-style "Downloaded" folder
/// (the layout produced by WOA Deployer's Talkman/Cityman deployment scripts). Pure file-system reads;
/// nothing is downloaded or modified. The model match matters: the 950's UEFI is
/// <c>MSM8992.UEFI.Lumia.950</c> and the 950 XL's is <c>MSM8994.UEFI.Lumia.950.XL</c>; booting a phone
/// with the other model's UEFI fails, so a folder that only holds the wrong model's files is rejected.
/// </summary>
public static class LumiaWoaPackageValidator
{
    public const string BootShimRelative = @"UEFI Loader for 8992 and 8994\ARM\Debug\BootShim.efi";

    // Driver packages shared by both models, in the order the WOA scripts inject them.
    private static readonly string[] CommonDriversBefore =
    {
        "HARDWARE.INPUT.SYNAPTICS_RMI4_F12_WIN10",
    };
    private static readonly string[] CommonDriversMiddle =
    {
        "HARDWARE.USB.MMO_USBC",
        "OEM.SOC_QC899X.MMO",
        "OEM.SOC_QC899X.MMO_MINIMAL",
        "GRAPHICS.SOC_QC899X.MMO_DESKTOP",
    };
    private static readonly string[] CommonDriversAfter =
    {
        "PLATFORM.SOC_QC899X.BASE",
        "PLATFORM.SOC_QC899X.BASE_MINIMAL",
        "PLATFORM.SOC_QC899X.LATE_SOC",
        "PLATFORM.SOC_QC899X.MMO",
        "PLATFORM.SOC_QC899X.MMO_DESKTOP",
        "SUPPORT.DESKTOP.BASE",
        "SUPPORT.DESKTOP.EXTRAS",
        "SUPPORT.DESKTOP.MMO_EXTRAS",
        "SUPPORT.DESKTOP.MOBILE_BRIDGE",
        "SUPPORT.DESKTOP.MOBILE_COMPONENTS",
        "SUPPORT.DESKTOP.MOBILE_RIL",
        "SUPPORT.DESKTOP.MOBILE_RIL_EXTRAS",
    };

    /// <summary>The driver package folder names for a model, in WOA script injection order.</summary>
    public static IReadOnlyList<string> DriverPackagesFor(LumiaModelDescriptor model)
    {
        var soc = SocNumber(model);
        var list = new List<string>(CommonDriversBefore)
        {
            $"DEVICE.SOC_QC899X.{model.DriverFamily}",
            $"DEVICE.SOC_QC899X.{model.DriverFamily}_DESKTOP",
        };
        list.AddRange(CommonDriversMiddle);
        list.Add($"HARDWARE.CAMERA.MMO_{soc}");
        list.Add($"PLATFORM.SOC_QC899X.{soc}");
        list.Add($"PLATFORM.SOC_QC899X.{soc}_MINIMAL");
        list.AddRange(CommonDriversAfter);
        return list;
    }

    /// <summary>"8992" for MSM8992, "8994" for MSM8994.</summary>
    public static string SocNumber(LumiaModelDescriptor model) =>
        model.SocPlatform.StartsWith("MSM", StringComparison.OrdinalIgnoreCase) ? model.SocPlatform[3..] : model.SocPlatform;

    public static string UefiElfRelative(LumiaModelDescriptor model) => Path.Combine(model.UefiPackage, "ELF", "UEFI.elf");

    public static LumiaWoaPackage Validate(string? folder, LumiaModelDescriptor? model)
    {
        var pkg = new LumiaWoaPackage { Folder = folder ?? "", Model = model?.Id ?? LumiaModelId.Unknown };
        if (model is null || model.Id == LumiaModelId.Unknown)
        {
            pkg.Missing.Add("Select the phone model (Lumia 950 or 950 XL).");
            pkg.Summary = "No phone model selected.";
            return pkg;
        }
        if (string.IsNullOrWhiteSpace(folder) || !Directory.Exists(folder))
        {
            pkg.Missing.Add("Select the WOA files folder (WOA Deployer's \"Downloaded\" folder).");
            pkg.Summary = "No WOA files folder selected.";
            return pkg;
        }

        // UEFI — must be this model's.
        var uefi = Path.Combine(folder, UefiElfRelative(model));
        if (File.Exists(uefi)) pkg.UefiElfPath = uefi;
        else
        {
            var other = LumiaModelCatalog.All.FirstOrDefault(m => m.Id != model.Id
                && File.Exists(Path.Combine(folder, UefiElfRelative(m))));
            pkg.Missing.Add(other is not null
                ? $"UEFI for the {model.FriendlyName} ({model.UefiPackage}\\ELF\\UEFI.elf). This folder only has the "
                  + $"{other.FriendlyName}'s UEFI ({other.UefiPackage}), which will not boot a {model.FriendlyName}."
                : $"UEFI for the {model.FriendlyName}: {model.UefiPackage}\\ELF\\UEFI.elf");
        }

        // BootShim — shared by 8992 and 8994.
        var shim = Path.Combine(folder, BootShimRelative);
        if (File.Exists(shim)) pkg.BootShimPath = shim;
        else pkg.Missing.Add("BootShim chain-loader: " + BootShimRelative);

        // Drivers.
        foreach (var name in DriverPackagesFor(model))
        {
            var dir = Path.Combine(folder, name);
            if (Directory.Exists(dir) && Directory.EnumerateFiles(dir, "*.inf", SearchOption.AllDirectories).Any())
                pkg.DriverFolders.Add(dir);
            else
                pkg.Missing.Add("Driver package: " + name);
        }

        // Developer Menu — optional (WOA Deployer keeps it in Core\Developer Menu, a sibling of Downloaded).
        foreach (var candidate in new[]
                 {
                     Path.Combine(folder, "Developer Menu"),
                     Path.Combine(Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(folder)) ?? folder, "Core", "Developer Menu"),
                 })
        {
            if (File.Exists(Path.Combine(candidate, "developermenu.efi"))) { pkg.DeveloperMenuFolder = candidate; break; }
        }
        if (pkg.DeveloperMenuFolder is null)
            pkg.Warnings.Add("Developer Menu (developermenu.efi) not found — it won't be installed, so getting back into "
                           + "mass-storage mode later will need WPinternals.");

        pkg.Ok = pkg.Missing.Count == 0;
        pkg.Summary = pkg.Ok
            ? $"WOA files for the {model.FriendlyName} found: UEFI, BootShim and {pkg.DriverFolders.Count} driver packages"
              + (pkg.DeveloperMenuFolder is null ? " (no Developer Menu)." : ", plus the Developer Menu.")
            : $"{pkg.Missing.Count} required item(s) missing for the {model.FriendlyName}.";
        return pkg;
    }
}
