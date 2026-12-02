namespace FileSearch.Ntfs;

public static class DiskReplay
{
    public static object CatchUp(IJournalSource source,DiskSnapshot store,CancellationToken token=default)
    {
        if(!store.EnumerationComplete) throw new NtfsProbeException("capture_incomplete","枚举未到终点，不能声明完整续读。");
        var fence=source.Window; store.Validate(source.Volume,fence);
        var checkpoint=store.Checkpoint; var last=checkpoint.LastAppliedUsn; long applied=0,duplicates=0;
        var pending=new List<NtfsRecord>(512);
        foreach(var record in source.Read(checkpoint.ReadFromUsn))
        {
            token.ThrowIfCancellationRequested();
            if(record.Usn>=fence.NextUsn) break;
            if(record.Usn<=last) { duplicates++;continue; }
            pending.Add(record);last=record.Usn;applied++;
            if(pending.Count>=512)
            {
                store.ApplyEvents(pending,checkpoint with {ReadFromUsn=last,LastAppliedUsn=last},false); pending.Clear();
                SqliteWorkScope.Yield();
            }
        }
        var problem=checkpoint.Validate(source.Volume,source.Window);
        if(problem!=null) { store.MarkGap();throw new NtfsProbeException(problem,"读取期间出现日志缺口，需要重新枚举。"); }
        var next=checkpoint with {ReadFromUsn=fence.NextUsn,LastAppliedUsn=last};
        store.ApplyEvents(pending,next,true);
        return new {AppliedRecords=applied,SkippedDuplicateRecords=duplicates,Fence=fence,Checkpoint=next,CaughtUpToFence=true};
    }
}
