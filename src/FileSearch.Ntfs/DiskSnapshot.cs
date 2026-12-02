using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace FileSearch.Ntfs;

/// <summary>A separate, resumable metadata cache; never opens the desktop application's index.</summary>
public sealed partial class DiskSnapshot : IDisposable
{
    private readonly SqliteConnection db;
    public VolumeIdentity Volume { get; private set; }
    public JournalWindow Baseline { get; }
    public JournalCheckpoint Checkpoint => Get<JournalCheckpoint>("checkpoint");
    public bool EnumerationComplete => Get<bool>("enumeration_complete");
    public ulong NextReference => Get<ulong>("next_reference");

    public DiskSnapshot(string path,VolumeIdentity? volume=null,JournalWindow? baseline=null,NtfsSnapshot? seed=null)
    {
        var create=volume!=null;
        if (create) { using var file=new FileStream(path,FileMode.CreateNew,FileAccess.Write,FileShare.None); }
        db=SqliteWorkScope.Open(new SqliteConnectionStringBuilder { DataSource=path,Mode=SqliteOpenMode.ReadWrite,DefaultTimeout=5 }.ToString());
        Execute("PRAGMA journal_mode=WAL; PRAGMA synchronous=NORMAL; PRAGMA cache_size=-32768;");
        if (create)
        {
            Execute("""
                CREATE TABLE meta(key TEXT PRIMARY KEY,value TEXT NOT NULL);
                CREATE TABLE records(id TEXT PRIMARY KEY,parent TEXT NOT NULL,name TEXT NOT NULL,attrs INTEGER NOT NULL,usn INTEGER NOT NULL,
                    valid INTEGER NOT NULL,pending INTEGER NOT NULL DEFAULT 0,reconcile INTEGER NOT NULL DEFAULT 0);
                CREATE INDEX ix_records_parent ON records(parent);
                CREATE TABLE paths(id TEXT PRIMARY KEY,path TEXT NOT NULL);
                CREATE TABLE dirty(id TEXT PRIMARY KEY);
                """);
            using var tx=db.BeginTransaction();
            Set("format","FileSearch.NtfsDisk/1",tx); Set("volume",volume!,tx); Set("baseline",baseline!,tx);
            Set("checkpoint",seed?.Checkpoint ?? new(volume!.VolumeId,baseline!.JournalId,baseline.NextUsn),tx);
            Set("next_reference",seed?.NextFileReference ?? 0UL,tx); Set("enumeration_complete",false,tx);
            Set("capture_batches",seed==null ? 0 : 1,tx); Set("caught_up",false,tx); Set("valid_session",true,tx);
            if (seed!=null) foreach (var record in seed.Records) Put(record,false,tx);
            tx.Commit();
        }
        if (Get<string>("format")!="FileSearch.NtfsDisk/1") throw new InvalidDataException("不是本原型的结果库。");
        Volume=Get<VolumeIdentity>("volume"); Baseline=Get<JournalWindow>("baseline");
        Execute("CREATE TABLE IF NOT EXISTS export_changes(id TEXT PRIMARY KEY)");
        Execute("CREATE INDEX IF NOT EXISTS ix_records_unreliable ON records(id) WHERE pending=1 OR reconcile=1");
    }
    public void Validate(VolumeIdentity volume,JournalWindow window)
    {
        if (!Get<bool>("valid_session")) throw new NtfsProbeException("needs_recapture","结果库记录了日志缺口，需要重新枚举。");
        var error=Checkpoint.Validate(volume,window);
        if (error!=null || Volume.RootFileId!=volume.RootFileId) throw new NtfsProbeException(error ?? "root_changed","检查点或卷身份改变，需要重新枚举。");
    }
    public void SaveBatch(MftBatch batch)
    {
        using var tx=db.BeginTransaction();
        foreach (var record in batch.Records) Put(record,false,tx);
        Set("next_reference",batch.NextFileReference,tx);
        Set("enumeration_complete",batch.End,tx);
        Set("capture_batches",Get<int>("capture_batches",tx)+(batch.End ? 0 : 1),tx);
        tx.Commit();
    }
    private void Put(NtfsRecord record,bool delta,SqliteTransaction tx)
    {
        var valid=record.FileId==GetVolumeRootId(tx) || FileGraph.SafeComponent(record.Name);
        using var command=db.CreateCommand(); command.Transaction=tx;
        command.CommandText="""
            INSERT INTO records(id,parent,name,attrs,usn,valid) VALUES($id,$parent,$name,$attrs,$usn,$valid)
            ON CONFLICT(id) DO UPDATE SET parent=excluded.parent,name=excluded.name,attrs=excluded.attrs,usn=excluded.usn,valid=excluded.valid,
                pending=CASE WHEN $delta=1 THEN 0 ELSE records.pending END,
                reconcile=CASE WHEN $delta=0 AND (records.parent<>excluded.parent OR records.name<>excluded.name) THEN 1 ELSE records.reconcile END
            WHERE excluded.usn>=records.usn;
            """;
        Add(command,("$id",record.FileId),("$parent",record.ParentId),("$name",record.Name),("$attrs",record.Attributes),("$usn",record.Usn),("$valid",valid ? 1 : 0),("$delta",delta ? 1 : 0));
        command.ExecuteNonQuery();
    }
    private string GetVolumeRootId(SqliteTransaction tx) => Volume?.RootFileId ?? Get<VolumeIdentity>("volume",tx).RootFileId;

