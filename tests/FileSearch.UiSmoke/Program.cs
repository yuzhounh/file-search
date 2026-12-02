using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using System.Windows.Markup;
using System.Xml.Linq;
using FileSearch.App;
using FileSearch.Core;
using FileSearch.Ntfs;

internal static class Program
{
    internal static Application CreateTestApplication()
    {
        var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        var project = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../../../"));
        var source = Path.Combine(project, "src/FileSearch.App/App.xaml");
        XNamespace wpf = "http://schemas.microsoft.com/winfx/2006/xaml/presentation";
        var resources = XDocument.Load(source).Root!.Element(wpf + "Application.Resources")!.Element(wpf + "ResourceDictionary")!;
        resources.SetAttributeValue(XNamespace.Xmlns + "x", "http://schemas.microsoft.com/winfx/2006/xaml");
        resources.SetAttributeValue(XNamespace.Xmlns + "local", "clr-namespace:FileSearch.App;assembly=FileSearch");
        app.Resources = (ResourceDictionary)XamlReader.Parse(resources.ToString(), new ParserContext { BaseUri = new Uri(source) });
        return app;
    }

    [STAThread]
    private static int Main(string[] args)
    {
        if(args.Contains("--layout"))return WindowLayoutSmoke.Run();
        if(args.Contains("--app-exit"))return AppExitSmoke.Run();
        if(args.Contains("--app-exit-child"))return AppExitSmoke.RunChild(args);
        if(args.Contains("--search-state"))return SearchStateSmoke.Run();
        if(args.Contains("--sdk-paths"))return SearchFailureRepro.CheckLongPaths();
        if (args.Length is 2 or 3 && args[0] == "--startup-timing")
            return StartupTimingSmoke.Run(Path.GetFullPath(args[1]), args.Length == 3 ? uint.Parse(args[2]) : 4096);
        if(args.Length==2 && args[0]=="--search-totals")return SearchTotalsSmoke.Run(Path.GetFullPath(args[1]));
        if(args.Contains("--search-scale"))return SearchScaleSmoke.Run();
        if(args.Length==2&&args[0]=="--search-failure-repro")return SearchFailureRepro.Run(Path.GetFullPath(args[1]));
        if(args.Contains("--index-rules-native"))return IndexRulesNativeSmoke.Run();
        if(args.Contains("--settings-save"))return SettingsSaveSmoke.Run();
        if(args.Contains("--exclusions"))return ExclusionSmoke.Run();
        if(args.Length==2 && args[0]=="--name-queries")
            return EverythingIntegration.Run(examplePath:Path.GetFullPath(args[1]));
        if(args.Contains("--everything"))return EverythingIntegration.Run();
        if(args.Length==2 && args[0]=="--migrate-body")return EverythingIntegration.Run(Path.GetFullPath(args[1]));
        var passed=0; var failed=false; var exiting=false;
        var app = CreateTestApplication();
        var native=new WaitingNative(); var exitClock=new Stopwatch();
        void Check(bool value,string message)
        {
            if(!value) throw new InvalidOperationException(message);
            passed++; Console.WriteLine("PASS: "+message);
        }
        app.Exit+=(_,_)=>
        {
            if(failed) return;
            try {Check(exiting && native.Stopped && exitClock.Elapsed<TimeSpan.FromSeconds(4),"window Exit drains active scan and shuts down promptly");}
            catch(Exception ex) {failed=true;Console.Error.WriteLine(ex);}
        };
        var watchdog=new DispatcherTimer {Interval=TimeSpan.FromSeconds(10)};
        watchdog.Tick+=(_,_)=> {failed=true;Console.Error.WriteLine("FAIL: window test timed out");app.Shutdown(1);}; watchdog.Start();
        app.Dispatcher.BeginInvoke(new Action(async ()=>
        {
            try
            {
                var project=Path.GetFullPath(Path.Combine(AppContext.BaseDirectory,"../../../../../"));
                var run=Path.Combine(project,"tmp","ui-smoke",Guid.NewGuid().ToString("N"));
                var files=Path.Combine(run,"files"); Directory.CreateDirectory(files);
                var store=new IndexStore(Path.Combine(run,"db","index.db")); var root=store.AddRoot(files);
                var entries=new[]{new FileEntry(Path.Combine(files,"one.txt"),"one.txt",1,1),new FileEntry(Path.Combine(files,"two.txt"),"two.txt",2,2)};
                store.Upsert(root.Id,entries,"fixture");
                // Construct the real WPF controls, without Show/Loaded or starting the user's application.
                var main=new MainWindow(); var writer=new IndexCoordinator(store,native);
                Set(main,"store",store); Set(main,"coordinator",writer);
                var results=(DataGrid)main.FindName("Results"); results.ItemsSource=entries; results.SelectedIndex=0;
                var next=(MenuItem)main.FindName("NextPageItem"); next.IsEnabled=true;
                var gate=(SemaphoreSlim)Get(main,"queryGate")!; await gate.WaitAsync();
                var scan=writer.RefreshAsync(); await native.Entered.Task.WaitAsync(TimeSpan.FromSeconds(4));
                var ticks=0; var timer=new DispatcherTimer {Interval=TimeSpan.FromMilliseconds(15)};
                timer.Tick+=(_,_)=>ticks++; timer.Start();
                typeof(MainWindow).GetMethod("ScheduleSearch",BindingFlags.Instance|BindingFlags.NonPublic)!.Invoke(main,[false,false]);
                await Task.Delay(250); timer.Stop();
                Check((bool)Get(main,"searchRunning")! && ticks>=3,"WPF dispatcher remains responsive during scan and pending search");
                Check(results.Items.Count==2 && ReferenceEquals(results.SelectedItem,entries[0]),"background query retains current results and selection");
                Check(FileCommands.Open.CanExecute(null,main) && FileCommands.CopyPath.CanExecute(null,main) && FileCommands.SelectAll.CanExecute(null,main),"open copy and selection commands stay enabled during background search");
                Check(next.IsEnabled,"background query does not disable paging");
                gate.Release();
                exiting=true;exitClock.Start();main.RequestExit();
                Check(main.Title.Contains("正在退出"),"Exit immediately displays shutdown feedback");
                _=scan.ContinueWith(t=> { _=t.Exception; },TaskContinuationOptions.OnlyOnFaulted);
            }
            catch(Exception ex) {failed=true;Console.Error.WriteLine(ex);app.Shutdown(1);}
        }));
        app.Run();
        Console.WriteLine($"{(failed ? "FAIL" : "PASS")}: {passed} WPF responsiveness checks; no real index opened.");
        return failed?1:0;
    }
    private static object? Get(object target,string field)=>target.GetType().GetField(field,BindingFlags.Instance|BindingFlags.NonPublic)!.GetValue(target);
    private static void Set(object target,string field,object value)=>target.GetType().GetField(field,BindingFlags.Instance|BindingFlags.NonPublic)!.SetValue(target,value);
    private sealed class WaitingNative:INtfsIndexer
    {
        public TaskCompletionSource Entered {get;}=new(TaskCreationOptions.RunContinuationsAsynchronously);
        public volatile bool Stopped;
        public NativeIndexSession? Open(SearchRoot root,IndexStore store,CancellationToken token,Action<string> progress)
        {
            Entered.TrySetResult();
            try {while(true) {token.ThrowIfCancellationRequested();SqliteWorkScope.Yield();Thread.Sleep(2);}}
            finally {Stopped=true;}
        }
    }
}
