using System.IO;
using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Threading;
using FileSearch.App;
using FileSearch.Core;

internal static class SearchStateSmoke
{
    private const BindingFlags Instance = BindingFlags.Instance | BindingFlags.NonPublic;

    private sealed class Client : IEverythingClient
    {
        public EverythingReadiness Readiness { get; set; }
        public Func<Task<EverythingBatch>> Reply { get; set; } = () => Task.FromResult(new EverythingBatch([], 0, 1));
        public int Calls;
        public Task<EverythingBatch> QueryAsync(string query, uint offset, uint limit, uint sort, CancellationToken token)
        {
            Interlocked.Increment(ref Calls);
            return Reply();
        }
    }

    public static int Run()
    {
        var app = Program.CreateTestApplication();
        app.Dispatcher.BeginInvoke(new Action(async () =>
        {
            try { await CheckWindow(); app.Shutdown(0); }
            catch (Exception ex) { Console.Error.WriteLine(ex); app.Shutdown(1); }
        }));
        return app.Run();
    }

    private static async Task CheckWindow()
    {
        var project = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../../../"));
        var directory = Path.Combine(project, "tmp", "Search State", Guid.NewGuid().ToString("N"));
        var files = Directory.CreateDirectory(Path.Combine(directory, "files")).FullName;
        var store = BodyIndexMigration.Open(Path.Combine(directory, "db"));
        store.AddRoot(files);
        await using var writer = new IndexCoordinator(store);
        var main = new MainWindow();
        var client = new Client();
        var type = typeof(MainWindow);
        type.GetField("store", Instance)!.SetValue(main, store);
        type.GetField("externalSearch", Instance)!.SetValue(main, new EverythingSearch(store, client));
        type.GetField("coordinator", Instance)!.SetValue(main, writer);
        new WindowInteropHelper(main).EnsureHandle();
        var settings = new IndexSettingsWindow(main, store, writer, null, SettingsSection.General);
        typeof(IndexSettingsWindow).GetMethod("SettingsLoaded", Instance)!.Invoke(settings, [settings, new RoutedEventArgs()]);
        await Until(() => ((FrameworkElement)settings.FindName("SettingsActions")).IsEnabled);
        var empty = (FrameworkElement)main.FindName("EmptySearchPanel");
        var hint = (TextBlock)main.FindName("EmptySearchText");
        var status = (TextBlock)settings.FindName("FileSearchStatus");
        var retry = (Button)main.FindName("RetrySearchButton");
        var rows = ((DataGrid)main.FindName("Results")).Items;
        var refresh = (Button)settings.FindName("RefreshBodyButton");
        var stop = (Button)settings.FindName("StopBodyButton");
        var pause = (Button)settings.FindName("PauseButton");
        var body = (FrameworkElement)settings.FindName("BodyActivity");
        var timer = (DispatcherTimer)type.GetField("everythingReadyTimer", Instance)!.GetValue(main)!;
        timer.Interval = TimeSpan.FromMilliseconds(35);
        Task Active() => (Task)type.GetField("activeSearch", Instance)!.GetValue(main)!;
        void Search() => type.GetMethod("ScheduleSearch", Instance)!.Invoke(main, [true, true]);
        bool Matches(string text) => hint.Text.Contains(text) && status.Text == hint.Text;
        try
        {
            Check(empty.Visibility == Visibility.Visible && Matches("准备搜索"), "startup hint is visible in the list and settings");
            Check(body.Visibility == Visibility.Collapsed && !refresh.IsEnabled && !stop.IsEnabled && !pause.IsEnabled,
                "zero body scopes collapse detail and disable body commands");
            type.GetMethod("SetStatusBarShown", Instance)!.Invoke(main, [false]);
            client.Readiness = EverythingReadiness.Loading;
            Search();
            Check(Matches("等待 Everything") && retry.Visibility == Visibility.Collapsed && client.Calls == 0,
                "loading has a visible explanation with the status bar hidden");
            client.Readiness = EverythingReadiness.Unavailable;
            await Until(() => Matches("无法连接") && retry.Visibility == Visibility.Visible);
            var reply = new TaskCompletionSource<EverythingBatch>(TaskCreationOptions.RunContinuationsAsynchronously);
            client.Reply = () => reply.Task;
            client.Readiness = EverythingReadiness.Ready;
            await Until(() => client.Calls == 1);
            Check(Matches("第一页"), "client recovers and starts a single first-page query");
            reply.SetResult(new([new(Path.Combine(files, "one.txt"), "one.txt", 1, 1)], 1, 1));
            await Active();
            Check(rows.Count == 1 && empty.Visibility == Visibility.Collapsed && Matches("已显示 1 项"), "loaded page reports its row count");
            client.Reply = () => Task.FromResult(new EverythingBatch([], 0, 1));
            Search(); await Active();
            Check(Matches("没有匹配项") && retry.Visibility == Visibility.Collapsed, "completed empty page has a distinct state");
            client.Reply = () => Task.FromException<EverythingBatch>(new TimeoutException("模拟延迟"));
            Search(); await Active();
            Check(Matches("查询超时") && retry.Visibility == Visibility.Visible, "query timeout offers a retry");

            var late = new TaskCompletionSource<EverythingBatch>(TaskCreationOptions.RunContinuationsAsynchronously);
            client.Reply = () => late.Task;
            var before = client.Calls;
            Search(); var old = Active();
            await Until(() => client.Calls > before);
            client.Readiness = EverythingReadiness.Loading;
            Search();
            late.SetException(new IOException("旧查询"));
            await old;
            Check(Matches("等待 Everything") && !hint.Text.Contains("旧查询"), "late failure cannot overwrite a newer waiting search");

            store.SetContentScope(files, true, "auto", ".txt");
            typeof(IndexSettingsWindow).GetMethod("UpdateProgress", Instance)!.Invoke(settings, null);
            Check(body.Visibility == Visibility.Visible && refresh.IsEnabled && !stop.IsEnabled, "enabled idle scope permits refresh only");
            type.GetProperty("Scanning")!.SetValue(main, true);
            typeof(IndexSettingsWindow).GetMethod("UpdateProgress", Instance)!.Invoke(settings, null);
            Check(stop.IsEnabled, "running discovery enables stop");
        }
        finally { timer.Stop(); settings.Close(); }
    }

    private static async Task Until(Func<bool> predicate)
    {
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (!predicate())
        {
            if (DateTime.UtcNow >= deadline) throw new TimeoutException("Expected UI state was not reached");
            await Task.Delay(15);
        }
    }

    private static void Check(bool condition, string description)
    {
        if (!condition) throw new InvalidOperationException(description);
        Console.WriteLine("PASS: " + description);
    }
}
