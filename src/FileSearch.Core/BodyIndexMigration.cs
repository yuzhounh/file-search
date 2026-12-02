using FileSearch.Ntfs;
using Microsoft.Data.Sqlite;

namespace FileSearch.Core;

public static class BodyIndexMigration
{
    public static IndexStore Open(string directory,CancellationToken token=default)
    {
        using var scope=new SqliteWorkScope(token);
        var target=Path.Combine(directory,"content.db");
        var store=new IndexStore(target,bodyOnly:true);
        using var db = store.Open();
        using var c=db.CreateCommand();
        c.CommandText="CREATE TABLE IF NOT EXISTS backend_settings(id INTEGER PRIMARY KEY,backend TEXT NOT NULL); SELECT count(*) FROM backend_settings";
        if(Convert.ToInt64(c.ExecuteScalar())>0)return store;
        var legacy=Path.Combine(directory,"index.db");
        if(File.Exists(legacy))
        {
            using var source=SqliteWorkScope.Open(new SqliteConnectionStringBuilder{DataSource=legacy,Mode=SqliteOpenMode.ReadOnly,Pooling=false}.ToString());
            using var snapshot=source.BeginTransaction(deferred:true);
            using var tx=db.BeginTransaction();c.Transaction=tx;
            void Copy(string table,string? where=null)
            {
                token.ThrowIfCancellationRequested();
                c.CommandText=$"DELETE FROM {table}";c.ExecuteNonQuery();
                using var read=source.CreateCommand();read.Transaction=snapshot;read.CommandText=$"SELECT * FROM {table} {where}";
                using var rows=read.ExecuteReader();using var insert=db.CreateCommand();insert.Transaction=tx;
                var columns=Enumerable.Range(0,rows.FieldCount).Select(rows.GetName).ToArray();
                insert.CommandText=$"INSERT INTO {table} ({string.Join(',',columns.Select(n=>'\"'+n+'\"'))}) VALUES ({string.Join(',',columns.Select((_,i)=>'$'+i.ToString()))})";
                for(var i=0;i<columns.Length;i++)insert.Parameters.AddWithValue("$"+i,DBNull.Value);
                while(rows.Read())
                {
                    token.ThrowIfCancellationRequested();
                    for(var i=0;i<columns.Length;i++)insert.Parameters[i].Value=rows.GetValue(i);
                    insert.ExecuteNonQuery();
                }
            }
            foreach(var table in new[]{"roots","content_settings","content_scopes","catalog_settings","excluded_paths","search_bookmarks","name_scopes","directory_rules"})Copy(table);
            // Drive primary-key lookups from the body table, not the full legacy name catalog.
            Copy("files","WHERE id IN (SELECT file_id FROM content_documents)");
            Copy("content_documents");
            c.CommandText="""
                UPDATE catalog_settings SET document_preset=1,names_paused=0;
                UPDATE roots SET state='名称由 Everything 提供';
                INSERT INTO backend_settings VALUES(1,'everything');
                """;
            c.ExecuteNonQuery();tx.Commit();c.Transaction=null;
        }
        else {c.CommandText="INSERT INTO backend_settings VALUES(1,'everything')";c.ExecuteNonQuery();}
        return new IndexStore(target,bodyOnly:true);
    }
}
