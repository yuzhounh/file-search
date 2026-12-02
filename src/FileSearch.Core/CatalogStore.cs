using FileSearch.Contracts;
using Microsoft.Data.Sqlite;

namespace FileSearch.Core;

public sealed partial class IndexStore
{
    private const string BestScope = """
        COALESCE(unified_content_scope(f.path,r.volume_id,r.path),
        (SELECT b.id FROM content_scopes b WHERE (f.path_key=b.path_key OR substr(f.path_key,1,length(b.prefix_key))=b.prefix_key)
        AND (b.volume_id='' OR b.volume_id=r.volume_id) ORDER BY length(b.path_key) DESC LIMIT 1))
        """;
    private static void MigrateCatalog(SqliteConnection db)
    {
        using (var preferences = db.CreateCommand())
        {
            preferences.CommandText = "CREATE TABLE IF NOT EXISTS search_bookmarks(path_key TEXT PRIMARY KEY,path TEXT NOT NULL)";
            preferences.ExecuteNonQuery();
        }
        using var version = db.CreateCommand(); version.CommandText = "PRAGMA user_version";
        if (Convert.ToInt32(version.ExecuteScalar()) >= 3) return;
        using var tx = db.BeginTransaction(); using var command = db.CreateCommand(); command.Transaction = tx;
        command.CommandText = """
            ALTER TABLE roots ADD COLUMN enabled INTEGER NOT NULL DEFAULT 1;
            ALTER TABLE roots ADD COLUMN kind TEXT NOT NULL DEFAULT 'folder';
            ALTER TABLE roots ADD COLUMN volume_id TEXT NOT NULL DEFAULT '';
            ALTER TABLE roots ADD COLUMN label TEXT NOT NULL DEFAULT '';
            ALTER TABLE files ADD COLUMN is_directory INTEGER NOT NULL DEFAULT 0;
            ALTER TABLE files ADD COLUMN parent_key TEXT NOT NULL DEFAULT '';
            UPDATE files SET parent_key=parent_key(path);
            CREATE INDEX ix_files_parent ON files(root_id,parent_key);
            CREATE INDEX ix_files_name_path ON files(name_key,path_key);
            CREATE TABLE catalog_settings(id INTEGER PRIMARY KEY CHECK(id=1),auto_fixed INTEGER NOT NULL DEFAULT 1);
            INSERT INTO catalog_settings(id) VALUES(1);
            CREATE TABLE excluded_paths(path TEXT NOT NULL,path_key TEXT PRIMARY KEY);
            CREATE TABLE content_scopes(id INTEGER PRIMARY KEY,path TEXT NOT NULL,path_key TEXT NOT NULL UNIQUE,prefix_key TEXT NOT NULL,
                enabled INTEGER NOT NULL,text_encoding TEXT NOT NULL,text_extensions TEXT NOT NULL,volume_id TEXT NOT NULL DEFAULT '');
            INSERT INTO content_scopes(path,path_key,prefix_key,enabled,text_encoding,text_extensions)
                SELECT path,path_key,CASE WHEN substr(path_key,-1)='\' THEN path_key ELSE path_key||'\' END,1,text_encoding,text_extensions FROM roots WHERE content_enabled=1;
            ALTER TABLE content_documents ADD COLUMN scope_id INTEGER REFERENCES content_scopes(id) ON DELETE CASCADE;
            UPDATE content_documents SET scope_id=(SELECT s.id FROM content_scopes s JOIN files f ON f.id=content_documents.file_id
                WHERE f.path_key=s.path_key OR substr(f.path_key,1,length(s.prefix_key))=s.prefix_key ORDER BY length(s.path_key) DESC LIMIT 1);
            DELETE FROM content_documents WHERE scope_id IS NULL;
            DROP TRIGGER files_content_ai;
            DROP TRIGGER files_content_au;
            """;
        command.ExecuteNonQuery();
        var insert = $"""
            INSERT INTO content_documents(file_id,revision,request_id,scope_id)
            SELECT f.id,f.revision,lower(hex(randomblob(16))),s.id FROM files f JOIN roots r ON r.id=f.root_id
            JOIN content_scopes s ON s.id={BestScope}
            WHERE f.id=new.id AND r.enabled=1 AND f.is_directory=0 AND s.enabled=1 AND content_supported(f.name,s.text_extensions);
            """;
        command.CommandText = $"""
            CREATE TRIGGER files_content_ai AFTER INSERT ON files BEGIN {insert} END;
            CREATE TRIGGER files_content_au AFTER UPDATE OF revision ON files WHEN old.revision<>new.revision BEGIN
                DELETE FROM content_documents WHERE file_id=new.id; {insert} END;
            PRAGMA user_version=3;
            """;
        command.ExecuteNonQuery(); tx.Commit();
    }

