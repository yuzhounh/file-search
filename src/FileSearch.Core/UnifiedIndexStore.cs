using FileSearch.Contracts;
using Microsoft.Data.Sqlite;

namespace FileSearch.Core;

public sealed partial class IndexStore
{
    private IReadOnlyDictionary<string,long> unifiedScopes = new Dictionary<string,long>();
    private SearchRoot[] unifiedRoots = [];
    private void EnsureUnifiedStorage()
    {
        Execute("""
            CREATE TABLE IF NOT EXISTS index_rule_options(id INTEGER PRIMARY KEY CHECK(id=1),auto_removable INTEGER NOT NULL DEFAULT 0);
            INSERT OR IGNORE INTO index_rule_options(id) VALUES(1);
            """);
    }
    public bool AutoRemovable
    {
        get { using var db=Open();using var c=db.CreateCommand();c.CommandText="SELECT auto_removable FROM index_rule_options WHERE id=1";return Convert.ToBoolean(c.ExecuteScalar()); }
    }
    public void SetAutoRemovable(bool value) => Execute("UPDATE index_rule_options SET auto_removable=$v WHERE id=1",("$v",value?1:0));
    private static string VolumeToken(SearchRoot root) => root.VolumeId.Length>0 ? root.VolumeId : "folder:"+FilePaths.Key(root.Path);
    private void RefreshUnifiedRoots() => Volatile.Write(ref unifiedRoots,Roots().ToArray());

    public NameIndexRule[] BindContentVolumes(IEnumerable<NameIndexRule> rules)
    {
        var roots=Roots();
        return rules.Select(rule=>rule.Content!="body" || rule.ContentVolumes!=null ? rule : rule with
        {
            ContentVolumes=roots.Where(r=>r.Enabled && (rule.Directory.Length==0 || FilePaths.Within(rule.Directory,r.Path) || FilePaths.Within(r.Path,rule.Directory)))
                .Select(VolumeToken).Distinct(StringComparer.OrdinalIgnoreCase).ToArray()
        }).ToArray();
    }
    public NameIndexRule[] ImportLegacyIndexRules(IEnumerable<NameIndexRule> native)
    {
        var rules=new List<NameIndexRule>();
        var roots=Roots();
        rules.Add(new(Guid.NewGuid().ToString("N"),false,FilesOnly:false,FoldersOnly:true,
            RawPattern:@"^(?:.*\\)?\s*[\p{P}\p{S}][^\\]*$",Origin:"legacy:folder-display"));
        if (NameScoped)
        {
            foreach(var root in roots) rules.Add(NameIndexRule.Create(false,root.Path,"",false) with {Origin="legacy:root"});
            foreach(var scope in NameScopes().Where(s=>roots.Any(r=>r.Enabled && FilePaths.Within(s.Path,r.Path))))
            {
                rules.Add(NameIndexRule.Create(true,scope.Path,"",false) with {FoldersOnly=true,Origin="legacy:names"});
                if(NameExtensions.Length>0)rules.Add(NameIndexRule.Create(true,scope.Path,NameExtensions,true) with {Origin="legacy:names"});
            }
        }
        if(PruneToolDirectories)rules.Add(new(Guid.NewGuid().ToString("N"),false,FilesOnly:false,
            RawPattern:@"(?:^|\\)(?:\.[^\\]*|node_modules|__pycache__|venv|System Volume Information|\$RECYCLE\.BIN)(?:\\|$)",Origin:"legacy:tools"));
        foreach(var rule in DirectoryRules.OrderBy(x=>x.Path.Length))
        {
            rules.AddRange(LegacyDepthRules(rule));
        }
        foreach(var path in Exclusions())rules.Add(NameIndexRule.Create(false,path,"",false) with{Origin="legacy:exclude"});
        foreach(var root in roots.Where(r=>!r.Enabled))rules.Add(NameIndexRule.Create(false,root.Path,"",false) with{Origin="legacy:disabled"});
        foreach(var scope in ContentScopes().Where(s=>!s.Path.StartsWith("@RULE/",StringComparison.Ordinal)))
            rules.Add(NameIndexRule.CreateUnified(true,"directory",scope.Path,"files","",false,null,scope.Enabled?"body":"names",scope.EncodingName,scope.TextExtensions)
                with{Origin="legacy:content",NameEffect=false,BackingScopeId=scope.Id,ContentVolumes=scope.VolumeId.Length>0?[scope.VolumeId]:null});
        rules.AddRange(native);
        return BindContentVolumes(rules);
    }
    private NameIndexRule[] LegacyDepthRules(DirectoryRule rule)
    {
        var origin=rule.Automatic?"legacy:auto":"legacy:depth";
        var folders=NameIndexRule.CreateUnified(true,"directory",rule.Path,"folders","",false,rule.Depth<0?null:rule.Depth,"keep")
            with{Origin=origin+":folders",Id=origin+":folders:"+rule.Key};
        var files=NameIndexRule.CreateUnified(true,"directory",rule.Path,"files",NameScoped?NameExtensions:"",false,rule.Depth<0?null:rule.Depth,"keep")
            with{Origin=origin+":files",Id=origin+":files:"+rule.Key};
        return [folders,files];
    }
    public NameIndexRule[] MergeAutomaticIndexRules(IEnumerable<NameIndexRule> source)
    {
        var rules=source.Where(r=>!r.Origin.StartsWith("legacy:auto",StringComparison.Ordinal)).ToList();
        var insert=rules.FindIndex(r=>r.Origin.Length==0||r.Origin.StartsWith("native:",StringComparison.Ordinal));
        if(insert<0)insert=rules.Count;
        rules.InsertRange(insert,DirectoryRules.Where(r=>r.Automatic).OrderBy(r=>r.Path.Length).SelectMany(LegacyDepthRules));
        return rules.ToArray();
    }
    public NameIndexRule[] ReconcileAutomaticIndexRules(NameIndexRule[] rules)
    {
        foreach(var auto in DirectoryRules.Where(r=>r.Automatic).ToArray())
        {
            var parts=rules.Where(r=>r.Origin.StartsWith("legacy:auto",StringComparison.Ordinal)&&FilePaths.Key(r.Directory)==auto.Key).ToArray();
            if(parts.Length==2)continue;
            RemoveDirectoryRule(auto.Path);
            rules=rules.Select(r=>parts.Contains(r)?r with{Origin=""}:r).ToArray();
        }
        return rules;
    }

