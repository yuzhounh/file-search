using System.Collections.Concurrent;
using FileSearch.Ntfs;
using Microsoft.Data.Sqlite;

namespace FileSearch.Core;

/// <summary>Owns one writer worker. Watcher callbacks only coalesce paths and wake it.</summary>
public sealed class IndexCoordinator : IAsyncDisposable
{
    private sealed record Work(Action<CancellationToken> Run, TaskCompletionSource Completion, long? ScanEpoch);
    private sealed record PendingChange(string Path,long Version);
    private readonly IndexStore store;
    private readonly IndexScanner scanner;
    private readonly CancellationTokenSource lifetime = new();
    private readonly SemaphoreSlim wake = new(0, 1);
    private readonly ConcurrentQueue<Work> commands = new();
    private readonly ConcurrentQueue<Work> foreground = new();
    private long scanEpoch;
    private volatile bool suspended;
    private bool stopping;
    private readonly ConcurrentDictionary<(long Root, string Key), PendingChange> pending = new();
    private readonly INtfsIndexer ntfs;
    private readonly HashSet<long> nativeRoots=[];
    private readonly Dictionary<long,DateTime> nextNativePoll=[];
    private long eventVersion;
    private readonly ConcurrentDictionary<long, byte> dirty = new();
    private readonly Dictionary<long, FileSystemWatcher[]> watchers = [];
    private readonly object scanLock = new();
    private CancellationTokenSource? activeScan;
    private readonly Task worker;
    private readonly Task? volumeMonitor;
    private VolumeInfo[]? changedVolumes;
    private long scanningRoot;
    public event Action<long>? VolumeUnavailable;
    public event Action? VolumesChanged;
    private volatile bool paused;
    public bool Paused => paused || suspended;
    public event Action<IndexProgress>? Progress;
    public event Action? Changed;

    public IndexCoordinator(IndexStore store, INtfsIndexer? ntfs = null, Func<IReadOnlyList<VolumeInfo>>? discoverVolumes = null)
    {
        this.store = store;
        scanner = new(store);
        this.ntfs=ntfs ?? new NtfsIndexer();
        paused = !store.BodyOnly && store.NamesPaused;
        worker = Task.Run(WorkerAsync);
        if (discoverVolumes != null) volumeMonitor = Task.Run(() => MonitorVolumesAsync(discoverVolumes));
    }

    private async Task MonitorVolumesAsync(Func<IReadOnlyList<VolumeInfo>> discover)
    {
        string? previous = null;
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(5));
        try
        {
            do
            {
                try
                {
                    var volumes = discover().ToArray();
                    var signature = string.Join('|',volumes.OrderBy(v=>v.Identity).Select(v=>$"{v.Identity}:{v.Path}:{v.Label}:{v.Ready}"));
                    if (signature != previous)
                    {
                        previous = signature; Interlocked.Exchange(ref changedVolumes,volumes);
                        var interrupted = Interlocked.Read(ref scanningRoot);
                        if (interrupted != 0) dirty[interrupted]=0;
                        InterruptScan(); Signal();
                    }
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            } while (await timer.WaitForNextTickAsync(lifetime.Token));
        }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { }
    }

    private void ReconcileVolumes()
    {
        if (Interlocked.Exchange(ref changedVolumes,null) is not { } volumes) return;
        var before=store.Roots().ToDictionary(r=>r.Id);
        foreach (var root in before.Values.Where(r=>r.Online && r.VolumeId.Length>0 && r.Kind!="folder"))
            if (!volumes.Any(v=>v.Identity==root.VolumeId && FilePaths.Key(v.Path)==FilePaths.Key(root.Path))) VolumeUnavailable?.Invoke(root.Id);
        store.RegisterVolumes(volumes);
        var after=store.Roots();
        var catalogChanged = before.Count != after.Count;
        foreach (var root in after)
        {
            if (before.TryGetValue(root.Id, out var old) && old.Online == root.Online && old.Path == root.Path)
            {
                catalogChanged |= old.Label != root.Label || old.Enabled != root.Enabled || old.VolumeId != root.VolumeId || old.Kind != root.Kind;
                continue;
            }
            catalogChanged = true;
            if(watchers.Remove(root.Id,out var group)) foreach(var watcher in group) watcher.Dispose();
            nativeRoots.Remove(root.Id); nextNativePoll.Remove(root.Id);
            foreach(var key in pending.Keys.Where(k=>k.Root==root.Id)) pending.TryRemove(key,out _);
            if(root.Enabled && root.Online) dirty[root.Id]=0; else dirty.TryRemove(root.Id,out _);
        }
        if (catalogChanged)
        {
            VolumesChanged?.Invoke();
            Changed?.Invoke();
        }
    }

