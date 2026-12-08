namespace Wmbe.Core.Models;

/// <summary>
/// A readable/writable store of files under a patch root (a mounted MainOS or EFIESP volume). Abstracted
/// so the root-access patcher can be unit-tested in memory, and so the live path can add its own safety
/// checks. Paths are relative (e.g. "Windows\\System32\\NTOSKRNL.EXE").
/// </summary>
public interface IPatchFileStore
{
    /// <summary>Reads a file, or null if it does not exist.</summary>
    byte[]? Read(string relativePath);
    /// <summary>Writes a file (it must already exist — patches never create files).</summary>
    void Write(string relativePath, byte[] bytes);
    /// <summary>True if the file exists.</summary>
    bool Exists(string relativePath);
}

/// <summary>Outcome of applying or reverting the root patch set.</summary>
public sealed class RootPatchResult
{
    public bool Ok { get; set; }
    public string Message { get; set; } = "";
    /// <summary>True when the phone was already in the requested state (no file needed changing).</summary>
    public bool NothingToDo { get; set; }
    public List<string> FilesChanged { get; } = new();
    public List<string> Problems { get; } = new();

    /// <summary>Per named-definition detail, for the log / UI.</summary>
    public List<string> Steps { get; } = new();
}
