using Microsoft.Data.Sqlite;
using System.Text;
using FileSearch.Contracts;

namespace FileSearch.Core;

public sealed partial class IndexStore
{
    private static void MigrateContent(SqliteConnection db)
    {
        using var version = db.CreateCommand();
        version.CommandText = "PRAGMA user_version";
        var current = Convert.ToInt32(version.ExecuteScalar());
        if (current > 10) throw new InvalidOperationException("索引库版本比程序新，请使用匹配版本的程序。");
        if (current >= 2) return;
        using var transaction = db.BeginTransaction();
        using var command = db.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = $"""
            ALTER TABLE roots ADD COLUMN content_enabled INTEGER NOT NULL DEFAULT 0;
            ALTER TABLE roots ADD COLUMN text_encoding TEXT NOT NULL DEFAULT 'auto';
            ALTER TABLE roots ADD COLUMN text_extensions TEXT NOT NULL DEFAULT '{ContentPolicy.DefaultTextExtensions}';
            ALTER TABLE files ADD COLUMN revision INTEGER NOT NULL DEFAULT 0;
            CREATE TABLE content_settings(id INTEGER PRIMARY KEY CHECK(id=1),paused INTEGER NOT NULL DEFAULT 0);
            INSERT INTO content_settings(id) VALUES(1);
            CREATE TABLE content_documents(file_id INTEGER PRIMARY KEY REFERENCES files(id) ON DELETE CASCADE,
                revision INTEGER NOT NULL, request_id TEXT NOT NULL, state TEXT NOT NULL DEFAULT 'pending',
                text_key TEXT NOT NULL DEFAULT '',reason TEXT NOT NULL DEFAULT '',encoding TEXT NOT NULL DEFAULT '',
                extractor_version TEXT NOT NULL DEFAULT '{ContentPolicy.Version}',attempts INTEGER NOT NULL DEFAULT 0,
                next_attempt INTEGER NOT NULL DEFAULT 0,indexed_at INTEGER NOT NULL DEFAULT 0);
            CREATE INDEX ix_content_pending ON content_documents(state,next_attempt,file_id);
            CREATE VIRTUAL TABLE content_fts USING fts5(text_key,content='content_documents',content_rowid='file_id',tokenize='trigram');
            CREATE TRIGGER content_ai AFTER INSERT ON content_documents BEGIN INSERT INTO content_fts(rowid,text_key) VALUES(new.file_id,new.text_key); END;
            CREATE TRIGGER content_ad AFTER DELETE ON content_documents BEGIN INSERT INTO content_fts(content_fts,rowid,text_key) VALUES('delete',old.file_id,old.text_key); END;
            CREATE TRIGGER content_au AFTER UPDATE OF text_key ON content_documents WHEN old.text_key IS NOT new.text_key BEGIN
                INSERT INTO content_fts(content_fts,rowid,text_key) VALUES('delete',old.file_id,old.text_key);
                INSERT INTO content_fts(rowid,text_key) VALUES(new.file_id,new.text_key); END;
            CREATE TRIGGER files_content_ai AFTER INSERT ON files BEGIN
                INSERT INTO content_documents(file_id,revision,request_id)
                SELECT new.id,new.revision,lower(hex(randomblob(16))) FROM roots r
                WHERE r.id=new.root_id AND r.content_enabled=1 AND content_supported(new.name,r.text_extensions);
            END;
            CREATE TRIGGER files_content_au AFTER UPDATE OF revision ON files WHEN old.revision<>new.revision BEGIN
                DELETE FROM content_documents WHERE file_id=new.id;
                INSERT INTO content_documents(file_id,revision,request_id)
                SELECT new.id,new.revision,lower(hex(randomblob(16))) FROM roots r
                WHERE r.id=new.root_id AND r.content_enabled=1 AND content_supported(new.name,r.text_extensions);
            END;
            PRAGMA user_version=2;
            """;
        command.ExecuteNonQuery();
        transaction.Commit();
    }

    public void ConfigureContent(long rootId, bool enabled, string encodingName, string textExtensions, bool rebuild = false)
    {
        var root = Roots().SingleOrDefault(r => r.Id == rootId) ?? throw new InvalidOperationException("搜索范围已移除。");
        SetContentScope(root.Path, enabled, encodingName, textExtensions, rebuild);
        Execute("UPDATE roots SET content_enabled=$enabled,text_encoding=$encoding,text_extensions=$extensions WHERE id=$id", ("$enabled",enabled ? 1 : 0),("$encoding",encodingName),("$extensions",ContentPolicy.NormalizeExtensions(textExtensions)),("$id",rootId));
    }

    public bool HasContentScopes => NameIndexPolicy.Unified
        ? NameIndexPolicy.Rules.Any(rule => rule.Include && rule.Content == "body" && !rule.FoldersOnly)
        : ContentScopes().Any(scope => scope.Enabled);

