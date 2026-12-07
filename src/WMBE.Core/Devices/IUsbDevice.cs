namespace Wmbe.Core.Devices;

/// <summary>
/// Minimal bulk-transfer USB device abstraction — the single seam between LES's device protocols
/// (Lumia flash, Qualcomm EDL) and the host USB stack. Everything above it (packet framing, the
/// flash protocol, unlock orchestration) talks only to this interface, so the whole stack is
/// unit-testable against an in-memory fake with no phone present. The one real implementation,
/// <see cref="WinUsbDevice"/>, is a thin P/Invoke shim; keeping it behind this seam isolates the
/// native layer that can only be verified on hardware.
/// </summary>
public interface IUsbDevice : IDisposable
{
    /// <summary>True while the underlying handle/pipes are open.</summary>
    bool IsOpen { get; }

    /// <summary>A short human-readable identity for logs (device path or a fake's name).</summary>
    string Description { get; }

    /// <summary>
    /// Writes one bulk-OUT transfer. Throws <see cref="UsbTransferException"/> on failure.
    /// </summary>
    void Write(byte[] data, int timeoutMs = 10_000);

    /// <summary>
    /// Reads one bulk-IN transfer of up to <paramref name="maxLength"/> bytes and returns exactly
    /// the bytes transferred. Throws <see cref="UsbTransferException"/> on failure.
    /// </summary>
    byte[] Read(int maxLength, int timeoutMs = 10_000);
}

/// <summary>Raised when a USB bulk transfer fails or the device is not in a usable state.</summary>
public sealed class UsbTransferException : Exception
{
    public UsbTransferException(string message, Exception? inner = null) : base(message, inner) { }
}
