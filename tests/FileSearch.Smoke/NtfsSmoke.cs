using System.Buffers.Binary;
using System.Text;
using System.Text.Json;
using FileSearch.Ntfs;

internal static class NtfsSmoke
{
    public static void Run(string run,Action<bool,string> check)
    {
        var root=FileIds.FromUInt64(5); var folder=FileIds.FromUInt64(10); var file=FileIds.FromUInt64(20);
        var buffer=Batch(30,Record(10,5,"论文目录",0x10,80),Record(20,10,"基金😀.txt",0,81));
        var batch=MftRecordReader.Decode(buffer);
        check(batch.NextFileReference==30 && batch.Records.Count==2 && batch.Records[1].Name=="基金😀.txt","native V2 Unicode record layout");
        check(batch.Records[0].FileId==folder && batch.Records[0].IsDirectory,"native file IDs and directory attribute");
        Reject<InvalidDataException>(()=>MftRecordReader.Decode(buffer[..^1]),"truncated native record rejected",check);
        var broken=(byte[])buffer.Clone(); BinaryPrimitives.WriteUInt32LittleEndian(broken.AsSpan(8),0);
        Reject<InvalidDataException>(()=>MftRecordReader.Decode(broken),"zero record length cannot loop",check);
        broken=(byte[])buffer.Clone(); BinaryPrimitives.WriteUInt16LittleEndian(broken.AsSpan(8+56),ushort.MaxValue);
        Reject<InvalidDataException>(()=>MftRecordReader.Decode(broken),"filename outside native record rejected",check);
        broken=(byte[])buffer.Clone(); BinaryPrimitives.WriteUInt16LittleEndian(broken.AsSpan(8+4),3);
        Reject<NotSupportedException>(()=>MftRecordReader.Decode(broken),"unsupported native version explicitly rejected",check);
        var graph=new FileGraph(root,batch.Records);
        var mount=Path.GetPathRoot(Path.GetFullPath(run))!;
        check(graph.Resolve(file,mount)==Path.Combine(mount,"论文目录","基金😀.txt"),"parent IDs resolve Unicode paths");
        graph.Apply(new(folder,root,"新目录",0x10,101,0x2000));
        check(graph.Resolve(file,mount)==Path.Combine(mount,"新目录","基金😀.txt"),"directory rename updates descendant paths lazily");
        graph.Apply(new(file,folder,"基金😀.txt",0,102,0x1000));
        check(graph.Resolve(file,mount)==null,"unpaired old rename does not publish stale path");
        graph.Apply(new(file,root,"新文件.txt",0,103,0x2000));
        check(graph.Resolve(file,mount)==Path.Combine(mount,"新文件.txt") && graph.PendingRenames.Count==0,"new rename completes move without duplicate record");
        graph.Apply(new(file,root,"旧事件.txt",0,90,0x2000));
        check(graph.Resolve(file,mount)==Path.Combine(mount,"新文件.txt"),"older journal event cannot overwrite newer name");
        graph.Apply(new(file,root,"新文件.txt",0,104,0x10000));
        check(graph.RequiresReconcile.Contains(file) && graph.Resolve(file,mount)==null,"hard-link changes request reconciliation");
        graph.Apply(new(file,root,"新文件.txt",0,105,0x200));
        check(graph.Records.All(r=>r.FileId!=file),"journal delete removes indexed record");
        graph=new(root,[new(folder,root,"dir",0x10,1),new(file,folder,"child.txt",0,2)]);
        graph.Apply(new(folder,root,"dir",0x10,3,0x200));
        check(graph.Records.Count==0,"directory deletion removes descendants");
        graph=new(root,[new(file,folder,"orphan.txt",0,1)]);
        check(graph.Resolve(file,mount)==null,"missing parent never defaults to drive root");
        graph=new(root,[new(folder,file,"cycle",0x10,1),new(file,folder,"cycle.txt",0,2)]);
        check(graph.Resolve(file,mount)==null,"cycle terminates path resolution");
        graph=new(root,[new(file,root,"..",0,1)]);
        check(graph.Resolve(file,mount)==null && graph.RequiresReconcile.Contains(file),"path traversal component is not accepted");

        var volume=new VolumeIdentity(mount,"test-volume","NTFS",root);
        var window=new JournalWindow(7,10,100,10);
        var checkpoint=new JournalCheckpoint(volume.VolumeId,7,100);
        check(checkpoint.Validate(volume,window)==null,"valid volume/journal checkpoint");
        check(checkpoint.Validate(volume with {VolumeId="other"},window)=="volume_changed","checkpoint rejects another volume");
        check(checkpoint.Validate(volume,window with {JournalId=8})=="journal_recreated","checkpoint detects journal replacement");
        check((checkpoint with {ReadFromUsn=9}).Validate(volume,window)=="journal_gap","checkpoint detects purged journal prefix");
        check(checkpoint.Validate(volume,window with {LowestValidUsn=101,NextUsn=200})=="journal_gap","lowest-valid USN gap detected");
        check((checkpoint with {ReadFromUsn=101}).Validate(volume,window)=="checkpoint_ahead","checkpoint ahead of journal is rejected");

        using var fake=new FakeSource(volume,window,[new(30,batch.Records,false),new(30,[],true)]);
        var snapshot=PrototypeEngine.Capture(fake,new(MaxBatches:1));
        check(!snapshot.EnumerationComplete && snapshot.StopReason=="batch_limit" && snapshot.NextFileReference==30,"bounded capture is explicitly incomplete");
        using var eventsBeforeCapture=new FakeSource(volume,window,[]);
        Reject<NtfsProbeException>(()=>PrototypeEngine.Replay(eventsBeforeCapture,snapshot),"partial MFT cannot masquerade as complete replay base",check);
        snapshot=PrototypeEngine.Capture(fake,new(),snapshot);
        check(snapshot.EnumerationComplete && snapshot.Records.Count==2,"capture resumes from stored enumeration cursor");
        using (var cancel=new CancellationTokenSource())
        {
            cancel.Cancel();
            Reject<OperationCanceledException>(()=>PrototypeEngine.Replay(fake,snapshot,token:cancel.Token),"replay cancellation checked before I/O",check);
        }
        var changes=new[] {new NtfsRecord(file,folder,"基金😀.txt",0,100,0x1000),new NtfsRecord(file,root,"重命名.txt",0,110,0x2000),new NtfsRecord(file,root,"未来.txt",0,130,0x2000)};
        using var journal=new FakeSource(volume,window with {NextUsn=130},[],changes);
        PrototypeEngine.Replay(journal,snapshot,maxEvents:1);
        check(!snapshot.CaughtUpToFence && snapshot.Checkpoint.ReadFromUsn==100 && snapshot.Checkpoint.LastAppliedUsn==100,"partial replay saves real record boundary instead of USN plus one");
        PrototypeEngine.Replay(journal,snapshot,maxEvents:1);
        check(snapshot.CaughtUpToFence && snapshot.Checkpoint.ReadFromUsn==130 && snapshot.Checkpoint.LastAppliedUsn==110,"resume is idempotent and stops at captured fence");
        check(FileGraph.FromSnapshot(snapshot).Resolve(file,mount)==Path.Combine(mount,"重命名.txt"),"post-fence changes are left for later replay");
        Directory.CreateDirectory(run);
        var state=Path.Combine(run,"ntfs-state.json"); SnapshotFile.SaveNew(state,snapshot);
        var restored=SnapshotFile.Load(state);
        check(restored.Checkpoint==snapshot.Checkpoint && restored.Records.Count==snapshot.Records.Count,"graph and checkpoint persist in one snapshot");
        Reject<IOException>(()=>SnapshotFile.SaveNew(state,snapshot),"snapshot save cannot overwrite an existing file",check);
        var corrupt=Path.Combine(run,"incomplete-state.json"); File.WriteAllText(corrupt,"{\"Format\":");
        Reject<JsonException>(()=>SnapshotFile.Load(corrupt),"interrupted snapshot is not resumed as valid",check);
        using var changedJournal=new FakeSource(volume,window with {JournalId=8,NextUsn=140},[],changes);
        Reject<NtfsProbeException>(()=>PrototypeEngine.Replay(changedJournal,snapshot),"journal identity change stops replay before applying records",check);
        using var changedRoot=new FakeSource(volume with {RootFileId=FileIds.FromUInt64(99)},window with {NextUsn=140},[],changes);
        Reject<NtfsProbeException>(()=>PrototypeEngine.Replay(changedRoot,snapshot),"changed root identity cannot reuse old graph",check);
        var database=Path.Combine(run,"ntfs-disk.sqlite");
        JournalCheckpoint persisted;
        using(var disk=new DiskSnapshot(database,volume,window))
        {
            disk.SaveBatch(new(30,batch.Records,false));
            check(!disk.EnumerationComplete && disk.NextReference==30,"disk cache commits batch records and enumeration cursor together");
            disk.SaveBatch(new(30,[],true));disk.RebuildPaths();
            check(disk.PathFor(file)==Path.Combine(mount,"论文目录","基金😀.txt"),"disk cache restores Unicode parent paths");
            var cp=checkpoint with {ReadFromUsn=110,LastAppliedUsn=101};
            disk.ApplyEvents([new(folder,root,"磁盘新目录",0x10,101,0x2000)],cp,true);disk.ResolveDirty();
            check(disk.PathFor(file)==Path.Combine(mount,"磁盘新目录","基金😀.txt"),"disk incremental directory rename rebuilds descendant paths");
            persisted=disk.Checkpoint;
        }
        using(var disk=new DiskSnapshot(database))
        {
            check(disk.Checkpoint==persisted && disk.EnumerationComplete,"disk checkpoint survives close and reopen");
            using var source=new FakeSource(volume,window with {NextUsn=130},[],[new(file,folder,"基金😀.txt",0,120,0x200)]);
            DiskReplay.CatchUp(source,disk);disk.ResolveDirty();
            check(!disk.Contains(file) && disk.PathFor(file)==null,"disk journal replay deletes record and cached path");
            check(disk.Checkpoint.ReadFromUsn==130 && disk.CaughtUp,"disk journal replay checkpoints captured fence");
            using var duplicate=new FakeSource(volume,window with {NextUsn=140},[],[new(file,folder,"基金😀.txt",0,120,0x100)]);
            DiskReplay.CatchUp(duplicate,disk);
            check(!disk.Contains(file),"disk checkpoint does not resurrect records from old journal events");
        }
    }

