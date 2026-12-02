using Microsoft.Data.Sqlite;

namespace FileSearch.Core;

public sealed record NameScope(string Path, string VolumeId);

public sealed partial class IndexStore
{
    public const string DocumentExtensions = ".pdf .doc .docx .docm .dot .dotx .rtf .xls .xlsx .xlsm .ppt .pptx .pptm .odt .ods .odp .epub .txt .md .markdown .rst .tex .bib .csv .tsv .html .htm";
    private sealed record NamePolicy(bool Enabled, NameScope[] Scopes, (string Key,string Prefix)[] Keys, HashSet<string> Extensions, bool PruneTools);
    private NamePolicy namePolicy = new(false, [], [], new(StringComparer.OrdinalIgnoreCase), false);
    private bool deferNameMaintenance;
    private static readonly HashSet<string> ToolDirectories = new(StringComparer.OrdinalIgnoreCase)
    {
        "$RECYCLE.BIN", "System Volume Information", ".git", ".svn", "node_modules", ".venv", "venv", "__pycache__",
        ".pytest_cache", ".mypy_cache", ".ruff_cache", ".next", ".nuxt", ".gradle", ".vs"
    };

    private static void MigrateNamePolicy(SqliteConnection db)
    {
        using var c = db.CreateCommand(); c.CommandText = "PRAGMA user_version";
        if (Convert.ToInt32(c.ExecuteScalar()) >= 9) return;
        using var tx = db.BeginTransaction(); c.Transaction = tx;
        c.CommandText = """
            ALTER TABLE catalog_settings ADD COLUMN name_scoped INTEGER NOT NULL DEFAULT 0;
            ALTER TABLE catalog_settings ADD COLUMN name_extensions TEXT NOT NULL DEFAULT '';
            ALTER TABLE catalog_settings ADD COLUMN prune_tools INTEGER NOT NULL DEFAULT 0;
            ALTER TABLE catalog_settings ADD COLUMN document_preset INTEGER NOT NULL DEFAULT 0;
            CREATE TABLE name_scopes(path TEXT NOT NULL,path_key TEXT PRIMARY KEY,volume_id TEXT NOT NULL DEFAULT '');
            PRAGMA user_version=9;
            """;
        c.ExecuteNonQuery(); tx.Commit();
    }

    public IReadOnlyList<NameScope> NameScopes()
    {
        using var db = Open(); using var c = db.CreateCommand();
        c.CommandText = "SELECT path,volume_id FROM name_scopes ORDER BY path_key";
        using var r = c.ExecuteReader(); var result = new List<NameScope>();
        while (r.Read()) result.Add(new(r.GetString(0), r.GetString(1)));
        return result;
    }

    public bool NameScoped => Volatile.Read(ref namePolicy).Enabled;
    public bool PruneToolDirectories => Volatile.Read(ref namePolicy).PruneTools;
    public string NameExtensions => string.Join(' ', Volatile.Read(ref namePolicy).Extensions.Order(StringComparer.Ordinal));

    public static string NormalizeNameExtensions(string value)
    {
        var parts = value.Split([' ', ',', ';', '\r', '\n', '\t'], StringSplitOptions.RemoveEmptyEntries)
            .Select(x => x.Trim().ToLowerInvariant()).Distinct().Order().ToArray();
        if (parts.Length > 100 || parts.Any(x => x.Length is < 2 or > 16 || x[0] != '.' || !x[1..].All(char.IsAsciiLetterOrDigit)))
            throw new ArgumentException("名称索引后缀须为 .pdf 这样的形式，最多 100 项；留空只索引文件夹。");
        return string.Join(' ', parts);
    }

    private void ReloadNamePolicy()
    {
        using var db = Open(); using var c = db.CreateCommand();
        c.CommandText = "SELECT name_scoped,name_extensions,prune_tools FROM catalog_settings WHERE id=1";
        bool enabled, prune; string extensions;
        using (var r = c.ExecuteReader()) { r.Read(); enabled = r.GetBoolean(0); extensions = r.GetString(1); prune = r.GetBoolean(2); }
        c.CommandText = """
            SELECT s.path,s.volume_id FROM name_scopes s WHERE EXISTS(
                SELECT 1 FROM roots r WHERE r.enabled=1 AND (s.volume_id='' OR s.volume_id=r.volume_id)
                AND (s.path_key=r.path_key OR substr(s.path_key,1,length(r.path_key)+CASE WHEN substr(r.path_key,-1)='\' THEN 0 ELSE 1 END)=r.path_key||CASE WHEN substr(r.path_key,-1)='\' THEN '' ELSE '\' END))
            """;
        using var reader = c.ExecuteReader(); var scopes = new List<NameScope>();
        while (reader.Read()) scopes.Add(new(reader.GetString(0), reader.GetString(1)));
        Volatile.Write(ref namePolicy, new(enabled, scopes.ToArray(), scopes.Select(s=>(FilePaths.Key(s.Path),FilePaths.Prefix(FilePaths.Key(s.Path)))).ToArray(), new(extensions.Split(' ', StringSplitOptions.RemoveEmptyEntries), StringComparer.OrdinalIgnoreCase), prune));
        ReloadDirectoryRules();
    }