    public Task AddRootAsync(string path) => Enqueue(token =>
    {
        var root = store.AddRoot(path);
        EnsureWatcher(root);
        Changed?.Invoke();
        Scan(root, root.Path, token);
    });

    public Task RemoveRootAsync(long id) => Enqueue(token =>
    {
        if (watchers.Remove(id, out var group)) foreach (var watcher in group) watcher.Dispose();
        dirty.TryRemove(id, out _);
        nativeRoots.Remove(id); nextNativePoll.Remove(id);
        store.RemoveRoot(id);
        Changed?.Invoke();
    });

    public Task CleanupNameCacheAsync() => Enqueue(token =>
    {
        if(Paused || !store.NameCleanupPending) return;
        var operation=Guid.NewGuid();
        Progress?.Invoke(new("后台整理旧索引；名称检索可继续使用",true,"旧索引","整理缓存",OperationId:operation));
        try
        {
            store.CleanupNameCache(token,count=>Progress?.Invoke(new("后台整理旧索引；名称检索可继续使用",true,"旧索引","整理缓存",count,OperationId:operation)));
            Progress?.Invoke(new("旧索引整理完成",false,"旧索引","完成",OperationId:operation));
        }
        catch(OperationCanceledException)
        {
            Progress?.Invoke(new("旧索引整理已停止，下次启动继续",false,"旧索引","已取消",OperationId:operation));
            throw;
        }
        finally { Changed?.Invoke(); }
    }, scanning: true);

    public Task RefreshAsync()
    {
        lock (scanLock) suspended = false;
        return Enqueue(token =>
    {
        ReconcileVolumes();
        foreach (var root in store.Roots().Where(r => r.Enabled && r.Online))
        {
            token.ThrowIfCancellationRequested();
            EnsureWatcher(root);
            Scan(root, root.Path, token);
        }
        }, scanning: true);
    }

    public void CancelScan()
    {
        lock (scanLock)
        {
            suspended = true;
            scanEpoch++;
            activeScan?.Cancel();
        }
        Progress?.Invoke(new("正在停止索引；已提交记录保留，可点击刷新继续", false, Stage: "正在停止"));
        Signal();
    }

    private void InterruptScan() { lock (scanLock) activeScan?.Cancel(); }

    public async Task PauseAsync(bool value)
    {
        if (value) { paused = true; CancelScan(); }
        await Enqueue(_ =>
        {
            store.SetNamesPaused(value); paused = value; suspended = value;
            if (!value) foreach (var root in store.Roots().Where(r => r.Enabled)) dirty[root.Id] = 0;
            Progress?.Invoke(new(value ? "名称索引已暂停" : "名称索引已恢复", false));
            Changed?.Invoke();
        }, priority: true);
        Signal();
    }

    public async Task<T> WriteContentAsync<T>(Func<IndexStore, T> operation, bool notify = false)
    {
        T result = default!;
        await Enqueue(_ => { result = operation(store); if (notify) Changed?.Invoke(); }, priority: true);
        return result;
    }

    public Task ConfigureContentAsync(long id, bool enabled, string encoding, string extensions, bool rebuild = false) =>
        Enqueue(_ => { store.ConfigureContent(id, enabled, encoding, extensions, rebuild); Changed?.Invoke(); });

