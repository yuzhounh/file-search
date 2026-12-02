using System.IO;
using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using FileSearch.App;
using FileSearch.Core;
using Microsoft.Data.Sqlite;

internal static class SearchTotalsSmoke
{
    private const BindingFlags Instance = BindingFlags.Instance | BindingFlags.NonPublic;

    public static int Run(string liveDatabase)
    {
        var project = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../../../"));
        var app = Program.CreateTestApplication();

        app.Dispatcher.BeginInvoke(new Action(async () =>
        {
            try
            {
                var directory = Path.Combine(project, "tmp", "Search Totals Smoke", Guid.NewGuid().ToString("N"));
                Directory.CreateDirectory(directory);
                var database = Path.Combine(directory, "content.db");
                using (var source = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = liveDatabase, Mode = SqliteOpenMode.ReadOnly, Pooling = false }.ToString()))
                using (var copy = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = database, Pooling = false }.ToString()))
                {
                    source.Open(); copy.Open(); source.BackupDatabase(copy);
                }
                var ruleName = "Everything Index Rules.json";
                var liveRules = Path.Combine(Path.GetDirectoryName(liveDatabase)!, ruleName);
                if (File.Exists(liveRules)) File.Copy(liveRules, Path.Combine(directory, ruleName));
                var store = BodyIndexMigration.Open(directory);
                new EverythingRuleManager(store).Read();
                Check(store.NameIndexPolicy.RequiresClientFiltering, "live rule set requires local filtering");

                var window = new MainWindow();
                using var native = new EverythingClient();
                var client = new PausedCountClient(native);
                typeof(MainWindow).GetField("store", Instance)!.SetValue(window, store);
                typeof(MainWindow).GetField("externalSearch", Instance)!.SetValue(window, new EverythingSearch(store, client));
                var searchBox = (TextBox)window.FindName("SearchBox");
                var rows = ((DataGrid)window.FindName("Results")).Items;
                var result = (TextBlock)window.FindName("ResultStatus");
                var page = (TextBlock)window.FindName("PageStatus");
                var next = (MenuItem)window.FindName("NextPageItem");
                Task Active() => (Task)typeof(MainWindow).GetField("activeSearch", Instance)!.GetValue(window)!;
                void NewSearch() => typeof(MainWindow).GetMethod("ScheduleSearch", Instance)!.Invoke(window, [true, true]);
                var timeout = TimeSpan.FromSeconds(20);

                NewSearch();
                await Active().WaitAsync(timeout);
                Check(rows.Count == 500 && result.Text.StartsWith("最多 ") && page.Text == "第 1 页" && !client.Started.Task.IsCompleted,
                    "startup browsing shows the known upper bound without a background count");

                searchBox.Text = "深度学习";
                await client.Started.Task.WaitAsync(timeout);
                Check(rows.Count == 500 && result.Text == "正在统计…" && page.Text == "第 1 页" && next.IsEnabled,
                    "page 1 is available while the exact count is pending");
                var oldCount = Active();
                typeof(MainWindow).GetMethod("NextPageClick", Instance)!.Invoke(window, [window, new RoutedEventArgs()]);
                await Active().WaitAsync(timeout);
                var lastCount = rows.Count;
                var expected = $"共 {500+lastCount:N0} 项 · 共 2 页";
                Check(lastCount > 0 && !next.IsEnabled && result.Text == expected && page.Text == "第 2 页",
                    $"last page reports exact totals immediately: {result.Text}, {page.Text}, {lastCount} rows");
                await oldCount.WaitAsync(timeout);
                Check(client.Cancelled && result.Text == expected, "turning the page cancels the old count");

                client.Release.TrySetResult();
                NewSearch();
                await Active().WaitAsync(timeout);
                Check(rows.Count == 500 && result.Text == expected && page.Text == "第 1 页",
                    $"background count and final page agree: {result.Text}, {page.Text}");

                searchBox.Text = "  ";
                await Active().WaitAsync(timeout);
                Check(rows.Count == 500 && result.Text.StartsWith("最多 ") && page.Text == "第 1 页",
                    "a whitespace-only query returns to browsing without an exact count");

                searchBox.Text = "filesearch-smoke-no-match-14fa3bbc";
                await Active().WaitAsync(timeout);
                Check(rows.Count == 0 && result.Text == "共 0 项 · 共 0 页" && page.Text == "" && !next.IsEnabled,
                    "a new empty result clears the previous totals");
                app.Shutdown(0);
            }
            catch (Exception ex) { Console.Error.WriteLine(ex); app.Shutdown(1); }
        }));
        return app.Run();
    }

    private static void Check(bool condition, string description)
    {
        if (!condition) throw new InvalidOperationException(description);
        Console.WriteLine("PASS: " + description);
    }

    private sealed class PausedCountClient(IEverythingClient client) : IEverythingClient
    {
        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public bool Cancelled { get; private set; }

        public async Task<EverythingBatch> QueryAsync(string query, uint offset, uint limit, uint sort, CancellationToken token)
        {
            if (limit == 2048)
            {
                Started.TrySetResult();
                try { await Release.Task.WaitAsync(token); }
                catch (OperationCanceledException) { Cancelled = true; throw; }
            }
            return await client.QueryAsync(query, offset, limit, sort, token);
        }
    }
}
