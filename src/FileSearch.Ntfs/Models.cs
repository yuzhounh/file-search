using System.Globalization;

namespace FileSearch.Ntfs;

public sealed record VolumeIdentity(string RootPath, string VolumeId, string FileSystem, string RootFileId);
public sealed record JournalWindow(ulong JournalId, long FirstUsn, long NextUsn, long LowestValidUsn);
public sealed record JournalCheckpoint(string VolumeId, ulong JournalId, long ReadFromUsn, long LastAppliedUsn = -1)
{
    public string? Validate(VolumeIdentity volume, JournalWindow journal)
    {
        if (!string.Equals(VolumeId,volume.VolumeId,StringComparison.OrdinalIgnoreCase)) return "volume_changed";
        if (JournalId != journal.JournalId) return "journal_recreated";
        if (ReadFromUsn < Math.Max(journal.FirstUsn,journal.LowestValidUsn)) return "journal_gap";
        if (ReadFromUsn > journal.NextUsn) return "checkpoint_ahead";
        if (LastAppliedUsn < -1 || LastAppliedUsn > ReadFromUsn) return "invalid_checkpoint";
        return null;
    }
}
public sealed record NtfsRecord(string FileId, string ParentId, string Name, uint Attributes, long Usn, uint Reason = 0)
{
    public bool IsDirectory => (Attributes & 0x10) != 0;
    public bool IsReparsePoint => (Attributes & 0x400) != 0;
}
public sealed record MftBatch(ulong NextFileReference, IReadOnlyList<NtfsRecord> Records, bool End);
public sealed record ProbeLimits(int MaxBatches = 4, int MaxEntries = 100_000, int MaxSeconds = 5)
{
    public void Validate()
    {
        if (MaxBatches is < 1 or > 1024 || MaxEntries is < 1024 or > 1_000_000 || MaxSeconds is < 1 or > 60)
            throw new ArgumentException("限额须为 batches=1..1024、entries=1024..1000000、seconds=1..60。");
    }
}
public sealed class NtfsSnapshot
{
    public string Format { get; init; } = "FileSearch.NtfsPrototype/1";
    public required VolumeIdentity Volume { get; set; }
    public required JournalWindow Baseline { get; init; }
    public required JournalCheckpoint Checkpoint { get; set; }
    public ulong NextFileReference { get; set; }
    public bool EnumerationComplete { get; set; }
    public bool CaughtUpToFence { get; set; }
    public List<NtfsRecord> Records { get; set; } = [];
    public List<string> PendingRenames { get; set; } = [];
    public List<string> RequiresReconcile { get; set; } = [];
    public string StopReason { get; set; } = "not_started";
    public string CoverageNote { get; init; } = "原型每个文件引用号保存一个名称；不能据此保证枚举全部硬链接路径。未接入主程序索引。";
}

public sealed record ProbeFailure(string Code, string Message, int? NativeError = null, bool DirectoryFallbackAvailable = true);

public static class FileIds
{
    public static string Canonical(string hex) => UInt128.Parse(hex,NumberStyles.AllowHexSpecifier,CultureInfo.InvariantCulture).ToString("x32",CultureInfo.InvariantCulture);
    public static string FromUInt64(ulong value) => value.ToString("x32",CultureInfo.InvariantCulture);
}
