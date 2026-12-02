using System.Text.RegularExpressions;
using FileSearch.Core;
using FileSearch.Contracts;

internal static class UnifiedIndexRulesSmoke
{
    public static void Run(string run,Action<bool,string> check)
    {
        var root=Path.Combine(run,"Files");Directory.CreateDirectory(root);
        var block=NameIndexRule.CreateUnified(false,"directory",root,"both","",false,null,"keep");
        foreach(int? depth in new int?[]{0,1,2,3,6,null})
        {
            var include=NameIndexRule.CreateUnified(true,"directory",root,"both","",false,depth,"keep");
            var policy=new NameIndexPolicy([block,include],true);
            var deniedFiles=policy.DeniedPattern(false);var deniedFolders=policy.DeniedPattern(true);
            for(var level=0;level<=7;level++)
            {
                var folder=Enumerable.Range(1,level).Aggregate(root,(p,n)=>Path.Combine(p,"Level"+n));
                var expected=depth==null||level<=depth;
                check(policy.Decide(folder,true)==expected,$"depth {depth?.ToString()??"all"} folder boundary {level}");
                check((deniedFolders.Length>0&&Regex.IsMatch(folder,deniedFolders,RegexOptions.IgnoreCase))==!expected,"compiled directory boundary agrees");
                if(level==0)continue;
                var file=Path.Combine(Path.GetDirectoryName(folder)!,"file.txt");
                check(policy.Decide(file,false)==expected,"file depth uses the same path level as directories");
                check((deniedFiles.Length>0&&Regex.IsMatch(file,deniedFiles,RegexOptions.IgnoreCase))==!expected,"compiled file boundary agrees");
            }
        }
        var kept = NameIndexRule.LimitDirectory(root, 1);
        var fileBlock = NameIndexRule.Create(false, "", ".dcm", true);
        var levelPolicy = new NameIndexPolicy([fileBlock, kept], true);
        check(levelPolicy.Decide(Path.Combine(root, "new.dcm"), false) == false &&
            levelPolicy.Decide(Path.Combine(root, "new.txt"), false) == null &&
            levelPolicy.Decide(Path.Combine(root, "new", "deeper"), true) == false &&
            levelPolicy.Decide(root + "-sibling", true) == null, "directory limit only restricts deeper future entries and respects sibling boundaries");
        var one=Path.Combine(root,"one.txt");var child=Path.Combine(root,"Child");var nested=Path.Combine(child,"two.txt");
        Directory.CreateDirectory(child);File.WriteAllText(one,"one");File.WriteAllText(nested,"two");
        var exact=NameIndexRule.CreateUnified(true,"file",one,"files","",false,null,"names");
        var selected=new NameIndexPolicy([block,exact],true);
        check(selected.Decide(one,false)==true&&selected.Decide(one+".bak",false)==false,"exact-file inclusion does not include prefixes or siblings");
        check(selected.Decide(nested,false)==false,"exact-file inclusion leaves other files excluded");
        var global=NameIndexRule.CreateUnified(true,"all","","files",".txt",false,null,"keep");
        check(new NameIndexPolicy([block,global],true).DeniedPattern(true)=="","global file restoration leaves ancestor folders traversable");
        var folderOnly=NameIndexRule.CreateUnified(false,"directory",child,"folders","",false,null,"keep");
        check(new NameIndexPolicy([folderOnly],true).DeniedPattern(true)==""&&new NameIndexPolicy([folderOnly],true).Decide(nested,false)==null,
            "directory-entry exclusion preserves descendant files in the physical index");

        var store=new IndexStore(Path.Combine(run,"Data","content.db"),bodyOnly:true);var searchRoot=store.AddRoot(root);
        store.SetNamePolicy([root],".txt",false);store.SetContentScope(root,true,"utf-8",".txt");
        new IndexScanner(store).Scan(searchRoot,root,default);
        var job=store.TakeContentJob()??throw new Exception("Missing legacy content job");
        check(store.CompleteContentJob(job,new("ready","legacy-content",SourceSize:job.Size,SourceModified:job.Modified)),"legacy content fixture is ready");
        var legacyScope=store.ContentScopes().Single();
        var imported=store.ImportLegacyIndexRules([NameIndexRule.Create(false,"",".dcm",true)]);
        store.ActivateUnifiedRules(imported);
        check(store.Search("legacy-content",includeContent:true).Files.Count==1,"migration preserves extracted content and its existing scope");
        check(store.NameIndexPolicy.Rules.Any(r=>r.BackingScopeId==legacyScope.Id&&r.Content=="body"&&!r.NameEffect),"legacy content authorization remains independent of name membership");
        store.ActivateUnifiedRules(store.NameIndexPolicy.Rules.Select(r=>r.BackingScopeId==legacyScope.Id?r with{RebuildContent=true}:r).ToArray(),true);
        check(store.ContentStatistics().Ready==0&&store.ContentStatistics().Pending>0,"explicit rebuild requeues only authorized cached content");
        check(store.NameIndexPolicy.Rules.All(r=>!r.RebuildContent),"content rebuild requests are consumed rather than repeated on reopening");
        var shallow=NameIndexRule.CreateUnified(true,"directory",root,"files",".txt",false,1,"body","utf-8",".txt");
        store.ActivateUnifiedRules(store.BindContentVolumes([shallow]),true);
        new IndexScanner(store).Scan(searchRoot,root,default);
        check(store.IsBodyFileAllowed(one)&&!store.IsBodyFileAllowed(nested),"bounded content rule accepts direct files and rejects deeper files");
        check(store.CanDescend(root)&&!store.CanDescend(child),"bounded content scanning stops before entering deeper directories");
        var queue=new List<ContentJob>();
        while(store.TakeContentJob() is {} work)queue.Add(work);
        check(queue.Count==1&&queue[0].Path==one,"only the authorized shallow file enters the content extraction queue");
        var names=NameIndexRule.CreateUnified(true,"directory",root,"files",".txt",false,null,"names");
        var bodyChild=NameIndexRule.CreateUnified(true,"directory",child,"files",".txt",false,null,"body","utf-8",".txt");
        store.ActivateUnifiedRules(store.BindContentVolumes([names,bodyChild]),true);
        check(!store.IsBodyFileAllowed(one)&&store.IsBodyFileAllowed(nested),"later child content authorization overrides a parent names-only rule");
        var membershipOnly=NameIndexRule.CreateUnified(true,"file",nested,"files","",false,null,"keep");
        store.ActivateUnifiedRules(store.BindContentVolumes([names,bodyChild,membershipOnly]),true);
        check(store.IsBodyFileAllowed(nested),"name-only membership operation keeps previously authorized content settings");
        store.ActivateUnifiedRules(store.BindContentVolumes([names,bodyChild,membershipOnly.NewOperation(false)]),true);
        check(!store.IsBodyFileAllowed(nested)&&store.TakeContentJob()==null,"exclusion stops content jobs even when an older content rule is enabled");
        check(!store.CompleteContentJob(queue[0],new("ready","late")),"a stale extraction cannot commit after its permission changes");

        var volumes=new IndexStore(Path.Combine(run,"Volumes","content.db"),bodyOnly:true);
        var mount=Path.Combine(run,"Mount");Directory.CreateDirectory(mount);
        volumes.SetAutoFixed(true);volumes.SetAutoRemovable(false);
        volumes.RegisterVolumes([new(mount,"volume-one","Fixture",true,true)]);
        var permit=NameIndexRule.CreateUnified(true,"directory",mount,"files",".txt",false,null,"body","auto",".txt");
        var authorized=volumes.BindContentVolumes([permit]);volumes.ActivateUnifiedRules(authorized,true);
        check(volumes.IsBodyFileAllowed(Path.Combine(mount,"sample.txt")),"content authorization binds to the present volume identity");
        volumes.RegisterVolumes([new(mount,"volume-two","Replacement",true,true)]);
        check(!volumes.IsBodyFileAllowed(Path.Combine(mount,"sample.txt")),"a replacement disk never inherits another disk's content permission");
        var usb=Path.Combine(run,"USB");Directory.CreateDirectory(usb);
        volumes.RegisterVolumes([new(mount,"volume-two","Replacement",true,true),new(usb,"usb-one","USB",false,true)]);
        check(!volumes.Roots().Single(r=>r.VolumeId=="usb-one").Enabled,"new removable disks remain excluded while their option is off");
        volumes.SetAutoRemovable(true);
        var usb2=Path.Combine(run,"USB Two");Directory.CreateDirectory(usb2);
        volumes.RegisterVolumes([new(mount,"volume-two","Replacement",true,true),new(usb,"usb-one","USB",false,true),new(usb2,"usb-two","USB 2",false,true)]);
        check(volumes.Roots().Single(r=>r.VolumeId=="usb-two").Enabled&&!volumes.IsBodyFileAllowed(Path.Combine(usb2,"sample.txt")),
            "new removable-disk inclusion enables names without enabling content");
        var legacyDepth=new IndexStore(Path.Combine(run,"Legacy Depth","content.db"),bodyOnly:true);
        legacyDepth.AddRoot(root);legacyDepth.SetNamePolicy([root],".txt",false);legacyDepth.SetDirectoryRule(root,1);
        var samples=new[]{(root,true),(child,true),(Path.Combine(child,"Deep"),true),(one,false),(nested,false)};
        var before=samples.Select(x=>legacyDepth.IsEntryAllowed(x.Item1,x.Item2)).ToArray();
        legacyDepth.ActivateUnifiedRules(legacyDepth.ImportLegacyIndexRules([]));
        check(samples.Select(x=>legacyDepth.IsEntryAllowed(x.Item1,x.Item2)).SequenceEqual(before),"legacy scientific directory depth preserves both directory and file boundaries");
        legacyDepth.SetDirectoryRule(child,0,true);
        check(legacyDepth.NameIndexPolicy.Rules.Any(r=>r.Directory==child&&r.Origin.StartsWith("legacy:auto")),"previously recorded automatic depth rules retain their unified representation");
        var manual=NameIndexRule.CreateUnified(true,"directory",child,"both","",false,null,"keep");
        legacyDepth.ActivateUnifiedRules(legacyDepth.NameIndexPolicy.Rules.Append(manual).ToArray());
        legacyDepth.SetDirectoryRule(child,0,true);
        check(legacyDepth.IsNameEntryAllowed(nested,false),"later manual directory inclusion stays above automatic depth rules");
        var retained=legacyDepth.NameIndexPolicy.Rules.Where(r=>!r.Origin.StartsWith("legacy:auto")).ToArray();
        legacyDepth.ReconcileAutomaticIndexRules(retained);
        check(!legacyDepth.DirectoryRules.Any(r=>r.Automatic&&r.Path==child),"removing an automatic rule does not silently resurrect it on reload");
    }
}
