using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace Wmbe.Core.Devices;

/// <summary>
/// Real <see cref="IUsbDevice"/> over Microsoft WinUSB, via P/Invoke only (BCL, no NuGet):
/// <c>setupapi.dll</c> discovers the device-interface path, <c>kernel32.dll</c> opens it, and
/// <c>winusb.dll</c> initialises the interface, finds the bulk IN/OUT pipes and moves data.
///
/// <para><b>Hardware-pending.</b> This is the one layer in the device stack that cannot be verified
/// without a connected phone. It is deliberately thin and sits behind <see cref="IUsbDevice"/> so
/// that every protocol/engine above it is exercised against <c>FakeUsbDevice</c> in tests, and the
/// native path is proven separately on real hardware. The handle is opened with
/// <c>FILE_FLAG_OVERLAPPED</c> (WinUSB requires it), and transfers are issued without an OVERLAPPED
/// structure so they complete synchronously, bounded by per-pipe transfer timeouts.</para>
/// </summary>
public sealed class WinUsbDevice : IUsbDevice
{
    private SafeFileHandle? _file;
    private IntPtr _winusb = IntPtr.Zero;
    private byte _bulkIn;   // pipe id with the 0x80 direction bit set
    private byte _bulkOut;
    private bool _haveIn, _haveOut;

    public bool IsOpen => _file is { IsClosed: false, IsInvalid: false } && _winusb != IntPtr.Zero;
    public string Description { get; private set; } = "(unopened WinUSB device)";

    private WinUsbDevice() { }

    /// <summary>
    /// Opens the first present device exposing <paramref name="interfaceGuid"/>. When
    /// <paramref name="instancePathFilter"/> is set, only a device whose path contains it
    /// (case-insensitive, e.g. a "VID_0421&amp;PID_066E" fragment) is opened.
    /// </summary>
    public static bool TryOpen(Guid interfaceGuid, string? instancePathFilter,
        out WinUsbDevice? device, out string error)
    {
        device = null;
        error = "";
        string? path = FindDevicePath(interfaceGuid, instancePathFilter, out error);
        if (path is null)
        {
            if (string.IsNullOrEmpty(error)) error = "No matching WinUSB device interface is present.";
            return false;
        }

        var d = new WinUsbDevice { Description = path };
        try
        {
            d._file = CreateFile(path, GENERIC_READ | GENERIC_WRITE,
                FILE_SHARE_READ | FILE_SHARE_WRITE, IntPtr.Zero, OPEN_EXISTING,
                FILE_ATTRIBUTE_NORMAL | FILE_FLAG_OVERLAPPED, IntPtr.Zero);
            if (d._file.IsInvalid)
            {
                error = $"CreateFile failed (Win32 {Marshal.GetLastWin32Error()}). " +
                        "The WinUSB driver may not be bound to this interface, or it is already open.";
                d.Dispose();
                return false;
            }

            if (!WinUsb_Initialize(d._file, out d._winusb))
            {
                error = $"WinUsb_Initialize failed (Win32 {Marshal.GetLastWin32Error()}).";
                d.Dispose();
                return false;
            }

            if (!d.DiscoverPipes(out error)) { d.Dispose(); return false; }
            device = d;
            return true;
        }
        catch (Exception ex)
        {
            error = "WinUSB open error: " + ex.Message;
            d.Dispose();
            return false;
        }
    }

    private bool DiscoverPipes(out string error)
    {
        error = "";
        if (!WinUsb_QueryInterfaceSettings(_winusb, 0, out var iface))
        {
            error = $"WinUsb_QueryInterfaceSettings failed (Win32 {Marshal.GetLastWin32Error()}).";
            return false;
        }

        for (byte i = 0; i < iface.bNumEndpoints; i++)
        {
            if (!WinUsb_QueryPipe(_winusb, 0, i, out var pipe)) continue;
            // PipeType 2 == UsbdPipeTypeBulk. High bit of the address is the IN direction.
            if (pipe.PipeType != 2) continue;
            if ((pipe.PipeId & 0x80) != 0) { _bulkIn = pipe.PipeId; _haveIn = true; }
            else { _bulkOut = pipe.PipeId; _haveOut = true; }
        }

        if (!_haveIn || !_haveOut)
        {
            error = "Device does not expose both a bulk IN and a bulk OUT pipe.";
            return false;
        }
        // Fail fast rather than hang forever if the phone stops responding mid-session.
        SetPipeTimeout(_bulkIn, 10_000);
        SetPipeTimeout(_bulkOut, 10_000);
        return true;
    }

