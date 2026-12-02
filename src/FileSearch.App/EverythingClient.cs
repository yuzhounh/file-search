using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows.Interop;
using System.Windows.Threading;
using FileSearch.Core;

namespace FileSearch.App;

internal sealed class EverythingDisconnectedException() : IOException("请检查 Everything 客户端是否正在运行。") { }

/// <summary>One asynchronous SDK query at a time; canceled replies cannot overwrite a newer query.</summary>
public sealed class EverythingClient : IEverythingClient, IDisposable
{
    private static readonly SemaphoreSlim lifecycle = new(1,1);
    internal static async Task<T> ChangeConfigurationAsync<T>(Func<Task<T>> action)
    {
        await lifecycle.WaitAsync();
        try { return await action(); }
        finally { lifecycle.Release(); }
    }
    private readonly Dispatcher dispatcher=Dispatcher.CurrentDispatcher;
    private readonly HwndSource window;
    private readonly SemaphoreSlim gate=new(1,1);
    private TaskCompletionSource<EverythingBatch>? pending;
    private uint reply;
    private bool disposed, usedSdkQuery;

    public EverythingReadiness Readiness => GetReadiness();

    internal static EverythingReadiness GetReadiness()
    {
        if (Native.Everything_IsDBLoaded()) return EverythingReadiness.Ready;
        return Native.Everything_GetLastError() == 0 ? EverythingReadiness.Loading : EverythingReadiness.Unavailable;
    }

    public EverythingClient()
    {
        window=new HwndSource(new HwndSourceParameters("FileSearch Everything IPC") {ParentWindow=new IntPtr(-3),WindowStyle=0});
        window.AddHook(Receive);
    }

    public async Task<EverythingBatch> QueryAsync(string query,uint offset,uint limit,uint sort,CancellationToken token)
    {
        await lifecycle.WaitAsync(token).ConfigureAwait(false);
        try { await gate.WaitAsync(token).ConfigureAwait(false); }
        catch { lifecycle.Release(); throw; }
        try
        {
            using var deadline=CancellationTokenSource.CreateLinkedTokenSource(token);
            deadline.CancelAfter(TimeSpan.FromSeconds(15));
            var completion=new TaskCompletionSource<EverythingBatch>(TaskCreationOptions.RunContinuationsAsynchronously);
            uint request=0;
            await dispatcher.InvokeAsync(()=>
            {
                ObjectDisposedException.ThrowIf(disposed,this);
                token.ThrowIfCancellationRequested();
                request=++reply; pending=completion;
                Native.Everything_Reset();
                usedSdkQuery = true;
                Native.Everything_SetSearchW(query);
                Native.Everything_SetReplyWindow(window.Handle); Native.Everything_SetReplyID(request);
                Native.Everything_SetOffset(offset); Native.Everything_SetMax(limit); Native.Everything_SetSort(sort);
                Native.Everything_SetRequestFlags(4|16|64);
                if (!Native.Everything_QueryW(false))
                {
                    var error = Native.Everything_GetLastError();
                    completion.TrySetException(error == Native.IpcError ? new EverythingDisconnectedException()
                        : new IOException($"Everything 查询失败（错误 {error}）。"));
                }
            });
            try {return await completion.Task.WaitAsync(deadline.Token).ConfigureAwait(false);}
            catch(OperationCanceledException) when(!token.IsCancellationRequested) {throw new TimeoutException("Everything 查询暂未返回，请缩小范围或重试。");}
            finally
            {
                await dispatcher.InvokeAsync(()=> {if(reply==request) {pending=null;++reply;}});
            }
        }
        finally {gate.Release();lifecycle.Release();}
    }

    private IntPtr Receive(IntPtr hwnd,int message,IntPtr wparam,IntPtr lparam,ref bool handled)
    {
        if(pending==null || !Native.Everything_IsQueryReply((uint)message,wparam,lparam,reply)) return IntPtr.Zero;
        handled=true;
        try
        {
            var count = Native.Everything_GetNumResults();
            var files = new List<FileEntry>(checked((int)count));
            using var buffer = new PathBuffer();
            for (uint i = 0; i < count; i++)
            {
                var full = buffer.Read(i);
                var knownSize=Native.Everything_GetResultSize(i,out var size);
                var knownDate=Native.Everything_GetResultDateModified(i,out var date);
                long ticks=0;
                if(knownDate && date>0) {try {ticks=DateTime.FromFileTimeUtc(date).Ticks;}catch(ArgumentOutOfRangeException){knownDate=false;}}
                var directory=Native.Everything_IsFolderResult(i);
                files.Add(new(full,Path.GetFileName(Path.TrimEndingDirectorySeparator(full)),Math.Max(0,size),ticks,
                    IsDirectory:directory,MetadataKnown:knownDate && (directory || knownSize && size>=0)));
            }
            pending.TrySetResult(new(files,Native.Everything_GetTotResults(),Native.Everything_GetResultListSort()));
        }
        catch(Exception ex) {pending.TrySetException(ex);}
        return new IntPtr(1);
    }

