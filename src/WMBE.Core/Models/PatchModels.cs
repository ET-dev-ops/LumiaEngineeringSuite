namespace Wmbe.Core.Models;

/// <summary>
/// A single in-place binary patch: find <see cref="Find"/> in a module and replace it with
/// <see cref="Replace"/> (same length). This is the mechanism WPinternals' PatchEngine uses to adjust
/// boot/UEFI modules; the mechanism is general and safe to implement and test. The actual
/// unlock <em>patch definitions</em> (which bytes, in which module) are model/firmware-specific unlock
/// resources that LES does not ship — they are provided/validated as part of the unlock resource set.
/// </summary>
public sealed class PatchDefinition
{
    public string Name { get; set; } = "";
    public byte[] Find { get; set; } = Array.Empty<byte>();
    public byte[] Replace { get; set; } = Array.Empty<byte>();

    /// <summary>Optional expected offset, to reject a match in the wrong place.</summary>
    public int? ExpectedOffset { get; set; }

    public bool IsWellFormed => Find.Length > 0 && Find.Length == Replace.Length;
}

/// <summary>Result of applying a <see cref="PatchDefinition"/> to a module.</summary>
public sealed class PatchResult
{
    public bool Ok { get; set; }
    public string Message { get; set; } = "";
    public int Offset { get; set; } = -1;
    public byte[]? Patched { get; set; }
}
