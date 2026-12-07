using System.Collections.Generic;
using Wmbe.Core.Devices;

namespace Wmbe.Core.Tests;

/// <summary>
/// In-memory <see cref="IUsbDevice"/> for protocol tests: records every write and replays scripted
/// responses in order. This is the seam that lets the flash protocol be exercised with no hardware.
/// </summary>
internal sealed class FakeUsbDevice : IUsbDevice
{
    private readonly Queue<byte[]> _responses = new();

    public List<byte[]> Writes { get; } = new();
    public bool IsOpen { get; private set; } = true;
    public string Description => "fake-usb";

    public FakeUsbDevice EnqueueResponse(byte[] response)
    {
        _responses.Enqueue(response);
        return this;
    }

    public void Write(byte[] data, int timeoutMs = 10_000) => Writes.Add(data);

    public byte[] Read(int maxLength, int timeoutMs = 10_000)
    {
        if (_responses.Count == 0) return System.Array.Empty<byte>();
        var next = _responses.Dequeue();
        if (next.Length <= maxLength) return next;
        var head = new byte[maxLength];
        System.Array.Copy(next, head, maxLength);
        return head;
    }

    public void Dispose() => IsOpen = false;
}
