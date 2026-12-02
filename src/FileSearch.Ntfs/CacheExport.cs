namespace FileSearch.Ntfs;

public sealed record NtfsExportRow(string FileId,string? Path,string? Name,uint Attributes,long Usn,bool Exists)
{
    public bool IsDirectory => (Attributes&0x10)!=0;
    public bool IsReparsePoint => (Attributes&0x400)!=0;
}

public sealed partial class DiskSnapshot
{
    public bool PathsReady
    {
        get
        {
            using var c=db.CreateCommand();c.CommandText="SELECT value FROM meta WHERE key='paths_ready'";
            return c.ExecuteScalar() is string value && value=="true";
        }
    }
    public bool HasUnreliableChanges
    {
        get {using var c=db.CreateCommand();c.CommandText="SELECT EXISTS(SELECT 1 FROM records WHERE pending=1 OR reconcile=1)";return Convert.ToBoolean(c.ExecuteScalar());}
    }
    public long UnresolvedCount
    {
        get {using var c=db.CreateCommand();c.CommandText="SELECT count(*) FROM records r LEFT JOIN paths p ON p.id=r.id WHERE p.id IS NULL";return Convert.ToInt64(c.ExecuteScalar());}
    }
    public long ExportCount(bool full)
    {
        using var c = db.CreateCommand();
        c.CommandText = full
            ? "SELECT count(*) FROM records r JOIN paths p ON p.id=r.id WHERE r.id<>$root"
            : "SELECT count(*) FROM export_changes WHERE id<>$root";
        c.Parameters.AddWithValue("$root", Volume.RootFileId);
        return Convert.ToInt64(c.ExecuteScalar());
    }
    public IEnumerable<NtfsExportRow> Export(bool full)
    {
        using var c=db.CreateCommand();
        c.CommandText=full
            ? "SELECT r.id,p.path,r.name,r.attrs,r.usn,1 FROM records r JOIN paths p ON p.id=r.id WHERE r.id<>$root ORDER BY r.id"
            : "SELECT e.id,p.path,r.name,coalesce(r.attrs,0),coalesce(r.usn,0),r.id IS NOT NULL FROM export_changes e LEFT JOIN records r ON r.id=e.id LEFT JOIN paths p ON p.id=e.id WHERE e.id<>$root ORDER BY e.id";
        c.Parameters.AddWithValue("$root",Volume.RootFileId);
        using var reader=c.ExecuteReader();
        while(reader.Read()) yield return new(reader.GetString(0),reader.IsDBNull(1)?null:reader.GetString(1),reader.IsDBNull(2)?null:reader.GetString(2),checked((uint)reader.GetInt64(3)),reader.GetInt64(4),reader.GetBoolean(5));
    }
    public IReadOnlyList<NtfsExportRow> ExportBatch(bool full, string after, int limit = 512)
    {
        using var c=db.CreateCommand();
        c.CommandText=full
            ? "SELECT r.id,p.path,r.name,r.attrs,r.usn,1 FROM records r JOIN paths p ON p.id=r.id WHERE r.id<>$root AND r.id>$after ORDER BY r.id LIMIT $limit"
            : "SELECT e.id,p.path,r.name,coalesce(r.attrs,0),coalesce(r.usn,0),r.id IS NOT NULL FROM export_changes e LEFT JOIN records r ON r.id=e.id LEFT JOIN paths p ON p.id=e.id WHERE e.id<>$root AND e.id>$after ORDER BY e.id LIMIT $limit";
        c.Parameters.AddWithValue("$root",Volume.RootFileId);
        c.Parameters.AddWithValue("$after",after);
        c.Parameters.AddWithValue("$limit",limit);
        var rows=new List<NtfsExportRow>();
        using var reader=c.ExecuteReader();
        while(reader.Read()) rows.Add(new(reader.GetString(0),reader.IsDBNull(1)?null:reader.GetString(1),reader.IsDBNull(2)?null:reader.GetString(2),checked((uint)reader.GetInt64(3)),reader.GetInt64(4),reader.GetBoolean(5)));
        return rows;
    }
    public bool Acknowledge(JournalCheckpoint checkpoint)
    {
        if(Checkpoint!=checkpoint)return false;
        Execute("DELETE FROM export_changes");return true;
    }
    public void Rebase(VolumeIdentity volume)
    {
        if(Volume.VolumeId!=volume.VolumeId || Volume.RootFileId!=volume.RootFileId) throw new NtfsProbeException("volume_changed","缓存身份改变。");
        if(Volume.RootPath==volume.RootPath)return;
        using var tx=db.BeginTransaction();
        Execute("UPDATE paths SET path=$new||substr(path,length($old)+1)",tx,("$new",volume.RootPath),("$old",Volume.RootPath));
        Set("volume",volume,tx);tx.Commit();Volume=volume;
    }
}