    private void SetPipeTimeout(byte pipeId, uint ms)
    {
        var value = ms;
        var buf = BitConverter.GetBytes(value);
        var h = GCHandle.Alloc(buf, GCHandleType.Pinned);
        try { WinUsb_SetPipePolicy(_winusb, pipeId, PIPE_TRANSFER_TIMEOUT, (uint)buf.Length, h.AddrOfPinnedObject()); }
        finally { h.Free(); }
    }

    public void Write(byte[] data, int timeoutMs = 10_000)
    {
        if (!IsOpen) throw new UsbTransferException("USB device is not open.");
        if (data is null) throw new ArgumentNullException(nameof(data));
        SetPipeTimeout(_bulkOut, (uint)Math.Max(1, timeoutMs));
        if (!WinUsb_WritePipe(_winusb, _bulkOut, data, (uint)data.Length, out uint sent, IntPtr.Zero))
            throw new UsbTransferException($"Bulk write failed (Win32 {Marshal.GetLastWin32Error()}).");
        if (sent != data.Length)
            throw new UsbTransferException($"Short bulk write: {sent}/{data.Length} bytes.");
    }

    public byte[] Read(int maxLength, int timeoutMs = 10_000)
    {
        if (!IsOpen) throw new UsbTransferException("USB device is not open.");
        if (maxLength <= 0) return Array.Empty<byte>();
        SetPipeTimeout(_bulkIn, (uint)Math.Max(1, timeoutMs));
        var buffer = new byte[maxLength];
        if (!WinUsb_ReadPipe(_winusb, _bulkIn, buffer, (uint)buffer.Length, out uint read, IntPtr.Zero))
            throw new UsbTransferException($"Bulk read failed (Win32 {Marshal.GetLastWin32Error()}).");
        if (read == (uint)buffer.Length) return buffer;
        var trimmed = new byte[read];
        Array.Copy(buffer, trimmed, (int)read);
        return trimmed;
    }

    public void Dispose()
    {
        try { if (_winusb != IntPtr.Zero) { WinUsb_Free(_winusb); _winusb = IntPtr.Zero; } } catch { }
        try { _file?.Dispose(); } catch { }
        _file = null;
        _haveIn = _haveOut = false;
    }

    // ------------------------------------------------------------------
    // Device-path discovery via SetupAPI
    // ------------------------------------------------------------------

    /// <summary>True when a present device exposes <paramref name="interfaceGuid"/> (no handle is opened).</summary>
    public static bool IsInterfacePresent(Guid interfaceGuid, string? instancePathFilter = null)
        => FindDevicePath(interfaceGuid, instancePathFilter, out _) is not null;

    private static string? FindDevicePath(Guid interfaceGuid, string? filter, out string error)
    {
        error = "";
        IntPtr set = SetupDiGetClassDevs(ref interfaceGuid, IntPtr.Zero, IntPtr.Zero,
            DIGCF_PRESENT | DIGCF_DEVICEINTERFACE);
        if (set == INVALID_HANDLE_VALUE)
        {
            error = $"SetupDiGetClassDevs failed (Win32 {Marshal.GetLastWin32Error()}).";
            return null;
        }
        try
        {
            var data = new SP_DEVICE_INTERFACE_DATA { cbSize = (uint)Marshal.SizeOf<SP_DEVICE_INTERFACE_DATA>() };
            for (uint index = 0; SetupDiEnumDeviceInterfaces(set, IntPtr.Zero, ref interfaceGuid, index, ref data); index++)
            {
                SetupDiGetDeviceInterfaceDetail(set, ref data, IntPtr.Zero, 0, out uint required, IntPtr.Zero);
                if (required == 0) continue;

                IntPtr detail = Marshal.AllocHGlobal((int)required);
                try
                {
                    // cbSize of SP_DEVICE_INTERFACE_DETAIL_DATA_W is 8 on 64-bit, 6 on 32-bit.
                    Marshal.WriteInt32(detail, IntPtr.Size == 8 ? 8 : 6);
                    if (SetupDiGetDeviceInterfaceDetail(set, ref data, detail, required, out _, IntPtr.Zero))
                    {
                        string path = Marshal.PtrToStringUni(detail + 4) ?? "";
                        if (string.IsNullOrEmpty(filter) ||
                            path.Contains(filter, StringComparison.OrdinalIgnoreCase))
                            return path;
                    }
                }
                finally { Marshal.FreeHGlobal(detail); }
            }
            return null;
        }
        finally { SetupDiDestroyDeviceInfoList(set); }
    }