    public ContentStats ContentStatistics(long? rootId = null)
    {
        using var db = Open();
        using var command = db.CreateCommand();
        command.CommandText = """
            SELECT (SELECT count(*) FROM content_scopes WHERE enabled=1),
                coalesce(sum(c.state='ready'),0),coalesce(sum(c.state='partial'),0),
                coalesce(sum(c.state IN ('pending','running','deferred')),0),
                coalesce(sum(c.state NOT IN ('ready','partial','pending','running','deferred')),0)
            FROM content_documents c JOIN files f ON f.id=c.file_id JOIN roots r ON r.id=f.root_id
            WHERE r.enabled=1 AND ($root IS NULL OR r.id=$root)
            """;
        command.Parameters.AddWithValue("$root", (object?)rootId ?? DBNull.Value);
        using var reader = command.ExecuteReader();
        reader.Read();
        var enabled=NameIndexPolicy.Unified?NameIndexPolicy.Rules.LongCount(r=>r.Include&&r.Content=="body"&&!r.FoldersOnly):reader.GetInt64(0);
        return new(enabled, reader.GetInt64(1), reader.GetInt64(2), reader.GetInt64(3), reader.GetInt64(4));
    }

    public IReadOnlyList<ContentProblem> ContentProblems(long rootId)
    {
        using var db = Open();
        using var command = db.CreateCommand();
        command.CommandText = "SELECT f.path,c.state,c.reason FROM content_documents c JOIN files f ON f.id=c.file_id WHERE f.root_id=$root AND c.state NOT IN ('ready','pending','running') ORDER BY f.path_key LIMIT 500";
        command.Parameters.AddWithValue("$root", rootId);
        using var reader = command.ExecuteReader();
        var result = new List<ContentProblem>();
        while (reader.Read()) result.Add(new(reader.GetString(0), StateLabel(reader.GetString(1)), reader.GetString(2)));
        return result;
    }

    public static string StateLabel(string state) => state switch
    {
        "ready" => "完成", "partial" => "部分索引", "pending" => "等待", "running" => "提取中",
        "deferred" => "待读取（请刷新）", "no_text" => "无可提取文字", "password" => "需要密码",
        "skipped" => "已跳过", "unavailable" => "解析器不可用", _ => "失败"
    };

    public bool ContentPaused
    {
        get { using var db = Open(); using var c = db.CreateCommand(); c.CommandText = "SELECT paused FROM content_settings WHERE id=1"; return Convert.ToBoolean(c.ExecuteScalar()); }
    }
    public void SetContentPaused(bool paused) => Execute("UPDATE content_settings SET paused=$value WHERE id=1", ("$value", paused ? 1 : 0));

    public void RecoverContentJobs()
    {
        Execute("""
            UPDATE content_documents SET state='pending',reason='上次提取中断，继续排队' WHERE state='running';
            UPDATE content_documents SET state='pending',text_key='',request_id=lower(hex(randomblob(16))),
                extractor_version=$version,attempts=0,next_attempt=0 WHERE extractor_version<>$version;
            """, ("$version", ContentPolicy.Version));
    }

    public void RetryDeferredContent(long rootId) => Execute("""
        UPDATE content_documents SET state='pending',attempts=0,next_attempt=0
        WHERE state='deferred' AND file_id IN (SELECT id FROM files WHERE root_id=$id)
        """, ("$id", rootId));

    private const string EligibleContentJobs = """
        FROM content_documents c JOIN files f ON f.id=c.file_id JOIN roots r ON r.id=f.root_id JOIN content_scopes s ON s.id=c.scope_id
        WHERE c.state='pending' AND r.enabled=1 AND r.online=1 AND s.enabled=1 AND f.metadata_known=1 AND r.state NOT LIKE '离线%'
            AND entry_allowed(f.path,f.is_directory) AND s.id=COALESCE(unified_content_scope(f.path,r.volume_id,r.path),s.id)
        """;

    internal TimeSpan NextContentWake()
    {
        using var db = Open();
        using var command = db.CreateCommand();
        command.CommandText = "SELECT MIN(c.next_attempt) " + EligibleContentJobs;
        if (command.ExecuteScalar() is not long due) return Timeout.InfiniteTimeSpan;
        return TimeSpan.FromTicks(Math.Clamp(due - DateTime.UtcNow.Ticks, 0, TimeSpan.FromMilliseconds(int.MaxValue).Ticks));
    }

