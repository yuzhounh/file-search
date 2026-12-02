using System.Text;
using Microsoft.Data.Sqlite;
using FileSearch.Contracts;

namespace FileSearch.Core;

public sealed partial class IndexStore
{
    private readonly string connectionString;
    public string DataDirectory { get; }
    public bool BodyOnly { get; }
    private string[] excludedPaths = [];
    private readonly string dataKey;

    public IndexStore(string databasePath, bool bodyOnly = false)
    {
        BodyOnly=bodyOnly;
        var path = System.IO.Path.GetFullPath(databasePath);
        DataDirectory = System.IO.Path.GetDirectoryName(path)!;
        dataKey = FilePaths.Key(DataDirectory);
        System.IO.Directory.CreateDirectory(DataDirectory);
        connectionString = new SqliteConnectionStringBuilder { DataSource = path, ForeignKeys = true, DefaultTimeout = 5 }.ToString();
        using var db = Open();
        using var command = db.CreateCommand();
        command.CommandText = """
            PRAGMA journal_mode=WAL;
            CREATE TABLE IF NOT EXISTS roots(id INTEGER PRIMARY KEY, path TEXT NOT NULL, path_key TEXT NOT NULL UNIQUE, state TEXT NOT NULL DEFAULT '等待扫描');
            CREATE TABLE IF NOT EXISTS files(id INTEGER PRIMARY KEY, root_id INTEGER NOT NULL REFERENCES roots(id) ON DELETE CASCADE,
                path TEXT NOT NULL, path_key TEXT NOT NULL UNIQUE, name TEXT NOT NULL, name_key TEXT NOT NULL,
                size INTEGER NOT NULL, modified INTEGER NOT NULL, generation TEXT NOT NULL);
            CREATE INDEX IF NOT EXISTS ix_files_root ON files(root_id);
            CREATE INDEX IF NOT EXISTS ix_files_name ON files(name_key);
            """;
        command.ExecuteNonQuery();
        command.CommandText = BodyOnly
            ? "DROP TRIGGER IF EXISTS files_ai; DROP TRIGGER IF EXISTS files_ad; DROP TRIGGER IF EXISTS files_au; DROP TABLE IF EXISTS names;"
            : """
            CREATE VIRTUAL TABLE IF NOT EXISTS names USING fts5(name_key, content='files', content_rowid='id', tokenize='trigram');
            CREATE TRIGGER IF NOT EXISTS files_ai AFTER INSERT ON files BEGIN INSERT INTO names(rowid,name_key) VALUES(new.id,new.name_key); END;
            CREATE TRIGGER IF NOT EXISTS files_ad AFTER DELETE ON files BEGIN INSERT INTO names(names,rowid,name_key) VALUES('delete',old.id,old.name_key); END;
            CREATE TRIGGER IF NOT EXISTS files_au AFTER UPDATE OF name_key ON files WHEN old.name_key IS NOT new.name_key BEGIN
                INSERT INTO names(names,rowid,name_key) VALUES('delete',old.id,old.name_key);
                INSERT INTO names(rowid,name_key) VALUES(new.id,new.name_key); END;
            """;
        command.ExecuteNonQuery();
        MigrateContent(db);
        MigrateCatalog(db);
        MigrateNative(db);
        MigratePreferences(db);
        MigrateLegacyFilters(db);
        MigrateOpenFormats(db);
        MigrateMailFilters(db);
        MigrateNamePolicy(db);
        MigrateVolumePolicy(db);
        using (var work = db.CreateCommand())
        {
            work.CommandText = """
                CREATE TABLE IF NOT EXISTS native_import_work(
                    root_id INTEGER PRIMARY KEY REFERENCES roots(id) ON DELETE CASCADE,
                    cache_path TEXT NOT NULL,policy INTEGER NOT NULL,checkpoint TEXT NOT NULL,
                    full INTEGER NOT NULL,generation TEXT NOT NULL,after_id TEXT NOT NULL DEFAULT '',
                    processed INTEGER NOT NULL DEFAULT 0,prune_after INTEGER NOT NULL DEFAULT 0);
                CREATE TABLE IF NOT EXISTS name_cleanup_work(
                    id INTEGER PRIMARY KEY CHECK(id=1),policy INTEGER NOT NULL,after_id INTEGER NOT NULL,processed INTEGER NOT NULL);
                """;
            work.ExecuteNonQuery();
        }
        ReloadExclusions();
        ReloadNamePolicy();
        EnsureUnifiedStorage();
    }