    private bool PolicyPathAllowed(string path)
    {
        var policy = Volatile.Read(ref namePolicy);
        return !ExcludedToolPath(path, policy) && (!policy.Enabled || policy.Keys.Any(s => path==s.Key || path.StartsWith(s.Prefix,StringComparison.Ordinal)));
    }

    private static bool ExcludedToolPath(string path, NamePolicy policy) => policy.PruneTools &&
        path.Split([Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar], StringSplitOptions.RemoveEmptyEntries)
            .Any(part => part.StartsWith('.') || ToolDirectories.Contains(part));

    public bool IsEntryAllowed(string path, bool isDirectory)
    {
        if(NameIndexPolicy.Unified)return !FilePaths.Within(path,DataDirectory) && (NameIndexPolicy.Decide(path,isDirectory)??true);
        var policy = Volatile.Read(ref namePolicy);
        if (policy.Enabled && !isDirectory && !policy.Extensions.Contains(Path.GetExtension(path))) return false;
        return IsPathAllowed(path) && RuleAllows(path,isDirectory);
    }

    public bool CanTraverse(string path)
    {
        if(NameIndexPolicy.Unified)return !FilePaths.Within(path,DataDirectory) && NameIndexPolicy.CanReach(path);
        var key = FilePaths.Key(path);
        if (!IsKeyUnexcluded(key)) return false;
        var policy = Volatile.Read(ref namePolicy);
        return RuleAllows(path,true) && !ExcludedToolPath(path, policy) && (!policy.Enabled || policy.Scopes.Any(s => FilePaths.Within(path, s.Path) || FilePaths.Within(s.Path, path)));
    }

    public IReadOnlyList<string> ScanPaths(SearchRoot root, string scope)
    {
        if(BodyOnly && NameIndexPolicy.Unified)return UnifiedScanPaths(root,scope);
        if(BodyOnly)
        {
            var bodyPaths=ContentScopes().Where(s=>s.Enabled && (s.VolumeId.Length==0 || s.VolumeId==root.VolumeId) && FilePaths.Within(s.Path,root.Path))
                .Select(s=>FilePaths.Within(scope,s.Path) ? scope : FilePaths.Within(s.Path,scope) ? s.Path : null)
                .Where(p=>p!=null && CanTraverse(p)).Cast<string>().Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
            return bodyPaths.Where(p=>!bodyPaths.Any(other=>p!=other && FilePaths.Within(p,other))).ToArray();
        }
        var policy = Volatile.Read(ref namePolicy);
        if (!policy.Enabled) return [scope];
        var paths = policy.Scopes.Where(s => FilePaths.Within(s.Path, root.Path))
            .Select(s => FilePaths.Within(scope, s.Path) ? scope : FilePaths.Within(s.Path, scope) ? s.Path : null)
            .Where(p => p != null && CanTraverse(p)).Cast<string>().Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        var minimal = paths.Where(p => !paths.Any(other => !string.Equals(p, other, StringComparison.OrdinalIgnoreCase) && FilePaths.Within(p, other)));
        // Reach an explicitly restored document subtree directly, without walking its pruned data ancestors.
        var restored = DirectoryRules.Where(r => r.Depth < 0 && FilePaths.Within(r.Path,root.Path) && FilePaths.Within(r.Path,scope) && IsPathAllowed(r.Path)
            && DirectoryRules.Any(parent => parent.Depth >= 0 && FilePaths.Within(r.Path,parent.Path) && RelativeDepth(r.Path,parent.Path) > parent.Depth)).Select(r=>r.Path);
        return minimal.Concat(restored).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
    }

    public bool RequiresDirectoryScan(SearchRoot root) => NameScoped && FilePaths.Key(root.Path)==FilePaths.Key(Path.GetPathRoot(Environment.SystemDirectory)!);

