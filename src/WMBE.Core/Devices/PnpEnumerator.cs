using System.Runtime.InteropServices;
using System.Text;

namespace Wmbe.Core.Devices;

/// <summary>One present PnP device: its instance id and the best display name Windows has for it.</summary>
public sealed record PnpDeviceEntry(string InstanceId, string Name);

/// <summary>
/// Lists the devices currently present on the host through SetupAPI. This is the same information
/// <c>Get-CimInstance Win32_PnPEntity</c> returns, but it takes tens of milliseconds instead of
/// several seconds, which is what lets LES re-detect the phone every time USB changes. Read-only.
/// </summary>
public static class PnpEnumerator
{
    /// <summary>Returns every present device, or null when SetupAPI itself fails.</summary>
    public static IReadOnlyList<PnpDeviceEntry>? EnumeratePresent()
    {
        if (!OperatingSystem.IsWindows()) return null;
        IntPtr set = SetupDiGetClassDevs(IntPtr.Zero, null, IntPtr.Zero, DIGCF_PRESENT | DIGCF_ALLCLASSES);
        if (set == INVALID_HANDLE_VALUE) return null;
        try
        {
            var list = new List<PnpDeviceEntry>(256);
            var info = new SP_DEVINFO_DATA { cbSize = (uint)Marshal.SizeOf<SP_DEVINFO_DATA>() };
            var idBuf = new StringBuilder(512);
            for (uint i = 0; SetupDiEnumDeviceInfo(set, i, ref info); i++)
            {
                idBuf.Clear();
                if (!SetupDiGetDeviceInstanceId(set, ref info, idBuf, idBuf.Capacity, out _)) continue;
                var id = idBuf.ToString();
                var name = ReadStringProperty(set, ref info, SPDRP_FRIENDLYNAME)
                           ?? ReadStringProperty(set, ref info, SPDRP_DEVICEDESC)
                           ?? "";
                list.Add(new PnpDeviceEntry(id, name));
            }
            return list;
        }
        catch
        {
            return null;
        }
        finally
        {
            SetupDiDestroyDeviceInfoList(set);
        }
    }

    private static string? ReadStringProperty(IntPtr set, ref SP_DEVINFO_DATA info, uint property)
    {
        var buf = new byte[1024];
        if (!SetupDiGetDeviceRegistryProperty(set, ref info, property, out _, buf, (uint)buf.Length, out uint size))
            return null;
        if (size < 2) return null;
        var s = Encoding.Unicode.GetString(buf, 0, (int)Math.Min(size, (uint)buf.Length)).TrimEnd('\0');
        return string.IsNullOrWhiteSpace(s) ? null : s;
    }

    private const uint DIGCF_PRESENT = 0x02, DIGCF_ALLCLASSES = 0x04;
    private const uint SPDRP_DEVICEDESC = 0x00, SPDRP_FRIENDLYNAME = 0x0C;
    private static readonly IntPtr INVALID_HANDLE_VALUE = new(-1);

    [StructLayout(LayoutKind.Sequential)]
    private struct SP_DEVINFO_DATA
    {
        public uint cbSize;
        public Guid ClassGuid;
        public uint DevInst;
        public UIntPtr Reserved;
    }

    [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr SetupDiGetClassDevs(IntPtr classGuid, string? enumerator, IntPtr hwnd, uint flags);

    [DllImport("setupapi.dll", SetLastError = true)]
    private static extern bool SetupDiEnumDeviceInfo(IntPtr set, uint index, ref SP_DEVINFO_DATA info);

    [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool SetupDiGetDeviceInstanceId(IntPtr set, ref SP_DEVINFO_DATA info,
        StringBuilder id, int idSize, out int required);

    [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool SetupDiGetDeviceRegistryProperty(IntPtr set, ref SP_DEVINFO_DATA info,
        uint property, out uint regType, byte[] buffer, uint bufferSize, out uint required);

    [DllImport("setupapi.dll", SetLastError = true)]
    private static extern bool SetupDiDestroyDeviceInfoList(IntPtr set);
}
