namespace Wmbe.Core.Models;

/// <summary>
/// The byte-layout facts a native FFU flash needs to stream the file: where the FFU's header ends and
/// the chunk payload begins, the chunk size, and how many chunks follow. Produced by
/// <see cref="Engines.FfuFlashPlanner"/> by parsing the FFU's security / image / store headers. This is
/// the flash-time complement to the <see cref="FfuFlashPlan"/> preflight assessment (identity + FFU↔model
/// compatibility). Read-only; the FFU file is never modified.
/// </summary>
public sealed class FfuFlashLayout
{
    public bool Ok { get; set; }
    public string? Error { get; set; }

    public long FileSize { get; set; }
    /// <summary>Chunk size in bytes (ChunkSizeKb × 1024).</summary>
    public int ChunkSize { get; set; }
    /// <summary>Offset where the chunk payload begins (= total length of the security+image+store headers). Also the number of header bytes sent in the flash header packet.</summary>
    public long HeaderLength { get; set; }
    /// <summary>Number of payload chunks after the header.</summary>
    public int TotalChunkCount { get; set; }
    /// <summary>Platform ID from the store header (e.g. "Microsoft.MSM8992.P6218.1.0").</summary>
    public string? PlatformId { get; set; }

    /// <summary>Total bytes the flash will stream (header + all chunks).</summary>
    public long FlashBytes => HeaderLength + (long)TotalChunkCount * ChunkSize;
}
