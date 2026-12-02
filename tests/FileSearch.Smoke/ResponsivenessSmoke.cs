using FileSearch.Core;
using FileSearch.Contracts;
using FileSearch.Ntfs;
using Microsoft.Data.Sqlite;

internal static class ResponsivenessSmoke
{
    public static async Task RunAsync(string run,Action<bool,string> check)
    {
        Directory.CreateDirectory(run);
        // Cancel while SQLite is executing, rather than merely before the command starts.
        var sqlPath=Path.Combine(run,"cancel.sqlite");
        using(var cancel=new CancellationTokenSource())
        using(var scope=new SqliteWorkScope(cancel.Token))
        using(var db=SqliteWorkScope.Open($"Data Source={sqlPath}"))
        using(var c=db.CreateCommand())
        {
            db.CreateFunction("cancel_now",()=> { cancel.Cancel(); return 1; });
            c.CommandText="WITH RECURSIVE n(x) AS (VALUES(cancel_now()) UNION ALL SELECT x+1 FROM n WHERE x<100000000) SELECT sum(x) FROM n";
            try { c.ExecuteScalar(); check(false,"running SQL cancellation"); }
            catch(SqliteException ex) { check(ex.SqliteErrorCode==9,"long SQL stops inside SQLite on cancellation"); }
            check(!NtfsIndexer.CanFallback(new SqliteException("interrupted",9)),"user cancellation cannot trigger directory fallback");
        }
        using(var db=SqliteWorkScope.Open($"Data Source={sqlPath}"))
        using(var c=db.CreateCommand()) { c.CommandText="SELECT 42"; check(Convert.ToInt32(c.ExecuteScalar())==42,"pooled connection works after canceled handle is returned"); }

        var files=Path.Combine(run,"files"); Directory.CreateDirectory(files);
        var path=Path.Combine(run,"db","index.db"); var store=new IndexStore(path); var root=store.AddRoot(files);
        store.Upsert(root.Id,[new(Path.Combine(files,"available.txt"),"available.txt",1,1)],"seed");
        var native=new WaitingNative(); var writer=new IndexCoordinator(store,native);
        var refresh=writer.RefreshAsync();
        await native.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        check(store.Search("available").Files.Count==1,"existing names remain queryable during an active scan");
        var priority=await writer.WriteContentAsync(s=>s.Roots().Count).WaitAsync(TimeSpan.FromSeconds(3));
        check(priority==1 && !refresh.IsCompleted,"foreground work is serviced at scan batch boundaries");
        var queuedRefresh=writer.RefreshAsync();
        writer.CancelScan();
        await Canceled(refresh); await Canceled(queuedRefresh);
        var calls=native.Calls;
        await Task.Delay(750);
        check(writer.Paused && native.Calls==calls,"cancel stops pending refreshes and automatic rescan");
        var resume=writer.RefreshAsync();
        await Until(()=>native.Calls>calls);
        var content=new ContentIndexer(store,writer,new NoExtractor());
        content.RequestStop(); writer.RequestStop();
        await Task.WhenAll(content.DisposeAsync().AsTask(),writer.DisposeAsync().AsTask()).WaitAsync(TimeSpan.FromSeconds(4));
        await Canceled(resume);
        await Canceled(writer.RefreshAsync());
        check(true,"shutdown drains both workers and rejects work submitted after stop");

        NativeResume(run,check);
        CleanupResume(run,check);
        DirtyResume(run,check);
    }

    private static void NativeResume(string run,Action<bool,string> check)
    {
        var files=Path.Combine(run,"native"); Directory.CreateDirectory(files);
        var dbPath=Path.Combine(run,"native-db","index.db"); var store=new IndexStore(dbPath); var root=store.AddRoot(files);
        var cachePath=Path.Combine(run,"native.sqlite");
        var volume=new VolumeIdentity(files,"resume-fixture","NTFS",FileIds.FromUInt64(1));
        using(var cache=new DiskSnapshot(cachePath,volume,new(1,0,5000,0)))
        {
            cache.SaveBatch(new(2000,Enumerable.Range(2,1500).Select(i=>new NtfsRecord(FileIds.FromUInt64((ulong)i),volume.RootFileId,$"resume-{i:0000}.txt",0,i)).ToArray(),true));
            cache.RebuildPaths(); cache.ApplyEvents([],cache.Checkpoint,true);
        }
        using(var cancel=new CancellationTokenSource())
        using(var work=new SqliteWorkScope(cancel.Token,()=>cancel.Cancel()))
        using(var session=new NativeIndexSession(cachePath,new DiskSnapshot(cachePath)))
        {
            try { store.ImportNative(root,session,cancel.Token); check(false,"expected import cancellation"); }
            catch(OperationCanceledException) { }
        }
        check(Scalar(dbPath,"SELECT processed FROM native_import_work")==512,"import progress commits atomically with the first 512 records");
        store=new IndexStore(dbPath);
        using(var session=new NativeIndexSession(cachePath,new DiskSnapshot(cachePath)))
        {
            check(store.CanResumeNative(root.Id,cachePath,session.Snapshot),"reopened application recognizes frozen cache checkpoint");
            long first=-1;
            var imported=store.ImportNative(root,session,CancellationToken.None,(done,_)=> {if(first<0)first=done;});
            check(first==512 && imported==988,"resume skips committed records instead of repeating a full import");
        }
        check(store.Roots(true).Single().FileCount==1500 && Scalar(dbPath,"SELECT count(*) FROM native_import_work")==0,"resumed import contains all records and clears the completed cursor");
        store.InvalidateNative(root.Id);
        using(var cancel=new CancellationTokenSource())
        using(var session=new NativeIndexSession(cachePath,new DiskSnapshot(cachePath)))
        {
            try { store.ImportNative(root,session,cancel.Token,finalizing:()=>cancel.Cancel()); }
            catch(OperationCanceledException) { }
        }
        using(var session=new NativeIndexSession(cachePath,new DiskSnapshot(cachePath)))
        {
            store.SetExclusions([Path.Combine(files,"resume-0002.txt")]);
            check(!store.CanResumeNative(root.Id,cachePath,session.Snapshot),"policy changes invalidate an incompatible resume cursor");
            store.ImportNative(root,session,CancellationToken.None);
        }
        check(store.Search("resume-0002").Files.Count==0 && store.Roots(true).Single().FileCount==1499,"policy restart reconciles excluded records without losing allowed records");
    }