    // GetResultFullPathNameW returns UTF-16 characters, excluding the terminator.
    private sealed class PathBuffer : IDisposable
    {
        private const int InitialCapacity = 512;
        private int capacity = InitialCapacity;
        private IntPtr address = Marshal.AllocHGlobal(InitialCapacity * sizeof(char));

        public string Read(uint index)
        {
            var length = Native.Everything_GetResultFullPathNameW(index, address, (uint)capacity);
            if (length >= capacity - 1)
            {
                var pathLength = Native.Everything_GetResultFullPathNameW(index, IntPtr.Zero, 0);
                if (pathLength == 0) throw new IOException("Everything 无法确定结果路径的长度。");
                var required = checked((int)pathLength + 1);
                if (required > capacity)
                {
                    address = Marshal.ReAllocHGlobal(address, checked(required * sizeof(char)));
                    capacity = required;
                    length = Native.Everything_GetResultFullPathNameW(index, address, (uint)capacity);
                }
            }
            if (length == 0 || length >= capacity) throw new IOException($"Everything 无法完整读取结果路径（错误 {Native.Everything_GetLastError()}）。");
            return Marshal.PtrToStringUni(address, checked((int)length))!;
        }

        public void Dispose() => Marshal.FreeHGlobal(address);
    }

    internal static void StartBackground(string executable)
    {
        Process.Start(new ProcessStartInfo(executable, "-startup")
        {
            UseShellExecute = false, CreateNoWindow = true, WindowStyle = ProcessWindowStyle.Hidden,
            WorkingDirectory = Path.GetDirectoryName(executable)!
        })?.Dispose();
    }

    public static void EnsureBackground()
    {
        lifecycle.Wait();
        try { EnsureBackgroundCore(); }
        finally { lifecycle.Release(); }
    }
    private static void EnsureBackgroundCore()
    {
        // The shared user client owns the database. Do not create another instance or terminate it on exit.
        foreach(var process in Process.GetProcessesByName("Everything"))
        {
            using(process) {try {if(process.SessionId==Process.GetCurrentProcess().SessionId)return;}catch(InvalidOperationException){}}
        }
        var executable=Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),"Everything","Everything.exe");
        if(!File.Exists(executable)) throw new FileNotFoundException("请先安装 Everything；本软件不会创建另一套名称索引。",executable);
        StartBackground(executable);
    }

    public void Dispose()
    {
        if(disposed)return; disposed=true;pending?.TrySetCanceled();pending=null;
        window.RemoveHook(Receive);
        window.Dispose();
        if (usedSdkQuery) Native.Everything_CleanUp();
    }

    private static class Native
    {
        internal const uint IpcError = 2;
        private const string Dll="Everything64.dll";
        [DllImport(Dll)] public static extern void Everything_Reset();
        [DllImport(Dll)] public static extern void Everything_CleanUp();
        [DllImport(Dll,CharSet=CharSet.Unicode)] public static extern void Everything_SetSearchW(string query);
        [DllImport(Dll)] public static extern void Everything_SetReplyWindow(IntPtr window);
        [DllImport(Dll)] public static extern void Everything_SetReplyID(uint id);
        [DllImport(Dll)] public static extern void Everything_SetOffset(uint offset);
        [DllImport(Dll)] public static extern void Everything_SetMax(uint max);
        [DllImport(Dll)] public static extern void Everything_SetSort(uint sort);
        [DllImport(Dll)] public static extern void Everything_SetRequestFlags(uint flags);
        [DllImport(Dll)] [return:MarshalAs(UnmanagedType.Bool)] public static extern bool Everything_QueryW([MarshalAs(UnmanagedType.Bool)]bool wait);
        [DllImport(Dll)] [return:MarshalAs(UnmanagedType.Bool)] public static extern bool Everything_IsQueryReply(uint message,IntPtr wparam,IntPtr lparam,uint id);
        [DllImport(Dll)] public static extern uint Everything_GetNumResults();
        [DllImport(Dll)] public static extern uint Everything_GetTotResults();
        [DllImport(Dll)] public static extern uint Everything_GetLastError();
        [DllImport(Dll)] public static extern uint Everything_GetResultListSort();
        [DllImport(Dll)] [return:MarshalAs(UnmanagedType.Bool)] public static extern bool Everything_IsDBLoaded();
        [DllImport(Dll, ExactSpelling=true)] public static extern uint Everything_GetResultFullPathNameW(uint index,IntPtr buffer,uint length);
        [DllImport(Dll)] [return:MarshalAs(UnmanagedType.Bool)] public static extern bool Everything_IsFolderResult(uint index);
        [DllImport(Dll)] [return:MarshalAs(UnmanagedType.Bool)] public static extern bool Everything_GetResultSize(uint index,out long value);
        [DllImport(Dll)] [return:MarshalAs(UnmanagedType.Bool)] public static extern bool Everything_GetResultDateModified(uint index,out long value);
    }
}
