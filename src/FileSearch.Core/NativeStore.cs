using FileSearch.Ntfs;
using Microsoft.Data.Sqlite;

namespace FileSearch.Core;

public sealed partial class IndexStore
{
    private static void MigrateNative(SqliteConnection db)
    {
        using var c=db.CreateCommand(); c.CommandText="PRAGMA user_version";
        if (Convert.ToInt32(c.ExecuteScalar())>=4) return;
        using var tx=db.BeginTransaction(); c.Transaction=tx;
        c.CommandText="""
            ALTER TABLE files ADD COLUMN ntfs_id TEXT;
            ALTER TABLE files ADD COLUMN ntfs_usn INTEGER;
            ALTER TABLE files ADD COLUMN metadata_known INTEGER NOT NULL DEFAULT 1;
            ALTER TABLE files ADD COLUMN metadata_retry INTEGER NOT NULL DEFAULT 0;
            CREATE INDEX ix_files_ntfs ON files(root_id,ntfs_id);
            CREATE INDEX ix_files_unknown_legacy ON files(id) WHERE metadata_known=0 AND ntfs_id IS NULL;
            ALTER TABLE catalog_settings ADD COLUMN revision INTEGER NOT NULL DEFAULT 0;
            CREATE TABLE native_state(root_id INTEGER PRIMARY KEY REFERENCES roots(id) ON DELETE CASCADE,
                cache_path TEXT NOT NULL,imported INTEGER NOT NULL DEFAULT 0,policy_revision INTEGER NOT NULL DEFAULT -1,
                checkpoint TEXT NOT NULL DEFAULT '');
            PRAGMA user_version=4;
            """;
        c.ExecuteNonQuery(); tx.Commit();
    }
    public string? NativeCachePath(long rootId)
    {
        using var db=Open(); using var c=db.CreateCommand(); c.CommandText="SELECT cache_path FROM native_state WHERE root_id=$id";
        c.Parameters.AddWithValue("$id",rootId); return c.ExecuteScalar() as string;
    }
    public void SaveNativeCache(long rootId,string path) => Execute("""
        INSERT INTO native_state(root_id,cache_path) VALUES($id,$path)
        ON CONFLICT(root_id) DO UPDATE SET cache_path=excluded.cache_path,imported=0
        """,("$id",rootId),("$path",path));
    public void InvalidateNative(long rootId) => Execute("UPDATE native_state SET imported=0 WHERE root_id=$id; DELETE FROM native_import_work WHERE root_id=$id",("$id",rootId));

    public bool CanResumeNative(long rootId,string path,DiskSnapshot snapshot)
    {
        using var db=Open(); using var c=db.CreateCommand();
        c.CommandText="SELECT EXISTS(SELECT 1 FROM native_import_work WHERE root_id=$id AND cache_path=$path AND policy=(SELECT revision FROM catalog_settings WHERE id=1) AND checkpoint=$checkpoint)";
        c.Parameters.AddWithValue("$id",rootId); c.Parameters.AddWithValue("$path",path);
        c.Parameters.AddWithValue("$checkpoint",System.Text.Json.JsonSerializer.Serialize(snapshot.Checkpoint));
        return Convert.ToBoolean(c.ExecuteScalar());
    }

    public long ImportNative(SearchRoot root,NativeIndexSession session,CancellationToken token,
        Action<long, long>? progress = null, Action? finalizing = null)
    {
        using var scope=new SqliteWorkScope(token);
        try { return ImportNativeCore(root,session,token,progress,finalizing); }
        catch(SqliteException) when(token.IsCancellationRequested) { throw new OperationCanceledException(token); }
    }