    public void ActivateUnifiedRules(NameIndexRule[] rules, bool synchronize = false)
    {
        var bound=BindContentVolumes(rules);
        var scopes=new Dictionary<string,long>();
        using(var db=Open())
        using(var tx=db.BeginTransaction())
        using(var c=db.CreateCommand())
        {
            c.Transaction=tx;
            foreach(var rule in bound.Where(x=>x.Content=="body" && x.Include && !x.FoldersOnly))
            {
                var encoding=rule.Encoding;
                var extensions=ContentPolicy.NormalizeExtensions(rule.TextExtensions);
                c.Parameters.Clear();
                c.CommandText="SELECT id FROM content_scopes WHERE id=$id";c.Parameters.AddWithValue("$id",rule.BackingScopeId);
                var old=c.ExecuteScalar();
                if(old!=null)
                {
                    var id=Convert.ToInt64(old);
                    c.CommandText="DELETE FROM content_documents WHERE scope_id=$id AND ($reset=1 OR EXISTS(SELECT 1 FROM content_scopes WHERE id=$id AND text_encoding<>$enc)); UPDATE content_scopes SET enabled=1,text_encoding=$enc,text_extensions=$ext WHERE id=$id";
                    c.Parameters.AddWithValue("$reset",rule.RebuildContent?1:0);c.Parameters.AddWithValue("$enc",encoding);c.Parameters.AddWithValue("$ext",extensions);c.ExecuteNonQuery();scopes[rule.Id]=id;
                }
                else
                {
                    c.Parameters.Clear();c.CommandText="""
                        INSERT INTO content_scopes(path,path_key,prefix_key,enabled,text_encoding,text_extensions,volume_id)
                        VALUES($path,$path,$path,1,$enc,$ext,'')
                        ON CONFLICT(path_key) DO UPDATE SET enabled=1,text_encoding=excluded.text_encoding,text_extensions=excluded.text_extensions RETURNING id
                        """;
                    c.Parameters.AddWithValue("$path","@RULE/"+rule.Id);c.Parameters.AddWithValue("$enc",encoding);c.Parameters.AddWithValue("$ext",extensions);
                    scopes[rule.Id]=Convert.ToInt64(c.ExecuteScalar());
                }
            }
            // Existing databases also need the shared selector, without rebuilding text or name indexes.
            c.Parameters.Clear();c.CommandText=$"""
                DROP TRIGGER IF EXISTS files_content_ai; DROP TRIGGER IF EXISTS files_content_au;
                CREATE TRIGGER files_content_ai AFTER INSERT ON files BEGIN
                    INSERT INTO content_documents(file_id,revision,request_id,scope_id)
                    SELECT f.id,f.revision,lower(hex(randomblob(16))),s.id FROM files f JOIN roots r ON r.id=f.root_id JOIN content_scopes s ON s.id={BestScope}
                    WHERE f.id=new.id AND r.enabled=1 AND f.is_directory=0 AND s.enabled=1 AND content_supported(f.name,s.text_extensions);
                END;
                CREATE TRIGGER files_content_au AFTER UPDATE OF revision ON files WHEN old.revision<>new.revision BEGIN
                    DELETE FROM content_documents WHERE file_id=new.id;
                    INSERT INTO content_documents(file_id,revision,request_id,scope_id)
                    SELECT f.id,f.revision,lower(hex(randomblob(16))),s.id FROM files f JOIN roots r ON r.id=f.root_id JOIN content_scopes s ON s.id={BestScope}
                    WHERE f.id=new.id AND r.enabled=1 AND f.is_directory=0 AND s.enabled=1 AND content_supported(f.name,s.text_extensions);
                END;
                """;c.ExecuteNonQuery();tx.Commit();
        }
        Volatile.Write(ref unifiedScopes,scopes);RefreshUnifiedRoots();
        NameIndexPolicy=new(bound.Select(r=>scopes.TryGetValue(r.Id,out var id)?r with{BackingScopeId=id,RebuildContent=false}:r with{RebuildContent=false}),true);
        if(synchronize)SynchronizeContent();
    }
    private long? UnifiedContentScope(string path,string volume,string rootPath)
    {
        var policy=NameIndexPolicy;
        if(!policy.Unified)return null;
        var rule=policy.ContentRule(path);
        if(rule is not {Content:"body"})return 0;
        var token=volume.Length>0?volume:"folder:"+FilePaths.Key(rootPath);
        if(rule.ContentVolumes==null || !rule.ContentVolumes.Contains(token,StringComparer.OrdinalIgnoreCase))return 0;
        return Volatile.Read(ref unifiedScopes).GetValueOrDefault(rule.Id);
    }
    private bool UnifiedBodyAllowed(string path)
    {
        var root=Volatile.Read(ref unifiedRoots).Where(r=>r.Enabled && FilePaths.Within(path,r.Path)).OrderByDescending(r=>r.Path.Length).FirstOrDefault();
        if(root==null)return false;
        var rule=NameIndexPolicy.ContentRule(path);
        return UnifiedContentScope(path,root.VolumeId,root.Path)>0 && rule!=null && ContentPolicy.Supported(path,rule.TextExtensions);
    }
    private IReadOnlyList<string> UnifiedScanPaths(SearchRoot root,string scope)
    {
        var token=VolumeToken(root);
        var paths=NameIndexPolicy.Rules.Where(r=>r.Include && r.Content=="body" && r.ContentVolumes?.Contains(token,StringComparer.OrdinalIgnoreCase)==true)
            .Select(r=>r.Directory.Length==0 ? root.Path : r.ExactFile ? Path.GetDirectoryName(r.Directory)! : r.Directory)
            .Where(p=>FilePaths.Within(p,root.Path) || FilePaths.Within(root.Path,p))
            .Select(p=>FilePaths.Within(root.Path,p)?root.Path:p)
            .Where(p=>FilePaths.Within(p,scope) || FilePaths.Within(scope,p))
            .Select(p=>FilePaths.Within(scope,p)?scope:p).Where(CanTraverse).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        return paths.Where(p=>!paths.Any(other=>!p.Equals(other,StringComparison.OrdinalIgnoreCase) && FilePaths.Within(p,other))).ToArray();
    }
    private bool UnifiedCanDescend(string path)
    {
        if(!CanTraverse(path))return false;
        foreach(var rule in NameIndexPolicy.Rules.Where(r=>r.Include && r.Content=="body"))
        {
            if(rule.ExactFile)
            {
                if(FilePaths.Within(rule.Directory,path) && UnifiedBodyAllowed(rule.Directory))return true;
                continue;
            }
            var start=rule.Directory.Length==0 ? path : FilePaths.Within(path,rule.Directory)?path:FilePaths.Within(rule.Directory,path)?rule.Directory:null;
            if(start==null)continue;
            foreach(var extension in rule.TextExtensions.Split(' ',StringSplitOptions.RemoveEmptyEntries))
                if(UnifiedBodyAllowed(Path.Combine(start,"__filesearch_scope_probe__"+extension)))return true;
        }
        return false;
    }
}
