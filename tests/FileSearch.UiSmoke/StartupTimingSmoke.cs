using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using FileSearch.App;
using FileSearch.Core;
using Microsoft.Data.Sqlite;

internal static class StartupTimingSmoke
{
    private const BindingFlags Instance = BindingFlags.Instance | BindingFlags.NonPublic;

    public static int Run(string sourceDatabase, uint batchLimit)
    {
        var app = Program.CreateTestApplication();
        app.Dispatcher.BeginInvoke(new Action(async () =>
        {
            try { await Measure(sourceDatabase, batchLimit); }
            catch (Exception ex) { Console.Error.WriteLine(ex); app.Shutdown(1); }
        }));
        return app.Run();
    }

    private static async Task Measure(string sourceDatabase, uint batchLimit)
    {
        var project = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../../../"));
        var directory = Directory.CreateDirectory(Path.Combine(project, "tmp", "Startup Timing", Guid.NewGuid().ToString("N"))).FullName;
        using (var source = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = sourceDatabase, Mode = SqliteOpenMode.ReadOnly, Pooling = false }.ToString()))
        using (var copy = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = Path.Combine(directory, "content.db"), Pooling = false }.ToString()))
        {
            source.Open(); copy.Open(); source.BackupDatabase(copy);
        }
        const string ruleFile = "Everything Index Rules.json";
        var rules = Path.Combine(Path.GetDirectoryName(sourceDatabase)!, ruleFile);
        if (File.Exists(rules)) File.Copy(rules, Path.Combine(directory, ruleFile));
        var checkedStore = BodyIndexMigration.Open(directory);
        var snapshot = new EverythingRuleManager(checkedStore).Read();
        if (snapshot.Rules.Any(rule => rule.Include && rule.Content == "body")) throw new InvalidOperationException("This timing case requires a name-only fixture");
        if (!EverythingRuleManager.IsReady) throw new InvalidOperationException("Shared Everything must already be ready");
        typeof(App).GetProperty("DataDirectory")!.SetValue(null, directory);

        var allocated = GC.GetTotalAllocatedBytes(true);
        var clock = Stopwatch.StartNew();
        var main = new MainWindow();
        var results = (DataGrid)main.FindName("Results");
        var box = (TextBox)main.FindName("SearchBox");
        var type = typeof(MainWindow);
        CountingClient? client = null;
        long prepared = 0;
        box.IsEnabledChanged += (_, _) =>
        {
            if (!box.IsEnabled) return;
            prepared = clock.ElapsedMilliseconds;
            var native = (EverythingClient)type.GetField("everything", Instance)!.GetValue(main)!;
            var store = (IndexStore)type.GetField("store", Instance)!.GetValue(main)!;
            client = new CountingClient(native, batchLimit);
            type.GetField("externalSearch", Instance)!.SetValue(main, new EverythingSearch(store, client));
        };
        type.GetMethod("WindowLoaded", Instance)!.Invoke(main, [main, new RoutedEventArgs()]);
        while (results.Items.Count == 0)
        {
            if (clock.Elapsed > TimeSpan.FromSeconds(30)) throw new TimeoutException("First page did not arrive");
            await Task.Delay(10);
        }
        results.ApplyTemplate();
        results.Measure(new Size(1040, 570));
        results.Arrange(new Rect(0, 0, 1040, 570));
        results.UpdateLayout();
        if (results.ItemContainerGenerator.ContainerFromIndex(0) is not DataGridRow { ActualHeight: > 0 })
            throw new InvalidOperationException("First data row was not laid out");
        var firstRow = clock.ElapsedMilliseconds;
        var firstPageBatches = client!.Calls;
        var firstPageCandidates = client.Candidates;
        var bytes = GC.GetTotalAllocatedBytes(true) - allocated;
        // Allow the previous version's one-second refresh timer to fire.
        await Task.Delay(1900);
        var active = (Task?)type.GetField("activeSearch", Instance)!.GetValue(main);
        if (active != null) await active.WaitAsync(TimeSpan.FromSeconds(20));
        Console.WriteLine(JsonSerializer.Serialize(new {rows = results.Items.Count, startToFirstRowMs = firstRow,
            preparedToFirstRowMs = firstRow - prepared, firstPageBatches, firstPageCandidates, batchLimit, logicalQueries = type.GetField("searchVersion", Instance)!.GetValue(main),
            allBatches = client.Calls, allocatedMiB = Math.Round(bytes / 1048576.0, 2)}));
        main.RequestExit();
    }

    private sealed class CountingClient(IEverythingClient inner, uint batchLimit) : IEverythingClient
    {
        public int Calls, Candidates;
        public async Task<EverythingBatch> QueryAsync(string query, uint offset, uint limit, uint sort, CancellationToken token)
        {
            Interlocked.Increment(ref Calls);
            var batch = await inner.QueryAsync(query, offset, Math.Min(limit, batchLimit), sort, token);
            Interlocked.Add(ref Candidates, batch.Files.Count);
            return batch;
        }
    }
}