    public bool IsBodyFileAllowed(string path,IReadOnlyList<ContentScope>? scopes=null)
    {
        if(NameIndexPolicy.Unified)return UnifiedBodyAllowed(path);
        var scope=(scopes??ContentScopes()).Where(s=>FilePaths.Within(path,s.Path)).OrderByDescending(s=>s.Path.Length).FirstOrDefault();
        return scope is {Enabled:true} && FileSearch.Contracts.ContentPolicy.Supported(Path.GetFileName(path),scope.TextExtensions);
    }

    public void SetNamePolicy(IEnumerable<string> paths, string extensions, bool pruneTools)
    {
        extensions = NormalizeNameExtensions(extensions);
        var roots = Roots();
        var scopes = paths.Select(path =>
        {
            if (!Path.IsPathFullyQualified(path)) throw new ArgumentException("名称范围必须是完整目录路径。");
            path = FilePaths.Normalize(path);
            var root = roots.Where(r => FilePaths.Within(path, r.Path)).OrderByDescending(r => r.Path.Length).FirstOrDefault()
                ?? throw new ArgumentException($"请先在磁盘与目录中添加此位置：{path}");
            return new NameScope(path, root.VolumeId);
        }).DistinctBy(s => FilePaths.Key(s.Path)).ToArray();
        using (var db = Open())
        using (var tx = db.BeginTransaction())
        using (var c = db.CreateCommand())
        {
            c.Transaction = tx; c.CommandText = "DELETE FROM name_scopes"; c.ExecuteNonQuery();
            foreach (var scope in scopes)
            {
                c.Parameters.Clear(); c.CommandText = "INSERT INTO name_scopes(path,path_key,volume_id) VALUES($path,$key,$volume)";
                c.Parameters.AddWithValue("$path", scope.Path); c.Parameters.AddWithValue("$key", FilePaths.Key(scope.Path));
                c.Parameters.AddWithValue("$volume", scope.VolumeId); c.ExecuteNonQuery();
            }
            c.Parameters.Clear();
            c.CommandText = "UPDATE catalog_settings SET name_scoped=1,name_extensions=$extensions,prune_tools=$prune,revision=revision+1 WHERE id=1";
            c.Parameters.AddWithValue("$extensions", extensions); c.Parameters.AddWithValue("$prune", pruneTools ? 1 : 0); c.ExecuteNonQuery();
            tx.Commit();
        }
        ReloadNamePolicy();
        if (!deferNameMaintenance) Execute("DELETE FROM files WHERE NOT entry_allowed(path,is_directory)");
        SynchronizeContent();
    }

    public void AddNameScope(string path)
    {
        path = FilePaths.Normalize(path);
        if (!Directory.Exists(path) || (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
            throw new IOException("请选择可访问的实际文件夹。");
        var root = Roots().FirstOrDefault(r => FilePaths.Within(path, r.Path)) ?? AddRoot(path);
        SetRootEnabled(root.Id, true);
        SetNamePolicy(NameScopes().Select(s => s.Path).Append(path), NameScoped ? NameExtensions : DocumentExtensions, PruneToolDirectories);
    }

    public void InitializeDocumentDefaults(IReadOnlyList<VolumeInfo> volumes, IEnumerable<string> personalFolders, bool deferCleanup = false, Action<string>? progress = null)
    {
        using (var db = Open())
        using (var c = db.CreateCommand())
        {
            c.CommandText = "SELECT document_preset FROM catalog_settings WHERE id=1";
            if (Convert.ToBoolean(c.ExecuteScalar())) return;
        }
        deferNameMaintenance=deferCleanup;
        try
        {
        progress?.Invoke("发现磁盘");
        SetAutoFixed(true);
        RegisterVolumes(volumes);
        progress?.Invoke("配置文档范围");
        var paths = new List<string>();
        var includeRemovable = AutoRemovable;
        foreach (var volume in volumes.Where(v => v.Ready && (v.Fixed || includeRemovable)))
        {
            if (FilePaths.Key(volume.Path) == FilePaths.Key(Path.GetPathRoot(Environment.SystemDirectory)!)) continue;
            paths.Add(volume.Path);
            AddDefaultVolumeExclusions(volume.Path);
        }
        ReloadExclusions();
        paths.AddRange(personalFolders.Where(p => !string.IsNullOrWhiteSpace(p) && Directory.Exists(p)));
        foreach (var root in Roots()) SetRootEnabled(root.Id, paths.Any(p => FilePaths.Within(p, root.Path)));
        SetNamePolicy(paths, DocumentExtensions, true);
        // 2 means the approved configuration is ready; old-cache cleanup remains resumable.
        Execute("UPDATE catalog_settings SET document_preset=$value WHERE id=1",("$value",deferCleanup ? 2 : 1));
        }
        finally { deferNameMaintenance=false; }
    }
}