    private static void CleanupResume(string run,Action<bool,string> check)
    {
        var files=Path.Combine(run,"cleanup"); Directory.CreateDirectory(files);
        var path=Path.Combine(run,"cleanup-db","index.db"); var store=new IndexStore(path); var root=store.AddRoot(files);
        store.Upsert(root.Id,Enumerable.Range(0,1200).Select(i=>new FileEntry(Path.Combine(files,$"item-{i}.txt"),$"item-{i}.txt",1,1)).ToArray(),"seed");
        using(var cancel=new CancellationTokenSource())
        using(var work=new SqliteWorkScope(cancel.Token,()=>cancel.Cancel()))
        {
            try {store.CleanupNameCache(cancel.Token);check(false,"expected cleanup cancellation");}
            catch(OperationCanceledException) { }
        }
        check(Scalar(path,"SELECT processed FROM name_cleanup_work")==512,"cleanup preserves a durable batch cursor");
        long first=-1,last=0;
        new IndexStore(path).CleanupNameCache(CancellationToken.None,n=>{if(first<0)first=n;last=n;});
        check(first==512 && last==1200,"cleanup resumes at saved progress across reopening");
    }

    private static void DirtyResume(string run,Action<bool,string> check)
    {
        var path=Path.Combine(run,"dirty.sqlite");
        var volume=new VolumeIdentity(Path.Combine(run,"tree"),"dirty-fixture","NTFS",FileIds.FromUInt64(1));
        using var cache=new DiskSnapshot(path,volume,new(1,0,20000,0));
        var records=new List<NtfsRecord>{new(FileIds.FromUInt64(2),volume.RootFileId,"old",0x10,1)};
        for(ulong i=0;i<4100;i++)
        {
            records.Add(new(FileIds.FromUInt64(3+i),FileIds.FromUInt64(2),$"d{i}",0x10,(long)i+2));
            records.Add(new(FileIds.FromUInt64(10000+i),FileIds.FromUInt64(3+i),"leaf.txt",0,(long)i+5000));
        }
        cache.SaveBatch(new(20000,records,true)); cache.RebuildPaths();
        cache.ApplyEvents([new(FileIds.FromUInt64(2),volume.RootFileId,"renamed",0x10,15000,0x2000)],cache.Checkpoint,true);
        using(var cancel=new CancellationTokenSource())
        using(var work=new SqliteWorkScope(cancel.Token,()=>cancel.Cancel()))
        {
            try {cache.ResolveDirty(cancel.Token);check(false,"expected path cancellation");}
            catch(OperationCanceledException) { }
        }
        cache.ResolveDirty();
        check(cache.Export(true).Count(r=>r.Name=="leaf.txt")==4100,"partial path reconstruction resumes through already committed parent directories");
    }

    private static long Scalar(string path,string sql)
    {
        using var db=SqliteWorkScope.Open($"Data Source={path}"); using var c=db.CreateCommand();c.CommandText=sql;
        return Convert.ToInt64(c.ExecuteScalar());
    }
    private static async Task Canceled(Task task)
    {try {await task.WaitAsync(TimeSpan.FromSeconds(4));throw new Exception("Expected canceled task");}catch(OperationCanceledException) { }}
    private static async Task Until(Func<bool> condition)
    {using var deadline=new CancellationTokenSource(TimeSpan.FromSeconds(4));while(!condition())await Task.Delay(10,deadline.Token);}
    private sealed class WaitingNative : INtfsIndexer
    {
        public readonly TaskCompletionSource Entered=new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int Calls;
        public NativeIndexSession? Open(SearchRoot root,IndexStore store,CancellationToken token,Action<string> progress)
        {
            Interlocked.Increment(ref Calls); Entered.TrySetResult();
            while(true) {token.ThrowIfCancellationRequested();SqliteWorkScope.Yield();Thread.Sleep(2);}
        }
    }
    private sealed class NoExtractor : IExtractorClient
    {
        public Task<ExtractionResult> ExtractAsync(ExtractionRequest request,CancellationToken token) => throw new InvalidOperationException("No body scope authorized");
        public ValueTask DisposeAsync()=>ValueTask.CompletedTask;
    }
}
