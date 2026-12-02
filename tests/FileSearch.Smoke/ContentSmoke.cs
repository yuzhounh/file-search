using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using FileSearch.Contracts;
using FileSearch.Core;
using FileSearch.Extractor;

internal static class ContentSmoke
{
    public static async Task RunAsync(string run, Action<bool, string> check, Func<Func<bool>, string, Task> until)
    {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        var root = Path.Combine(run, "content");
        Directory.CreateDirectory(root);
        var plain = Path.Combine(root, "plain.txt");
        await File.WriteAllTextAsync(plain, "正文研究基金 共享标记 Café cafe\u0301 100% _ \"quoted\"", new UTF8Encoding(false));
        await File.WriteAllTextAsync(Path.Combine(root, "source.tex"), "\\section{TeX独特文字} 共享标记");
        await File.WriteAllTextAsync(Path.Combine(root, "table.csv"), "姓名,项目\n张三,CSV独特文字\n", Encoding.GetEncoding("GB18030"));
        await File.WriteAllTextAsync(Path.Combine(root, "unicode.md"), "# Markdown独特文字\n```\n代码也能查\n```", Encoding.Unicode);
        await File.WriteAllTextAsync(Path.Combine(root, "研究命名.txt"), "正文研究基金 共享标记");
        await File.WriteAllTextAsync(Path.Combine(root, "binary.bin"), "二进制扩展排除文字");
        ContentFixtures.Docx(Path.Combine(root, "office.docx"));
        ContentFixtures.UnicodePdf(Path.Combine(root, "paper.pdf"));
        ContentFixtures.ImagePdf(Path.Combine(root, "image.pdf"));
        ContentFixtures.PasswordPdf(Path.Combine(root, "locked.pdf"));
        await File.WriteAllTextAsync(Path.Combine(root, "broken.pdf"), "not a PDF");
        await File.WriteAllTextAsync(Path.Combine(root, "broken.docx"), "not a ZIP");

        var request = new ExtractionRequest("probe", plain, root, ContentPolicy.DefaultTextExtensions);
        var docx = DocumentExtractor.Extract(request with { Path = Path.Combine(root, "office.docx") });
        check(docx.State == "ready", "DOCX extraction: " + docx.Reason);
        foreach (var term in new[] { "DOCX基金文字", "表格内容", "页眉内容", "页脚内容", "脚注内容", "尾注内容", "文本框内容", "插入的保留词", "字段结果保留词", "兼容分支文字" })
            check(docx.Text.Contains(term), "DOCX includes " + term);
        check(!docx.Text.Contains("禁用词"), "DOCX excludes deleted, hidden, field instructions and alternate duplicate");
        var pdf = DocumentExtractor.Extract(request with { Path = Path.Combine(root, "paper.pdf") });
        check(pdf.State == "ready" && pdf.Text.Contains("PDF正文基金论文") && pdf.Text.Contains("Second column searchable"), "Chinese and English PDF text columns: " + pdf.Reason);
        check(DocumentExtractor.Extract(request with { Path = Path.Combine(root, "image.pdf") }).State == "no_text", "image-only PDF has no extractable text");
        check(DocumentExtractor.Extract(request with { Path = Path.Combine(root, "locked.pdf") }).State == "password", "password PDF explicitly skipped");
        check(DocumentExtractor.Extract(request with { Path = Path.Combine(root, "broken.pdf") }).State == "failed", "malformed PDF classified");
        check(DocumentExtractor.Extract(request with { Path = Path.Combine(root, "broken.docx") }).State == "failed", "malformed DOCX classified");
        var csv = DocumentExtractor.Extract(request with { Path = Path.Combine(root, "table.csv") });
        check(csv.State == "ready" && csv.Text.Contains("CSV独特文字") && csv.EncodingName.Contains("推测"), "GB18030 CSV fallback");
        check(DocumentExtractor.Extract(request with { Path = Path.Combine(root, "unicode.md") }).Text.Contains("代码也能查"), "UTF16 BOM Markdown source");
        check(DocumentExtractor.Extract(request with { MaxFileBytes = 1 }).State == "skipped", "file size limit reported");
        var capped = DocumentExtractor.Extract(request with { MaxCharacters = 3 });
        check(capped.State == "partial" && capped.Text == "正文研", "character cap explicitly partial");
        var emoji = Path.Combine(root, "boundary.txt");
        await File.WriteAllTextAsync(emoji, new string('a', 8191) + "😀尾巴");
        var emojiText = DocumentExtractor.Extract(request with { Path = emoji });
        check(emojiText.State == "ready" && emojiText.Text.EndsWith("😀尾巴"), "UTF8 surrogate across read buffers");
        check(DocumentExtractor.Extract(request with { Path = Path.Combine(root, "office.docx"), MaxXmlBytes = 8 }).State == "skipped", "DOCX expansion limit reported");

        var store = new IndexStore(Path.Combine(run, "content-db", "index.db"));
        var scope = store.AddRoot(root);
        new IndexScanner(store).Scan(scope, root, CancellationToken.None);
        check(!store.Roots().Single().ContentEnabled && store.ContentStatistics().EnabledRoots == 0, "new scopes default to filename only");
        check(store.Search("正文研究", includeContent: true).Files.Count == 0, "disabled content never read or searched");
        store.ConfigureContent(scope.Id, true, "auto", ContentPolicy.DefaultTextExtensions);
        var first = store.TakeContentJob()!;
        store.RecoverContentJobs();
        check(store.TakeContentJob()?.FileId == first.FileId, "interrupted extraction is durable and recoverable");
        store.RecoverContentJobs();
        await using (var writer = new IndexCoordinator(store))
        {
            await writer.RefreshAsync();
            await using var indexer = new ContentIndexer(store, writer, new ExtractorClient(Path.Combine(AppContext.BaseDirectory, "Extractor", "FileSearch.Extractor.exe")));
            await until(() => store.ContentStatistics().Pending == 0, "separate extractor process drains durable queue");
            check(store.ContentStatistics() is { Ready: >= 7, Skipped: >= 4 }, "good files continue past empty, password and corrupt documents");
            check(store.Search("正文研究").Files.Count == 0 && store.Search("正文研究", includeContent: true).Files.Count == 2, "filename default versus content matches");
            foreach (var term in new[] { "基", "基金", "共享标记", "TeX独特", "CSV独特", "Markdown独特", "表格内容", "PDF正文", "Café", "100%", "_", "\"quoted\"" })
                check(store.Search(term, includeContent: true).Files.Count > 0, "content literal query " + term);
            check(store.Search("二进制扩展排除", includeContent: true).Files.Count == 0, "binary extension is not indexed as text");
            var matches = store.Search("研究", includeContent: true).Files;
            check(matches.Count == matches.Select(x => x.Path).Distinct().Count() && matches.Select(f => f.Name).SequenceEqual(matches.Select(f => f.Name).Order(StringComparer.OrdinalIgnoreCase)), "merged results follow global name sort without duplicates");
            check(store.Search("共享标记", limit: 1, includeContent: true).HasMore, "merged result cap");
            using (var canceled = new CancellationTokenSource())
            {
                canceled.Cancel();
                try { store.Search("基", token: canceled.Token, includeContent: true); throw new Exception("query not canceled"); }
                catch (OperationCanceledException) { check(true, "short content query cancellation"); }
            }
            await File.WriteAllTextAsync(plain, "替换之后的新文字");
            await until(() => store.Search("替换之后", includeContent: true).Files.Count == 1, "watcher re-extracts edited contents");
            check(store.Search("100%", includeContent: true).Files.Count == 0, "edited file does not retain old body hits");
            var renamed = Path.Combine(root, "renamed.csv");
            File.Move(Path.Combine(root, "table.csv"), renamed);
            await until(() => store.Search("CSV独特", includeContent: true).Files is { Count: 1 } files && files[0].Path == renamed, "content follows filename rename");
            File.Delete(renamed);
            await until(() => store.Search("CSV独特", includeContent: true).Files.Count == 0, "deletion removes content and FTS");
            await indexer.PauseAsync(true);
            check(new IndexStore(Path.Combine(run, "content-db", "index.db")).ContentPaused, "pause persists without rebuilding index");
        }

        await MigrationAndStaleAsync(run, check);
        await PauseAndExtensionsAsync(run, check, until);
        await ProcessRecoveryAsync(run, check);
    }

