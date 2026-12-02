namespace FileSearch.Core;

public sealed partial class IndexStore
{
    public bool NameCleanupPending
    {
        get { using var db=Open(); using var c=db.CreateCommand(); c.CommandText="SELECT document_preset=2 FROM catalog_settings WHERE id=1"; return Convert.ToBoolean(c.ExecuteScalar()); }
    }

    public void CleanupNameCache(CancellationToken token, Action<long>? report = null)
    {
        using var scope=new FileSearch.Ntfs.SqliteWorkScope(token);
        try { CleanupNameCacheCore(token,report); }
        catch(Microsoft.Data.Sqlite.SqliteException) when(token.IsCancellationRequested) { throw new OperationCanceledException(token); }
    }

    private void CleanupNameCacheCore(CancellationToken token,Action<long>? report)
    {
        token.ThrowIfCancellationRequested();
        using var db=Open();
        long after=0,processed=0;
        using var state=db.CreateCommand();
        state.CommandText="SELECT revision FROM catalog_settings WHERE id=1";
        var policy=Convert.ToInt64(state.ExecuteScalar());
        state.CommandText="SELECT after_id,processed FROM name_cleanup_work WHERE id=1 AND policy=$policy";
        state.Parameters.AddWithValue("$policy",policy);
        using(var r=state.ExecuteReader()) if(r.Read()) { after=r.GetInt64(0); processed=r.GetInt64(1); }
        report?.Invoke(processed);
        var clock=System.Diagnostics.Stopwatch.StartNew();
        while(true)
        {
            token.ThrowIfCancellationRequested();
            using var read=db.CreateCommand();
            read.CommandText="SELECT id FROM files WHERE id>$after ORDER BY id LIMIT 512";
            read.Parameters.AddWithValue("$after",after);
            var ids=new List<long>(); using(var r=read.ExecuteReader()) while(r.Read()) ids.Add(r.GetInt64(0));
            if(ids.Count==0) break;
            using var tx=db.BeginTransaction();
            using var remove=db.CreateCommand();
            remove.Transaction=tx;
            remove.CommandText="""
                DELETE FROM files WHERE id>$after AND id<=$last AND
                (NOT entry_allowed(path,is_directory) OR root_id IN(SELECT id FROM roots WHERE enabled=0))
                """;
            remove.Parameters.AddWithValue("$after",after); remove.Parameters.AddWithValue("$last",ids[^1]); remove.ExecuteNonQuery();
            after=ids[^1]; processed+=ids.Count;
            state.Transaction=tx; state.Parameters.Clear();
            state.CommandText="INSERT OR REPLACE INTO name_cleanup_work(id,policy,after_id,processed) VALUES(1,$policy,$after,$processed)";
            state.Parameters.AddWithValue("$policy",policy); state.Parameters.AddWithValue("$after",after); state.Parameters.AddWithValue("$processed",processed);
            state.ExecuteNonQuery(); tx.Commit(); state.Transaction=null;
            FileSearch.Ntfs.SqliteWorkScope.Yield(changed:true);
            if(clock.ElapsedMilliseconds>=250) { report?.Invoke(processed); clock.Restart(); }
        }
        SynchronizeContent();
        Execute("UPDATE catalog_settings SET document_preset=1 WHERE id=1; DELETE FROM name_cleanup_work WHERE id=1");
        report?.Invoke(processed);
    }
}
