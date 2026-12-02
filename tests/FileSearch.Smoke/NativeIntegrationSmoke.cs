using System.ComponentModel;
using System.Runtime.Versioning;
using FileSearch.Core;
using FileSearch.Contracts;
using FileSearch.Extractor;
using FileSearch.Ntfs;

[SupportedOSPlatform("windows10.0")]
internal static class NativeIntegrationSmoke
{
    public static async Task RunAsync(string run,Action<bool,string> check)
    {
        var rootPath=Path.Combine(run,"native-files"); var docs=Path.Combine(rootPath,"docs");
        var excluded=Path.Combine(rootPath,"excluded"); Directory.CreateDirectory(docs); Directory.CreateDirectory(excluded);
        var file=Path.Combine(docs,"note.tex"); File.WriteAllText(file,"nativebodyneedle");
        var hidden=Path.Combine(excluded,"secret.csv"); File.WriteAllText(hidden,"secretbody");
        var link=Path.Combine(rootPath,"junction");
        var store=new IndexStore(Path.Combine(run,"native-db","index.db"));var root=store.AddRoot(rootPath);
        var rootId=JournalReader.RootId(rootPath); var dirId=JournalReader.RootId(docs); var fileId=JournalReader.RootId(file);
        var excludedId=JournalReader.RootId(excluded); var hiddenId=JournalReader.RootId(hidden);
        var volume=new VolumeIdentity(rootPath,"fixture-native-volume","NTFS",rootId);
        var window=new JournalWindow(7,0,100,0);
        var cachePath=Path.Combine(run,"native-cache.sqlite");
        using(var cache=new DiskSnapshot(cachePath,volume,window))
        {
            cache.SaveBatch(new(99,[new(dirId,rootId,"docs",0x10,1),new(fileId,dirId,"note.tex",0,2),
                new(excludedId,rootId,"excluded",0x10,3),new(hiddenId,excludedId,"secret.csv",0,4),
                new(FileIds.FromUInt64(999),rootId,"junction",0x410,5)],true)); cache.RebuildPaths();
            cache.ApplyEvents([],cache.Checkpoint,true);
        }
        store.SetExclusions([excluded]);
        Import();
        check(store.Search("note.tex").Files.Count==1 && store.Search("docs").Files.Single().IsDirectory,"native full import includes files and directories");
        check(store.Search("secret").Files.Count==0 && store.Search("junction").Files.Count==0,"native export obeys exclusions and omits reparse points");
        var entry=store.Search("note.tex").Files.Single();
        check(!entry.MetadataKnown && entry.Modified=="" && entry.DisplaySize=="","unhydrated native rows display blank metadata");
        check(store.PendingMetadata().Count==0 && store.TakeContentJob()==null,"filename-only import does not read all files or enable bodies");
        store.SetContentScope(docs,true,"auto",ContentPolicy.DefaultTextExtensions);
        check(store.TakeContentJob()==null && store.PendingMetadata().SequenceEqual([file]),"manual body scope queues metadata before extraction");
        check(store.HydrateMetadata(file) && store.Search("note.tex").Files.Single().MetadataKnown,"visible/body metadata hydration validates file identity");
        var job=store.TakeContentJob()!; check(job!=null,"hydrated manual body is extractable");
        store.CompleteContentJob(job!,DocumentExtractor.Extract(new(job!.RequestId,job.Path,job.RootPath,job.TextExtensions,job.EncodingName)));
        check(store.Search("nativebodyneedle",includeContent:true).Files.Count==1,"native filename rows support manually scoped plain-text contents");
        Import(); check(store.Search("note.tex").Files.Single().MetadataKnown && store.Search("nativebodyneedle",includeContent:true).Files.Count==1,"empty delta preserves hydrated metadata and body text");
        store.SetExclusions([]); Import(); check(store.Search("secret").Files.Count==1,"removing exclusions re-exports unchanged cached records");
        store.SetExclusions([excluded]); Import();check(store.Search("secret").Files.Count==0,"adding exclusions removes native searchable rows");
        var moved=Path.Combine(rootPath,"moved"); Directory.Move(docs,moved); file=Path.Combine(moved,"note.tex");
        using(var cache=new DiskSnapshot(cachePath))
        {
            cache.ApplyEvents([new(dirId,rootId,"moved",0x10,101,0x2000)],cache.Checkpoint with {ReadFromUsn=102,LastAppliedUsn=101},true);
            cache.ResolveDirty(); check(cache.Export(false).Any(r=>r.FileId==fileId && r.Path==file),"directory rename exports descendants with unchanged child USNs");
        }
        Import(); check(store.Search("note.tex").Files.Single().Path==file && store.Search("docs").Files.Count==0,"native delta replaces renamed directory and descendant paths");
        check(store.Search("nativebodyneedle",includeContent:true).Files.Count==0,"move outside enabled body scope removes old body text");
        using(var cache=new DiskSnapshot(cachePath)) check(!cache.Export(false).Any(),"import acknowledges cache ledger after application commit");
        using(var cache=new DiskSnapshot(cachePath))
        {
            cache.ApplyEvents([new(dirId,rootId,"moved",0x10,103,0x200)],cache.Checkpoint with {ReadFromUsn=104,LastAppliedUsn=103},true);
            check(cache.Export(false).Count(r=>!r.Exists)==2,"directory delete ledger retains descendant tombstones");
        }
        Import();check(store.Search("note.tex").Files.Count==0 && store.Search("moved").Files.Count==0,"native deletion removes descendant application rows");
        using(var canceled=new CancellationTokenSource())
        {
            canceled.Cancel();try { Import(canceled.Token); throw new Exception("expected cancellation"); } catch(OperationCanceledException) { }
        }
        Import();check(store.Search("excluded").Files.Count==0,"canceled import recovers with safe full export and exclusions");
        var stale=new FileEntry(Path.Combine(rootPath,"missing.txt"),"missing.txt",1,DateTime.UtcNow.Ticks);
        store.Upsert(root.Id,[stale],"legacy"); store.InvalidateNative(root.Id); Import();
        check(store.PendingMetadata().Contains(stale.Path) && store.HydrateMetadata(stale.Path) && store.Search("missing").Files.Count==0,"legacy scanner rows are checked lazily rather than silently lost");
        var fallbackPath=Path.Combine(run,"fallback-files");Directory.CreateDirectory(fallbackPath);File.WriteAllText(Path.Combine(fallbackPath,"fallback.txt"),"fallback");
        foreach(var failure in new (string Name,Exception? Error,string Label)[] {
            ("denied",new Win32Exception(5),"access denied falls back without elevation"),
            ("unsupported",null,"unsupported backend falls back to directory scan"),
            ("journal",new InvalidDataException("日志存在需目录核对的硬链接或未完成重命名。"),"journal reconciliation error falls back to directory scan") })
        {
            var fallbackStore=new IndexStore(Path.Combine(run,failure.Name+"-db","index.db"));fallbackStore.AddRoot(fallbackPath);
            var excludedFallback=Path.Combine(fallbackPath,"excluded");Directory.CreateDirectory(excludedFallback);
            File.WriteAllText(Path.Combine(excludedFallback,"hidden.txt"),"must remain excluded");fallbackStore.SetExclusions([excludedFallback]);
            await using var coordinator=new IndexCoordinator(fallbackStore,new Fallback(failure.Error)); await coordinator.RefreshAsync();
            check(fallbackStore.Search("fallback").Files.Count==1 && fallbackStore.Roots().Single().State.Contains("目录扫描"),failure.Label);
            if(failure.Name=="journal") check(fallbackStore.Search("hidden").Files.Count==0 && fallbackStore.ContentScopes().Count==0,
                "journal fallback retains directory exclusions and does not enable body indexing");
        }
        await using(var coordinator=new IndexCoordinator(store,new Cached(cachePath)))
        {
            await coordinator.RefreshAsync();check(store.Roots().Single().State.StartsWith("NTFS 就绪"),"coordinator selects the native backend and imports its checkpoint");
            await coordinator.RefreshAsync();check(store.Roots().Single().State.StartsWith("NTFS 就绪"),"coordinator can reopen a completed native cache");
        }
        store.SetRootEnabled(root.Id,false);Import();check(store.Search("",limit:100).Files.Count==0,"disabled disk remains absent from search");

        void Import(CancellationToken token=default)
        { using var session=new NativeIndexSession(cachePath,new DiskSnapshot(cachePath));store.ImportNative(root,session,token); }
    }
    private sealed class Fallback(Exception? error):INtfsIndexer
    {
        public NativeIndexSession? Open(SearchRoot root,IndexStore store,CancellationToken token,Action<string> progress)
        { if(error!=null)throw error; return null; }
    }
    private sealed class Cached(string path):INtfsIndexer
    {
        public NativeIndexSession? Open(SearchRoot root,IndexStore store,CancellationToken token,Action<string> progress) => new(path,new DiskSnapshot(path));
    }
}