    private static void Reject<T>(Action action,string name,Action<bool,string> check) where T:Exception
    {
        try {action();} catch(T) {check(true,name);return;} throw new InvalidOperationException("FAIL: "+name);
    }
    private static byte[] Record(ulong id,ulong parent,string name,uint attributes,long usn)
    {
        var text=Encoding.Unicode.GetBytes(name); var data=new byte[(60+text.Length+7)/8*8];
        BinaryPrimitives.WriteUInt32LittleEndian(data,(uint)data.Length); BinaryPrimitives.WriteUInt16LittleEndian(data.AsSpan(4),2);
        BinaryPrimitives.WriteUInt64LittleEndian(data.AsSpan(8),id); BinaryPrimitives.WriteUInt64LittleEndian(data.AsSpan(16),parent);
        BinaryPrimitives.WriteInt64LittleEndian(data.AsSpan(24),usn); BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(52),attributes);
        BinaryPrimitives.WriteUInt16LittleEndian(data.AsSpan(56),(ushort)text.Length); BinaryPrimitives.WriteUInt16LittleEndian(data.AsSpan(58),60);
        text.CopyTo(data,60); return data;
    }
    private static byte[] Batch(ulong next,params byte[][] records)
    {
        var output=new byte[8+records.Sum(r=>r.Length)]; BinaryPrimitives.WriteUInt64LittleEndian(output,next); var offset=8;
        foreach(var record in records){record.CopyTo(output,offset);offset+=record.Length;} return output;
    }
    private sealed class FakeSource(VolumeIdentity volume,JournalWindow window,IEnumerable<MftBatch> batches,IEnumerable<NtfsRecord>? events=null) : IMftSource,IJournalSource
    {
        private readonly Queue<MftBatch> pending=new(batches);
        public VolumeIdentity Volume=>volume;
        public JournalWindow Window=>window;
        public MftBatch Read(ulong fromReference,long highUsn)=>pending.Dequeue();
        public IEnumerable<NtfsRecord> Read(long fromUsn)=>(events ?? []).Where(e=>e.Usn>=fromUsn);
        public void Dispose() { }
    }
}
