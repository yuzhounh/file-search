using System.Text.Json;
using System.Text.RegularExpressions;
using FileSearch.Core;

internal static class NameIndexRulesSmoke
{
    public static void Run(string run, Action<bool,string> check)
    {
        var denyDcm = NameIndexRule.Create(false,"",".dcm",true);
        var restore = NameIndexRule.Create(true,@"D:\Research\Keep",".dcm",true);
        var excludeAgain = NameIndexRule.Create(false,@"D:\Research\Keep\Private",".dcm",true);
        var path = @"D:\Research\Keep\person\image.DCM";
        void Verify(NameIndexRule[] rules, string candidate, bool folder, bool denied, string label)
        {
            var policy = new NameIndexPolicy(rules);
            check(policy.Decide(candidate,folder) == !denied,label+" (File Search)");
            var pattern = policy.DeniedPattern(folder);
            check((pattern.Length>0 && Regex.IsMatch(candidate,pattern,RegexOptions.IgnoreCase))==denied,label+" (Everything configuration)");
        }
        Verify([denyDcm,restore],path,false,false,"later scoped include overrides global extension exclusion");
        Verify([denyDcm,restore],@"E:\Research\image.dcm",false,true,"other disks remain excluded");
        Verify([denyDcm,restore,excludeAgain],@"D:\Research\Keep\Private\image.dcm",false,true,"later child exclusion overrides earlier include");
        Verify([denyDcm,restore,excludeAgain],path,false,false,"child exclusion preserves sibling restore");
        Verify([restore,denyDcm],path,false,true,"later global exclusion supersedes scoped whitelist");
        var parent = NameIndexRule.Create(false,@"D:\Research","",false);
        var child = NameIndexRule.Create(true,@"D:\Research\Keep","",true);
        Verify([parent,child],path,false,false,"restore files under excluded parent");
        Verify([parent,child],@"D:\Research\Other\image.jpg",false,true,"unrestored sibling remains excluded");
        var folders = new NameIndexPolicy([parent,child]).DeniedPattern(true);
        check(!Regex.IsMatch(@"D:\Research",folders,RegexOptions.IgnoreCase) &&
            !Regex.IsMatch(@"D:\Research\Keep\person",folders,RegexOptions.IgnoreCase) &&
            Regex.IsMatch(@"D:\Research\Other",folders,RegexOptions.IgnoreCase),"ancestors and restored subtree remain traversable");
        check(new NameIndexPolicy([parent]).Decide(@"D:\Research2\image.jpg",false)==null,"directory matching respects path boundaries");
        var noExtension=NameIndexRule.Create(false,"","",true,true);
        Verify([noExtension],@"D:\folder.with.dots\LICENSE",false,true,"extensionless rule examines leaf name");
        check(new NameIndexPolicy([noExtension]).Decide(@"D:\folder.with.dots\image.jpg",false)==null,"extensionless exclusion preserves files with suffixes");
        check(new NameIndexPolicy([noExtension]).Decide(@"D:\Folder",true)==null,"extensionless exclusion preserves directories");
        var ini="[Everything]\r\nrun_in_background=1\r\nshow_tray_icon=0\r\nindex_size=1\r\nexclude_list_enabled=1\r\n"+
            "include_only_files=\r\nexclude_files=*.dcm;*.mat;regex:^[^.]*$;regex:^D:\\\\Fixtures\\\\Example Photos\\\\\r\nexclude_folders=\r\n[Other]\r\nexclude_files=unrelated\r\n";
        var imported=EverythingRuleFile.Import(ini);
        check(imported.Length==4 && imported.Any(x=>x.Extensions==".dcm") && imported.Any(x=>x.NoExtension),"existing type and extensionless exclusions are imported");
        check(imported.Any(x=>x.Directory==@"D:\Fixtures\Example Photos" && x.FilesOnly),"Photos file-only rule is imported as an editable directory rule");
        var importedPolicy=new NameIndexPolicy(imported);
        check(importedPolicy.Decide(@"D:\Fixtures\Example Photos\photo.jpg",false)==false &&
            importedPolicy.Decide(@"D:\Fixtures\Example Photos\Album",true)==null,"Photos exclusion preserves directory entries");
        var rendered=EverythingRuleFile.Render(ini,imported.Append(restore));
        check(rendered.Contains("show_tray_icon=0\r\nindex_size=1") && rendered.EndsWith("[Other]\r\nexclude_files=unrelated\r\n"),"save preserves unrelated settings and sections");
        var values=EverythingRuleFile.Values(rendered);
        var nativeFilters = values["exclude_files"].Split(';').Select(term => new Regex(term[6..], RegexOptions.IgnoreCase)).ToArray();
        check(nativeFilters.Any(filter => filter.IsMatch(@"C:\file.dcm")) && !nativeFilters.Any(filter => filter.IsMatch(path)),
            "separate INI filters implement restore exceptions");
        var comma=NameIndexRule.Create(false,@"D:\Test, Folder","",false);
        var commaIni=EverythingRuleFile.Render(ini,[comma]);
        var roundTrip=EverythingRuleFile.Import(commaIni);
        check(EverythingRuleFile.Values(commaIni)["exclude_folders"].StartsWith('"') && roundTrip.Any(x=>x.Origin=="native:folder"),"comma-containing folder regex uses Everything INI quoting");
        var wildcard=EverythingRuleFile.Import(ini.Replace("*.dcm;*.mat;regex:^[^.]*$;regex:^D:\\\\Fixtures\\\\Example Photos\\\\","*.cache"));
        check(new NameIndexPolicy(wildcard).Decide(@"D:\a.cache",false)==false,"imported wildcard exclusions remain effective");
        var only=EverythingRuleFile.Import(ini.Replace("include_only_files=\r\n","include_only_files=*.pdf\r\n"));
        check(new NameIndexPolicy(only).Decide(@"D:\file.txt",false)==false,"existing include-only restriction is retained");
        Directory.CreateDirectory(run);
        var state=Path.Combine(run,"Everything Rules.json");
        var saved=new EverythingRuleSnapshot(EverythingRuleFile.Signature(rendered),imported.Append(restore).ToArray());
        EverythingRuleFile.WriteAtomic(state,JsonSerializer.Serialize(saved));
        check(EverythingRuleFile.Load(rendered,state).Rules.Last().Include,"structured include and operation order survive reopening");
        var external=rendered.Replace("exclude_files="+values["exclude_files"],"exclude_files=*.tmp");
        check(EverythingRuleFile.Load(external,state).Rules.Any(x=>x.Extensions==".tmp"),"external Everything changes are re-imported instead of overwritten");
        var store=new IndexStore(Path.Combine(run,"db","content.db"),bodyOnly:true);
        var fixture=Path.Combine(run,"files"); Directory.CreateDirectory(fixture); store.AddRoot(fixture);
        store.SetNamePolicy([fixture],".txt",false); store.SetExclusions([fixture]);
        store.NameIndexPolicy=new([NameIndexRule.Create(true,fixture,".dcm",true)]);
        check(store.IsNameEntryAllowed(Path.Combine(fixture,"file.dcm"),false) && !store.IsEntryAllowed(Path.Combine(fixture,"file.dcm"),false),
            "explicit name whitelist overrides legacy filters without enabling body access");
        check(!store.IsNameEntryAllowed(Path.Combine(store.DataDirectory,"file.dcm"),false),"program data directory remains protected");
        UnifiedIndexRulesSmoke.Run(Path.Combine(run,"Unified Rules"),check);
    }
}