    internal SqliteConnection Open()
    {
        var db = FileSearch.Ntfs.SqliteWorkScope.Open(connectionString);
        try
        {
        // Query-side tuning for the large name index (per connection; WAL stays persistent).
        using (var pragma = db.CreateCommand())
        {
            pragma.CommandText = "PRAGMA synchronous=NORMAL;PRAGMA cache_size=-32768;PRAGMA mmap_size=268435456;PRAGMA journal_size_limit=67108864;";
            pragma.ExecuteNonQuery();
        }
        db.CreateFunction<string, string, bool>("content_supported", ContentPolicy.Supported, isDeterministic: true);
        db.CreateFunction<string, bool>("path_allowed", IsPathAllowed);
        db.CreateFunction<string, bool>("path_key_allowed", IsKeyAllowed);
        db.CreateFunction<string, bool, bool>("entry_allowed", IsEntryAllowed);
        db.CreateFunction<string,string,string,long?>("unified_content_scope",UnifiedContentScope);
        db.CreateFunction<string, string>("parent_key", path => FilePaths.Key(Path.GetDirectoryName(path) ?? path), isDeterministic: true);
        return db;
        }
        catch { db.Dispose(); throw; }
    }

    public IReadOnlyList<SearchRoot> Roots(bool includeCounts = false)
    {
        using var db = Open();
        using var command = db.CreateCommand();
        // Configuration and hotplug checks must never enumerate the file catalog.
        var counts = includeCounts ? "LEFT JOIN (SELECT root_id,sum(CASE WHEN is_directory=0 THEN 1 ELSE 0 END) AS files,sum(CASE WHEN is_directory=1 THEN 1 ELSE 0 END) AS dirs FROM files GROUP BY root_id) c ON c.root_id=r.id" : "";
        command.CommandText = $"""
            SELECT r.id,r.path,r.state,{(includeCounts ? "coalesce(c.files,0)" : "0")},r.content_enabled,r.text_encoding,r.text_extensions,r.enabled,r.kind,r.volume_id,r.label,{(includeCounts ? "coalesce(c.dirs,0)" : "0")},r.online,r.last_path
            FROM roots r
            {counts}
            ORDER BY r.path_key
            """;
        using var reader = command.ExecuteReader();
        var roots = new List<SearchRoot>();
        while (reader.Read()) roots.Add(new(reader.GetInt64(0), reader.GetString(1), reader.GetString(2), reader.GetInt64(3), reader.GetBoolean(4), reader.GetString(5), reader.GetString(6), "", reader.GetBoolean(7), reader.GetString(8), reader.GetString(9), reader.GetString(10), reader.GetInt64(11),reader.GetBoolean(12),reader.GetString(13),includeCounts));
        for (var i = 0; i < roots.Count; i++)
            if (includeCounts && roots[i].ContentEnabled) roots[i] = roots[i] with { ContentSummary = ContentStatistics(roots[i].Id).Summary };
        return roots;
    }

