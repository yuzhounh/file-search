using System.ComponentModel;
using FileSearch.Ntfs;

namespace FileSearch.Core;

public sealed partial class IndexStore
{
    public IReadOnlyList<string> PendingMetadata(int limit=32)
    {
        using var db=Open(); using var c=db.CreateCommand();
        c.CommandText="""
            SELECT path FROM (
                SELECT f.path,f.id FROM files f JOIN roots r ON r.id=f.root_id WHERE r.enabled=1 AND r.online=1 AND f.metadata_known=0
                    AND f.ntfs_id IS NULL AND f.metadata_retry<=$now AND r.state NOT LIKE '离线%'
                UNION
                SELECT f.path,f.id FROM content_documents d JOIN files f ON f.id=d.file_id JOIN roots r ON r.id=f.root_id
                    WHERE d.state='pending' AND f.metadata_known=0 AND f.metadata_retry<=$now AND r.enabled=1 AND r.online=1 AND r.state NOT LIKE '离线%'
            ) ORDER BY id LIMIT $limit
            """;
        c.Parameters.AddWithValue("$now",DateTimeOffset.UtcNow.ToUnixTimeSeconds());
        c.Parameters.AddWithValue("$limit",limit); using var r=c.ExecuteReader(); var paths=new List<string>();
        while(r.Read()) paths.Add(r.GetString(0)); return paths;
    }

    public bool HydrateMetadata(string path)
    {
        if (!IsPathAllowed(path)) return false;
        using var db=Open(); using var c=db.CreateCommand();
        c.CommandText="SELECT f.id,f.root_id,f.ntfs_id,r.path FROM files f JOIN roots r ON r.id=f.root_id WHERE f.path_key=$path AND r.enabled=1 AND r.online=1 AND f.metadata_known=0 AND f.metadata_retry<=$now";
        c.Parameters.AddWithValue("$now",DateTimeOffset.UtcNow.ToUnixTimeSeconds());
        c.Parameters.AddWithValue("$path",FilePaths.Key(path)); long id,root; string? native; string rootPath;
        using (var r=c.ExecuteReader()) { if(!r.Read()) return false; id=r.GetInt64(0);root=r.GetInt64(1);native=r.IsDBNull(2)?null:r.GetString(2);rootPath=r.GetString(3); }
        try
        {
            var parent=path;
            while (FilePaths.Within(parent,rootPath))
            {
                if ((File.GetAttributes(parent)&FileAttributes.ReparsePoint)!=0) { RemovePath(root,path); return true; }
                if (FilePaths.Key(parent)==FilePaths.Key(rootPath)) break;
                parent=Path.GetDirectoryName(parent)!;
            }
            if (native!=null && OperatingSystem.IsWindowsVersionAtLeast(10) && JournalReader.RootId(path)!=native)
            { RemovePath(root,path); InvalidateNative(root); return true; }
            var entry=IndexScanner.ReadEntry(path);
            c.Parameters.Clear(); c.CommandText="UPDATE files SET size=$size,modified=$modified,metadata_known=1,revision=revision+1 WHERE id=$id AND metadata_known=0";
            c.Parameters.AddWithValue("$size",entry.Size);c.Parameters.AddWithValue("$modified",entry.ModifiedUtcTicks);c.Parameters.AddWithValue("$id",id);
            return c.ExecuteNonQuery()>0;
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException) { RemovePath(root,path); return true; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or Win32Exception)
        { Execute("UPDATE files SET metadata_retry=$retry WHERE id=$id",("$retry",DateTimeOffset.UtcNow.AddSeconds(30).ToUnixTimeSeconds()),("$id",id)); return false; }
    }
}
