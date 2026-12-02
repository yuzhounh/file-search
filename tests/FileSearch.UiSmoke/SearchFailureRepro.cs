using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Threading;
using FileSearch.App;
using FileSearch.Core;

internal static class SearchFailureRepro
{
    public static int CheckLongPaths()
    {
        var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        app.Dispatcher.BeginInvoke(new Action(async () =>
        {
            try
            {
                var project = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../../../"));
                var marker = "路径验证" + Guid.NewGuid().ToString("N");
                var expected = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (var length in new[] { 511, 512, 735 })
                {
                    var directory = Path.Combine(project, "tmp", "SDK Paths", Guid.NewGuid().ToString("N"));
                    var suffix = marker;
                    while (length - Path.Combine(directory, suffix).Length > 120) directory = Path.Combine(directory, new string('目', 70));
                    Directory.CreateDirectory(directory);
                    var name = new string('文', length - Path.Combine(directory, suffix).Length) + suffix;
                    var path = Path.Combine(directory, name);
                    Directory.CreateDirectory(path);
                    expected.Add(path);
                }
                using var client = new EverythingClient();
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
                while (true)
                {
                    var batch = await client.QueryAsync("folder: " + EverythingSearch.Literal(marker), 0, 8, 1, timeout.Token);
                    if (batch.Files.Count == expected.Count)
                    {
                        if (!expected.SetEquals(batch.Files.Select(entry => entry.Path))) throw new InvalidOperationException("SDK returned truncated paths");
                        break;
                    }
                    await Task.Delay(150, timeout.Token);
                }
                Console.WriteLine("PASS: complete Unicode SDK paths at 511, 512 and 735 UTF-16 characters");
                app.Shutdown(0);
            }
            catch (Exception ex) { Console.Error.WriteLine(ex); app.Shutdown(1); }
        }));
        return app.Run();
    }

    public static int Run(string directory)
    {
        var app=new Application{ShutdownMode=ShutdownMode.OnExplicitShutdown};var failed=false;
        var watchdog=new DispatcherTimer{Interval=TimeSpan.FromSeconds(28)};
        watchdog.Tick+=(_,_)=>{failed=true;Console.Error.WriteLine("Search reproduction timed out");app.Shutdown(1);};watchdog.Start();
        app.Dispatcher.BeginInvoke(new Action(async()=>
        {
            try
            {
                // The caller supplies a disposable SQLite backup; never open the user's live database here.
                var store=new IndexStore(Path.Combine(directory,"content.db"),bodyOnly:true);
                var rules=store.ImportLegacyIndexRules(EverythingRuleFile.Import(File.ReadAllText(Path.Combine(directory,"Everything.ini"))));
                store.ActivateUnifiedRules(rules);
                var policy=new NameIndexPolicy(rules);
                Console.WriteLine($"Physical exclusion expressions: files={policy.DeniedPattern(false).Length}; folders={policy.DeniedPattern(true).Length}");
                using var client=new EverythingClient();var watch=Stopwatch.StartNew();
                var simple=await client.QueryAsync("",0,1,1,default);
                Console.WriteLine($"Simple Everything query: {watch.ElapsedMilliseconds} ms; total={simple.Total}; rules={rules.Length}");
                var wrapper=new RecordingClient(client,directory);var search=new EverythingSearch(store,wrapper);
                watch.Restart();var result=await search.SearchAsync("",false,null,null,SearchSort.Name,false,default);
                Console.WriteLine($"Startup search: {watch.ElapsedMilliseconds} ms; results={result.Files.Count}; total={result.Total}");
                if(result.Files.Count==0)throw new Exception("Startup returned no results");
            }
            catch(Exception ex){failed=true;Console.Error.WriteLine(ex);}
            finally{watchdog.Stop();app.Shutdown(failed?1:0);}
        }));
        app.Run();return failed?1:0;
    }
    private sealed class RecordingClient(IEverythingClient inner,string directory):IEverythingClient
    {
        public Task<EverythingBatch> QueryAsync(string query,uint offset,uint limit,uint sort,CancellationToken token)
        {File.WriteAllText(Path.Combine(directory,"query.txt"),query);Console.WriteLine($"Query: chars={query.Length}; offset={offset}; max={limit}; sort={sort}");return inner.QueryAsync(query,offset,limit,sort,token);}
    }
}