    private const string Subtree="WITH RECURSIVE subtree(id) AS (SELECT $id UNION SELECT r.id FROM records r JOIN subtree s ON r.parent=s.id) ";
    private void Invalidate(string id,SqliteTransaction tx)
    {
        Execute(Subtree+"INSERT OR IGNORE INTO export_changes(id) SELECT id FROM subtree",tx,("$id",id));
        Execute(Subtree+"DELETE FROM paths WHERE id IN(SELECT id FROM subtree)",tx,("$id",id));
        Execute("INSERT OR IGNORE INTO dirty(id) VALUES($id)",tx,("$id",id));
    }
    public int ApplyEvents(IReadOnlyList<NtfsRecord> changes,JournalCheckpoint checkpoint,bool complete)
    {
        using var tx=db.BeginTransaction();
        foreach (var record in changes)
        {
            if (record.FileId==Volume.RootFileId) continue;
            var old=Node(record.FileId,tx);
            if (old!=null && old.Value.Record.Usn>=record.Usn) continue;
            Execute("INSERT OR IGNORE INTO export_changes(id) VALUES($id)",tx,("$id",record.FileId));
            if ((record.Reason&0x200)!=0)
            {
                Execute(Subtree+"INSERT OR IGNORE INTO export_changes(id) SELECT id FROM subtree",tx,("$id",record.FileId));
                Execute(Subtree+"DELETE FROM paths WHERE id IN(SELECT id FROM subtree)",tx,("$id",record.FileId));
                Execute(Subtree+"DELETE FROM dirty WHERE id IN(SELECT id FROM subtree)",tx,("$id",record.FileId));
                Execute(Subtree+"DELETE FROM records WHERE id IN(SELECT id FROM subtree)",tx,("$id",record.FileId));
                continue;
            }
            if ((record.Reason&0x1000)!=0 && (record.Reason&0x2000)==0)
            {
                Invalidate(record.FileId,tx);
                Execute("UPDATE records SET pending=1,usn=$usn WHERE id=$id",tx,("$usn",record.Usn),("$id",record.FileId));
                continue;
            }
            if (!FileGraph.SafeComponent(record.Name))
            {
                Invalidate(record.FileId,tx);
                Execute("UPDATE records SET reconcile=1,usn=$usn WHERE id=$id",tx,("$usn",record.Usn),("$id",record.FileId));
                continue;
            }
            if (old==null || old.Value.Record.ParentId!=record.ParentId || old.Value.Record.Name!=record.Name || old.Value.Record.Attributes!=record.Attributes || old.Value.Pending)
                Invalidate(record.FileId,tx);
            Put(record,true,tx);
            if ((record.Reason&0x10000)!=0)
            {
                Invalidate(record.FileId,tx);
                Execute("UPDATE records SET reconcile=1 WHERE id=$id",tx,("$id",record.FileId));
            }
        }
        Set("checkpoint",checkpoint,tx); Set("caught_up",complete,tx); tx.Commit(); return changes.Count;
    }
    public void MarkGap() => Set("valid_session",false);
    public bool CaughtUp => Get<bool>("caught_up");
    public void RebuildPaths(CancellationToken token=default)
    {
        using var scope=new SqliteWorkScope(token);
        Set("paths_ready",false);
        Execute("DELETE FROM paths; DELETE FROM dirty;");
        Execute("INSERT INTO paths(id,path) VALUES($id,$path)",null,("$id",Volume.RootFileId),("$path",Volume.RootPath));
        ResolveDescendants(Volume.RootFileId,Volume.RootPath,token);
        Set("paths_ready",true);
    }
    public void ResolveDirty(CancellationToken token=default)
    {
        using var scope=new SqliteWorkScope(token);
        var ids=new List<string>();
        using(var c=db.CreateCommand()) { c.CommandText="SELECT id FROM dirty"; using var r=c.ExecuteReader(); while(r.Read()) ids.Add(r.GetString(0)); }
        foreach(var id in ids)
        {
            token.ThrowIfCancellationRequested();
            var path=EnsurePath(id);
            if(path==null) continue;
            var node=Node(id);
            if(node is { } value && value.Record.IsDirectory && !value.Record.IsReparsePoint) ResolveDescendants(id,path,token);
            Execute("DELETE FROM dirty WHERE id=$id",null,("$id",id));
        }
    }
    private void ResolveDescendants(string root,string path,CancellationToken token)
    {
        var queue=new Queue<(string Id,string Path)>(); queue.Enqueue((root,path));
        var visited=new HashSet<string>();
        using var children=db.CreateCommand(); children.CommandText="SELECT id,parent,name,attrs,usn,valid,pending,reconcile FROM records WHERE parent=$parent AND id<>$parent";
        children.Parameters.AddWithValue("$parent",""); children.Prepare();
        var count=0; SqliteTransaction? tx=db.BeginTransaction();
        try
        {
            while(queue.TryDequeue(out var parent))
            {
                if(!visited.Add(parent.Id)) continue;
                token.ThrowIfCancellationRequested();
                children.Transaction=tx; children.Parameters["$parent"].Value=parent.Id;
                var rows=new List<NtfsRecord>();
                using(var reader=children.ExecuteReader())
                    while(reader.Read()) if(reader.GetBoolean(5) && !reader.GetBoolean(6) && !reader.GetBoolean(7)) rows.Add(ReadRecord(reader));
                foreach(var node in rows)
                {
                    token.ThrowIfCancellationRequested();
                    var full=Path.Combine(parent.Path,node.Name);
                    Execute("INSERT OR IGNORE INTO paths(id,path) VALUES($id,$path)",tx,("$id",node.FileId),("$path",full));
                    // A prior interrupted batch may already contain this directory but not its descendants.
                    if(node.IsDirectory && !node.IsReparsePoint) queue.Enqueue((node.FileId,full));
                    if(++count%4096==0) { tx.Commit(); tx.Dispose(); tx=null; SqliteWorkScope.Yield(); tx=db.BeginTransaction(); }
                }
            }
            tx.Commit();
        }
        finally { tx?.Dispose(); }
    }
    private string? EnsurePath(string id)
    {
        var stack=new List<NtfsRecord>(); var seen=new HashSet<string>(); string? parentPath;
        while((parentPath=PathFor(id))==null)
        {
            if(!seen.Add(id) || stack.Count>1024) return null;
            var node=Node(id);
            if(node is not { } value || !value.Valid || value.Pending || value.Reconcile) return null;
            if(stack.Count>0 && value.Record.IsReparsePoint) return null;
            stack.Add(value.Record); id=value.Record.ParentId;
        }
        var ancestor=Node(id);
        if(stack.Count>0 && ancestor is { } cached && cached.Record.IsReparsePoint) return null;
        for(var i=stack.Count-1;i>=0;i--)
        {
            parentPath=Path.Combine(parentPath,stack[i].Name);
            Execute("INSERT OR IGNORE INTO paths(id,path) VALUES($id,$path)",null,("$id",stack[i].FileId),("$path",parentPath));
        }
        return parentPath;
    }
    public string? PathFor(string id)
    {
        using var c=db.CreateCommand(); c.CommandText="SELECT path FROM paths WHERE id=$id"; Add(c,("$id",id)); return c.ExecuteScalar() as string;
    }
    public bool Contains(string id) => Node(id)!=null;
    private (NtfsRecord Record,bool Valid,bool Pending,bool Reconcile)? Node(string id,SqliteTransaction? tx=null)
    {
        using var c=db.CreateCommand(); c.Transaction=tx; c.CommandText="SELECT id,parent,name,attrs,usn,valid,pending,reconcile FROM records WHERE id=$id"; Add(c,("$id",id));
        using var r=c.ExecuteReader(); return r.Read() ? (ReadRecord(r),r.GetBoolean(5),r.GetBoolean(6),r.GetBoolean(7)) : null;
    }
    private static NtfsRecord ReadRecord(SqliteDataReader r)=>new(r.GetString(0),r.GetString(1),r.GetString(2),checked((uint)r.GetInt64(3)),r.GetInt64(4));
    public IReadOnlyList<(string Id,string Path)> Samples(string excludedPrefix,int limit=96)
    {
        var output=new List<(string,string)>(); var known=new HashSet<string>();
        foreach(var unicode in new[]{false,true})
        {
            using var c=db.CreateCommand();
            c.CommandText="SELECT r.id,p.path FROM records r JOIN paths p ON p.id=r.id WHERE r.id<>$root AND (r.attrs & 1024)=0 AND substr(p.path,1,length($exclude))<>$exclude AND substr(p.path,1,4)<>'D:\\$' AND ($unicode=0 OR has_unicode(r.name)) ORDER BY r.id LIMIT $limit";
            db.CreateFunction<string,bool>("has_unicode",s=>s.Any(ch=>ch>127),isDeterministic:true);
            Add(c,("$root",Volume.RootFileId),("$exclude",excludedPrefix),("$unicode",unicode?1:0),("$limit",limit/2));
            using var reader=c.ExecuteReader(); while(reader.Read()) if(known.Add(reader.GetString(0))) output.Add((reader.GetString(0),reader.GetString(1)));
        }
        return output;
    }
    public object Statistics()
    {
        long Scalar(string sql){using var c=db.CreateCommand();c.CommandText=sql;return Convert.ToInt64(c.ExecuteScalar());}
        return new { Records=Scalar("SELECT count(*) FROM records"),ResolvedPaths=Scalar("SELECT count(*) FROM records r JOIN paths p ON p.id=r.id"),
            UnresolvedPaths=Scalar("SELECT count(*) FROM records r LEFT JOIN paths p ON p.id=r.id WHERE p.id IS NULL"),
            PendingRenames=Scalar("SELECT count(*) FROM records WHERE pending=1"),RequiresReconcile=Scalar("SELECT count(*) FROM records WHERE reconcile=1"),
            InvalidNames=Scalar("SELECT count(*) FROM records WHERE valid=0"),DirectMissingParents=Scalar("SELECT count(*) FROM records r LEFT JOIN records p ON p.id=r.parent WHERE p.id IS NULL"),
            EnumerationComplete,CaughtUpToFence=CaughtUp,CaptureBatches=Get<int>("capture_batches"),NextFileReference=NextReference,Checkpoint };
    }
    private T Get<T>(string key,SqliteTransaction? tx=null)
    {
        using var c=db.CreateCommand();c.Transaction=tx;c.CommandText="SELECT value FROM meta WHERE key=$key";Add(c,("$key",key));
        return JsonSerializer.Deserialize<T>((string?)c.ExecuteScalar() ?? throw new InvalidDataException("缺少结果库元数据："+key))!;
    }
    private void Set<T>(string key,T value,SqliteTransaction? tx=null)=>Execute("INSERT INTO meta(key,value) VALUES($key,$value) ON CONFLICT(key) DO UPDATE SET value=excluded.value",tx,("$key",key),("$value",JsonSerializer.Serialize(value)));
    private int Execute(string sql,SqliteTransaction? tx=null,params (string Name,object Value)[] parameters)
    {
        using var c=db.CreateCommand();c.Transaction=tx;c.CommandText=sql;Add(c,parameters);return c.ExecuteNonQuery();
    }
    private static void Add(SqliteCommand c,params (string Name,object Value)[] values){foreach(var(name,value)in values)c.Parameters.AddWithValue(name,value);}
    public void Dispose(){db.Close();db.Dispose();}
}
