using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using FileSearch.App;
using FileSearch.Core;
using System.Windows.Media.Imaging;

internal static class AppExitSmoke
{
    private const BindingFlags Instance = BindingFlags.Instance | BindingFlags.NonPublic;

    public static int Run()
    {
        try
        {
            var project = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../../../"));
            foreach (var mode in new[] { "menu", "tray", "early" })
            {
                var directory = Directory.CreateDirectory(Path.Combine(project, "tmp", "Exit Smoke", Guid.NewGuid().ToString("N"))).FullName;
                using var child = Start(directory, mode);
                try
                {
                    if (!child.WaitForExit(15000)) throw new TimeoutException($"The {mode} exit left the test process alive");
                    if (child.ExitCode != 0 || !File.Exists(Path.Combine(directory, "Exit observed.txt")))
                    {
                        var error = Path.Combine(directory, "Failure.txt");
                        throw new InvalidOperationException($"The {mode} exit did not complete: {child.ExitCode}. " + (File.Exists(error) ? File.ReadAllText(error) : ""));
                    }
                    using var lockProbe = File.Open(Path.Combine(directory, "instance.lock"), FileMode.Open, FileAccess.Read, FileShare.None);
                    Console.WriteLine($"PASS: {mode} exits the process and releases the instance lock");
                }
                finally
                {
                    if (!child.HasExited) child.Kill(entireProcessTree: true);
                }
            }
            return 0;
        }
        catch (Exception ex) { Console.Error.WriteLine(ex); return 1; }
    }

    private static Process Start(string directory, string mode)
    {
        var start = new ProcessStartInfo(Environment.ProcessPath!) { UseShellExecute = false, CreateNoWindow = true };
        foreach (var arg in new[] { "--app-exit-child", mode, "--data-dir", directory, "--no-scan" }) start.ArgumentList.Add(arg);
        if (mode is "tray" or "early")
        {
            start.ArgumentList.Add("--startup");
            start.ArgumentList.Add("--hidden");
        }
        return Process.Start(start)!;
    }

    public static int RunChild(string[] args)
    {
        var mode = args[Array.IndexOf(args, "--app-exit-child") + 1];
        var app = new App();
        app.InitializeComponent();
        if (mode == "duplicate") return app.Run();
        app.Exit += (_, _) => File.WriteAllText(Path.Combine(App.DataDirectory, "Exit observed.txt"), mode);
        app.Startup += (_, _) => _ = app.Dispatcher.InvokeAsync(async () =>
        {
            try
            {
                var main = (MainWindow)app.MainWindow;
                var clock = Stopwatch.StartNew();
                while (mode != "early" && typeof(MainWindow).GetField("trayMenu", Instance)!.GetValue(main) == null)
                {
                    if (clock.Elapsed > TimeSpan.FromSeconds(8)) throw new TimeoutException("File Search initialization did not complete");
                    await Task.Delay(20);
                }
                if (mode != "early")
                {
                    var entry = new FileEntry(Path.Combine(App.DataDirectory, "fixture.txt"), "fixture.txt", 0, 0);
                    var icon = (Task<BitmapSource?>)typeof(SystemFileIcon).GetMethod("GetIconAsync", BindingFlags.NonPublic | BindingFlags.Static)!.Invoke(null, [entry, 16])!;
                    await icon.WaitAsync(TimeSpan.FromSeconds(3));
                }
                if (mode == "tray")
                {
                    using var duplicate = Start(App.DataDirectory, "duplicate");
                    await duplicate.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(4));
                    if (duplicate.ExitCode != 0) throw new InvalidOperationException("Second launch did not hand off");
                    main.Hide();
                    var tray = typeof(MainWindow).GetField("trayMenu", Instance)!.GetValue(main)!;
                    var popup = (ContextMenu)tray.GetType().GetMethod("CreatePopup", Instance)!.Invoke(tray, null)!;
                    popup.Items.OfType<MenuItem>().Single(item => Equals(item.Header, "退出")).RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
                }
                else
                {
                    var menu = ((DockPanel)main.Content).Children.OfType<Menu>().Single();
                    var file = (MenuItem)menu.Items[0];
                    file.Items.OfType<MenuItem>().Single(item => Equals(item.Header, "退出")).RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
                }
            }
            catch (Exception ex)
            {
                File.WriteAllText(Path.Combine(App.DataDirectory, "Failure.txt"), ex.ToString());
                app.Shutdown(1);
            }
        }, DispatcherPriority.Send);
        var result = app.Run();
        if (result == 0 && mode != "early")
        {
            var worker = (Lazy<Thread>)typeof(SystemFileIcon).GetField("Worker", BindingFlags.NonPublic | BindingFlags.Static)!.GetValue(null)!;
            if (worker.IsValueCreated && !worker.Value.Join(500)) return 2;
        }
        return result;
    }
}
