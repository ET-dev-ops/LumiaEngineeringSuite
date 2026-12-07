namespace Wmbe.Core.Models;

/// <summary>Validation of a Qualcomm emergency programmer (Firehose loader) file.</summary>
public sealed class EdlProgrammerInfo
{
    public bool Ok { get; set; }
    public string? Error { get; set; }
    public string Path { get; set; } = "";
    public long Size { get; set; }
    public string SizeText => Size >= 1024 * 1024 ? $"{Size / (1024d * 1024):N1} MB" : $"{Size / 1024d:N0} KB";
}

/// <summary>Outcome of an EDL recovery session.</summary>
public sealed class EdlRecoveryResult
{
    public bool Ok { get; set; }
    public string Summary { get; set; } = "";
    public bool ProgrammerUploaded { get; set; }
}
