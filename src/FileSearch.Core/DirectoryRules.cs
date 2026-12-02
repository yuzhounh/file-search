namespace FileSearch.Core;

public sealed record DirectoryRule(string Path, string VolumeId, int Depth, bool Automatic)
{
    public string Key { get; } = FilePaths.Key(Path);
    public string Prefix { get; } = FilePaths.Prefix(FilePaths.Key(Path));
    public string Mode => Depth < 0 ? "普通文档（递归）" : Depth == 0 ? "仅此入口" : $"入口及下 {Depth} 层目录";
    public string Source => Automatic ? "自动识别" : "手动设置";
}

public sealed partial class IndexStore
{
    private DirectoryRule[] directoryRules = [];
    public IReadOnlyList<DirectoryRule> DirectoryRules => Volatile.Read(ref directoryRules);

    private void ReloadDirectoryRules()
    {
        using var db = Open(); using var c = db.CreateCommand();
        c.CommandText = "SELECT path,volume_id,depth,automatic FROM directory_rules ORDER BY length(path_key) DESC";
        using var r = c.ExecuteReader(); var rules = new List<DirectoryRule>();
        while (r.Read()) rules.Add(new(r.GetString(0), r.GetString(1), r.GetInt32(2), r.GetBoolean(3)));
        Volatile.Write(ref directoryRules, rules.ToArray());
    }

    private DirectoryRule? RuleFor(string path)
    {
        var key=FilePaths.Key(path);
        return Volatile.Read(ref directoryRules).FirstOrDefault(r=>key==r.Key || key.StartsWith(r.Prefix,StringComparison.Ordinal));
    }
    private static int RelativeDepth(string path, string parent) => FilePaths.Key(path) == FilePaths.Key(parent) ? 0 :
        Path.GetRelativePath(parent, path).Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries).Length;

    private bool RuleAllows(string path, bool isDirectory)
    {
        var rule = RuleFor(path);
        if (rule == null || rule.Depth < 0) return true;
        var depth = RelativeDepth(path, rule.Path);
        return depth <= rule.Depth;
    }

    public bool CanDescend(string path)
    {
        if(NameIndexPolicy.Unified)return BodyOnly?UnifiedCanDescend(path):CanTraverse(path);
        if (!CanTraverse(path)) return false;
        var rule = RuleFor(path);
        return rule == null || rule.Depth < 0 || RelativeDepth(path, rule.Path) < rule.Depth;
    }

    public void SetDirectoryRule(string path, int depth, bool automatic = false)
    {
        if (depth is < -1 or > 8) throw new ArgumentException("保留层数须为 0–8；-1 表示普通文档递归索引。");
        path = FilePaths.Normalize(path);
        var root = Roots().FirstOrDefault(r => FilePaths.Within(path, r.Path)) ?? throw new ArgumentException("请先纳入该目录所在磁盘。");
        Execute("""
            INSERT INTO directory_rules(path,path_key,volume_id,depth,automatic) VALUES($path,$key,$volume,$depth,$auto)
            ON CONFLICT(path_key) DO UPDATE SET depth=excluded.depth,automatic=excluded.automatic;
            """, ("$path",path),("$key",FilePaths.Key(path)),("$volume",root.VolumeId),("$depth",depth),("$auto",automatic ? 1 : 0));
        ReloadDirectoryRules();
        if(automatic && NameIndexPolicy.Unified)NameIndexPolicy=new(MergeAutomaticIndexRules(NameIndexPolicy.Rules),true);
        Execute("UPDATE catalog_settings SET revision=revision+1 WHERE id=1");
        if (!deferNameMaintenance && !automatic)
            Execute("DELETE FROM files WHERE (path_key=$key OR substr(path_key,1,length($prefix))=$prefix) AND NOT entry_allowed(path,is_directory)",
                ("$key",FilePaths.Key(path)),("$prefix",FilePaths.Prefix(FilePaths.Key(path))));
    }

    public void RemoveDirectoryRule(string path)
    {
        Execute("DELETE FROM directory_rules WHERE path_key=$key", ("$key", FilePaths.Key(path)));
        ReloadDirectoryRules(); Execute("UPDATE catalog_settings SET revision=revision+1 WHERE id=1");
    }

}
