using System.Diagnostics;
using System.Runtime.Versioning;

namespace FileSearch.Ntfs;

public interface IMftSource : IDisposable
{
    VolumeIdentity Volume { get; }
    JournalWindow Window { get; }
    MftBatch Read(ulong fromReference,long highUsn);
}
public interface IJournalSource : IDisposable
{
    VolumeIdentity Volume { get; }
    JournalWindow Window { get; }
    IEnumerable<NtfsRecord> Read(long fromUsn);
}

public sealed class NtfsProbeException(string code,string message) : Exception(message)
{
    public string Code { get; } = code;
}

public static class PrototypeEngine
{
    private static void Validate(NtfsSnapshot snapshot,VolumeIdentity volume,JournalWindow current)
    {
        var problem=snapshot.Checkpoint.Validate(volume,current);
        if (problem != null) throw new NtfsProbeException(problem,"检查点已不适用，需重新枚举；未更改原有快照或磁盘日志。");
        if (snapshot.Volume.RootFileId!=volume.RootFileId) throw new NtfsProbeException("root_changed","卷根文件身份改变，需重新枚举。");
    }
    public static NtfsSnapshot Capture(IMftSource source,ProbeLimits limits,NtfsSnapshot? previous=null,CancellationToken token=default)
    {
        limits.Validate(); token.ThrowIfCancellationRequested();
        var current=source.Window;
        var snapshot=previous ?? new NtfsSnapshot { Volume=source.Volume,Baseline=current,
            Checkpoint=new(source.Volume.VolumeId,current.JournalId,current.NextUsn) };
        Validate(snapshot,source.Volume,current);
        if (snapshot.EnumerationComplete) throw new NtfsProbeException("already_captured","已有完整枚举，请执行 replay 或重新 capture。");
        snapshot.Volume=source.Volume;
        var graph=FileGraph.FromSnapshot(snapshot); var clock=Stopwatch.StartNew();
        snapshot.StopReason="batch_limit";
        for (var batch=0;batch<limits.MaxBatches;batch++)
        {
            token.ThrowIfCancellationRequested();
            if (clock.Elapsed >= TimeSpan.FromSeconds(limits.MaxSeconds)) { snapshot.StopReason="time_limit"; break; }
            var data=source.Read(snapshot.NextFileReference,snapshot.Baseline.NextUsn);
            if (data.End) { snapshot.EnumerationComplete=true; snapshot.StopReason="enumeration_end"; break; }
            if (data.NextFileReference <= snapshot.NextFileReference || data.Records.Count==0) throw new InvalidDataException("MFT 游标未前进。");
            if (graph.Records.Count+data.Records.Count>limits.MaxEntries) { snapshot.StopReason="entry_limit"; break; }
            foreach (var record in data.Records) graph.Seed(record);
            snapshot.NextFileReference=data.NextFileReference;
        }
        Validate(snapshot,source.Volume,source.Window);
        graph.StoreIn(snapshot); return snapshot;
    }

    public static NtfsSnapshot Replay(IJournalSource source,NtfsSnapshot snapshot,int maxEvents=10_000,int maxSeconds=5,CancellationToken token=default)
    {
        if (maxEvents is < 1 or > 100_000 || maxSeconds is < 1 or > 60) throw new ArgumentException("续读限额无效。");
        token.ThrowIfCancellationRequested();
        if (!snapshot.EnumerationComplete) throw new NtfsProbeException("capture_incomplete","MFT 枚举未完成，不能把部分清单当作完整索引续读。");
        var fence=source.Window; Validate(snapshot,source.Volume,fence);
        var original=snapshot.Checkpoint;
        var graph=FileGraph.FromSnapshot(snapshot); var last=original.LastAppliedUsn;
        var count=0; var complete=true; var clock=Stopwatch.StartNew();
        snapshot.StopReason="journal_fence";
        foreach (var record in source.Read(original.ReadFromUsn))
        {
            token.ThrowIfCancellationRequested();
            if (record.Usn>=fence.NextUsn) break;
            if (record.Usn<=last) continue; // resume from a real record boundary, not USN+1
            if (count>=maxEvents || clock.Elapsed>=TimeSpan.FromSeconds(maxSeconds))
            { complete=false; snapshot.StopReason=count>=maxEvents ? "event_limit" : "time_limit"; break; }
            graph.Apply(record); last=record.Usn; count++;
        }
        var after=source.Window;
        var problem=original.Validate(source.Volume,after);
        if (problem != null) throw new NtfsProbeException(problem,"日志读取期间发生缺口或重建，需重新枚举。");
        snapshot.Volume=source.Volume;
        snapshot.Checkpoint=original with { ReadFromUsn=complete ? fence.NextUsn : last, LastAppliedUsn=last };
        snapshot.CaughtUpToFence=complete;
        graph.StoreIn(snapshot); return snapshot;
    }

    public static object Summary(NtfsSnapshot snapshot)
    {
        var graph=FileGraph.FromSnapshot(snapshot);
        var resolved=graph.Records.Count(r=>graph.Resolve(r.FileId,snapshot.Volume.RootPath)!=null);
        return new { snapshot.Format,snapshot.Volume.RootPath,snapshot.Volume.FileSystem,snapshot.EnumerationComplete,
            snapshot.CaughtUpToFence,Records=snapshot.Records.Count,ResolvedPaths=resolved,
            UnresolvedPaths=snapshot.Records.Count-resolved,PendingRenames=snapshot.PendingRenames.Count,
            RequiresReconcile=snapshot.RequiresReconcile.Count,snapshot.NextFileReference,snapshot.Checkpoint,
            snapshot.StopReason,snapshot.CoverageNote,AppIntegration=false };
    }
}

[SupportedOSPlatform("windows10.0")]
public sealed class WindowsMftSource : IMftSource
{
    private readonly NativeVolume volume;
    public VolumeIdentity Volume { get; }
    public WindowsMftSource(string drive,bool genericRead = false)
    {
        volume=new(drive,genericRead ? VolumeReadAccess.GenericRead : VolumeReadAccess.Metadata);
        try { Volume=new(volume.RootPath,volume.VolumeId,"NTFS",JournalReader.RootId(volume.RootPath)); }
        catch { volume.Dispose(); throw; }
    }
    public JournalWindow Window => volume.QueryJournal();
    public MftBatch Read(ulong fromReference,long highUsn) => volume.ReadMft(fromReference,highUsn);
    public void Dispose() => volume.Dispose();
}

[SupportedOSPlatform("windows10.0")]
public sealed class WindowsJournalSource : IJournalSource
{
    private readonly JournalReader reader;
    public VolumeIdentity Volume { get; }
    public WindowsJournalSource(string drive,bool unprivileged=false)
    {
        using var volume=new NativeVolume(drive);
        Volume=new(volume.RootPath,volume.VolumeId,"NTFS",JournalReader.RootId(volume.RootPath));
        reader=new(volume.RootPath,unprivileged);
    }
    public JournalWindow Window => reader.Window;
    public IEnumerable<NtfsRecord> Read(long fromUsn) => reader.Read(fromUsn);
    public void Dispose() => reader.Dispose();
}