    public bool IsPathAllowed(string path)
    {
        if(NameIndexPolicy.Unified)return !FilePaths.Within(path,DataDirectory) &&
            (NameIndexPolicy.Decide(path,false)!=false || NameIndexPolicy.CanReach(path));
        var key = FilePaths.Key(path);
        return IsKeyAllowed(key);
    }
    private bool IsKeyAllowed(string key)
        => IsKeyUnexcluded(key) && PolicyPathAllowed(key);

    private bool IsKeyUnexcluded(string key)
    {
        if (key == dataKey || key.StartsWith(FilePaths.Prefix(dataKey), StringComparison.Ordinal)) return false;
        return !Volatile.Read(ref excludedPaths).Any(x => key == x || key.StartsWith(FilePaths.Prefix(x), StringComparison.Ordinal));
    }
    public IReadOnlyList<string> SearchBookmarks()
    {
        using var db = Open(); using var c = db.CreateCommand(); c.CommandText = "SELECT path FROM search_bookmarks ORDER BY path_key";
        using var reader = c.ExecuteReader(); var result = new List<string>(); while (reader.Read()) result.Add(reader.GetString(0)); return result;
    }
    public void SaveSearchBookmark(string path)
    {
        path = FilePaths.Normalize(path);
        Execute("INSERT INTO search_bookmarks(path_key,path) VALUES($key,$path) ON CONFLICT(path_key) DO UPDATE SET path=excluded.path", ("$key",FilePaths.Key(path)),("$path",path));
    }
    public void ClearSearchBookmarks() => Execute("DELETE FROM search_bookmarks");
    private void ReloadExclusions() => Volatile.Write(ref excludedPaths, Exclusions().Select(FilePaths.Key).ToArray());
    public IReadOnlyList<string> Exclusions()
    {
        using var db = Open(); using var c = db.CreateCommand(); c.CommandText = "SELECT path FROM excluded_paths ORDER BY path_key";
        using var reader = c.ExecuteReader(); var list = new List<string>(); while (reader.Read()) list.Add(reader.GetString(0)); return list;
    }
    public void SetExclusions(IEnumerable<string> paths)
    {
        var entries = paths.Select(FilePaths.Normalize).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        using (var db = Open())
        using (var tx = db.BeginTransaction())
        using (var c = db.CreateCommand())
        {
            c.Transaction = tx; c.CommandText = "DELETE FROM excluded_paths"; c.ExecuteNonQuery();
            foreach (var entry in entries)
            {
                c.Parameters.Clear(); c.CommandText = "INSERT INTO excluded_paths(path,path_key) VALUES($path,$key)";
                c.Parameters.AddWithValue("$path", entry); c.Parameters.AddWithValue("$key", FilePaths.Key(entry)); c.ExecuteNonQuery();
            }
            tx.Commit();
        }
        ReloadExclusions();
        Execute("UPDATE catalog_settings SET revision=revision+1 WHERE id=1");
        if (!deferNameMaintenance) Execute("DELETE FROM files WHERE NOT path_allowed(path)");
        SynchronizeContent();
    }

    public bool AutoFixed
    {
        get { using var db = Open(); using var c = db.CreateCommand(); c.CommandText = "SELECT auto_fixed FROM catalog_settings WHERE id=1"; return Convert.ToBoolean(c.ExecuteScalar()); }
    }
    public void SetAutoFixed(bool enabled) => Execute("UPDATE catalog_settings SET auto_fixed=$value WHERE id=1", ("$value", enabled ? 1 : 0));

    public void SetRootEnabled(long id, bool enabled)
    {
        Execute("UPDATE roots SET enabled=$enabled,state=$state WHERE id=$id", ("$enabled", enabled ? 1 : 0), ("$state", enabled ? "等待扫描" : "已排除"), ("$id", id));
        if (!enabled && !deferNameMaintenance) Execute("DELETE FROM files WHERE root_id=$id", ("$id", id));
        Execute("UPDATE native_state SET imported=0 WHERE root_id=$id",("$id",id));
        ReloadNamePolicy();
    }

