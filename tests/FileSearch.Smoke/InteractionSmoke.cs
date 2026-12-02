using FileSearch.Contracts;
using FileSearch.Core;
using FileSearch.Extractor;
using Microsoft.Data.Sqlite;

internal static class InteractionSmoke
{
    public static async Task RunAsync(string run, Action<bool,string> check, Func<Func<bool>,string,Task> until)
    {
        var rootPath = Path.Combine(run, "interactive-files"); Directory.CreateDirectory(rootPath);
        var dbPath = Path.Combine(run, "interactive-db", "index.db");
        var store = new IndexStore(dbPath); var root = store.AddRoot(rootPath);
        var ticks = DateTime.UtcNow.Ticks;
        var entries = Enumerable.Range(0, 713).Select(i => new FileEntry(Path.Combine(rootPath, i % 2 == 0 ? "a" : "b", $"entry-{i:0000}.txt"), $"entry-{i:0000}.txt", (i * 31) % 43, ticks + i % 17)).ToArray();
        store.Upsert(root.Id, entries, "sort-fixture");
        foreach (var order in Enum.GetValues<SearchSort>()) foreach (var descending in new[] { false, true })
        {
            var all = Collect(store, "entry-", order, descending);
            var expected = descending ? entries.OrderByDescending(f => Key(f, order)).ThenByDescending(f => FilePaths.Key(f.Path), StringComparer.Ordinal)
                : entries.OrderBy(f => Key(f, order)).ThenBy(f => FilePaths.Key(f.Path), StringComparer.Ordinal);
            check(all.Select(f => f.Path).SequenceEqual(expected.Select(f => f.Path)), $"global {order} {(descending ? "descending" : "ascending")} across 713 rows with ties");
        }
        Sql(dbPath, "UPDATE files SET metadata_known=0 WHERE name='entry-0000.txt'");
        foreach (var descending in new[] { false, true })
            check(Collect(store, "entry-", SearchSort.Size, descending).Last().MetadataKnown == false, "unknown sizes remain last in both directions");
        check(store.Search("不存在").Files.Count == 0, "zero matches replace stale results with an empty page");
        // A timer races query completion; either a completed result or cancellation is valid.
        // ResponsivenessSmoke separately cancels deterministically inside a running SQLite statement.
        store.Upsert(root.Id, Enumerable.Range(0, 16000).Select(i => new FileEntry(Path.Combine(rootPath, $"cancel-{i:00000}.txt"), $"cancel-{i:00000}.txt", i, ticks)).ToArray(), "cancel-fixture");
        using (var cancel = new CancellationTokenSource())
        {
            cancel.CancelAfter(2);
            try { check(store.Search("Ω", token: cancel.Token, sort: SearchSort.Size).Files.Count==0, "fast query may finish before scheduled cancellation"); }
            catch (OperationCanceledException) { check(true, "running SQLite query cancellation"); }
        }
        check(store.Search("entry-0712").Files.Count == 1, "canceled connection is safely reusable for the latest query");

        var bodyPath = Path.Combine(run, "types"); Directory.CreateDirectory(bodyPath);
        var bodyDb = Path.Combine(run, "types-db", "index.db"); var body = new IndexStore(bodyDb); var bodyRoot = body.AddRoot(bodyPath);
        foreach (var name in new[] { "a.md", "z-shared.txt", "readme.tex" }) await File.WriteAllTextAsync(Path.Combine(bodyPath, name), "sharedword 中文正文");
        ContentFixtures.Docx(Path.Combine(bodyPath, "office.docx")); ContentFixtures.UnicodePdf(Path.Combine(bodyPath, "paper.pdf"));
        new IndexScanner(body).Scan(bodyRoot, bodyPath, CancellationToken.None);
        body.ConfigureContent(bodyRoot.Id, true, "auto", ".md .txt .tex .docx .pdf"); Drain(body);
        var oldRequest = Scalar(bodyDb, "SELECT request_id FROM content_documents JOIN files f ON f.id=file_id WHERE f.name='a.md'");
        check(body.Search("PDF正文", includeContent: true).Files.Count == 1, "PDF begins with explicit permission");
        var merged = Collect(body, "shared", SearchSort.Name, false, true);
        check(merged.Count == 3 && merged[0].Name == "a.md" && merged.Last().MatchSource == "文件名", "body and name matches share one global sort across pages");
        body.ConfigureContent(bodyRoot.Id, true, "auto", ".md .tex");
        check(body.ContentStatistics() is { Ready: 2, Pending: 0 } && body.Search("PDF正文", includeContent:true).Files.Count == 0, "unchecking PDF DOCX and TXT removes only their body caches");
        check(Scalar(bodyDb, "SELECT request_id FROM content_documents JOIN files f ON f.id=file_id WHERE f.name='a.md'") == oldRequest, "unchanged types retain extracted bodies and request identities");
        check(body.Search("office.docx").Files.Count == 1 && body.Search("paper.pdf").Files.Count == 1, "disabled body formats remain name-searchable");
        check(DocumentExtractor.Extract(new("disabled", Path.Combine(bodyPath, "paper.pdf"), bodyPath, ".md")).State == "skipped", "extractor independently enforces the same format whitelist");
        body.ConfigureContent(bodyRoot.Id, true, "auto", ".md .tex .pdf"); Drain(body);
        check(body.Search("PDF正文", includeContent:true).Files.Count == 1, "re-enabling one type queues and restores its body");
        // Simulate an existing v4 policy, with no new columns and implicit Office/PDF support.
        Sql(bodyDb, """
            ALTER TABLE catalog_settings DROP COLUMN names_paused;
            ALTER TABLE catalog_settings DROP COLUMN close_to_tray;
            ALTER TABLE catalog_settings DROP COLUMN name_scoped;
            ALTER TABLE catalog_settings DROP COLUMN name_extensions;
            ALTER TABLE catalog_settings DROP COLUMN prune_tools;
            ALTER TABLE catalog_settings DROP COLUMN document_preset;
            ALTER TABLE catalog_settings DROP COLUMN auto_data;
            ALTER TABLE roots DROP COLUMN online;
            ALTER TABLE roots DROP COLUMN last_path;
            DROP TABLE name_scopes;
            DROP TABLE directory_rules;
            DROP TABLE native_import_work;
            DROP TABLE name_cleanup_work;
            UPDATE content_scopes SET text_extensions='.md .tex';
            PRAGMA user_version=4;
            """);
        body = new IndexStore(bodyDb);
        check(body.ContentScopes().Single().TextExtensions.Split(' ').Contains(".pdf") && body.ContentScopes().Single().TextExtensions.Split(' ').Contains(".docx"), "v4 migration preserves formerly implicit PDF DOCX permission");
        check(Scalar(bodyDb, "SELECT request_id FROM content_documents JOIN files f ON f.id=file_id WHERE f.name='a.md'") == oldRequest, "v4 migration retains existing valid body caches");

        var pausePath = Path.Combine(run, "pause-files"); Directory.CreateDirectory(pausePath);
        var pauseDb = Path.Combine(run, "pause-db", "index.db"); var pauseStore = new IndexStore(pauseDb); pauseStore.AddRoot(pausePath);
        await using (var coordinator = new IndexCoordinator(pauseStore))
        {
            await coordinator.RefreshAsync(); await coordinator.PauseAsync(true);
            await File.WriteAllTextAsync(Path.Combine(pausePath, "while-paused.txt"), "pause fixture");
            await coordinator.RefreshAsync();
            check(pauseStore.Search("while-paused").Files.Count == 0 && new IndexStore(pauseDb).NamesPaused, "paused names skip refresh and persist the pause state");
            await coordinator.PauseAsync(false);
            await until(() => pauseStore.Search("while-paused").Files.Count == 1, "resume catches changes received during pause");
        }
        pauseStore.SetCloseToTray(false);
        check(!new IndexStore(pauseDb).CloseToTray, "close-to-tray preference persists");
        Console.WriteLine($"UI fixture database: {bodyDb}");
    }
    private static IComparable Key(FileEntry f, SearchSort sort) => sort switch
    { SearchSort.Size => f.Size, SearchSort.Modified => f.ModifiedUtcTicks, SearchSort.Path => FilePaths.Key(f.Directory), SearchSort.Source => 0, _ => f.Name.ToUpperInvariant() };
    private static List<FileEntry> Collect(IndexStore store, string query, SearchSort order, bool descending, bool content = false)
    {
        var result = new List<FileEntry>(); SearchCursor? cursor = null;
        do
        {
            var page = store.Search(query, limit: 71, includeContent: content, cursor: cursor, sort: order, descending: descending);
            result.AddRange(page.Files); cursor = page.Next;
        } while (cursor != null);
        return result;
    }
    private static void Drain(IndexStore store)
    {
        while (store.TakeContentJob() is { } job)
            if (!store.CompleteContentJob(job, DocumentExtractor.Extract(new(job.RequestId, job.Path, job.RootPath, job.TextExtensions)))) throw new InvalidOperationException("body fixture commit failed");
    }
    private static void Sql(string path, string sql)
    {
        using var db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource=path }.ToString()); db.Open(); using var c=db.CreateCommand(); c.CommandText=sql; c.ExecuteNonQuery();
    }
    private static string Scalar(string path, string sql)
    {
        using var db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource=path }.ToString()); db.Open(); using var c=db.CreateCommand(); c.CommandText=sql; return Convert.ToString(c.ExecuteScalar())!;
    }
}
