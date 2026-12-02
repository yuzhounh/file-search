using Microsoft.Data.Sqlite;

namespace FileSearch.Core;

public sealed partial class IndexStore
{
    private static void MigrateVolumePolicy(SqliteConnection db)
    {
        using var c = db.CreateCommand(); c.CommandText = "PRAGMA user_version";
        if (Convert.ToInt32(c.ExecuteScalar()) >= 10) return;
        using var tx = db.BeginTransaction(); c.Transaction = tx;
        c.CommandText = """
            ALTER TABLE roots ADD COLUMN online INTEGER NOT NULL DEFAULT 1;
            ALTER TABLE roots ADD COLUMN last_path TEXT NOT NULL DEFAULT '';
            UPDATE roots SET last_path=path;
            ALTER TABLE catalog_settings ADD COLUMN auto_data INTEGER NOT NULL DEFAULT 0;
            CREATE TABLE directory_rules(path TEXT NOT NULL,path_key TEXT PRIMARY KEY,volume_id TEXT NOT NULL,depth INTEGER NOT NULL,automatic INTEGER NOT NULL DEFAULT 0);
            PRAGMA user_version=10;
            """;
        c.ExecuteNonQuery(); tx.Commit();
    }

    private void DetachVolume(SearchRoot root)
    {
        // Move only cached paths into the volume namespace. No filesystem operation occurs.
        var offlinePath = root.VolumeId.StartsWith(@"\\?\Volume{", StringComparison.OrdinalIgnoreCase)
            ? root.VolumeId : $@"\\?\Volume{{{Guid.NewGuid()}}}\";
        RebaseVolume(root, offlinePath);
        Execute("UPDATE roots SET online=0,last_path=$last,state='离线；保留索引' WHERE id=$id", ("$last", root.Path), ("$id", root.Id));
    }

    public string DisplayPath(string path)
    {
        var root = Roots().FirstOrDefault(r => !r.Online && FilePaths.Within(path, r.Path));
        return root == null ? path : root.DisplayPath.TrimEnd('\\') + path[root.Path.TrimEnd('\\').Length..];
    }

    public bool AutoDataDetection
    {
        get { using var db = Open(); using var c = db.CreateCommand(); c.CommandText = "SELECT auto_data FROM catalog_settings WHERE id=1"; return Convert.ToBoolean(c.ExecuteScalar()); }
    }
    public void SetAutoDataDetection(bool value) => Execute("UPDATE catalog_settings SET auto_data=$v WHERE id=1", ("$v", value ? 1 : 0));

    private void AddAutomaticVolumeScope(VolumeInfo volume)
    {
        Execute("INSERT OR IGNORE INTO name_scopes(path,path_key,volume_id) VALUES($path,$key,$volume)",
            ("$path", FilePaths.Normalize(volume.Path)), ("$key", FilePaths.Key(volume.Path)), ("$volume", volume.Identity));
        AddDefaultVolumeExclusions(volume.Path);
        Execute("UPDATE catalog_settings SET revision=revision+1 WHERE id=1");
    }

    private void AddDefaultVolumeExclusions(string root)
    {
        foreach (var name in new[] { "Windows", "Program Files", "Program Files (x86)", "ProgramData", "$RECYCLE.BIN", "System Volume Information" })
        {
            var path = Path.Combine(root, name);
            Execute("INSERT OR IGNORE INTO excluded_paths(path,path_key) VALUES($path,$key)", ("$path", path), ("$key", FilePaths.Key(path)));
        }
    }
}