    public void RegisterVolumes(IEnumerable<VolumeInfo> volumes, bool deferCacheCleanup = false)
    {
        var available = volumes.Where(v => v.Ready).ToArray();
        foreach (var root in Roots().Where(r => r.Online && r.VolumeId.Length > 0 && r.Kind != "folder"))
            if (!available.Any(v => v.Identity == root.VolumeId && FilePaths.Key(v.Path) == FilePaths.Key(root.Path))) DetachVolume(root);
        foreach (var volume in available)
        {
            var path = FilePaths.Normalize(volume.Path); var key = FilePaths.Key(path);
            var roots = Roots();
            var existing = roots.FirstOrDefault(r => r.VolumeId.Length > 0 && r.VolumeId == volume.Identity)
                ?? roots.FirstOrDefault(r => r.VolumeId.Length == 0 && FilePaths.Key(r.Path) == key);
            if (existing != null)
            {
                if (FilePaths.Key(existing.Path) != key) RebaseVolume(existing, path);
                Execute("UPDATE roots SET kind=$kind,volume_id=$volume,label=$label,online=1,last_path=$path,state=CASE WHEN online=0 THEN '等待更新' ELSE state END WHERE id=$id", ("$path",path), ("$kind", volume.Fixed ? "fixed" : "removable"), ("$volume", volume.Identity), ("$label", volume.Label), ("$id", existing.Id));
            }
            else
            {
                var children = roots.Where(r => r.VolumeId.Length == 0 && FilePaths.Within(r.Path, path)).ToArray();
                using var db = Open(); using var tx = db.BeginTransaction(); using var c = db.CreateCommand(); c.Transaction = tx;
                c.CommandText = "INSERT INTO roots(path,path_key,kind,volume_id,label,enabled,state,last_path) VALUES($path,$key,$kind,$volume,$label,$enabled,'等待扫描',$path) RETURNING id";
                c.Parameters.AddWithValue("$path", path); c.Parameters.AddWithValue("$key", key);
                c.Parameters.AddWithValue("$kind", volume.Fixed ? "fixed" : "removable"); c.Parameters.AddWithValue("$volume", volume.Identity);
                var include = (volume.Fixed ? AutoFixed : AutoRemovable) && FilePaths.Key(path) != FilePaths.Key(Path.GetPathRoot(Environment.SystemDirectory)!);
                c.Parameters.AddWithValue("$label", volume.Label); c.Parameters.AddWithValue("$enabled", include ? 1 : 0);
                var id = Convert.ToInt64(c.ExecuteScalar());
                foreach (var child in children)
                {
                    c.Parameters.Clear(); c.CommandText = "UPDATE files SET root_id=$new WHERE root_id=$old; DELETE FROM roots WHERE id=$old;";
                    c.Parameters.AddWithValue("$new", id); c.Parameters.AddWithValue("$old", child.Id); c.ExecuteNonQuery();
                }
                tx.Commit();
                if (include && NameScoped) AddAutomaticVolumeScope(volume);
            }
            // Bind migrated, manually enabled body rules to the actual device.
            Execute("UPDATE content_scopes SET volume_id=$volume WHERE volume_id='' AND (path_key=$key OR substr(path_key,1,length($prefix))=$prefix)",
                ("$volume", volume.Identity), ("$key", key), ("$prefix", FilePaths.Prefix(key)));
            Execute("UPDATE name_scopes SET volume_id=$volume WHERE volume_id='' AND (path_key=$key OR substr(path_key,1,length($prefix))=$prefix)",
                ("$volume", volume.Identity), ("$key", key), ("$prefix", FilePaths.Prefix(key)));
        }
        ReloadExclusions(); ReloadNamePolicy();
        if(NameIndexPolicy.Unified)RefreshUnifiedRoots();
        if (!deferNameMaintenance && !deferCacheCleanup)
        {
            Execute("DELETE FROM files WHERE root_id IN(SELECT id FROM roots WHERE enabled=0)");
            SynchronizeContent();
        }
    }

