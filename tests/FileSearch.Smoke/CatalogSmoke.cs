using FileSearch.Contracts;
using FileSearch.Core;
using FileSearch.Extractor;

internal static class CatalogSmoke
{
    public static async Task RunAsync(string run, Action<bool,string> check)
    {
        var disk = Path.Combine(run,"disk");
        var docs = Path.Combine(disk,"docs");
        var privateFolder = Path.Combine(docs,"private");
        var data = Path.Combine(disk,"data");
        var database = Path.Combine(disk,"database");
        foreach (var directory in new[] { docs,privateFolder,data,database }) Directory.CreateDirectory(directory);
        await File.WriteAllTextAsync(Path.Combine(docs,"a.txt"),"needle sharedbody");
        await File.WriteAllTextAsync(Path.Combine(docs,"needle-name.txt"),"needle sharedbody");
        await File.WriteAllTextAsync(Path.Combine(privateFolder,"private.txt"),"needle privatebody");
        await File.WriteAllTextAsync(Path.Combine(data,"excluded.txt"),"must not index");
        await File.WriteAllTextAsync(Path.Combine(database,"retained.txt"),"database is not data");
        var store = new IndexStore(Path.Combine(run,"catalog-db","index.db"));
        var old = store.AddRoot(docs);
        new IndexScanner(store).Scan(old,docs,CancellationToken.None);
        store.ConfigureContent(old.Id,true,"auto",ContentPolicy.DefaultTextExtensions);
        Drain(store);
        var volume = new VolumeInfo(disk,"fake-fixed-volume","Test disk",true,true);
        store.RegisterVolumes([volume]);
        var root = store.Roots().Single();
        check(root.Path == disk && root.Enabled && root.Kind == "fixed", "fixed volumes default on and absorb nested metadata roots");
        check(store.Search("sharedbody",includeContent:true).Files.Count == 2, "promoting metadata root preserves explicitly enabled body scope");
        check(store.ContentScopes().Single().Path == docs && store.ContentScopes().Single().VolumeId == volume.Identity, "body remains manually scoped and bound to volume identity");
        store.SetExclusions([data]);
        new IndexScanner(store).Scan(root,disk,CancellationToken.None);
        check(store.Search("excluded").Files.Count == 0 && store.Search("retained").Files.Count == 1, "excluded directories are pruned with correct path boundary");
        check(store.Search("docs").Files.Single().IsDirectory && store.Search("docs").Files.Single().DisplaySize == "", "folders are searchable without fake file sizes");
        check(store.Search("",limit:500).Files.Count > 0, "empty search lists indexed entries");
        check(store.Search("retained",scopePath:docs).Files.Count == 0 && store.Search("a.txt",scopePath:docs).Files.Count == 1, "query scope filters arbitrary indexed subdirectories");
        store.SaveSearchBookmark(docs); store.SaveSearchBookmark(docs);
        check(new IndexStore(Path.Combine(run,"catalog-db","index.db")).SearchBookmarks().SequenceEqual(new[] {docs}), "common query scopes persist without duplicate bookmarks");
        store.ClearSearchBookmarks(); check(store.SearchBookmarks().Count==0 && store.Search("a.txt").Files.Count==1, "clearing bookmarks leaves indexed entries untouched");
        store.SetContentScope(privateFolder,false,"auto",ContentPolicy.DefaultTextExtensions);
        check(store.Search("privatebody",includeContent:true).Files.Count == 0 && store.Search("private.txt").Files.Count == 1, "body exclusion leaves filename searchable");
        var childRule = store.ContentScopes().Single(s=>s.Path==privateFolder);
        store.RemoveContentScope(childRule.Id); Drain(store);
        check(store.Search("privatebody",includeContent:true).Files.Count == 1, "removing child rule restores parent body policy");

        var merged = Collect(store,"needle",true,1);
        check(merged.Count == 3 && merged.Select(f=>f.Path).Distinct().Count()==3 && merged.Select(f=>f.Name).SequenceEqual(merged.Select(f=>f.Name).Order(StringComparer.OrdinalIgnoreCase)), "name and body pagination has global order without missing or duplicate rows");
        var entries = Enumerable.Range(0,703).Select(i=>new FileEntry(Path.Combine(disk,$"entry-{i:0000}.txt"),$"entry-{i:0000}.txt",i,DateTime.UtcNow.Ticks)).ToArray();
        store.Upsert(root.Id,entries,"synthetic-metadata");
        var all = Collect(store,"entry-",false,100);
        check(all.Count==703 && all.Select(f=>f.Path).Distinct().Count()==703, "keyset pagination crosses original 500-result ceiling");
        check(all.Select(f=>f.Name).SequenceEqual(all.Select(f=>f.Name).Order(StringComparer.OrdinalIgnoreCase)), "paged results retain global name order");

        var removablePath = Path.Combine(run,"portable"); Directory.CreateDirectory(removablePath);
        var removable = new VolumeInfo(removablePath,"fake-removable","Portable",false,true);
        store.RegisterVolumes([volume,removable]);
        check(!store.Roots().Single(r=>r.Path==removablePath).Enabled, "new removable data volumes default to excluded");
        store.SetAutoRemovable(true);
        var optedIn = Path.Combine(run, "portable-enabled"); Directory.CreateDirectory(optedIn);
        store.RegisterVolumes([volume, removable, removable with { Path=optedIn, Identity="opted-in-removable" }]);
        check(store.Roots().Single(r=>r.Path==optedIn).Enabled && !store.Roots().Single(r=>r.Path==removablePath).Enabled,
            "opting in includes new removable volumes and preserves earlier choices");
        store.SetRootEnabled(root.Id,false);
        store.RegisterVolumes([volume,removable]);
        check(!store.Roots().Single(r=>r.Path==disk).Enabled && store.Search("entry-").Files.Count==0, "excluded volume remains excluded across discovery");
        store.SetRootEnabled(root.Id,true);
        new IndexScanner(store).Scan(store.Roots().Single(r=>r.Id==root.Id),disk,CancellationToken.None);
        Drain(store);
        check(store.Search("sharedbody",includeContent:true).Files.Count==2, "reenabled volume retains explicit body rules");
        store.SetAutoFixed(false);
        var extraDisk = Path.Combine(run,"new-fixed"); Directory.CreateDirectory(extraDisk);
        store.RegisterVolumes([new(extraDisk,"new-fixed-volume","New fixed",true,true)]);
        check(!store.Roots().Single(r=>r.Path==extraDisk).Enabled, "automatic fixed-volume inclusion is configurable");

        var oldRuleCount = store.ContentScopes().Count;
        store.RegisterVolumes([volume with { Identity="replacement-volume" }]);
        check(!store.Roots().Single(r=>r.Id==root.Id).Online && store.ContentScopes().Count==oldRuleCount, "different device on same mount retains the original volume offline and preserves its manual rules");
        var replacementRoot=store.Roots().Single(r=>r.VolumeId=="replacement-volume");
        store.SetRootEnabled(replacementRoot.Id,true);
        new IndexScanner(store).Scan(replacementRoot,disk,CancellationToken.None);
        check(store.TakeContentJob()==null && store.Search("sharedbody",replacementRoot.Id,includeContent:true).Files.Count==0, "old body permissions do not transfer to a replacement volume");

        var moveStore = new IndexStore(Path.Combine(run,"move-db","index.db"));
        var original = Path.Combine(run,"mount-old"); var moved = Path.Combine(run,"mount-new");
        Directory.CreateDirectory(Path.Combine(original,"docs"));
        await File.WriteAllTextAsync(Path.Combine(original,"docs","move.txt"),"body content");
        var mount = new VolumeInfo(original,"same-physical-volume","Move",true,true);
        moveStore.RegisterVolumes([mount]);
        var sourceRoot = moveStore.Roots().Single();
        new IndexScanner(moveStore).Scan(sourceRoot,original,CancellationToken.None);
        moveStore.SetContentScope(Path.Combine(original,"docs"),true,"auto",ContentPolicy.DefaultTextExtensions);
        Drain(moveStore);
        Directory.Move(original,moved);
        moveStore.RegisterVolumes([mount with { Path=moved }]);
        Drain(moveStore);
        check(moveStore.Search("move.txt").Files.Single().Path==Path.Combine(moved,"docs","move.txt") && moveStore.Search("body content",includeContent:true).Files.Count==1, "same-volume mount change rebases metadata and body scope");
        Directory.Delete(Path.Combine(moved,"docs"),recursive:true);
        new IndexScanner(moveStore).Scan(moveStore.Roots().Single(),moved,CancellationToken.None);
        check(moveStore.Search("move").Files.Count==0 && moveStore.Search("body content",includeContent:true).Files.Count==0, "completed parent scan removes deleted subtree and content");
    }

    private static List<FileEntry> Collect(IndexStore store,string query,bool content,int size)
    {
        var result = new List<FileEntry>(); SearchCursor? cursor = null;
        for(var page=0;page<100;page++)
        {
            var current=store.Search(query,limit:size,includeContent:content,cursor:cursor);
            result.AddRange(current.Files); if(!current.HasMore)return result;
            cursor=current.Next ?? throw new InvalidOperationException("missing cursor");
        }
        throw new InvalidOperationException("pagination did not terminate");
    }
    private static void Drain(IndexStore store)
    {
        for(var i=0;i<1000;i++)
        {
            var job=store.TakeContentJob(); if(job==null)return;
            var result=DocumentExtractor.Extract(new(job.RequestId,job.Path,job.RootPath,job.TextExtensions,job.EncodingName));
            if(!store.CompleteContentJob(job,result)) throw new InvalidOperationException("test job did not commit");
        }
        throw new InvalidOperationException("body queue did not drain");
    }
}