    public ContentJob? TakeContentJob()
    {
        if (ContentPaused) return null;
        using var db = Open();
        using var command = db.CreateCommand();
        command.CommandText = "SELECT f.id,r.id,f.path,r.path,f.revision,c.request_id,f.size,f.modified,s.text_encoding,s.text_extensions,s.id "
            + EligibleContentJobs + " AND c.next_attempt<=$now ORDER BY c.file_id LIMIT 1";
        command.Parameters.AddWithValue("$now", DateTime.UtcNow.Ticks);
        ContentJob? job;
        using (var reader = command.ExecuteReader())
        {
            if (!reader.Read()) return null;
            job = new(reader.GetInt64(0), reader.GetInt64(1), reader.GetString(2), reader.GetString(3), reader.GetInt64(4), reader.GetString(5), reader.GetInt64(6), reader.GetInt64(7), reader.GetString(8), reader.GetString(9), reader.GetInt64(10));
        }
        command.CommandText = "UPDATE content_documents SET state='running' WHERE file_id=$id AND request_id=$request AND state='pending'";
        command.Parameters.Clear();
        command.Parameters.AddWithValue("$id", job.FileId);
        command.Parameters.AddWithValue("$request", job.RequestId);
        return command.ExecuteNonQuery() == 1 ? job : null;
    }

    public void ReleaseContentJob(ContentJob job) => Execute("UPDATE content_documents SET state='pending' WHERE file_id=$id AND request_id=$request AND state='running'", ("$id", job.FileId), ("$request", job.RequestId));

    public bool CompleteContentJob(ContentJob job, ExtractionResult result)
    {
        using (var guardDb = Open())
        using (var guard = guardDb.CreateCommand())
        {
            guard.CommandText = "SELECT count(*) FROM content_documents c JOIN files f ON f.id=c.file_id JOIN roots r ON r.id=f.root_id JOIN content_scopes s ON s.id=c.scope_id WHERE c.file_id=$id AND c.request_id=$request AND c.state='running' AND c.revision=$revision AND f.revision=$revision AND f.path=$path AND r.enabled=1 AND r.online=1 AND s.enabled=1 AND s.id=COALESCE(unified_content_scope(f.path,r.volume_id,r.path),s.id)";
            guard.Parameters.AddWithValue("$id", job.FileId);
            guard.Parameters.AddWithValue("$request", job.RequestId);
            guard.Parameters.AddWithValue("$revision", job.Revision);
            guard.Parameters.AddWithValue("$path", job.Path);
            if (Convert.ToInt64(guard.ExecuteScalar()) == 0) return false;
        }
        // Metadata reads are bounded; extraction never holds the writer transaction.
        if (!Directory.Exists(job.RootPath))
        {
            SetState(job.RootId, "离线／不可访问；保留旧索引");
            ReleaseContentJob(job);
            return false;
        }
        try
        {
            _ = File.GetAttributes(job.Path);
            var current = new FileInfo(job.Path);
            if (current.Length != job.Size || current.LastWriteTimeUtc.Ticks != job.Modified || result.State == "changed")
            {
                Upsert(job.RootId, [IndexScanner.ReadEntry(job.Path)], Guid.NewGuid().ToString("N"), forceContent: true);
                return false;
            }
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException) { RemovePath(job.RootId, job.Path); return false; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        { result = new("failed", Reason: $"无法核对文件状态：{ex.Message}", Transient: true); }
        if (result.State is "ready" or "partial" && (result.SourceSize != job.Size || result.SourceModified != job.Modified))
        { ReleaseContentJob(job); return false; }
        using var db = Open();
        using var command = db.CreateCommand();
        command.CommandText = """
            UPDATE content_documents SET state=CASE WHEN $transient=1 THEN CASE WHEN attempts<2 THEN 'pending' ELSE 'deferred' END ELSE $state END,
                text_key=$text,reason=$reason,encoding=$encoding,indexed_at=$now,
                attempts=attempts+CASE WHEN $transient=1 THEN 1 ELSE 0 END,next_attempt=$retry
            WHERE file_id=$id AND request_id=$request AND revision=$revision AND state='running' AND extractor_version=$version
                AND EXISTS(SELECT 1 FROM files f JOIN roots r ON r.id=f.root_id WHERE f.id=$id AND f.revision=$revision AND r.enabled=1)
            """;
        var terminal = result.State is "ready" or "partial" or "no_text" or "password" or "skipped" or "failed" or "unavailable" ? result.State : "failed";
        foreach (var (name, value) in new (string, object)[] {
            ("$transient",result.Transient ? 1 : 0),("$state",terminal),
            ("$text",terminal is "ready" or "partial" ? ContentPolicy.NormalizeText(result.Text) : ""),
            ("$reason",result.Reason),("$encoding",result.EncodingName),("$now",DateTime.UtcNow.Ticks),
            ("$retry",DateTime.UtcNow.AddSeconds(2).Ticks),("$id",job.FileId),("$request",job.RequestId),("$revision",job.Revision),("$version",ContentPolicy.Version) })
            command.Parameters.AddWithValue(name, value);
        return command.ExecuteNonQuery() == 1;
    }


}