    private void RebaseVolume(SearchRoot root, string path)
    {
        if (Roots().Any(r => r.Id != root.Id && FilePaths.Key(r.Path) == FilePaths.Key(path)))
            throw new InvalidOperationException("挂载路径与现有范围冲突，请在索引设置中处理。");
        var oldKey = FilePaths.Key(root.Path).TrimEnd('\\'); var newKey = FilePaths.Key(path).TrimEnd('\\');
        using var db = Open(); using var tx = db.BeginTransaction(); using var c = db.CreateCommand(); c.Transaction = tx;
        c.CommandText = """
            UPDATE content_scopes SET path=$new||substr(path,length($old)+1),path_key=$newKey||substr(path_key,length($oldKey)+1),
                prefix_key=$newKey||substr(prefix_key,length($oldKey)+1) WHERE volume_id=$volume;
            UPDATE name_scopes SET path=$new||substr(path,length($old)+1),path_key=$newKey||substr(path_key,length($oldKey)+1) WHERE volume_id=$volume;
            UPDATE directory_rules SET path=$new||substr(path,length($old)+1),path_key=$newKey||substr(path_key,length($oldKey)+1) WHERE volume_id=$volume;
            UPDATE excluded_paths SET path=$new||substr(path,length($old)+1),path_key=$newKey||substr(path_key,length($oldKey)+1)
                WHERE path_key=$oldKey OR substr(path_key,1,length($prefix))=$prefix;
            UPDATE roots SET path=$rootPath,path_key=$rootKey WHERE id=$id;
            UPDATE files SET path=$new||substr(path,length($old)+1),path_key=$newKey||substr(path_key,length($oldKey)+1),parent_key=parent_key($new||substr(path,length($old)+1)) WHERE root_id=$id;
            """;
        foreach (var (name, value) in new (string, object)[] { ("$new",path.TrimEnd('\\')),("$old",root.Path.TrimEnd('\\')),("$newKey",newKey),("$oldKey",oldKey),("$prefix",FilePaths.Prefix(oldKey)),("$id",root.Id),("$volume",root.VolumeId),("$rootPath",path),("$rootKey",FilePaths.Key(path)) }) c.Parameters.AddWithValue(name, value);
        c.ExecuteNonQuery(); tx.Commit(); ReloadExclusions();
        Execute("UPDATE catalog_settings SET revision=revision+1 WHERE id=1");
    }

    public IReadOnlyList<ContentScope> ContentScopes()
    {
        using var db = Open(); using var c = db.CreateCommand(); c.CommandText = "SELECT id,path,enabled,text_encoding,text_extensions,volume_id FROM content_scopes ORDER BY path_key";
        using var reader = c.ExecuteReader(); var result = new List<ContentScope>();
        while (reader.Read()) result.Add(new(reader.GetInt64(0),reader.GetString(1),reader.GetBoolean(2),reader.GetString(3),reader.GetString(4),reader.GetString(5)));
        return result;
    }

    public void PruneDirectory(long rootId, string path, string generation)
    {
        var missing = new List<string>();
        using (var db = Open())
        using (var c = db.CreateCommand())
        {
            c.CommandText = "SELECT path FROM files WHERE root_id=$id AND parent_key=$parent AND generation<>$generation AND is_directory=1";
            c.Parameters.AddWithValue("$id",rootId); c.Parameters.AddWithValue("$parent",FilePaths.Key(path)); c.Parameters.AddWithValue("$generation",generation);
            using var reader = c.ExecuteReader(); while (reader.Read()) missing.Add(reader.GetString(0));
        }
        foreach (var directory in missing) RemovePath(rootId,directory);
        Execute("DELETE FROM files WHERE root_id=$id AND parent_key=$parent AND generation<>$generation", ("$id",rootId),("$parent",FilePaths.Key(path)),("$generation",generation));
    }

    public IReadOnlyList<ContentProblem> ScopeProblems(long id)
    {
        using var db = Open(); using var c = db.CreateCommand();
        c.CommandText = "SELECT f.path,d.state,d.reason FROM content_documents d JOIN files f ON f.id=d.file_id WHERE d.scope_id=$id AND d.state NOT IN('ready','pending','running') ORDER BY f.path_key LIMIT 500";
        c.Parameters.AddWithValue("$id",id); using var reader = c.ExecuteReader(); var result = new List<ContentProblem>();
        while (reader.Read()) result.Add(new(reader.GetString(0),StateLabel(reader.GetString(1)),reader.GetString(2)));
        return result;
    }

