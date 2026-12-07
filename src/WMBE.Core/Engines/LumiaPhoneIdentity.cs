using System.Text;
using System.Text.RegularExpressions;
using Wmbe.Core.Models;

namespace Wmbe.Core.Engines;

/// <summary>
/// Works out which Lumia is connected, the same way WOA Deployer and WPinternals do:
/// <list type="bullet">
/// <item>Windows 10 Mobile running: the RM code in the USB device name ("Lumia 950 (RM-1104)").</item>
/// <item>Mass-storage mode: <c>product.dat</c> on the DPP partition (TYPE:RM-1104), read without mounting.</item>
/// <item>Flash / EDL mode: the phone doesn't name itself over USB, so LES only offers the last model it saw.</item>
/// </list>
/// Everything here is read-only.
/// </summary>
public static class LumiaPhoneIdentity
{
    /// <summary>Dual-SIM product codes (950: RM-1118, 950 XL: RM-1116).</summary>
    public static readonly IReadOnlySet<string> DualSimCodes = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "RM-1118", "RM-1116" };

    private static readonly Regex RmRx = new(@"(?<![A-Za-z])RM[-_ ]?(\d{3,4})(?!\d)", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    /// <summary>Normalises an RM code ("rm_1104" → "RM-1104"). Null when none is present.</summary>
    public static string? FindRmCode(string? text)
    {
        if (string.IsNullOrEmpty(text)) return null;
        var m = RmRx.Match(text);
        return m.Success ? "RM-" + m.Groups[1].Value : null;
    }

    /// <summary>Parses product.dat ("KEY:VALUE" lines).</summary>
    public static LumiaProductInfo ParseProductDat(string? text)
    {
        var info = new LumiaProductInfo();
        if (string.IsNullOrWhiteSpace(text)) { info.Error = "product.dat is empty."; return info; }
        foreach (var raw in text.Split('\n'))
        {
            var line = raw.Trim('\r', '\0', ' ', '\t');
            int c = line.IndexOf(':');
            if (c <= 0) continue;
            var key = line[..c].Trim();
            var value = line[(c + 1)..].Trim();
            if (key.Length > 0 && !info.Fields.ContainsKey(key)) info.Fields[key] = value;
        }
        info.RmCode = FindRmCode(info.Fields.TryGetValue("TYPE", out var type) ? type : null) ?? FindRmCode(text);
        if (info.Fields.TryGetValue("CTR", out var ctr) && ctr.Length > 0) info.ProductCode = ctr;
        if (info.RmCode is null) { info.Error = "product.dat has no RM product type."; return info; }
        info.Model = LumiaModelCatalog.ByProductCode(info.RmCode);
        info.DualSim = DualSimCodes.Contains(info.RmCode);
        if (info.Model is null) info.Error = $"{info.RmCode} is not a Lumia 950 or 950 XL product code.";
        return info;
    }

    /// <summary>Reads product.dat from a DPP partition image (any <see cref="IBlockSource"/>).</summary>
    public static LumiaProductInfo ReadProductDat(IBlockSource dpp)
    {
        var fat = FatReader.Open(dpp, out var err);
        if (fat is null) return new LumiaProductInfo { Error = "DPP partition: " + err };
        byte[]? data;
        try
        {
            data = fat.ReadFile("MMO/product.dat") ?? fat.ReadFile("product.dat");
        }
        catch (Exception ex)
        {
            return new LumiaProductInfo { Error = "DPP partition: " + ex.Message };
        }
        if (data is null) return new LumiaProductInfo { Error = "No product.dat on the DPP partition." };
        return ParseProductDat(Encoding.ASCII.GetString(data));
    }

    /// <summary>
    /// Reads product.dat from a phone in mass-storage mode (physical disk <paramref name="diskNumber"/>).
    /// Opens the disk read-only. Needs administrator rights.
    /// </summary>
    public static LumiaProductInfo ReadFromDisk(int diskNumber)
    {
        var gpt = PhysicalDiskReader.ReadGpt(diskNumber);
        if (!gpt.IsValid) return new LumiaProductInfo { Error = gpt.Error ?? "Could not read the phone's partition table." };
        var dpp = gpt.Partitions.FirstOrDefault(p => string.Equals(p.Name, "DPP", StringComparison.OrdinalIgnoreCase));
        if (dpp is null) return new LumiaProductInfo { Error = "The phone's partition table has no DPP partition." };
        try
        {
            using var fs = new FileStream(PhysicalDiskReader.DevicePath(diskNumber), FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            var src = new AlignedBlockSource(fs, (long)dpp.FirstLba * gpt.SectorSize, gpt.SectorSize);
            return ReadProductDat(src);
        }
        catch (UnauthorizedAccessException)
        {
            return new LumiaProductInfo { Error = "Reading the phone's identity needs LES running as Administrator." };
        }
        catch (Exception ex)
        {
            return new LumiaProductInfo { Error = "Could not read the phone's DPP partition: " + ex.Message };
        }
    }

    /// <summary>True for a top-level USB device (not a composite interface "&amp;MI_xx" or a USBSTOR child).</summary>
    public static bool IsPhysicalUsb(string instanceId) =>
        instanceId.StartsWith(@"USB\", StringComparison.OrdinalIgnoreCase)
        && !instanceId.Contains("&MI_", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Groups detected PnP entries into physical phones (pure). Composite interfaces of one phone are
    /// counted once; a mass-storage phone is counted by its disk (USBSTOR) entry.
    /// </summary>
    public static List<ConnectedPhone> BuildPhones(IEnumerable<DetectedDevice> devices)
    {
        var all = devices.ToList();
        var phones = new List<ConnectedPhone>();

        foreach (var d in all.Where(d => d.Mode is LumiaConnectionMode.Normal or LumiaConnectionMode.Flash
                                                  or LumiaConnectionMode.EmergencyDownload
                                         && IsPhysicalUsb(d.InstanceId)))
            phones.Add(new ConnectedPhone { Mode = d.Mode, DeviceName = d.Name, InstanceId = d.InstanceId });

        foreach (var d in all.Where(d => d.Mode == LumiaConnectionMode.MassStorage
                                         && d.InstanceId.StartsWith(@"USBSTOR\", StringComparison.OrdinalIgnoreCase)))
            phones.Add(new ConnectedPhone { Mode = d.Mode, DeviceName = d.Name, InstanceId = d.InstanceId });

        // Running phones name their RM code on an interface entry ("Lumia 950 (RM-1104)"). With one running
        // phone that code is its own; with several, use it only when they all agree.
        var running = phones.Where(p => p.Mode == LumiaConnectionMode.Normal).ToList();
        if (running.Count > 0)
        {
            var codes = all.Where(d => d.Mode == LumiaConnectionMode.Normal)
                           .Select(d => FindRmCode(d.Name)).Where(c => c is not null).Distinct().ToList();
            if (codes.Count == 1)
                foreach (var p in running)
                {
                    p.RmCode = codes[0];
                    p.Model = LumiaModelCatalog.ByProductCode(codes[0]);
                    p.DualSim = DualSimCodes.Contains(codes[0]!);
                    p.ModelSource = p.Model is null ? PhoneModelSource.None : PhoneModelSource.UsbName;
                    if (p.Model is null) p.ModelNote = $"{codes[0]} is not a Lumia 950 or 950 XL.";
                }
            else
                foreach (var p in running)
                    p.ModelNote = codes.Count == 0 ? "The phone didn't report its RM code over USB."
                                                   : "Several phones report different models; LES can't tell which is which.";
        }
        return phones;
    }

    /// <summary>Applies a remembered model as a hint to phones whose mode can't name one (flash/EDL).</summary>
    /// <summary>
    /// Fills a flash-mode phone from what its UEFI app reported: the chipset in the platform ID tells a 950
    /// from a 950 XL; a product readout (phone-info app) adds the RM code and product code.
    /// </summary>
    public static void ApplyUefi(ConnectedPhone phone, LumiaUefiInfo? info, LumiaProductReadout? product)
    {
        if (info is { Ok: true })
        {
            phone.Uefi = info;
            if (info.Model is { } m)
            {
                phone.Model = m;
                phone.ModelSource = PhoneModelSource.PlatformId;
                phone.ModelNote = "Flash mode reports the chipset (950 or 950 XL), not the RM code. Click Read product code for it.";
            }
        }
        if (product is { Ok: true } && (phone.Model is null || product.Model is null || product.Model.Id == phone.Model.Id))
        {
            phone.RmCode = FindRmCode(product.ProductType) ?? product.ProductType;
            phone.ProductCode = product.ProductCode;
            phone.DualSim = DualSimCodes.Contains(phone.RmCode ?? "");
            phone.Model = product.Model ?? phone.Model;
            phone.ModelSource = PhoneModelSource.PhoneInfoApp;
            phone.ModelNote = null;
        }
    }

    public static void ApplyLastSeen(IEnumerable<ConnectedPhone> phones, string? lastRm)
    {
        var model = LumiaModelCatalog.ByProductCode(lastRm);
        foreach (var p in phones.Where(p => p.Model is null && p.Mode is LumiaConnectionMode.Flash or LumiaConnectionMode.EmergencyDownload))
        {
            p.ModelNote ??= p.Mode == LumiaConnectionMode.Flash
                ? "Flash mode doesn't name the model over USB."
                : "Emergency mode doesn't name the model.";
            if (model is null) continue;
            p.Model = model;
            p.RmCode = lastRm;
            p.ModelSource = PhoneModelSource.LastSeen;
        }
    }
}