    // ------------------------------------------------------------------
    // P/Invoke
    // ------------------------------------------------------------------

    private const uint GENERIC_READ = 0x80000000, GENERIC_WRITE = 0x40000000;
    private const uint FILE_SHARE_READ = 1, FILE_SHARE_WRITE = 2;
    // WinUsb_Initialize requires a handle opened with FILE_FLAG_OVERLAPPED (without it: Win32 error 6,
    // found on the real phone 2026-12-07). Transfers still run synchronously: LES passes no OVERLAPPED.
    private const uint OPEN_EXISTING = 3, FILE_ATTRIBUTE_NORMAL = 0x80, FILE_FLAG_OVERLAPPED = 0x40000000;
    private const uint DIGCF_PRESENT = 0x02, DIGCF_DEVICEINTERFACE = 0x10;
    private const uint PIPE_TRANSFER_TIMEOUT = 0x03;
    private static readonly IntPtr INVALID_HANDLE_VALUE = new(-1);

    [StructLayout(LayoutKind.Sequential)]
    private struct SP_DEVICE_INTERFACE_DATA
    {
        public uint cbSize;
        public Guid InterfaceClassGuid;
        public uint Flags;
        public UIntPtr Reserved;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct USB_INTERFACE_DESCRIPTOR
    {
        public byte bLength, bDescriptorType, bInterfaceNumber, bAlternateSetting, bNumEndpoints;
        public byte bInterfaceClass, bInterfaceSubClass, bInterfaceProtocol, iInterface;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct WINUSB_PIPE_INFORMATION
    {
        public int PipeType;
        public byte PipeId;
        public ushort MaximumPacketSize;
        public byte Interval;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFile(string name, uint access, uint share,
        IntPtr sec, uint disposition, uint flags, IntPtr template);

    [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr SetupDiGetClassDevs(ref Guid classGuid, IntPtr enumerator,
        IntPtr hwnd, uint flags);

    [DllImport("setupapi.dll", SetLastError = true)]
    private static extern bool SetupDiEnumDeviceInterfaces(IntPtr set, IntPtr devInfo,
        ref Guid interfaceClassGuid, uint memberIndex, ref SP_DEVICE_INTERFACE_DATA data);

    [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool SetupDiGetDeviceInterfaceDetail(IntPtr set,
        ref SP_DEVICE_INTERFACE_DATA data, IntPtr detail, uint detailSize, out uint required, IntPtr devInfo);

    [DllImport("setupapi.dll", SetLastError = true)]
    private static extern bool SetupDiDestroyDeviceInfoList(IntPtr set);

    [DllImport("winusb.dll", SetLastError = true)]
    private static extern bool WinUsb_Initialize(SafeFileHandle device, out IntPtr iface);

    [DllImport("winusb.dll", SetLastError = true)]
    private static extern bool WinUsb_Free(IntPtr iface);

    [DllImport("winusb.dll", SetLastError = true)]
    private static extern bool WinUsb_QueryInterfaceSettings(IntPtr iface, byte altSetting,
        out USB_INTERFACE_DESCRIPTOR descriptor);

    [DllImport("winusb.dll", SetLastError = true)]
    private static extern bool WinUsb_QueryPipe(IntPtr iface, byte altSetting, byte pipeIndex,
        out WINUSB_PIPE_INFORMATION info);

    [DllImport("winusb.dll", SetLastError = true)]
    private static extern bool WinUsb_SetPipePolicy(IntPtr iface, byte pipeId, uint policyType,
        uint valueLength, IntPtr value);

    [DllImport("winusb.dll", SetLastError = true)]
    private static extern bool WinUsb_ReadPipe(IntPtr iface, byte pipeId, byte[] buffer,
        uint bufferLength, out uint transferred, IntPtr overlapped);

    [DllImport("winusb.dll", SetLastError = true)]
    private static extern bool WinUsb_WritePipe(IntPtr iface, byte pipeId, byte[] buffer,
        uint bufferLength, out uint transferred, IntPtr overlapped);
}