    public Task UpdateCatalogAsync(Action<IndexStore> operation)
    {
        InterruptScan();
        return Enqueue(_ =>
        {
            operation(store);
            foreach (var group in watchers.Values) foreach (var watcher in group) watcher.Dispose();
            watchers.Clear(); nativeRoots.Clear(); nextNativePoll.Clear();
            Changed?.Invoke();
        });
    }

    public bool HasPendingChanges(ContentJob job) => dirty.ContainsKey(job.RootId) || pending.Any(p => p.Key.Root == job.RootId && FilePaths.Within(job.Path, p.Value.Path));

    public Task HydrateResultsAsync(IEnumerable<string> paths) => Enqueue(token =>
    {
        if (paused) return;
        var changed=false;
        foreach(var path in paths.Distinct(StringComparer.OrdinalIgnoreCase).Take(64)) { token.ThrowIfCancellationRequested(); changed |= store.HydrateMetadata(path); }
        if(changed) Changed?.Invoke();
    }, priority: true);

    private Task Enqueue(Action<CancellationToken> action, bool scanning = false, bool priority = false)
    {
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (scanLock)
        {
            if (stopping) return Task.FromCanceled(new CancellationToken(true));
            (priority ? foreground : commands).Enqueue(new(action, completion, scanning ? scanEpoch : null));
        }
        Signal();
        return completion.Task;
    }

    private void Signal()
    {
        try { wake.Release(); }
        catch (SemaphoreFullException) { }
        catch (ObjectDisposedException) { }
    }

    private void QueuePath(SearchRoot root, string path)
    {
        if (lifetime.IsCancellationRequested || !store.CanTraverse(path)) return;
        if(store.BodyOnly && (store.NameIndexPolicy.Unified
            ? !store.IsBodyFileAllowed(path) && store.ScanPaths(root,path).Count==0
            : !store.ContentScopes().Any(s=>s.Enabled && FilePaths.Within(path,s.Path)))) return;
        if (pending.Count >= 4096) dirty[root.Id] = 0;
        else pending[(root.Id, FilePaths.Key(path))] = new(path,Interlocked.Increment(ref eventVersion));
        Signal();
    }

    private bool EnsureWatcher(SearchRoot root)
    {
        if (!root.Enabled || !root.Online) return false;
        if (nativeRoots.Contains(root.Id)) return false;
        var paths = store.ScanPaths(root, root.Path).Where(Directory.Exists).ToArray();
        if (watchers.TryGetValue(root.Id, out var current) && current.Select(w => w.Path).Order().SequenceEqual(paths.Order(), StringComparer.OrdinalIgnoreCase)) return false;
        if (watchers.Remove(root.Id, out var previous)) foreach (var item in previous) item.Dispose();
        var group = new List<FileSystemWatcher>();
        foreach (var path in paths)
        {
        FileSystemWatcher? watcher = null;
        try
        {
            watcher = new(path)
            {
                IncludeSubdirectories = true,
                NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName | NotifyFilters.LastWrite | NotifyFilters.Size,
                InternalBufferSize = 32768
            };
            watcher.Created += (_, e) => QueuePath(root, e.FullPath);
            watcher.Changed += (_, e) => QueuePath(root, e.FullPath);
            watcher.Deleted += (_, e) => QueuePath(root, e.FullPath);
            watcher.Renamed += (_, e) => { QueuePath(root, e.OldFullPath); QueuePath(root, e.FullPath); };
            watcher.Error += (_, _) => { dirty[root.Id] = 0; Signal(); };
            watcher.EnableRaisingEvents = true;
            group.Add(watcher);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            watcher?.Dispose();
            store.SetState(root.Id, "监控不可用；可手动刷新");
            Progress?.Invoke(new($"无法监控 {path}：{ex.Message}", false, root.Path, "监控不可用", HasIssues: true));
        }
        }
        if (group.Count > 0) watchers[root.Id] = group.ToArray();
        return group.Count > 0;
    }

