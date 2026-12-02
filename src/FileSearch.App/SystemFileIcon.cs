using System.Collections.Concurrent;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using FileSearch.Core;

namespace FileSearch.App;

public sealed class SystemFileIcon : Image
{
    public static readonly DependencyProperty EntryProperty = DependencyProperty.Register(
        nameof(Entry), typeof(FileEntry), typeof(SystemFileIcon), new PropertyMetadata(null, EntryChanged));
    private CancellationTokenSource? pending;

    public FileEntry? Entry { get => (FileEntry?)GetValue(EntryProperty); set => SetValue(EntryProperty, value); }

    public SystemFileIcon()
    {
        Loaded += (_, _) => RefreshIcon();
        Unloaded += (_, _) => CancelPending();
    }

    private static void EntryChanged(DependencyObject target, DependencyPropertyChangedEventArgs args)
    {
        var icon = (SystemFileIcon)target;
        icon.CancelPending();
        icon.Source = args.NewValue is FileEntry { IsDirectory: true } ? FolderFallback : FileFallback;
        if (icon.IsLoaded) icon.RefreshIcon();
    }

    private void CancelPending()
    {
        pending?.Cancel();
        pending?.Dispose();
        pending = null;
    }

    private async void RefreshIcon()
    {
        CancelPending();
        if (Entry is not { } entry) return;
        var request = pending = new CancellationTokenSource();
        try
        {
            var pixels = Math.Clamp((int)Math.Ceiling(16 * VisualTreeHelper.GetDpi(this).DpiScaleX), 16, 256);
            var image = await GetIconAsync(entry, pixels).WaitAsync(request.Token);
            if (ReferenceEquals(pending, request) && image != null) Source = image;
        }
        catch (OperationCanceledException) { }
        finally
        {
            if (ReferenceEquals(pending, request)) { pending = null; request.Dispose(); }
        }
    }

    private readonly record struct IconKey(string Extension, bool Directory, int Pixels);
    private sealed record IconRequest(IconKey Key, TaskCompletionSource<BitmapSource?> Completion);
    private static readonly Dictionary<IconKey, Task<BitmapSource?>> Cache = [];
    private static readonly BlockingCollection<IconRequest> Queue = new();
    private static readonly TaskCompletionSource WorkerExited = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private static readonly Lazy<Thread> Worker = new(() =>
    {
        var thread = new Thread(LoadIcons) { IsBackground = true, Name = "System file icons" };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        return thread;
    });

    private static Task<BitmapSource?> GetIconAsync(FileEntry entry, int pixels)
    {
        // Query the registered type, never a result's real path (including offline drives).
        var key = new IconKey(entry.IsDirectory ? "" : Path.GetExtension(entry.Name).ToLowerInvariant(), entry.IsDirectory, pixels);
        lock (Cache)
        {
            if (Queue.IsAddingCompleted) return Task.FromResult<BitmapSource?>(null);
            if (Cache.TryGetValue(key, out var cached)) return cached;
            var completion = new TaskCompletionSource<BitmapSource?>(TaskCreationOptions.RunContinuationsAsynchronously);
            Cache.Add(key, completion.Task);
            _ = Worker.Value;
            Queue.Add(new(key, completion));
            return completion.Task;
        }
    }

    internal static Task StopAsync()
    {
        lock (Cache)
        {
            Queue.CompleteAdding();
            return Worker.IsValueCreated ? WorkerExited.Task : Task.CompletedTask;
        }
    }

    private static void LoadIcons()
    {
        var initialized = CoInitializeEx(IntPtr.Zero, 2) >= 0;
        try
        {
            foreach (var request in Queue.GetConsumingEnumerable())
            {
                BitmapSource? image = null;
                try { if (!Queue.IsAddingCompleted) image = ReadIcon(request.Key); }
                catch (Exception ex) when (ex is ExternalException or ArgumentException or InvalidOperationException or NotSupportedException) { }
                request.Completion.TrySetResult(image);
            }
        }
        finally
        {
            if (initialized) CoUninitialize();
            WorkerExited.TrySetResult();
        }
    }

    private static BitmapSource? ReadIcon(IconKey key)
    {
        const uint icon = 0x100, smallIcon = 1, useFileAttributes = 0x10;
        var flags = icon | useFileAttributes | (key.Pixels <= 16 ? smallIcon : 0);
        var info = new ShellFileInfo();
        try
        {
            var result = SHGetFileInfoW(key.Directory ? "folder" : "file" + key.Extension,
                key.Directory ? 0x10u : 0x80u, ref info, (uint)Marshal.SizeOf<ShellFileInfo>(), flags);
            if (result == IntPtr.Zero || info.Icon == IntPtr.Zero) return null;
            var image = Imaging.CreateBitmapSourceFromHIcon(info.Icon, Int32Rect.Empty,
                BitmapSizeOptions.FromWidthAndHeight(key.Pixels, key.Pixels));
            image.Freeze();
            return image;
        }
        finally { if (info.Icon != IntPtr.Zero) DestroyIcon(info.Icon); }
    }

    private static readonly ImageSource FileFallback = Fallback(
        "M3,1.5 L9,1.5 13,5.5 13,14.5 3,14.5 Z M9,1.5 L9,5.5 13,5.5 M5,8 L11,8 M5,10.5 L11,10.5", "#F5F8FC", "#768BA5");
    private static readonly ImageSource FolderFallback = Fallback(
        "M1,3 L6,3 8,5 15,5 15,13.5 1,13.5 Z M1,6 L15,6", "#F6CF70", "#B48A32");

    private static ImageSource Fallback(string path, string fill, string stroke)
    {
        var drawing = new DrawingGroup();
        drawing.Children.Add(new GeometryDrawing(Brushes.Transparent, null, new RectangleGeometry(new Rect(0, 0, 16, 16))));
        drawing.Children.Add(new GeometryDrawing((Brush)new BrushConverter().ConvertFromString(fill)!,
            new Pen((Brush)new BrushConverter().ConvertFromString(stroke)!, 1), Geometry.Parse(path)));
        var image = new DrawingImage(drawing);
        image.Freeze();
        return image;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct ShellFileInfo
    {
        public IntPtr Icon;
        public int IconIndex;
        public uint Attributes;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)] public string DisplayName;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 80)] public string TypeName;
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern IntPtr SHGetFileInfoW(string path, uint attributes, ref ShellFileInfo info, uint size, uint flags);
    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DestroyIcon(IntPtr icon);
    [DllImport("ole32.dll")]
    private static extern int CoInitializeEx(IntPtr reserved, uint apartment);
    [DllImport("ole32.dll")]
    private static extern void CoUninitialize();
}