    private static async Task MigrationAndStaleAsync(string run, Action<bool, string> check)
    {
        var path = Path.Combine(run, "legacy"); Directory.CreateDirectory(path);
        var file = Path.Combine(path, "legacy-name.txt"); await File.WriteAllTextAsync(file, "legacy content");
        var dbPath = Path.Combine(run, "legacy-db", "index.db"); Directory.CreateDirectory(Path.GetDirectoryName(dbPath)!);
        using (var db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = dbPath }.ToString()))
        {
            db.Open(); using var sql = db.CreateCommand();
            sql.CommandText = """
                CREATE TABLE roots(id INTEGER PRIMARY KEY,path TEXT NOT NULL,path_key TEXT NOT NULL UNIQUE,state TEXT NOT NULL DEFAULT '就绪');
                CREATE TABLE files(id INTEGER PRIMARY KEY,root_id INTEGER NOT NULL REFERENCES roots(id) ON DELETE CASCADE,path TEXT NOT NULL,path_key TEXT NOT NULL UNIQUE,name TEXT NOT NULL,name_key TEXT NOT NULL,size INTEGER NOT NULL,modified INTEGER NOT NULL,generation TEXT NOT NULL);
                CREATE VIRTUAL TABLE names USING fts5(name_key,content='files',content_rowid='id',tokenize='trigram');
                INSERT INTO roots VALUES(1,$root,$rootKey,'就绪');
                INSERT INTO files VALUES(1,1,$file,$fileKey,'legacy-name.txt','LEGACY-NAME.TXT',$size,$modified,'old');
                INSERT INTO names(names) VALUES('rebuild');
                """;
            sql.Parameters.AddWithValue("$root", path); sql.Parameters.AddWithValue("$rootKey", FilePaths.Key(path));
            sql.Parameters.AddWithValue("$file", file); sql.Parameters.AddWithValue("$fileKey", FilePaths.Key(file));
            sql.Parameters.AddWithValue("$size", new FileInfo(file).Length); sql.Parameters.AddWithValue("$modified", File.GetLastWriteTimeUtc(file).Ticks);
            sql.ExecuteNonQuery();
        }
        var store = new IndexStore(dbPath);
        check(store.Search("legacy").Files.Count == 1 && !store.Roots().Single().ContentEnabled, "version-1 database migration keeps filename index and disables body by default");
        store.ConfigureContent(1, true, "auto", ContentPolicy.DefaultTextExtensions);
        var job = store.TakeContentJob()!;
        store.ConfigureContent(1, false, "auto", ContentPolicy.DefaultTextExtensions);
        var result = new ExtractionResult("ready", "stale secret", SourceSize: job.Size, SourceModified: job.Modified);
        check(!store.CompleteContentJob(job, result) && store.Search("stale", includeContent: true).Files.Count == 0, "disabling scope rejects an in-flight old result");
        store.ConfigureContent(1, true, "auto", ContentPolicy.DefaultTextExtensions);
        job = store.TakeContentJob()!;
        await File.WriteAllTextAsync(file, "changed content");
        store.Upsert(1, [IndexScanner.ReadEntry(file)], "new", forceContent: true);
        check(!store.CompleteContentJob(job, result), "changed revision rejects stale extraction");
        job = store.TakeContentJob()!;
        var current = DocumentExtractor.Extract(new(job.RequestId, file, path, ContentPolicy.DefaultTextExtensions));
        check(store.CompleteContentJob(job, current) && store.Search("changed content", includeContent: true).Files.Count == 1, "current revision commits searchable body");
        store.Upsert(1, [IndexScanner.ReadEntry(file)], "ordinary-rescan");
        check(store.ContentStatistics().Pending == 0, "unchanged metadata scan does not re-extract body");
        store.ConfigureContent(1, true, "auto", ContentPolicy.DefaultTextExtensions, rebuild: true);
        job = store.TakeContentJob()!;
        store.RemoveRoot(1);
        check(!store.CompleteContentJob(job, current) && File.Exists(file), "removing root rejects late body and preserves source");
    }

    private static async Task PauseAndExtensionsAsync(string run, Action<bool, string> check, Func<Func<bool>, string, Task> until)
    {
        var path = Path.Combine(run, "custom"); Directory.CreateDirectory(path);
        var file = Path.Combine(path, "document.note"); await File.WriteAllTextAsync(file, "custom extension needle");
        var store = new IndexStore(Path.Combine(run, "custom-db", "index.db"));
        var root = store.AddRoot(path); new IndexScanner(store).Scan(root, path, CancellationToken.None);
        store.ConfigureContent(root.Id, true, "utf-8", ContentPolicy.DefaultTextExtensions + " .note");
        var client = new FirstCallWaits();
        await using var writer = new IndexCoordinator(store);
        await writer.RefreshAsync();
        await using var indexer = new ContentIndexer(store, writer, client);
        await client.Started.Task.WaitAsync(TimeSpan.FromSeconds(8));
        await indexer.PauseAsync(true);
        await until(() => client.Canceled && store.ContentStatistics().Pending == 1, "pause cancels in-flight extraction and retains pending job");
        check(store.Search("custom extension", includeContent: true).Files.Count == 0, "canceled extraction never publishes a partial result");
        await indexer.PauseAsync(false);
        await until(() => store.Search("custom extension", includeContent: true).Files.Count == 1, "resume and custom plain-text extension");
        await writer.ConfigureContentAsync(root.Id, false, "utf-8", ContentPolicy.DefaultTextExtensions + " .note");
        check(store.Search("custom extension", includeContent: true).Files.Count == 0 && store.Search("document").Files.Count == 1, "turning body off purges content but keeps filename");
    }

    private static async Task ProcessRecoveryAsync(string run, Action<bool, string> check)
    {
        var request = new ExtractionRequest("protocol", Path.Combine(run, "hang"), run, ContentPolicy.DefaultTextExtensions);
        var executable = Path.Combine(AppContext.BaseDirectory, "FileSearch.Smoke.exe");
        await using var client = new ExtractorClient(executable, TimeSpan.FromSeconds(1), arguments: ["--protocol-peer"]);
        check((await client.ExtractAsync(request, CancellationToken.None)).Reason.Contains("超时"), "stalled process is killed on timeout");
        check((await client.ExtractAsync(request with { Path = "ok" }, CancellationToken.None)).State == "ready", "process restarts after timeout");
        check((await client.ExtractAsync(request with { Path = "crash" }, CancellationToken.None)).State == "failed", "crashed process is isolated");
        check((await client.ExtractAsync(request with { Path = "ok" }, CancellationToken.None)).State == "ready", "process restarts after crash");
        using (var cancel = new CancellationTokenSource(TimeSpan.FromMilliseconds(250)))
        {
            try { await client.ExtractAsync(request, cancel.Token); throw new Exception("worker not canceled"); }
            catch (OperationCanceledException) { check(true, "active parser process cancellation"); }
        }
        check((await client.ExtractAsync(request with { Path = "ok" }, CancellationToken.None)).State == "ready", "process recovers after cancellation");
        await using var limited = new ExtractorClient(executable, TimeSpan.FromSeconds(4), memoryLimit: 1, arguments: ["--protocol-peer"]);
        check((await limited.ExtractAsync(request, CancellationToken.None)).Reason.Contains("内存"), "worker memory soft limit stops owned process");
    }

    public static async Task ProtocolPeerAsync()
    {
        Console.InputEncoding = new UTF8Encoding(false); Console.OutputEncoding = new UTF8Encoding(false);
        while (await Console.In.ReadLineAsync() is { } line)
        {
            var request = JsonSerializer.Deserialize<ExtractionRequest>(line)!;
            if (request.Path.EndsWith("hang")) await Task.Delay(Timeout.Infinite);
            if (request.Path == "crash") Environment.Exit(17);
            await Console.Out.WriteLineAsync(JsonSerializer.Serialize(new ExtractionResponse(request.RequestId, new("ready", "protocol ok"))));
            await Console.Out.FlushAsync();
        }
    }

    private sealed class FirstCallWaits : IExtractorClient
    {
        private int calls;
        public readonly TaskCompletionSource Started = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public volatile bool Canceled;
        public async Task<ExtractionResult> ExtractAsync(ExtractionRequest request, CancellationToken token)
        {
            if (Interlocked.Increment(ref calls) == 1)
            {
                Started.TrySetResult();
                try { await Task.Delay(Timeout.Infinite, token); }
                catch (OperationCanceledException) { Canceled = true; throw; }
            }
            return DocumentExtractor.Extract(request);
        }
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
