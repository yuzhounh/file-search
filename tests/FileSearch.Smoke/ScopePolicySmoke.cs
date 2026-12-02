using FileSearch.Core;
using FileSearch.Ntfs;
using Microsoft.Data.Sqlite;

internal static class ScopePolicySmoke
{
    public static async Task RunAsync(string run, Action<bool,string> check, Func<Func<bool>,string,Task> until)
    {
        var disk=Path.Combine(run,"scope-disk"); var docs=Path.Combine(disk,"Documents"); var raw=Path.Combine(disk,"Raw_data");
        var dataset=Path.Combine(raw,"PPMI_baseline"); var series=Path.Combine(dataset,"PPMI","1234","scan","series");
        var deep=Path.Combine(docs,"project","manuscript","revision","final");
        foreach(var p in new[]{deep,series,Path.Combine(docs,"node_modules"),Path.Combine(docs,"folder.pdf")}) Directory.CreateDirectory(p);
        File.WriteAllText(Path.Combine(deep,"report.PDF"),"fixture");
        File.WriteAllText(Path.Combine(docs,"note.txt"),"fixture");
        File.WriteAllText(Path.Combine(docs,"helper.exe"),"fixture");
        File.WriteAllText(Path.Combine(docs,"node_modules","readme.md"),"fixture");
        File.WriteAllText(Path.Combine(series,"image.dcm"),"fixture");
        var db=Path.Combine(run,"scope-db","index.db"); var store=new IndexStore(db);
        var volume=new VolumeInfo(disk,"scope-volume-A","Drive A",true,true);
        store.RegisterVolumes([volume]); var root=store.Roots().Single();
        new IndexScanner(store).Scan(root,disk,CancellationToken.None);
        store.SetContentScope(docs,true,"auto",".txt");
        store.SetNamePolicy([docs,raw],IndexStore.DocumentExtensions,true);
        check(store.Search("helper.exe").Files.Count==0 && store.Search("readme.md").Files.Count==0,"policy removes cached binaries and dependency documents");
        store.SetDirectoryRule(raw,1);
        new IndexScanner(store).Scan(root,disk,CancellationToken.None);
        check(store.Search("report.PDF").Files.Count==1 && store.Search("folder.pdf").Files.Single().IsDirectory,"deep documents and extension-like folder names remain searchable");
        check(store.Search("PPMI_baseline").Files.Count==1 && store.Search("1234").Files.Count==0 && store.Search("image.dcm").Files.Count==0,"data boundary retains dataset entry and prunes subjects, series and image files");
        check(!store.CanTraverse(series) && store.CanTraverse(dataset),"watcher events below a data boundary are ignored");
        check(store.ScanPaths(root,disk).Count==2 && !store.ScanPaths(root,disk).Contains(disk),"restricted disk scans start at included directories");
        var reopened=new IndexStore(db); reopened.RegisterVolumes([volume]);
        check(reopened.NameScopes().Count==2 && reopened.Search("note.txt").Files.Count==1 && reopened.ContentScopes().Single().Enabled,"scope and explicit body permissions survive reopen and volume discovery");
        store.SetNamePolicy([docs,raw],".pdf",true);
        check(store.Search("note.txt").Files.Count==0 && store.Search("report.PDF").Files.Count==1,"file type changes remove only disallowed name entries");
        store.SetNamePolicy([docs,raw],IndexStore.DocumentExtensions,true);
        new IndexScanner(store).Scan(root,disk,CancellationToken.None);
        store.RegisterVolumes([]);
        var offline=store.Search("note.txt").Files.Single();
        check(offline.IsOffline && offline.VolumeLabel=="Drive A" && offline.DisplayPath==Path.Combine(docs,"note.txt"),"unplug preserves names with friendly original path and offline volume label");
        check(store.TakeContentJob()==null && store.ContentScopes().Single().Enabled,"offline body jobs stop without removing manual permissions");
        store.SetAutoRemovable(true);
        var replacement=volume with {Identity="scope-volume-B",Label="Drive B",Fixed=false};
        store.RegisterVolumes([replacement]); var second=store.Roots().Single(r=>r.VolumeId==replacement.Identity);
        check(second.Enabled && second.Online && store.Roots().Single(r=>r.Id==root.Id) is {Online:false,Enabled:true},"new removable data disk is included while old disk stays cached offline");
        store.Upsert(second.Id,[new(Path.Combine(docs,"note.txt"),"note.txt",7,DateTime.UtcNow.Ticks)],"replacement");
        check(store.Search("note.txt").Files.Count==2 && store.Search("note.txt").Files.Count(f=>f.IsOffline)==1,"same drive letter and relative name coexist for different volumes");
        check(store.ContentScopes().Count==1 && store.TakeContentJob()==null,"replacement does not inherit old volume body permissions");
        var newMount=Path.Combine(run,"scope-new-mount"); Directory.CreateDirectory(newMount);
        store.RegisterVolumes([replacement,volume with {Path=newMount}]);
        var restored=store.Search("note.txt").Files.Single(f=>f.VolumeId==volume.Identity);
        check(!restored.IsOffline && restored.Path==Path.Combine(newMount,"Documents","note.txt") && store.Roots().Single(r=>r.VolumeId==volume.Identity).Id==root.Id,"same volume on a new mount resumes its original identity and cached entries");
        check(store.DirectoryRules.Single().Path==Path.Combine(newMount,"Raw_data"),"data boundary follows its volume to the new mount");
        store.SetRootEnabled(second.Id,false); store.RegisterVolumes([replacement,volume with {Path=newMount}]);
        check(!store.Roots().Single(r=>r.Id==second.Id).Enabled,"explicitly excluded data disk stays excluded after rediscovery");

        var autoPath=Path.Combine(run,"auto-disk"); var autoRaw=Path.Combine(autoPath,"Raw_data");
        var autoImages=Path.Combine(autoRaw,"cohort","1234","series"); Directory.CreateDirectory(autoImages);
        File.WriteAllText(Path.Combine(autoImages,"a.nii.gz"),"fixture");
        var autoStore=new IndexStore(Path.Combine(run,"auto-db","index.db")); var autoRoot=autoStore.AddRoot(autoPath);
        autoStore.SetNamePolicy([autoPath],IndexStore.DocumentExtensions,true);
        autoStore.SetAutoDataDetection(true); // Simulate a preference persisted by an older version.
        new IndexScanner(autoStore).Scan(autoRoot,autoPath,CancellationToken.None);
        check(autoStore.DirectoryRules.Count==0 && autoStore.Search("1234").Files.Count==1,"directory names and imaging extensions never generate unsolicited rules");
        var readable=Path.Combine(autoRaw,"cohort","notes","report.pdf"); Directory.CreateDirectory(Path.GetDirectoryName(readable)!); File.WriteAllText(readable,"fixture");
        autoStore.SetDirectoryRule(autoRaw,-1); new IndexScanner(autoStore).Scan(autoRoot,autoPath,CancellationToken.None);
        check(autoStore.Search("report.pdf").Files.Count==1 && autoStore.DirectoryRules.Single() is {Depth:-1,Automatic:false},"manual recursive override restores deep documents and prevents automatic reclassification");
        autoStore.SetDirectoryRule(Path.GetDirectoryName(readable)!,-1); autoStore.SetDirectoryRule(autoRaw,0);
        new IndexScanner(autoStore).Scan(autoRoot,autoPath,CancellationToken.None);
        check(autoStore.Search("report.pdf").Files.Count==1 && autoStore.Search("1234").Files.Count==0,"explicit document subtree remains reachable inside a pruned data tree");
        var watched=Path.Combine(autoPath,"watch.txt");
        await using(var coordinator=new IndexCoordinator(autoStore))
        {
            await coordinator.RefreshAsync(); File.WriteAllText(watched,"fixture");
            await until(()=>autoStore.Search("watch.txt").Files.Count==1,"watcher includes newly created document");
            var binary=Path.ChangeExtension(watched,"exe"); File.Move(watched,binary);
            await until(()=>autoStore.Search("watch.txt").Files.Count==0,"watcher removes document renamed to excluded file type");
            check(autoStore.Search("watch.exe").Files.Count==0,"excluded renamed binary does not reenter name index");
        }

        var presetStore=new IndexStore(Path.Combine(run,"preset-db","index.db"));
        presetStore.InitializeDocumentDefaults([volume with {Label="ExampleFixed"},replacement with {Path=autoPath,Label="ExamplePortable"}],[docs]);
        check(presetStore.AutoFixed && presetStore.NameScopes().Any(s=>s.Path==disk) && !presetStore.NameScopes().Any(s=>s.Path==autoPath) &&
            presetStore.DirectoryRules.Count==0, "new installation uses generic data-drive defaults and no volume-label presets");
        presetStore.SetNamePolicy([docs],".pdf",true);
        presetStore.InitializeDocumentDefaults([volume],[]);
        check(presetStore.NameScopes().Count==1 && presetStore.NameExtensions==".pdf","initial defaults are applied once and preserve later adjustments");

        var nativeStore=new IndexStore(Path.Combine(run,"policy-native-db","index.db")); var nativeRoot=nativeStore.AddRoot(disk);
        nativeStore.SetNamePolicy([docs,raw],IndexStore.DocumentExtensions,true); nativeStore.SetDirectoryRule(raw,1);
        var cachePath=Path.Combine(run,"policy-native.sqlite"); var id=FileIds.FromUInt64(1); var window=new JournalWindow(1,0,10,0);
        using(var cache=new DiskSnapshot(cachePath,new(disk,"native-policy-volume","NTFS",id),window))
        {
            cache.SaveBatch(new(10,[new(FileIds.FromUInt64(2),id,"Documents",0x10,1),new(FileIds.FromUInt64(3),FileIds.FromUInt64(2),"a.pdf",0,2),
                new(FileIds.FromUInt64(4),FileIds.FromUInt64(2),"helper.exe",0,3),new(FileIds.FromUInt64(5),id,"Raw_data",0x10,4),
                new(FileIds.FromUInt64(6),FileIds.FromUInt64(5),"cohort",0x10,5),new(FileIds.FromUInt64(7),FileIds.FromUInt64(6),"1234",0x10,6)],true));
            cache.RebuildPaths(); cache.ApplyEvents([],cache.Checkpoint,true);
        }
        using(var session=new NativeIndexSession(cachePath,new(cachePath))) nativeStore.ImportNative(nativeRoot,session,CancellationToken.None);
        check(nativeStore.Search("a.pdf").Files.Count==1 && nativeStore.Search("helper.exe").Files.Count==0 && nativeStore.Search("cohort").Files.Count==1 && nativeStore.Search("1234").Files.Count==0,"native import uses the same file type and directory depth rules");

        // Simulate the previous schema using only this disposable fixture database.
        var migrationDb=Path.Combine(run,"policy-migration","index.db"); _=new IndexStore(migrationDb);
        using(var sql=new SqliteConnection(new SqliteConnectionStringBuilder{DataSource=migrationDb}.ToString()))
        {
            sql.Open(); using var c=sql.CreateCommand(); c.CommandText="""
                DROP TABLE name_scopes; DROP TABLE directory_rules;
                ALTER TABLE catalog_settings DROP COLUMN name_scoped; ALTER TABLE catalog_settings DROP COLUMN name_extensions;
                ALTER TABLE catalog_settings DROP COLUMN prune_tools; ALTER TABLE catalog_settings DROP COLUMN document_preset;
                ALTER TABLE catalog_settings DROP COLUMN auto_data; ALTER TABLE roots DROP COLUMN online; ALTER TABLE roots DROP COLUMN last_path;
                PRAGMA user_version=8;
                """; c.ExecuteNonQuery();
        }
        var migrated=new IndexStore(migrationDb);
        check(!migrated.NameScoped && migrated.DirectoryRules.Count==0 && migrated.ContentScopes().Count==0,"v8 migration creates scope and lifecycle schema without granting body permissions");

        var monitorStore=new IndexStore(Path.Combine(run,"monitor-db","index.db")); monitorStore.SetNamesPaused(true);
        VolumeInfo[] devices=[volume];
        await using(var coordinator=new IndexCoordinator(monitorStore,discoverVolumes:()=>Volatile.Read(ref devices)))
        {
            await until(()=>monitorStore.Roots().Any(r=>r.VolumeId==volume.Identity && r.Online),"program monitor discovers data disk while indexing is paused");
            Volatile.Write(ref devices,[]);
            await until(()=>monitorStore.Roots().Single().Online==false,"program monitor marks unplugged volume offline without user refresh");
            Volatile.Write(ref devices,[volume with {Path=newMount}]);
            await until(()=>monitorStore.Roots().Single() is {Online:true} r && r.Path==newMount,"program monitor restores replugged disk on changed mount");
        }
    }
}
