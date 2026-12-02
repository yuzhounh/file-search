using System.IO;
using System.Windows;
using System.IO.Pipes;
using System.Security.Cryptography;
using System.Text;

namespace FileSearch.App;

public partial class App : Application
{
    private FileStream? instanceLock;
    private readonly CancellationTokenSource lifetime = new();
    private Task? activationListener;
    public static string DataDirectory { get; private set; } = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "FileSearch");
    public static bool NoScan { get; private set; }
    private static string PipeName => "FileSearch-" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(DataDirectory.ToUpperInvariant())))[..24];

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        if (SystemParameters.HighContrast) Resources.MergedDictionaries.Clear();
        else
        {
            Resources[SystemParameters.VerticalScrollBarWidthKey] = SystemParameters.VerticalScrollBarWidth * .75;
            Resources[SystemParameters.HorizontalScrollBarHeightKey] = SystemParameters.HorizontalScrollBarHeight * .75;
        }
        var dataIndex = Array.IndexOf(e.Args, "--data-dir");
        if (dataIndex >= 0 && dataIndex + 1 < e.Args.Length) DataDirectory = Path.GetFullPath(e.Args[dataIndex + 1]);
        NoScan = e.Args.Contains("--no-scan");
        try
        {
            Directory.CreateDirectory(DataDirectory);
            instanceLock = new FileStream(Path.Combine(DataDirectory, "instance.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        }
        catch (IOException)
        {
            if (e.Args.Contains("--startup")) Shutdown();
            else _ = ActivateExistingAsync();
            return;
        }
        catch (UnauthorizedAccessException ex)
        {
            MessageBox.Show($"无法访问索引目录：{ex.Message}", "File Search", MessageBoxButton.OK, MessageBoxImage.Error);
            Shutdown();
            return;
        }
        var main = new MainWindow(); MainWindow = main;
        main.InitializeLayout(DataDirectory);
        if (e.Args.Contains("--startup") && e.Args.Contains("--hidden"))
        {
            main.ShowActivated = false; main.ShowInTaskbar = false; main.Opacity = 0;
            RoutedEventHandler? hide = null;
            hide = (_, _) =>
            {
                main.Loaded -= hide;
                main.Hide(); main.Opacity = 1; main.ShowInTaskbar = true; main.ShowActivated = true;
            };
            main.Loaded += hide;
        }
        main.Show();
        SessionEnding += (_, _) => main.RequestExit();
        activationListener = Task.Run(ListenAsync);
    }

    private async Task ActivateExistingAsync()
    {
        try
        {
            using var pipe = new NamedPipeClientStream(".", PipeName, PipeDirection.Out, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
            await pipe.ConnectAsync(timeout.Token);
            await pipe.WriteAsync(new byte[] { 1 }, timeout.Token);
        }
        catch (Exception ex) when (ex is IOException or TimeoutException or OperationCanceledException or UnauthorizedAccessException)
        { MessageBox.Show("无法唤醒已有窗口，请检查程序是否正在退出，或数据目录是否可访问。", "File Search"); }
        finally { Shutdown(); }
    }
    private async Task ListenAsync()
    {
        var token = lifetime.Token;
        while (!token.IsCancellationRequested)
        {
            try
            {
                using var pipe = new NamedPipeServerStream(PipeName, PipeDirection.In, 1, PipeTransmissionMode.Byte,
                    PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
                await pipe.WaitForConnectionAsync(token).ConfigureAwait(false);
                var input = new byte[1];
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
                timeout.CancelAfter(2000);
                if (await pipe.ReadAsync(input, timeout.Token).ConfigureAwait(false) > 0)
                    _ = Dispatcher.InvokeAsync(() => (MainWindow as MainWindow)?.RestoreWindow(), System.Windows.Threading.DispatcherPriority.Normal, token);
            }
            catch (OperationCanceledException) { }
            catch (IOException)
            {
                try { await Task.Delay(300, token).ConfigureAwait(false); }
                catch (OperationCanceledException) when (token.IsCancellationRequested) { break; }
            }
        }
    }

    internal Task StopActivationAsync()
    {
        lifetime.Cancel();
        return activationListener ?? Task.CompletedTask;
    }

    protected override void OnExit(ExitEventArgs e)
    {
        lifetime.Cancel();
        instanceLock?.Dispose();
        base.OnExit(e);
    }
}