    public SearchRoot AddRoot(string path)
    {
        path = FilePaths.Normalize(path);
        if (!System.IO.Directory.Exists(path)) throw new IOException("目录不存在或暂时无法访问。");
        if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0) throw new IOException("请选择实际文件夹，不使用链接或重解析目录作为范围。");
        if (FilePaths.Within(path, DataDirectory)) throw new IOException("不能索引程序自身的数据目录。");
        if (Roots().Any(r => FilePaths.Within(path, r.Path) || FilePaths.Within(r.Path, path)))
            throw new InvalidOperationException("此文件夹已被现有范围覆盖，或与已有子文件夹重叠。");
        using var db = Open();
        using var command = db.CreateCommand();
        command.CommandText = "INSERT INTO roots(path,path_key) VALUES($path,$key) RETURNING id";
        command.Parameters.AddWithValue("$path", path);
        command.Parameters.AddWithValue("$key", FilePaths.Key(path));
        return new(Convert.ToInt64(command.ExecuteScalar()), path, "等待扫描", 0);
    }

    public void RemoveRoot(long id) => Execute("DELETE FROM roots WHERE id=$id", ("$id", id));
    public void SetState(long id, string state) => Execute("UPDATE roots SET state=$state WHERE id=$id", ("$id", id), ("$state", state));

    public void Upsert(long rootId, IReadOnlyList<FileEntry> entries, string generation, bool forceContent = false)
    {
        if (entries.Count == 0) return;
        var bodyScopes=BodyOnly ? ContentScopes() : null;
        using var db = Open();
        using var transaction = db.BeginTransaction();
        using var command = db.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            INSERT INTO files(root_id,path,path_key,name,name_key,size,modified,generation,is_directory,parent_key)
            VALUES($root,$path,$key,$name,$nameKey,$size,$modified,$generation,$directory,$parent)
            ON CONFLICT(path_key) DO UPDATE SET path=excluded.path,name=excluded.name,name_key=excluded.name_key,
                size=excluded.size,modified=excluded.modified,generation=excluded.generation,is_directory=excluded.is_directory,parent_key=excluded.parent_key,
                metadata_known=1,ntfs_id=NULL,ntfs_usn=NULL,
                revision=files.revision+CASE WHEN files.size<>excluded.size OR files.modified<>excluded.modified OR files.path<>excluded.path OR files.is_directory<>excluded.is_directory OR $force=1 THEN 1 ELSE 0 END;
            """;
        foreach (var parameter in new[] { "$root", "$path", "$key", "$name", "$nameKey", "$size", "$modified", "$generation", "$directory", "$parent" })
            command.Parameters.AddWithValue(parameter, "");
        command.Parameters.AddWithValue("$force", forceContent ? 1 : 0);
        command.Prepare();
        foreach (var entry in entries)
        {
            if (!IsEntryAllowed(entry.Path, entry.IsDirectory) || BodyOnly && (entry.IsDirectory || !IsBodyFileAllowed(entry.Path,bodyScopes))) continue;
            command.Parameters["$root"].Value = rootId;
            command.Parameters["$path"].Value = entry.Path;
            command.Parameters["$key"].Value = FilePaths.Key(entry.Path);
            command.Parameters["$name"].Value = entry.Name;
            command.Parameters["$nameKey"].Value = entry.Name.ToUpperInvariant();
            command.Parameters["$size"].Value = entry.Size;
            command.Parameters["$modified"].Value = entry.ModifiedUtcTicks;
            command.Parameters["$generation"].Value = generation;
            command.Parameters["$directory"].Value = entry.IsDirectory ? 1 : 0;
            command.Parameters["$parent"].Value = FilePaths.Key(Path.GetDirectoryName(entry.Path) ?? entry.Path);
            command.ExecuteNonQuery();
        }
        transaction.Commit();
    }

    public void Prune(long rootId, string path, string generation) => Execute("""
        DELETE FROM files WHERE root_id=$id AND generation<>$generation
        AND (path_key=$key OR substr(path_key,1,length($prefix))=$prefix)
        """, ("$id", rootId), ("$generation", generation), ("$key", FilePaths.Key(path)), ("$prefix", FilePaths.Prefix(FilePaths.Key(path))));

    public void RemovePath(long rootId, string path) => Execute("""
        DELETE FROM files WHERE root_id=$id AND (path_key=$key OR substr(path_key,1,length($prefix))=$prefix)
        """, ("$id", rootId), ("$key", FilePaths.Key(path)), ("$prefix", FilePaths.Prefix(FilePaths.Key(path))));

    public SearchPage Search(string query, long? rootId = null, int limit = 500, CancellationToken token = default, bool includeContent = false, string? scopePath = null, SearchCursor? cursor = null,
        SearchSort sort = SearchSort.Name, bool descending = false)
    {
        token.ThrowIfCancellationRequested();
        query = query.Trim().ToUpperInvariant();
        if (limit is < 1 or > 5000) throw new ArgumentOutOfRangeException(nameof(limit));
        if (!Enum.IsDefined(sort)) throw new ArgumentOutOfRangeException(nameof(sort));
        if (cursor != null && (cursor.Sort != sort || cursor.Descending != descending))
            throw new ArgumentException("排序已改变，请从第一页开始。");
        using var db = Open();
        // This handler runs inside SQLite, including scans/sorts before the first row.
        // It does not race disposal or interrupt another connection in the pool.
        SQLitePCL.raw.sqlite3_progress_handler(db.Handle, 1000, _ => token.IsCancellationRequested ? 1 : 0, null);
        try
        {
        using var command = db.CreateCommand();
        var useFts = query.EnumerateRunes().Count() >= 3;
        var scopeKey = scopePath == null ? "" : FilePaths.Key(scopePath);
        var content = includeContent && query.Length > 0;
        var contentPredicate = content ? $"""
            c.state IN ('ready','partial') AND c.revision=f.revision AND c.extractor_version=$version
            AND s.enabled=1 AND s.id={BestScope} AND content_supported(f.name,s.text_extensions)
            AND instr(c.text_key,$body)>0
            """ : "0";
        var candidates = useFts && BodyOnly ? "WITH candidates(id) AS (SELECT rowid FROM content_fts WHERE content_fts MATCH $match)," : useFts ? $"""
            WITH candidates(id) AS (
                SELECT rowid FROM names WHERE names MATCH $match
                {(content ? "UNION SELECT rowid FROM content_fts WHERE content_fts MATCH $match" : "")}
            ),
            """ : "WITH ";
        var textKey = sort == SearchSort.Path ? "directory_key" : "name_key";
        var numeric = sort is SearchSort.Size or SearchSort.Modified or SearchSort.Source;
        var value = sort switch { SearchSort.Size => "size", SearchSort.Modified => "modified", SearchSort.Source => "source_order", _ => textKey };
        var unknown = sort switch { SearchSort.Size => "CASE WHEN metadata_known=0 OR is_directory=1 THEN 1 ELSE 0 END", SearchSort.Modified => "CASE WHEN metadata_known=0 THEN 1 ELSE 0 END", _ => "0" };
        var direction = descending ? "DESC" : "ASC";
        var comparison = descending ? "<" : ">";
        var hasUnknown = sort is SearchSort.Size or SearchSort.Modified;
        var after = cursor == null ? "1" : hasUnknown
            ? $"unknown_value>$unknown OR (unknown_value=$unknown AND (sort_value {comparison} $after OR (sort_value=$after AND path_key {comparison} $path)))"
            : $"sort_value {comparison} $after OR (sort_value=$after AND path_key {comparison} $path)";
        command.CommandText = $"""
            {candidates}
            matches AS (
                SELECT f.path,f.name,f.size,f.modified,f.is_directory,f.name_key,f.path_key,f.metadata_known,
                    f.parent_key AS directory_key,r.volume_id,r.label,r.online,
                    CASE WHEN r.online=0 THEN rtrim(r.last_path,'\')||substr(f.path,length(rtrim(r.path,'\'))+1) ELSE f.path END AS display_path,
                    CASE WHEN instr(f.name_key,$query)>0 THEN 0 ELSE 1 END AS source_order,
                    {(content ? "CASE WHEN instr(f.name_key,$query)>0 THEN '文件名' WHEN c.state='partial' THEN '正文（部分）' ELSE '正文' END" : "'文件名'")} AS source
                FROM {(useFts ? "candidates candidate JOIN files f ON f.id=candidate.id" : sort == SearchSort.Name ? "files f INDEXED BY ix_files_name_path" : "files f")}
                JOIN roots r ON r.id=f.root_id
                {(content ? "LEFT JOIN content_documents c ON c.file_id=f.id LEFT JOIN content_scopes s ON s.id=c.scope_id" : "")}
                WHERE ({(BodyOnly ? contentPredicate : $"instr(f.name_key,$query)>0 OR ({contentPredicate})")})
                    AND r.enabled=1 AND entry_allowed(f.path,f.is_directory)
                    {(rootId.HasValue ? "AND f.root_id=$root" : "")}
                    AND ($scope='' OR f.path_key=$scope OR substr(f.path_key,1,length($prefix))=$prefix)
            ), ordered AS (SELECT *,{unknown} AS unknown_value,{value} AS sort_value FROM matches)
            SELECT path,name,size,modified,is_directory,metadata_known,source,sort_value,path_key,unknown_value,volume_id,label,online,display_path
            FROM ordered
            WHERE {after}
            ORDER BY {(hasUnknown ? "unknown_value ASC," : "")}sort_value {direction},path_key {direction}
            LIMIT $limit
            """;
        command.Parameters.AddWithValue("$query", query);
        command.Parameters.AddWithValue("$body", ContentPolicy.NormalizeText(query));
        command.Parameters.AddWithValue("$version", ContentPolicy.Version);
        command.Parameters.AddWithValue("$limit", limit + 1);
        command.Parameters.AddWithValue("$scope", scopeKey);
        command.Parameters.AddWithValue("$prefix", scopeKey.Length == 0 ? "" : FilePaths.Prefix(scopeKey));
        command.Parameters.AddWithValue("$unknown", cursor?.Unknown ?? 0);
        command.Parameters.AddWithValue("$after", numeric ? (object)(cursor?.Value ?? 0) : cursor?.NameKey ?? "");
        command.Parameters.AddWithValue("$path", cursor?.PathKey ?? "");
        if (useFts) command.Parameters.AddWithValue("$match", "\"" + query.Replace("\"", "\"\"") + "\"");
        if (rootId.HasValue) command.Parameters.AddWithValue("$root", rootId.Value);
        var results = new List<FileEntry>();
        SearchCursor? next = null;
        bool more = false;
        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
            token.ThrowIfCancellationRequested();
            if (results.Count == limit) { more = true; break; }
            results.Add(new(reader.GetString(0), reader.GetString(1), reader.GetInt64(2), reader.GetInt64(3), BodyOnly ? "正文" : reader.GetString(6), reader.GetBoolean(4),reader.GetBoolean(5),reader.GetString(10),reader.GetString(11),!reader.GetBoolean(12),reader.GetString(13)));
            next = new(0, numeric ? "" : reader.GetString(7), reader.GetString(8), numeric ? reader.GetInt64(7) : 0,
                reader.GetInt32(9), sort, descending);
        }
        return new(results, more, null, more ? next : null);
        }
        catch (SqliteException) when (token.IsCancellationRequested) { throw new OperationCanceledException(token); }
        finally { SQLitePCL.raw.sqlite3_progress_handler(db.Handle, 0, null, null); }
    }

    private void Execute(string sql, params (string Name, object Value)[] parameters)
    {
        using var db = Open();
        using var command = db.CreateCommand();
        command.CommandText = sql;
        foreach (var (name, value) in parameters) command.Parameters.AddWithValue(name, value);
        command.ExecuteNonQuery();
    }

}
