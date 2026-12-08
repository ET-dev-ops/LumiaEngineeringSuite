using System.Text;

namespace Wmbe.Core.Engines;

/// <summary>
/// A model of the Lumia flash application's UEFI heap, used by the Spec B custom-flash exploit
/// (<see cref="LumiaCustomFlashPlanner"/>) to predict where the phone's own FFU headers sit in RAM.
/// Reimplemented from the reverse-engineered behaviour of WPinternals' <c>UefiMemorySim</c> — no code
/// was copied.
///
/// <para>The phone allocates its pool blocks <b>top-down</b>: each new <c>AllocatePool</c> lands at a
/// lower address than every previous one, with a 16-byte <c>phd0</c> head and an 8-byte <c>ptal</c>
/// tail around the content, and the whole block padded up to a 0x1000-byte page. By replaying the
/// phone's own allocation order (security header → image header → store header → the oversized V2
/// partial-header buffer) LES knows exactly which bytes an over-long V2 header write overruns, and
/// what it must overwrite them with.</para>
///
/// <para>Pure and unit-tested; nothing here touches a phone.</para>
/// </summary>
public sealed class LumiaUefiHeapSim
{
    public const uint PageSize = 0x1000;
    private const uint HeadBytes = 16;
    private const uint TailBytes = 8;

    private byte[] _buffer = Array.Empty<byte>();
    private readonly List<LumiaHeapAllocation> _allocations = new();
    private readonly List<(uint Start, uint End)> _freeRanges = new();

    /// <summary>The simulated heap. Offsets in <see cref="LumiaHeapAllocation"/> index this buffer.</summary>
    public byte[] Buffer => _buffer;

    /// <summary>Allocates a pool block of <paramref name="contentSize"/> content bytes (page-padded, top-down).</summary>
    public LumiaHeapAllocation AllocatePool(uint contentSize)
    {
        if (contentSize + HeadBytes + TailBytes < PageSize)
            throw new ArgumentOutOfRangeException(nameof(contentSize), "Pool allocations smaller than one page aren't modelled.");

        uint total = RoundUpToPage(contentSize + HeadBytes + TailBytes);
        var block = TakeFreeRange(total) ?? AllocateBelowLowest(total);

        block.HeadStart = block.TotalStart;
        block.ContentStart = block.HeadStart + HeadBytes;
        block.ContentEnd = block.ContentStart + contentSize - 1;
        uint tailStart = block.ContentEnd + 1;
        block.TailEnd = tailStart + TailBytes - 1;

        WriteAscii(_buffer, (int)block.HeadStart, "phd0");
        WriteUInt32(_buffer, (int)block.HeadStart + 4, contentSize + HeadBytes + TailBytes);
        WriteUInt32(_buffer, (int)block.HeadStart + 8, 0x04); // EfiBootServicesData
        WriteUInt32(_buffer, (int)block.HeadStart + 12, 0);   // reserved
        WriteAscii(_buffer, (int)tailStart, "ptal");
        WriteUInt32(_buffer, (int)tailStart + 4, contentSize + HeadBytes + TailBytes);

        InsertSorted(block);
        return block;
    }

    /// <summary>Frees a block, making its range available for reuse (the flash app frees its headers between attempts).</summary>
    public void FreePool(LumiaHeapAllocation block)
    {
        if (!_allocations.Remove(block)) return;
        _freeRanges.Add((block.TotalStart, block.TotalEnd));
        _freeRanges.Sort((a, b) => a.Start.CompareTo(b.Start));
        // Merge adjacent ranges.
        for (int i = 0; i < _freeRanges.Count - 1; i++)
        {
            if (_freeRanges[i].End + 1 != _freeRanges[i + 1].Start) continue;
            _freeRanges[i] = (_freeRanges[i].Start, _freeRanges[i + 1].End);
            _freeRanges.RemoveAt(i + 1);
            i--;
        }
    }

    private LumiaHeapAllocation? TakeFreeRange(uint total)
    {
        // Highest suitable free range wins; the block is carved from its top end (top-down allocator).
        for (int i = _freeRanges.Count - 1; i >= 0; i--)
        {
            var (start, end) = _freeRanges[i];
            if (end - start + 1 < total) continue;
            _freeRanges.RemoveAt(i);
            if (end - start + 1 > total) _freeRanges.Insert(i, (start, end - total));
            return new LumiaHeapAllocation { TotalStart = end - total + 1, TotalEnd = end };
        }
        return null;
    }

    private LumiaHeapAllocation AllocateBelowLowest(uint total)
    {
        uint lowest = _allocations.Count > 0 ? _allocations[0].TotalStart : (uint)_buffer.Length;
        if (lowest < total) Extend(total - lowest);
        uint start = _allocations.Count > 0 ? _allocations[0].TotalStart - total : (uint)_buffer.Length - total;
        return new LumiaHeapAllocation { TotalStart = start, TotalEnd = start + total - 1 };
    }

    /// <summary>Grows the heap downwards: new bytes go at the bottom and every existing offset shifts up.</summary>
    private void Extend(uint by)
    {
        var next = new byte[_buffer.Length + by];
        System.Buffer.BlockCopy(_buffer, 0, next, (int)by, _buffer.Length);
        foreach (var a in _allocations) a.Shift(by);
        for (int i = 0; i < _freeRanges.Count; i++) _freeRanges[i] = (_freeRanges[i].Start + by, _freeRanges[i].End + by);
        _buffer = next;
    }

    private void InsertSorted(LumiaHeapAllocation block)
    {
        int i = _allocations.FindIndex(a => a.TotalStart > block.TotalStart);
        if (i < 0) _allocations.Add(block); else _allocations.Insert(i, block);
    }

    public static uint RoundUpToPage(uint size) => size % PageSize == 0 ? size : (size / PageSize + 1) * PageSize;

    private static void WriteAscii(byte[] buf, int off, string s) => Encoding.ASCII.GetBytes(s).CopyTo(buf, off);
    private static void WriteUInt32(byte[] buf, int off, uint v)
    {
        buf[off] = (byte)v; buf[off + 1] = (byte)(v >> 8); buf[off + 2] = (byte)(v >> 16); buf[off + 3] = (byte)(v >> 24);
    }
}

/// <summary>One simulated pool block: head, content and tail offsets into <see cref="LumiaUefiHeapSim.Buffer"/>.</summary>
public sealed class LumiaHeapAllocation
{
    public uint TotalStart { get; set; }
    public uint TotalEnd { get; set; }
    public uint HeadStart { get; set; }
    public uint ContentStart { get; set; }
    public uint ContentEnd { get; set; }
    public uint TailEnd { get; set; }

    public uint ContentSize => ContentEnd - ContentStart + 1;

    /// <summary>Copies simulated heap bytes out of this block's content (what the phone's buffer would contain).</summary>
    public void ReadContent(LumiaUefiHeapSim heap, uint contentOffset, byte[] destination, int destinationOffset, int size)
        => System.Buffer.BlockCopy(heap.Buffer, (int)(ContentStart + contentOffset), destination, destinationOffset, size);

    /// <summary>Copies bytes into this block's content (e.g. the phone's FFU headers, or LES's modified copies).</summary>
    public void WriteContent(LumiaUefiHeapSim heap, byte[] source, int sourceOffset, int size, uint contentOffset = 0)
        => System.Buffer.BlockCopy(source, sourceOffset, heap.Buffer, (int)(ContentStart + contentOffset), size);

    internal void Shift(uint by)
    {
        TotalStart += by; TotalEnd += by; HeadStart += by;
        ContentStart += by; ContentEnd += by; TailEnd += by;
    }
}
