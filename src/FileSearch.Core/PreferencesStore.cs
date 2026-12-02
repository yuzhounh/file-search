using Microsoft.Data.Sqlite;

namespace FileSearch.Core;

public sealed partial class IndexStore
{
    private static void MigratePreferences(SqliteConnection db)
    {
        using var c = db.CreateCommand(); c.CommandText = "PRAGMA user_version";
        if (Convert.ToInt32(c.ExecuteScalar()) >= 5) return;
        using var tx = db.BeginTransaction(); c.Transaction = tx;
        // Preserve the effective v4 policy: PDF and DOCX were implicit for every scope.
        c.CommandText = """
            UPDATE roots SET text_extensions=trim(text_extensions||CASE WHEN instr(' '||text_extensions||' ',' .pdf ')=0 THEN ' .pdf' ELSE '' END||CASE WHEN instr(' '||text_extensions||' ',' .docx ')=0 THEN ' .docx' ELSE '' END);
            UPDATE content_scopes SET text_extensions=trim(text_extensions||CASE WHEN instr(' '||text_extensions||' ',' .pdf ')=0 THEN ' .pdf' ELSE '' END||CASE WHEN instr(' '||text_extensions||' ',' .docx ')=0 THEN ' .docx' ELSE '' END);
            ALTER TABLE catalog_settings ADD COLUMN names_paused INTEGER NOT NULL DEFAULT 0;
            ALTER TABLE catalog_settings ADD COLUMN close_to_tray INTEGER NOT NULL DEFAULT 1;
            PRAGMA user_version=5;
            """;
        c.ExecuteNonQuery(); tx.Commit();
    }
    private static void MigrateLegacyFilters(SqliteConnection db)
    {
        using var c = db.CreateCommand(); c.CommandText = "PRAGMA user_version";
        if (Convert.ToInt32(c.ExecuteScalar()) >= 6) return;
        using var tx = db.BeginTransaction(); c.Transaction = tx;
        // Older custom .rtf rules may contain raw RTF source. Invalidate only those bodies.
        // Walk existing body records and look up their file IDs, not the entire name catalog.
        c.CommandText = """
            UPDATE content_documents SET state='pending',text_key='',reason='RTF 已改用系统解析器，等待重新提取',
                request_id=lower(hex(randomblob(16))),attempts=0,next_attempt=0,indexed_at=0,encoding=''
            WHERE EXISTS(SELECT 1 FROM files f WHERE f.id=content_documents.file_id AND substr(f.name_key,-4)='.RTF');
            PRAGMA user_version=6;
            """;
        c.ExecuteNonQuery(); tx.Commit();
    }
    private static void MigrateOpenFormats(SqliteConnection db)
    {
        using var c = db.CreateCommand(); c.CommandText = "PRAGMA user_version";
        if (Convert.ToInt32(c.ExecuteScalar()) >= 7) return;
        using var tx = db.BeginTransaction(); c.Transaction = tx;
        c.CommandText = """
            UPDATE content_documents SET state='pending',text_key='',reason='开放文档格式解析器已更新，等待重新提取',
                request_id=lower(hex(randomblob(16))),attempts=0,next_attempt=0,indexed_at=0,encoding=''
            WHERE EXISTS(SELECT 1 FROM files f WHERE f.id=content_documents.file_id
                AND (substr(f.name_key,-4) IN ('.ODT','.ODS','.ODP') OR substr(f.name_key,-5)='.EPUB'));
            PRAGMA user_version=7;
            """;
        c.ExecuteNonQuery(); tx.Commit();
    }
    private static void MigrateMailFilters(SqliteConnection db)
    {
        using var c = db.CreateCommand(); c.CommandText = "PRAGMA user_version";
        if (Convert.ToInt32(c.ExecuteScalar()) >= 8) return;
        using var tx = db.BeginTransaction(); c.Transaction = tx;
        // Custom suffixes may previously have cached MIME source instead of decoded mail text.
        c.CommandText = """
            UPDATE content_documents SET state='pending',text_key='',reason='邮件已改用系统正文解析器，等待重新提取',
                request_id=lower(hex(randomblob(16))),attempts=0,next_attempt=0,indexed_at=0,encoding=''
            WHERE EXISTS(SELECT 1 FROM files f WHERE f.id=content_documents.file_id AND substr(f.name_key,-4) IN ('.EML','.MSG'));
            PRAGMA user_version=8;
            """;
        c.ExecuteNonQuery(); tx.Commit();
    }
    public bool NamesPaused
    {
        get { using var db = Open(); using var c = db.CreateCommand(); c.CommandText = "SELECT names_paused FROM catalog_settings WHERE id=1"; return Convert.ToBoolean(c.ExecuteScalar()); }
    }
    public void SetNamesPaused(bool value) => Execute("UPDATE catalog_settings SET names_paused=$v WHERE id=1", ("$v", value ? 1 : 0));
    public bool CloseToTray
    {
        get { using var db = Open(); using var c = db.CreateCommand(); c.CommandText = "SELECT close_to_tray FROM catalog_settings WHERE id=1"; return Convert.ToBoolean(c.ExecuteScalar()); }
    }
    public void SetCloseToTray(bool value) => Execute("UPDATE catalog_settings SET close_to_tray=$v WHERE id=1", ("$v", value ? 1 : 0));
}
