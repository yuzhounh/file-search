using System.IO;
using System.Windows;
using System.Windows.Threading;
using FileSearch.App;
using FileSearch.Core;
using FileSearch.Contracts;
using Microsoft.Data.Sqlite;

internal static class EverythingIntegration
{
    public static int Run(string? liveDirectory=null,string? examplePath=null)
    {
        var app=new Application{ShutdownMode=ShutdownMode.OnExplicitShutdown};var failed=false;var passed=0;
        void Check(bool value,string label){if(!value)throw new Exception(label);passed++;Console.WriteLine("PASS: "+label);}
        app.Dispatcher.BeginInvoke(new Action(async ()=>
        {
            try
            {
                if(liveDirectory!=null)
                {
                    var live=await Task.Run(()=>BodyIndexMigration.Open(liveDirectory));
                    using var liveClient=new EverythingClient();var liveSearch=new EverythingSearch(live,liveClient);
                    var result=await liveSearch.SearchAsync("README",false,null,null,SearchSort.Name,false,default);
                    Check(result.Files.Count>0,"real migrated configuration can query shared Everything names");
                    Console.WriteLine(System.Text.Json.JsonSerializer.Serialize(new {Database=Path.Combine(liveDirectory,"content.db"),
                        BodyFiles=live.Roots(true).Sum(r=>r.FileCount),Scopes=live.ContentScopes().Count,NameResults=result.Files.Count}));
                    return;
                }
                var project=Path.GetFullPath(Path.Combine(AppContext.BaseDirectory,"../../../../../"));
                var run=Path.Combine(project,"tmp","everything-smoke",Guid.NewGuid().ToString("N"));
                if(examplePath!=null)
                {
                    var store=BodyIndexMigration.Open(Path.Combine(run,"db"));
                    var directory=Directory.GetParent(Path.GetDirectoryName(examplePath)!)!.FullName;
                    store.AddRoot(directory);
                    using var nameClient=new EverythingClient();
                    await CheckNameQueries(new EverythingSearch(store,nameClient),directory,examplePath,Check);
                    Console.WriteLine($"PASS: {passed} Everything name query checks.");
                    return;
                }
                var files=Path.Combine(run,"files");Directory.CreateDirectory(files);
                for(var i=0;i<620;i++)File.WriteAllText(Path.Combine(files,$"es-fixture-{i:0000}.txt"),new string('x',i+1));
                foreach(var name in new[]{"literal[abc]_%_中文.txt","sharedneedle-name.txt","body-only.txt"})File.WriteAllText(Path.Combine(files,name),"sharedneedle 中文正文");
                var data=Path.Combine(run,"db");
                var body = new IndexStore(Path.Combine(data, "index.db"));
                var root = body.AddRoot(files);
                body.SetContentScope(files,true,"auto",".txt");
                new IndexScanner(body).Scan(root,files,default);
                // Build an actual content match, without invoking unrelated document parsers.
                for(var jobs=0;body.TakeContentJob() is {} job;jobs++)
                {
                    if(jobs>=623 || !body.CompleteContentJob(job,new ExtractionResult("ready",job.Path.EndsWith("body-only.txt")?"sharedneedle 中文正文":"other",SourceSize:job.Size,SourceModified:job.Modified)))
                        throw new Exception("Body fixture did not complete");
                }
                var nameOnly = Path.Combine(files, "not-in-body.dat");
                body.Upsert(root.Id, [new(nameOnly, Path.GetFileName(nameOnly), 5, 1)], "name-only");
                body.SaveSearchBookmark(files);
                using (var canceled = new CancellationTokenSource())
                {
                    canceled.Cancel();
                    try { BodyIndexMigration.Open(data, canceled.Token); throw new Exception("Canceled migration ran to completion"); }
                    catch (OperationCanceledException) { }
                }
                var target = Path.Combine(data, "content.db");
                _ = new IndexStore(target, bodyOnly:true);
                using (var testDb = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = target }.ToString()))
                {
                    testDb.Open();
                    using var trigger = testDb.CreateCommand();
                    trigger.CommandText = "CREATE TRIGGER fixture_abort BEFORE INSERT ON content_documents WHEN new.state='ready' BEGIN SELECT RAISE(ABORT,'fixture interruption'); END";
                    trigger.ExecuteNonQuery();
                    try { BodyIndexMigration.Open(data); throw new Exception("Migration should have been interrupted"); }
                    catch (SqliteException ex) when (ex.Message.Contains("fixture interruption", StringComparison.Ordinal)) { }
                    Check(Scalar(target,"SELECT count(*) FROM backend_settings") == 0 && Scalar(target,"SELECT count(*) FROM roots") == 0,
                        "interrupted migration rolls back copied rows and its completion marker");
                    trigger.CommandText = "DROP TRIGGER fixture_abort"; trigger.ExecuteNonQuery();
                }
                body = BodyIndexMigration.Open(data);
                body = BodyIndexMigration.Open(data);
                Check(body.Roots(true).Single().FileCount == 623 && body.SearchBookmarks().Contains(files), "migration retries, preserves authorized content and scopes, and skips name-only rows");
                var database=Path.Combine(data,"content.db");
                Check(body.BodyOnly && body.ContentStatistics().Ready==623,"authorized body results are available in the current database format");
                Check(body.Search("sharedneedle",includeContent:true).Files.Count==1,"body-only search cannot falsely match a name");
                Check(Scalar(database,"SELECT count(*) FROM sqlite_master WHERE name='names'")==0,"new database has no filename FTS index");
                Check(Scalar(database,"SELECT count(*) FROM sqlite_master WHERE name='file_favorites'")==0,"new databases omit the retired favorites table");
                var client=new FixtureIndex(files);var search=new EverythingSearch(body,client);
                var page=await search.SearchAsync("es-fixture",false,null,null,SearchSort.Name,false,default);
                Check(page.Files.Count==500 && page.HasMore,"the first page contains 500 results");
                var second=await search.SearchAsync("es-fixture",false,null,page.Next,SearchSort.Name,false,default);
                Check(second.Files.Count==120 && !second.HasMore && !page.Files.Select(f=>f.Path).Intersect(second.Files.Select(f=>f.Path)).Any(),"Everything pagination has no duplicates or omissions");
                Check(page.Total==620 && second.Total==620,"total count includes all pages");
                var formerlyPinned=second.Files.Last();
                using(var db=new SqliteConnection($"Data Source={database}"))
                {
                    db.Open();
                    using var command=db.CreateCommand();
                    command.CommandText="""
                        CREATE TABLE file_favorites(
                            favorite_key TEXT PRIMARY KEY,volume_id TEXT NOT NULL,relative_path TEXT NOT NULL,
                            path TEXT NOT NULL,name TEXT NOT NULL,is_directory INTEGER NOT NULL,created INTEGER NOT NULL);
                        INSERT INTO file_favorites VALUES('legacy','','',$path,$name,0,123);
                        """;
                    command.Parameters.AddWithValue("$path",formerlyPinned.Path);
                    command.Parameters.AddWithValue("$name",formerlyPinned.Name);
                    command.ExecuteNonQuery();
                }
                body.SaveSearchBookmark(files);
                var reopened=BodyIndexMigration.Open(data);
                Check(reopened.SearchBookmarks().SequenceEqual(new[]{files}),"saved search scopes remain available on an upgraded database");
                var upgradedSearch=new EverythingSearch(reopened,client);
                var upgradedFirst=await upgradedSearch.SearchAsync("es-fixture",false,null,null,SearchSort.Name,false,default);
                var upgradedNext=await upgradedSearch.SearchAsync("es-fixture",false,null,upgradedFirst.Next,SearchSort.Name,false,default);
                Check(upgradedFirst.Total==620 && upgradedNext.Total==620 &&
                    upgradedFirst.Files.Concat(upgradedNext.Files).Select(f=>f.Path).SequenceEqual(page.Files.Concat(second.Files).Select(f=>f.Path)),
                    "retired favorites leave sorting, totals and pagination unchanged");
                Check(Scalar(database,"SELECT count(*) FROM file_favorites WHERE favorite_key='legacy' AND name='es-fixture-0619.txt' AND created=123")==1,
                    "opening and searching an upgraded database preserves retired favorite data");
                var literal=await search.SearchAsync("[abc]_%_中",false,null,null,SearchSort.Name,false,default);
                Check(literal.Files.Count==1,"brackets percent underscore and Chinese are literal substring matches");
                var size=await search.SearchAsync("es-fixture",false,null,null,SearchSort.Size,true,default);
                Check(size.Files.First().Size==620 && size.Files.Last().Size==121,"size sorting happens globally before pagination");
                var combined=await search.SearchAsync("sharedneedle",true,null,null,SearchSort.Name,false,default);
                Check(combined.Files.Count==2 && combined.Files.Any(f=>f.MatchSource=="正文") && combined.Files.Any(f=>f.MatchSource=="文件名"),"filename and local body results are merged and correctly labeled");
                var bySource=await search.SearchAsync("sharedneedle",true,null,null,SearchSort.Source,false,default);
                Check(bySource.Files.Count==2 && bySource.Files[0].MatchSource=="文件名","source ordering keeps names before body-only hits");
                var chinese=await search.SearchAsync("中文正文",true,null,null,SearchSort.Name,false,default);
                Check(chinese.Files.Count==1 && chinese.Files[0].Name=="body-only.txt","Chinese body text is found through local extraction");
                var missingSearch=new EverythingSearch(body,new MissingName(client));
                var missing=await missingSearch.SearchAsync("sharedneedle",true,null,null,SearchSort.Name,false,default);
                Check(missing.Files.Count==2 && missing.Files[0].Name=="body-only.txt","body match outside Everything coverage remains visible in merged results");
                foreach(var descending in new[]{false,true})
                {
                    var mixed=await missingSearch.SearchAsync("sharedneedle",true,null,null,SearchSort.Source,descending,default);
                    var expected=descending?new[]{"正文","文件名"}:new[]{"文件名","正文"};
                    Check(mixed.Files.Select(f=>f.MatchSource).SequenceEqual(expected) && mixed.Total==2,
                        $"supplemental body matches respect source ordering (descending={descending})");
                }
                var emptyData=Path.Combine(run,"empty");var emptyLegacy=new IndexStore(Path.Combine(emptyData,"index.db"));emptyLegacy.AddRoot(files);
                new IndexScanner(emptyLegacy).Scan(emptyLegacy.Roots().Single(),files,default);
                var emptyBody=BodyIndexMigration.Open(emptyData);
                Check(emptyBody.Roots(true).Single().FileCount==0,"name-only legacy rows are not migrated");
                await using(var writer=new IndexCoordinator(emptyBody))await writer.RefreshAsync();
                Check(emptyBody.Roots(true).Single().FileCount==0 && !Directory.Exists(Path.Combine(emptyData,"ntfs-cache")),"no body permissions means no local filename scan or NTFS cache");
                var input=Path.Combine(files,"body-input");Directory.CreateDirectory(input);
                var document=Path.Combine(input,"text.txt");File.WriteAllText(document,"正文独立提取");
                emptyBody.SetContentScope(input,true,"auto",".txt");
                await using(var bodyWriter=new IndexCoordinator(emptyBody))
                await using(var extractor=new ContentIndexer(emptyBody,bodyWriter,new ExtractorClient(Path.Combine(AppContext.BaseDirectory,"Extractor","FileSearch.Extractor.exe"))))
                {
                    await bodyWriter.RefreshAsync();
                    for(var attempt=0;attempt<40 && emptyBody.Search("正文独立",includeContent:true).Files.Count==0;attempt++)await Task.Delay(150);
                    Check(emptyBody.Search("正文独立",includeContent:true).Files.Count==1 && emptyBody.Roots(true).Single().FileCount==1,"real extractor indexes only the enabled body folder");
                    File.WriteAllText(document,"变更后的正文");
                    for(var attempt=0;attempt<40 && emptyBody.Search("变更后的",includeContent:true).Files.Count==0;attempt++)await Task.Delay(150);
                    Check(emptyBody.Search("变更后的",includeContent:true).Files.Count==1,"body watcher refreshes changed content independently of Everything");
                }
                body.SetContentScope(files,false,"auto",".txt");
                Check(body.Roots(true).Single().FileCount==0,"disabling body scope removes its local metadata as well as extracted text");
                var stillNames=await search.SearchAsync("es-fixture",false,null,null,SearchSort.Name,false,default);
                Check(stillNames.Files.Count==500,"disabling body indexing does not affect shared filename search");
                Console.WriteLine($"PASS: {passed} search and storage integration checks. Fixtures: {run}");
            }
            catch(Exception ex){failed=true;Console.Error.WriteLine(ex);}
            finally{app.Shutdown();}
        }));app.Run();return failed?1:0;
    }

    private static async Task CheckNameQueries(EverythingSearch search,string directory,string path,Action<bool,string> check)
    {
        Task<SearchPage> Find(string query) => search.SearchAsync(query,false,directory,null,SearchSort.Name,false,default);
        foreach(var (query,expected,hasExperiment) in new[]
        {
            ("深度学习 课程大纲",true,true),
            ("课程大纲 示例 深度学习",true,true),
            ("示例 AND 深度学习 AND 课程大纲 docx",true,true),
            ("深度学习 AND (课程大纲 OR 教学大纲) NOT 实验",true,false),
            ("深度学习 AND 教学大纲 OR 课程大纲",true,true),
            ("深度学习 课程大纲 NOT (实验 OR 课程设计)",true,false),
            ("深度学习 课程大纲 NOT NOT 实验",false,true),
            ("\"深度学习-示例-课程大纲\"",true,false),
            ("\"深度学习 课程大纲\"",false,false)
        })
        {
            var result=await Find(query);
            var found=result.Files.Any(file=>string.Equals(file.Path,path,StringComparison.OrdinalIgnoreCase));
            var experiment=result.Files.Any(file=>file.Name.Contains("深度学习实验-示例-课程大纲",StringComparison.Ordinal));
            check(found==expected && experiment==hasExperiment,$"{query}: original={found}, experiment={experiment}, results={result.Files.Count}");
        }

        try
        {
            await Find("深度学习 AND (课程大纲 OR 教学大纲");
            check(false,"unclosed groups must report a syntax error");
        }
        catch(FormatException) { check(true,"unclosed groups report a syntax error"); }
    }

    private static long Scalar(string path,string sql)
    {
        using var db=new SqliteConnection($"Data Source={path}");db.Open();using var c=db.CreateCommand();c.CommandText=sql;return Convert.ToInt64(c.ExecuteScalar());
    }
    // The daily Everything configuration can exclude the project temp directory.
    // Supply these candidates directly while exercising real SQLite and search merging.
    private sealed class FixtureIndex(string directory):IEverythingClient
    {
        private readonly FileEntry[] files=Directory.EnumerateFiles(directory,"*.txt").Select(path=>
        {
            var info=new FileInfo(path);
            return new FileEntry(path,info.Name,info.Length,info.LastWriteTimeUtc.Ticks);
        }).ToArray();

        public Task<EverythingBatch> QueryAsync(string query,uint offset,uint limit,uint sort,CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            var keyword=new[]{"es-fixture","[abc]_%_中","sharedneedle"}.FirstOrDefault(term=>query.Contains(EverythingSearch.Literal(term),StringComparison.Ordinal));
            var fileList=System.Text.RegularExpressions.Regex.Match(query,"filelist:\"([^\"]*)\"");
            var paths=fileList.Success?fileList.Groups[1].Value.Split('|'):Array.Empty<string>();
            var excludesKeyword=keyword!=null && query.Contains("!"+EverythingSearch.Literal(keyword),StringComparison.Ordinal);
            var candidates=files.Where(file=>
            {
                var matchesName=keyword!=null && file.Name.Contains(keyword,StringComparison.OrdinalIgnoreCase);
                var matchesPath=paths.Contains(file.Path,StringComparer.OrdinalIgnoreCase);
                return excludesKeyword?matchesPath&&!matchesName:matchesPath||matchesName;
            });
            var sorted=(sort==6?candidates.OrderByDescending(file=>file.Size):
                sort==2?candidates.OrderByDescending(file=>file.Name,StringComparer.Ordinal):
                candidates.OrderBy(file=>file.Name,StringComparer.Ordinal)).ToArray();
            return Task.FromResult(new EverythingBatch(sorted.Skip((int)offset).Take((int)limit).ToArray(),(uint)sorted.Length,sort));
        }
    }
    private sealed class MissingName(IEverythingClient inner):IEverythingClient
    {
        public async Task<EverythingBatch> QueryAsync(string query,uint offset,uint limit,uint sort,CancellationToken token)
        {
            var result=await inner.QueryAsync(query,offset,limit,sort,token);
            var files=result.Files.Where(f=>f.Name!="body-only.txt").ToArray();
            return result with {Files=files,Total=result.Total-(uint)(result.Files.Count-files.Length)};
        }
    }
}