    private long ImportNativeCore(SearchRoot root,NativeIndexSession session,CancellationToken token,
        Action<long,long>? progress,Action? finalizing)
    {
        token.ThrowIfCancellationRequested();
        using var db=Open(); using var c=db.CreateCommand();
        c.CommandText="SELECT EXISTS(SELECT 1 FROM roots WHERE id=$root AND path=$path AND enabled=1)";
        c.Parameters.AddWithValue("$root",root.Id); c.Parameters.AddWithValue("$path",root.Path);
        if (!Convert.ToBoolean(c.ExecuteScalar())) return 0;
        if (!session.Snapshot.EnumerationComplete || !session.Snapshot.PathsReady || !session.Snapshot.CaughtUp || session.Snapshot.HasUnreliableChanges ||
            FilePaths.Key(session.Snapshot.Volume.RootPath)!=FilePaths.Key(root.Path))
            throw new InvalidDataException("NTFS 缓存尚未完成，或与索引范围不匹配。");
        c.Parameters.Clear();
        c.CommandText="SELECT revision FROM catalog_settings WHERE id=1"; var policy=Convert.ToInt64(c.ExecuteScalar());
        c.CommandText="SELECT imported=1 AND policy_revision=$policy AND cache_path=$path FROM native_state WHERE root_id=$id";
        c.Parameters.AddWithValue("$policy",policy); c.Parameters.AddWithValue("$path",session.CachePath); c.Parameters.AddWithValue("$id",root.Id);
        var full=!Convert.ToBoolean(c.ExecuteScalar() ?? false);
        if (NativeCachePath(root.Id)!=session.CachePath) SaveNativeCache(root.Id,session.CachePath);
        var checkpoint=System.Text.Json.JsonSerializer.Serialize(session.Snapshot.Checkpoint);
        var generation=Guid.NewGuid().ToString("N"); var after=""; long processed=0,pruneAfter=0,count=0;
        if(CanResumeNative(root.Id,session.CachePath,session.Snapshot))
        {
            c.Parameters.Clear(); c.CommandText="SELECT full,generation,after_id,processed,prune_after FROM native_import_work WHERE root_id=$root";
            c.Parameters.AddWithValue("$root",root.Id);
            using var r=c.ExecuteReader(); r.Read();
            full=r.GetBoolean(0); generation=r.GetString(1); after=r.GetString(2); processed=r.GetInt64(3); pruneAfter=r.GetInt64(4);
        }
        else
        {
            c.Parameters.Clear();
            c.CommandText="""
                INSERT OR REPLACE INTO native_import_work(root_id,cache_path,policy,checkpoint,full,generation)
                VALUES($root,$cache,$policy,$checkpoint,$full,$generation);
                UPDATE native_state SET imported=0 WHERE root_id=$root;
                """;
            foreach(var (name,value) in new (string,object)[] {("$root",root.Id),("$cache",session.CachePath),("$policy",policy),("$checkpoint",checkpoint),("$full",full),("$generation",generation)}) c.Parameters.AddWithValue(name,value);
            using var start=db.BeginTransaction(); c.Transaction=start; c.ExecuteNonQuery(); start.Commit(); c.Transaction=null;
        }
        progress?.Invoke(processed,0);
        using var remove=db.CreateCommand();
        remove.CommandText="DELETE FROM files WHERE root_id=$root AND ntfs_id=$id AND ($key='' OR path_key<>$key)";
        remove.Parameters.AddWithValue("$root",root.Id); remove.Parameters.AddWithValue("$id",""); remove.Parameters.AddWithValue("$key","");
        using var unresolved=db.CreateCommand();
        unresolved.CommandText="UPDATE files SET metadata_known=0,revision=revision+1 WHERE root_id=$root AND ntfs_id=$id";
        unresolved.Parameters.AddWithValue("$root",root.Id); unresolved.Parameters.AddWithValue("$id","");
        using var write=db.CreateCommand();
        write.CommandText="""
            INSERT INTO files(root_id,path,path_key,name,name_key,size,modified,generation,is_directory,parent_key,ntfs_id,ntfs_usn,metadata_known)
            VALUES($root,$path,$key,$name,$nameKey,0,0,$generation,$directory,$parent,$id,$usn,0)
            ON CONFLICT(path_key) DO UPDATE SET root_id=excluded.root_id,path=excluded.path,name=excluded.name,name_key=excluded.name_key,
                is_directory=excluded.is_directory,parent_key=excluded.parent_key,generation=excluded.generation,
                metadata_known=CASE WHEN files.ntfs_id=excluded.ntfs_id AND files.ntfs_usn=excluded.ntfs_usn THEN files.metadata_known ELSE 0 END,
                metadata_retry=0,
                revision=files.revision+CASE WHEN files.ntfs_id IS NOT excluded.ntfs_id OR files.ntfs_usn IS NOT excluded.ntfs_usn OR files.path<>excluded.path THEN 1 ELSE 0 END,
                ntfs_id=excluded.ntfs_id,ntfs_usn=excluded.ntfs_usn;
            """;
        foreach(var name in new[]{"$root","$path","$key","$name","$nameKey","$generation","$directory","$parent","$id","$usn"}) write.Parameters.AddWithValue(name,"");
        write.Parameters["$root"].Value=root.Id; write.Parameters["$generation"].Value=generation;
        var progressClock=System.Diagnostics.Stopwatch.StartNew();
        while(true)
        {
            token.ThrowIfCancellationRequested();
            var batch=session.Snapshot.ExportBatch(full,after);
            if(batch.Count==0) break;
            using var tx=db.BeginTransaction();
            write.Transaction=remove.Transaction=unresolved.Transaction=tx;
            foreach (var row in batch)
            {
                token.ThrowIfCancellationRequested();
                var allowed=row.Path!=null && !row.IsReparsePoint && IsEntryAllowed(row.Path,row.IsDirectory) && FilePaths.Within(row.Path,root.Path);
                // Full-export reconciliation removes obsolete rows together. Do not issue one
                // DELETE for every DICOM slice or dependency that never enters this catalog.
                if(full && row.Path!=null && !allowed) continue;
                if (row.Exists && row.Path==null)
                {
                    unresolved.Parameters["$id"].Value=row.FileId; unresolved.ExecuteNonQuery();
                }
                else
                {
                    remove.Parameters["$id"].Value=row.FileId;
                    remove.Parameters["$key"].Value=allowed ? FilePaths.Key(row.Path!) : ""; remove.ExecuteNonQuery();
                }
                if (!allowed) continue;
                var rowPath=row.Path!;
                write.Parameters["$path"].Value=rowPath; write.Parameters["$key"].Value=FilePaths.Key(rowPath);
                write.Parameters["$name"].Value=row.Name!; write.Parameters["$nameKey"].Value=row.Name!.ToUpperInvariant();
                write.Parameters["$directory"].Value=row.IsDirectory?1:0;
                write.Parameters["$parent"].Value=FilePaths.Key(Path.GetDirectoryName(rowPath)!);
                write.Parameters["$id"].Value=row.FileId; write.Parameters["$usn"].Value=row.Usn;
                write.ExecuteNonQuery(); count++;
            }
            after=batch[^1].FileId; processed+=batch.Count;
            c.Transaction=tx; c.Parameters.Clear();
            c.CommandText="UPDATE native_import_work SET after_id=$after,processed=$processed WHERE root_id=$root";
            c.Parameters.AddWithValue("$after",after); c.Parameters.AddWithValue("$processed",processed); c.Parameters.AddWithValue("$root",root.Id); c.ExecuteNonQuery();
            tx.Commit();
            c.Transaction=null; write.Transaction=remove.Transaction=unresolved.Transaction=null;
            SqliteWorkScope.Yield(changed:true);
            if (progressClock.ElapsedMilliseconds >= 250)
            {
                progress?.Invoke(processed, 0);
                progressClock.Restart();
            }
        }
        progress?.Invoke(processed, 0);
        finalizing?.Invoke();
        token.ThrowIfCancellationRequested();
        if (full)
        {
            // Missing parents are retained as unknown; only authoritative absence/path changes prune old native rows.
            c.Parameters.Clear(); c.CommandText="ATTACH DATABASE $cache AS native_cache";
            c.Parameters.AddWithValue("$cache",session.CachePath); c.ExecuteNonQuery();
            try
            {
                while(true)
                {
                    token.ThrowIfCancellationRequested();
                    c.Parameters.Clear(); c.Parameters.AddWithValue("$root",root.Id); c.Parameters.AddWithValue("$after",pruneAfter);
                    c.CommandText="SELECT id FROM files WHERE root_id=$root AND id>$after ORDER BY id LIMIT 512";
                    var ids=new List<long>(); using(var r=c.ExecuteReader()) while(r.Read()) ids.Add(r.GetInt64(0));
                    if(ids.Count==0) break;
                    using var tx=db.BeginTransaction(); c.Transaction=tx;
                    c.Parameters.AddWithValue("$last",ids[^1]); c.Parameters.AddWithValue("$generation",generation);
                    c.CommandText="""
                        DELETE FROM files WHERE root_id=$root AND id>$after AND id<=$last AND ntfs_id IS NOT NULL AND generation<>$generation
                            AND (NOT EXISTS(SELECT 1 FROM native_cache.records r WHERE r.id=files.ntfs_id)
                                OR EXISTS(SELECT 1 FROM native_cache.paths p WHERE p.id=files.ntfs_id));
                        UPDATE files SET metadata_known=0,revision=revision+1 WHERE root_id=$root AND id>$after AND id<=$last AND generation<>$generation;
                        UPDATE native_import_work SET prune_after=$last WHERE root_id=$root;
                        """;
                    c.ExecuteNonQuery(); tx.Commit(); c.Transaction=null; pruneAfter=ids[^1];
                    SqliteWorkScope.Yield(changed:true);
                }
            }
            finally
            {
                // The statement must also detach after cancellation, before returning this handle to the pool.
                c.Transaction=null; c.Parameters.Clear();
                using var uncancelled=new SqliteWorkScope(CancellationToken.None);
                c.CommandText="DETACH DATABASE native_cache"; c.ExecuteNonQuery();
            }
        }
        c.Parameters.Clear();
        c.CommandText="UPDATE native_state SET imported=1,policy_revision=$policy,checkpoint=$checkpoint WHERE root_id=$root; DELETE FROM native_import_work WHERE root_id=$root";
        c.Parameters.AddWithValue("$policy",policy); c.Parameters.AddWithValue("$root",root.Id);
        c.Parameters.AddWithValue("$checkpoint",checkpoint);
        using(var tx=db.BeginTransaction()) { c.Transaction=tx; c.ExecuteNonQuery(); tx.Commit(); c.Transaction=null; }
        session.Snapshot.Acknowledge(session.Snapshot.Checkpoint); return count;
    }
}