    public void SetContentScope(string path, bool enabled, string encoding, string extensions, bool rebuild = false)
    {
        path = FilePaths.Normalize(path); var key = FilePaths.Key(path);
        if (!ContentPolicy.Encodings.Contains(encoding)) throw new ArgumentException("不支持的文本编码。");
        extensions = ContentPolicy.NormalizeExtensions(extensions);
        var root = Roots().Where(r => r.Enabled && FilePaths.Within(path, r.Path)).OrderByDescending(r => r.Path.Length).FirstOrDefault();
        if (enabled && (root == null || !IsPathAllowed(path))) throw new InvalidOperationException("请先将此路径纳入名称索引，且不要将它排除。");
        var old = ContentScopes().FirstOrDefault(s => FilePaths.Key(s.Path) == key);
        if (!rebuild && old is not null && old.Enabled == enabled && old.EncodingName == encoding && old.TextExtensions == extensions && (root == null || old.VolumeId == root.VolumeId)) return;
        using (var db = Open())
        using (var tx = db.BeginTransaction())
        using (var c = db.CreateCommand())
        {
            c.Transaction = tx;
            c.CommandText = """
                INSERT INTO content_scopes(path,path_key,prefix_key,enabled,text_encoding,text_extensions,volume_id)
                VALUES($path,$key,$prefix,$enabled,$encoding,$extensions,$volume)
                ON CONFLICT(path_key) DO UPDATE SET enabled=excluded.enabled,text_encoding=excluded.text_encoding,text_extensions=excluded.text_extensions,volume_id=excluded.volume_id;
                DELETE FROM content_documents WHERE scope_id=(SELECT id FROM content_scopes WHERE path_key=$key) AND $reset=1;
                """;
            foreach (var (name, value) in new (string, object)[] { ("$path",path),("$key",key),("$prefix",FilePaths.Prefix(key)),("$enabled",enabled ? 1 : 0),("$encoding",encoding),("$extensions",extensions),("$volume",root?.VolumeId ?? old?.VolumeId ?? "") }) c.Parameters.AddWithValue(name,value);
            c.Parameters.AddWithValue("$reset", rebuild || old?.EncodingName != encoding || (old != null && old.VolumeId != (root?.VolumeId ?? old.VolumeId)) ? 1 : 0);
            c.ExecuteNonQuery(); tx.Commit();
        }
        SynchronizeContent();
    }

    public void RemoveContentScope(long id)
    {
        Execute("DELETE FROM content_scopes WHERE id=$id", ("$id",id)); SynchronizeContent();
    }

    private void SynchronizeContent()
    {
        if (deferNameMaintenance) return;
        if(BodyOnly)
        {
            Execute($"""
                DELETE FROM files WHERE id IN (
                    SELECT f.id FROM files f JOIN roots r ON r.id=f.root_id
                    WHERE NOT EXISTS(SELECT 1 FROM content_scopes s WHERE s.id={BestScope} AND s.enabled=1 AND content_supported(f.name,s.text_extensions)));
                """);
        }
        if (!ContentScopes().Any(s=>s.Enabled))
        {
            Execute("DELETE FROM content_documents");
            return;
        }
        Execute($"""
            DELETE FROM content_documents WHERE file_id IN (
                SELECT f.id FROM files f JOIN roots r ON r.id=f.root_id WHERE r.enabled=0 OR f.is_directory=1 OR NOT path_allowed(f.path)
                OR content_documents.scope_id IS NOT {BestScope}
                OR NOT EXISTS(SELECT 1 FROM content_scopes s WHERE s.id=content_documents.scope_id AND s.enabled=1 AND content_supported(f.name,s.text_extensions)));
            INSERT OR IGNORE INTO content_documents(file_id,revision,request_id,scope_id)
                SELECT f.id,f.revision,lower(hex(randomblob(16))),s.id FROM files f JOIN roots r ON r.id=f.root_id
                JOIN content_scopes s ON s.id={BestScope}
                WHERE r.enabled=1 AND s.enabled=1 AND f.is_directory=0 AND path_allowed(f.path) AND content_supported(f.name,s.text_extensions);
            """);
    }
}
