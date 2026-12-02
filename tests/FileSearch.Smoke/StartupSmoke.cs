using FileSearch.Core;
using Microsoft.Data.Sqlite;

internal static class StartupSmoke
{
    public static void Run(string run,Action<bool,string> check)
    {
        var disk=Path.Combine(run,"startup-disk"); var docs=Path.Combine(disk,"Documents");
        Directory.CreateDirectory(docs);
        var note=Path.Combine(docs,"paper.pdf"); var binary=Path.Combine(docs,"helper.exe"); var config=Path.Combine(docs,"old-config.json");
        File.WriteAllText(note,"fixture"); File.WriteAllText(binary,"fixture");
        File.WriteAllText(config,"fixture");
        var db=Path.Combine(run,"startup-db","index.db"); var store=new IndexStore(db);
        var volume=new VolumeInfo(disk,"startup-volume","Startup fixture",true,true);
        store.RegisterVolumes([volume]); var root=store.Roots().Single();
        store.Upsert(root.Id,[IndexScanner.ReadEntry(note),IndexScanner.ReadEntry(binary),IndexScanner.ReadEntry(config)],"legacy");
        store.SetContentScope(docs,true,"auto",".json");
        check(!store.Roots().Single().CountsKnown && store.Roots(includeCounts:true).Single() is {CountsKnown:true,FileCount:3},
            "ordinary root reads omit full-catalog statistics; explicit counts remain available");
        var stages=new List<string>();
        store.InitializeDocumentDefaults([volume],[docs],deferCleanup:true,progress:stages.Add);
        check(stages.Contains("发现磁盘") && stages.Contains("配置文档范围") && store.NameCleanupPending,
            "startup reports preparation stages and defers old-cache cleanup");
        check(store.Search("paper.pdf").Files.Count==1 && store.Search("helper.exe").Files.Count==0 && CachedBinaryExists(),
            "new document policy serves cached documents before physical cleanup and immediately hides old binaries");
        check(new IndexStore(db).NameCleanupPending,"deferred cleanup survives an interrupted application session");
        check(store.TakeContentJob()==null,"deferred cleanup cannot claim legacy body jobs outside the new document policy");
        long visited=0; store.CleanupNameCache(CancellationToken.None,count=>visited=count);
        check(!store.NameCleanupPending && !CachedBinaryExists() && File.Exists(binary) && visited==3,
            "bounded cleanup reports processed entries, removes only cache rows and preserves source files");
        var system=Path.GetPathRoot(Environment.SystemDirectory)!;
        check(store.RequiresDirectoryScan(root with {Path=system,Kind="fixed"}) && !store.RequiresDirectoryScan(root),
            "system volume uses selected folder scans while data volumes can use NTFS backend");
        var canceled=new CancellationToken(true);
        try { store.CleanupNameCache(canceled); throw new InvalidOperationException("expected cancellation"); }
        catch(OperationCanceledException) { check(true,"cache cleanup honors cancellation between batches"); }

        bool CachedBinaryExists()
        {
            using var sql=new SqliteConnection(new SqliteConnectionStringBuilder{DataSource=db,Mode=SqliteOpenMode.ReadOnly}.ToString());
            sql.Open(); using var c=sql.CreateCommand(); c.CommandText="SELECT EXISTS(SELECT 1 FROM files WHERE name='helper.exe')";
            return Convert.ToBoolean(c.ExecuteScalar());
        }
    }
}
