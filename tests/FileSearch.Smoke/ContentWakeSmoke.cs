using System.Collections.Concurrent;
using System.Diagnostics;
using FileSearch.Contracts;
using FileSearch.Core;

internal static class ContentWakeSmoke
{
    public static async Task RunAsync(string run, Action<bool,string> check, Func<Func<bool>,string,Task> until)
    {
        var files = Directory.CreateDirectory(Path.Combine(run, "body-wake-files")).FullName;
        var file = Path.Combine(files, "sample.txt");
        File.WriteAllText(file, "sample text");
        var store = BodyIndexMigration.Open(Path.Combine(run, "body-wake-db"));
        var root = store.AddRoot(files);
        await using var writer = new IndexCoordinator(store);
        var client = new RetryOnce();
        await using var indexer = new ContentIndexer(store, writer, client);
        var states = new ConcurrentQueue<IndexProgress>();
        indexer.DetailedProgress += states.Enqueue;
        // Synchronize with a complete initial wake whether or not the startup notification was observed.
        await writer.WriteContentAsync(_ => true, notify: true);
        await Task.Delay(500);
        var idle = states.Count;
        await Task.Delay(2200);
        check(states.Count == idle && client.Calls.IsEmpty, "disabled body indexing stays idle past the former polling interval");

        await indexer.PauseAsync(true);
        await writer.WriteContentAsync(s =>
        {
            s.SetContentScope(files, true, "auto", ".txt");
            s.Upsert(root.Id, [IndexScanner.ReadEntry(file)], "wake-test");
            return true;
        }, notify: true);
        await until(() => states.Any(state => state.Stage == "已暂停"), "rule change wakes the paused queue");
        check(client.Calls.IsEmpty, "paused queue does not claim an enabled file");
        await indexer.PauseAsync(false);
        await until(() => store.ContentStatistics().Ready == 1, "due transient retry wakes without a second file change");
        var times = client.Calls.ToArray();
        check(times.Length == 2 && Stopwatch.GetElapsedTime(times[0], times[1]) >= TimeSpan.FromMilliseconds(1800),
            "transient retry honors its stored deadline");
        check(store.Search("sample text", includeContent:true).Files.Count == 1, "resumed job makes only its authorized text searchable");
    }

    private sealed class RetryOnce : IExtractorClient
    {
        public ConcurrentQueue<long> Calls { get; } = new();

        public Task<ExtractionResult> ExtractAsync(ExtractionRequest request, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            Calls.Enqueue(Stopwatch.GetTimestamp());
            if (Calls.Count == 1) return Task.FromResult(new ExtractionResult("failed", Reason:"fixture busy", Transient:true));
            var info = new FileInfo(request.Path);
            return Task.FromResult(new ExtractionResult("ready", File.ReadAllText(request.Path), SourceSize:info.Length, SourceModified:info.LastWriteTimeUtc.Ticks));
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