    private async Task WorkerAsync()
    {
        var token = lifetime.Token;
        try
        {
            while (!token.IsCancellationRequested)
            {
                await wake.WaitAsync(TimeSpan.FromSeconds(60), token);
                // Serve UI-priority work immediately; only background scans need the
                // 350 ms debounce that coalesces bursts of file-system events.
                DrainForeground(token);
                await Task.Delay(350, token);
                using var backgroundScope = new SqliteWorkScope(token);
                ReconcileVolumes();
                DrainForeground(token);
                var commandCount = 0;
                while (commandCount++ < 64 && commands.TryDequeue(out var work))
                {
                    try
                    {
                        token.ThrowIfCancellationRequested();
                        if (work.ScanEpoch is { } epoch && (epoch != Interlocked.Read(ref scanEpoch) || suspended))
                            throw new OperationCanceledException();
                        RunCancelable(work.Run, work.ScanEpoch);
                        work.Completion.TrySetResult();
                    }
                    catch (OperationCanceledException) { work.Completion.TrySetCanceled(); }
                    catch (Exception ex) { work.Completion.TrySetException(ex); }
                }
                token.ThrowIfCancellationRequested();
                if (Paused) continue;
                try
                {
                    var roots = store.Roots().Where(r => r.Enabled && r.Online).ToDictionary(r => r.Id);
                    // Missing media and failed watchers are retried without discarding their index.
                    foreach (var root in roots.Values)
                    {
                        if (watchers.ContainsKey(root.Id) && !Directory.Exists(root.Path))
                        {
                            watchers.Remove(root.Id, out var watcher);
                            foreach (var item in watcher!) item.Dispose();
                            store.SetState(root.Id, "离线／不可访问；保留旧索引");
                            Progress?.Invoke(new($"范围不可访问，已保留旧索引：{root.Path}", false, root.Path, "离线", HasIssues: true));
                            Changed?.Invoke();
                        }
                        if (Directory.Exists(root.Path))
                        {
                            if (EnsureWatcher(root)) dirty[root.Id] = 0;
                        }
                    }
                    var rescanned = new HashSet<long>();
                    foreach (var id in dirty.Keys)
                    {
                        if (!dirty.TryRemove(id, out _) || !roots.TryGetValue(id, out var root)) continue;
                        if (watchers.Remove(id, out var old)) foreach (var item in old) item.Dispose();
                        EnsureWatcher(root);
                        RunCancelable(ct => Scan(root, root.Path, ct, background: true), Interlocked.Read(ref scanEpoch));
                        rescanned.Add(id);
                    }
                    var updated = false;
                    foreach (var root in roots.Values.Where(r=>nativeRoots.Contains(r.Id)))
                    {
                        if(rescanned.Contains(root.Id)) continue;
                        if(pending.Keys.Any(k=>k.Root==root.Id) || !nextNativePoll.TryGetValue(root.Id,out var due) || due<=DateTime.UtcNow)
                        { RunCancelable(ct=>Scan(root,root.Path,ct,background:true), Interlocked.Read(ref scanEpoch)); rescanned.Add(root.Id); }
                    }
                    foreach (var key in pending.Keys)
                    {
                        if (!roots.TryGetValue(key.Root, out var root)) { pending.TryRemove(key,out _); continue; }
                        if(nativeRoots.Contains(key.Root)) continue;
                        if (!pending.TryRemove(key, out var change)) continue;
                        // Events arriving during a full scan still need processing: a file may
                        // change after that scan visited its directory.
                        RunCancelable(ct => UpdatePath(root, change.Path, ct), Interlocked.Read(ref scanEpoch));
                        updated = true;
                    }
                    foreach(var path in store.PendingMetadata()) { token.ThrowIfCancellationRequested(); updated |= store.HydrateMetadata(path); }
                    if (updated || rescanned.Count > 0) Changed?.Invoke();
                }
                catch (OperationCanceledException) when (!token.IsCancellationRequested)
                {
                    Progress?.Invoke(new("扫描已取消；可点击刷新索引继续。", false));
                    Changed?.Invoke();
                }
                catch (Exception ex) when (!token.IsCancellationRequested)
                {
                    Progress?.Invoke(new($"索引更新失败：{ex.Message}。可点击刷新索引重试。", false, Stage: "失败", HasIssues: true));
                }
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (SqliteException) when (token.IsCancellationRequested) { }
        finally
        {
            foreach (var group in watchers.Values) foreach (var watcher in group) watcher.Dispose();
            watchers.Clear();
            while (commands.TryDequeue(out var work)) work.Completion.TrySetCanceled();
            while (foreground.TryDequeue(out var work)) work.Completion.TrySetCanceled();
        }
    }

    private void DrainForeground(CancellationToken token)
    {
        for (var i = 0; i < 8 && foreground.TryDequeue(out var work); i++)
        {
            try
            {
                token.ThrowIfCancellationRequested();
                using var scope = new SqliteWorkScope(token);
                work.Run(token);
                work.Completion.TrySetResult();
            }
            catch (Exception ex) when (token.IsCancellationRequested || ex is OperationCanceledException)
            { work.Completion.TrySetCanceled(); }
            catch (Exception ex) { work.Completion.TrySetException(ex); }
        }
        if (!foreground.IsEmpty) Signal();
    }

    private void RunCancelable(Action<CancellationToken> action, long? expectedEpoch = null)
    {
        using var scan = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
        lock (scanLock)
        {
            if (expectedEpoch != null && (expectedEpoch != scanEpoch || suspended)) throw new OperationCanceledException();
            activeScan = scan;
        }
        var changedClock = System.Diagnostics.Stopwatch.StartNew();
        using var scope = new SqliteWorkScope(scan.Token, () => DrainForeground(lifetime.Token), () =>
        {
            if (changedClock.ElapsedMilliseconds < 2000) return;
            Changed?.Invoke(); changedClock.Restart();
        });
        try { scan.Token.ThrowIfCancellationRequested(); action(scan.Token); }
        catch (SqliteException) when (scan.IsCancellationRequested) { throw new OperationCanceledException(scan.Token); }
        finally { lock (scanLock) activeScan = null; }
    }

    private void Scan(SearchRoot root, string scope, CancellationToken token, bool background = false)
    {
        if (Paused) return;
        if(store.BodyOnly && store.ScanPaths(root,scope).Count==0) return;
        var operation = Guid.NewGuid();
        void Report(string message, bool busy = true, string? stage = null, long? completed = null,
            long? total = null, bool issues = false, string unit = "项") =>
            Progress?.Invoke(new(message, busy, scope, stage, completed, total, operation, background, issues, unit));
        if (!root.Online || (volumeMonitor != null && !VolumeCatalog.IsCurrent(root.Path,root.VolumeId)) || !Directory.Exists(root.Path))
        {
            store.SetState(root.Id, "离线／不可访问；保留旧索引");
            Report($"范围不可访问，已保留旧索引：{root.Path}", false, "离线", issues: true);
            Changed?.Invoke();
            return;
        }
        store.SetState(root.Id, "正在扫描");
        Report($"正在扫描：{scope}", stage: "准备索引");
        Interlocked.Exchange(ref scanningRoot,root.Id);
        try
        {
            if (!store.BodyOnly && scope==root.Path && !store.RequiresDirectoryScan(root))
            {
                var watermark=Interlocked.Read(ref eventVersion);
                try
                {
                    Report($"读取 NTFS：{scope}");
                    using var session=ntfs.Open(root,store,token,message=>Report(message));
                    if(session!=null)
                    {
                        Report($"准备写入索引：{scope}", stage: "准备写入");
                        var imported=store.ImportNative(root,session,token,
                            (done,total)=>Report($"写入索引：{scope}",stage:"写入索引",completed:done,total:total > 0 ? total : null),
                            ()=>Report($"整理索引：{scope}",stage:"整理索引"));
                        nativeRoots.Add(root.Id); nextNativePoll[root.Id]=DateTime.UtcNow.AddSeconds(30);
                        if (watchers.Remove(root.Id,out var redundant)) foreach (var watcher in redundant) watcher.Dispose();
                        foreach(var item in pending.Where(p=>p.Key.Root==root.Id && p.Value.Version<=watermark))
                            ((ICollection<KeyValuePair<(long Root,string Key),PendingChange>>)pending).Remove(item);
                        store.SetState(root.Id,"NTFS 就绪");
                        Report($"NTFS 索引已更新 · {root.Path} · 本次写入 {imported:N0} 项",false,"完成");
                        return;
                    }
                }
                catch(Exception ex) when(NtfsIndexer.CanFallback(ex))
                { Report($"NTFS 不可用，回退目录扫描：{root.Path} · {ex.Message}"); }
                nativeRoots.Remove(root.Id); store.InvalidateNative(root.Id);
            }
            Report($"目录扫描：{scope}", stage: "扫描目录", completed: 0, unit: "个文件");
            var result = scanner.Scan(root, scope, token, progress: (count,directory) =>
                Report($"目录扫描：{directory}",stage:"扫描目录",completed:count,unit:"个文件"));
            if (scope == root.Path && result.Errors == 0) store.RetryDeferredContent(root.Id);
            var state = result.Errors > 0 ? $"部分完成；{result.Errors:N0} 项不可读，保留旧条目"
                : watchers.ContainsKey(root.Id) ? "就绪 · 目录扫描" : "监控不可用；可手动刷新";
            store.SetState(root.Id, state);
            Report(result.Errors > 0 ? $"{state}。{result.LastError}" : $"索引已更新 · 本次扫描 {result.Seen:N0} 个文件",
                false,"完成",issues:result.Errors>0 || !watchers.ContainsKey(root.Id));
        }
        catch (Exception ex) when (token.IsCancellationRequested || ex is OperationCanceledException)
        {
            dirty[root.Id] = 0;
            Report("扫描已取消，已提交的索引保留。",false,"已取消");
            throw new OperationCanceledException(token);
        }
        catch
        {
            store.SetState(root.Id, "扫描失败；可刷新重试");
            Report("扫描失败；已有索引保留，可刷新重试。",false,"失败",issues:true);
            throw;
        }
        finally { Interlocked.Exchange(ref scanningRoot,0); Changed?.Invoke(); }
    }

    private void UpdatePath(SearchRoot root, string path, CancellationToken token)
    {
        if (!store.CanTraverse(path)) return;
        if (!Directory.Exists(root.Path)) return;
        try
        {
            var attributes = File.GetAttributes(path);
            if ((attributes & FileAttributes.ReparsePoint) != 0)
            {
                store.RemovePath(root.Id, path);
                return;
            }
            // Do not accept watcher events that traverse a junction or symlink.
            var parent = Path.GetDirectoryName(path);
            while (parent != null && FilePaths.Within(parent, root.Path))
            {
                if ((File.GetAttributes(parent) & FileAttributes.ReparsePoint) != 0) return;
                if (FilePaths.Key(parent) == FilePaths.Key(root.Path)) break;
                parent = Path.GetDirectoryName(parent);
            }
            if ((attributes & FileAttributes.Directory) != 0) Scan(root, path, token, background: true);
            else store.Upsert(root.Id, [IndexScanner.ReadEntry(path)], Guid.NewGuid().ToString("N"), forceContent: true);
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            if (Directory.Exists(root.Path)) store.RemovePath(root.Id, path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            store.SetState(root.Id, "部分更新失败；可刷新重试");
            Progress?.Invoke(new($"暂时无法读取 {path}：{ex.Message}", false));
        }
    }

    public void RequestStop()
    {
        lock (scanLock)
        {
            if (stopping) return;
            stopping = true;
            suspended = true;
            lifetime.Cancel();
            activeScan?.Cancel();
        }
        Signal();
    }

    public async ValueTask DisposeAsync()
    {
        RequestStop();
        await worker.ConfigureAwait(false);
        if (volumeMonitor != null) await volumeMonitor.ConfigureAwait(false);
        lifetime.Dispose();
        wake.Dispose();
    }
}
