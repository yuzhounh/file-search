using FileSearch.Contracts;

namespace FileSearch.Core;

public sealed class ContentIndexer : IAsyncDisposable
{
    private readonly IndexStore store;
    private readonly IndexCoordinator writer;
    private readonly IExtractorClient client;
    private readonly CancellationTokenSource lifetime = new();
    private readonly SemaphoreSlim wake = new(0, 1);
    private readonly object jobLock = new();
    private CancellationTokenSource? active;
    private long? activeRoot;
    private readonly Task worker;
    public event Action<string>? Progress;
    public event Action<IndexProgress>? DetailedProgress;
    private volatile bool paused;
    public bool Paused => paused;

    public ContentIndexer(IndexStore store, IndexCoordinator writer, IExtractorClient client)
    {
        this.store = store; this.writer = writer; this.client = client;
        writer.Changed += Signal;
        worker = Task.Run(WorkAsync);
        Signal();
    }

    private void Signal() { try { wake.Release(); } catch (SemaphoreFullException) { } catch (ObjectDisposedException) { } }
    public void CancelCurrent() { lock (jobLock) active?.Cancel(); }
    public void CancelRoot(long root)
    {
        lock (jobLock) { if (activeRoot == root) active?.Cancel(); }
    }
    public async Task PauseAsync(bool paused)
    {
        this.paused = paused;
        if (paused) lock (jobLock) active?.Cancel();
        await writer.WriteContentAsync(s => { s.SetContentPaused(paused); return true; }, notify: true);
        Signal();
    }

    private async Task WorkAsync()
    {
        var token = lifetime.Token;
        using var scope = new FileSearch.Ntfs.SqliteWorkScope(token);
        try
        {
            await writer.WriteContentAsync(s => { s.RecoverContentJobs(); paused = s.ContentPaused; return true; });
            var delay = Timeout.InfiniteTimeSpan;
            IndexProgress? lastIdle = null;
            void ReportIdle(IndexProgress idle)
            {
                if (lastIdle == idle) return;
                lastIdle = idle;
                Progress?.Invoke(idle.Message);
                DetailedProgress?.Invoke(idle);
            }
            while (!token.IsCancellationRequested)
            {
                await wake.WaitAsync(delay, token);
                delay = Timeout.InfiniteTimeSpan;
                if (!store.HasContentScopes)
                {
                    ReportIdle(new("正文索引未开启", false));
                    continue;
                }
                var operation = Guid.NewGuid();
                long completed = 0;
                while (!token.IsCancellationRequested)
                {
                    var job = await writer.WriteContentAsync(s => s.TakeContentJob());
                    if (job == null) break;
                    lastIdle = null;
                    using var cancel = CancellationTokenSource.CreateLinkedTokenSource(token);
                    lock (jobLock) { active = cancel; activeRoot = job.RootId; }
                    try
                    {
                        // A pause can race a claim; check after publishing the active handle.
                        if (paused || store.ContentPaused) cancel.Cancel();
                        cancel.Token.ThrowIfCancellationRequested();
                        Progress?.Invoke($"正在提取正文：{job.Path}");
                        DetailedProgress?.Invoke(new($"正在提取正文：{job.Path}", true, "正文队列", "提取正文",
                            completed, OperationId: operation, Unit: "个文件"));
                        var result = await client.ExtractAsync(new(job.RequestId, job.Path, job.RootPath, job.TextExtensions, job.EncodingName), cancel.Token);
                        cancel.Token.ThrowIfCancellationRequested();
                        var applied = await writer.WriteContentAsync(s =>
                        {
                            if (writer.HasPendingChanges(job)) { s.ReleaseContentJob(job); return false; }
                            return s.CompleteContentJob(job, result);
                        }, notify: true);
                        if (applied) completed++;
                    }
                    catch (OperationCanceledException)
                    {
                        await writer.WriteContentAsync(s => { s.ReleaseContentJob(job); return true; }, notify: true);
                    }
                    catch (Exception ex)
                    {
                        await writer.WriteContentAsync(s => s.CompleteContentJob(job, new("failed", Reason: $"正文任务失败：{ex.Message}")), notify: true);
                        completed++;
                    }
                    finally { lock (jobLock) { active = null; activeRoot = null; } }
                }
                var stats = store.ContentStatistics();
                var isPaused = store.ContentPaused;
                if (!isPaused && stats.Pending > 0) delay = store.NextContentWake();
                var message = isPaused ? "正文索引已暂停" : stats.Summary;
                ReportIdle(new(message, false, Stage: isPaused ? "已暂停" : stats.Pending > 0 ? "待处理" : "完成",
                    HasIssues: stats.Partial + stats.Skipped > 0));
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception ex)
        {
            var message = $"正文队列停止：{ex.Message}。重新启动程序后继续。";
            Progress?.Invoke(message);
            DetailedProgress?.Invoke(new(message, false, Stage: "失败", HasIssues: true));
        }
    }

    public void RequestStop()
    {
        writer.Changed -= Signal;
        lifetime.Cancel();
        lock (jobLock) active?.Cancel();
        Signal();
    }

    public async ValueTask DisposeAsync()
    {
        RequestStop();
        await worker.ConfigureAwait(false);
        await client.DisposeAsync();
        lifetime.Dispose(); wake.Dispose();
    }
}
