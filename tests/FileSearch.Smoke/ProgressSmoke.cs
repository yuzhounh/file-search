using FileSearch.Core;
using FileSearch.Ntfs;

internal static class ProgressSmoke
{
    public static void Run(string run, Action<bool, string> check)
    {
        var tracker = new IndexProgressTracker();
        var operation = Guid.NewGuid();
        IndexProgress Reading(long count, long? total = 1000, string stage = "写入索引") =>
            new("fixture", true, "fixture-root", stage, count, total, operation);
        tracker.Update(Reading(0), TimeSpan.Zero);
        tracker.Update(Reading(100), TimeSpan.FromSeconds(1));
        check(tracker.Remaining(TimeSpan.FromSeconds(1)) == null, "ETA waits for a stable measured rate");
        tracker.Update(Reading(200), TimeSpan.FromSeconds(2));
        tracker.Update(Reading(300), TimeSpan.FromSeconds(3));
        check(tracker.Percentage == 30 && tracker.Remaining(TimeSpan.FromSeconds(3)) == TimeSpan.FromSeconds(7),
            "known workload yields a stage percentage and measured remaining time");
        check(tracker.Remaining(TimeSpan.FromSeconds(20)) == null, "stalled progress discards the old ETA");
        tracker.Update(Reading(0, null, "扫描目录"), TimeSpan.FromSeconds(4));
        check(tracker.Percentage == null && tracker.Remaining(TimeSpan.FromSeconds(4)) == null && tracker.Elapsed(TimeSpan.FromSeconds(4)).TotalSeconds == 4,
            "unknown directory total clears ETA without resetting task elapsed time");
        tracker.Update(new("paused", false), TimeSpan.FromSeconds(5));
        check(tracker.Remaining(TimeSpan.FromSeconds(9)) == null && tracker.Elapsed(TimeSpan.FromSeconds(9)).TotalSeconds == 5,
            "pause freezes elapsed time and removes estimates");
        tracker.Update(Reading(0) with { OperationId = Guid.NewGuid() }, TimeSpan.FromSeconds(10));
        check(tracker.Elapsed(TimeSpan.FromSeconds(10)) == TimeSpan.Zero && tracker.Remaining(TimeSpan.FromSeconds(10)) == null,
            "a new operation does not inherit the previous operation rate");
        tracker.Update(Reading(0, 0), TimeSpan.FromSeconds(11));
        check(tracker.Percentage == null && tracker.Remaining(TimeSpan.FromSeconds(11)) == null, "empty work does not produce a false percentage or ETA");

        var rootPath = Path.Combine(run, "progress-files");
        Directory.CreateDirectory(Path.Combine(rootPath, "docs"));
        File.WriteAllText(Path.Combine(rootPath, "docs", "first.txt"), "fixture");
        File.WriteAllText(Path.Combine(rootPath, "second.txt"), "fixture");
        var store = new IndexStore(Path.Combine(run, "progress-db", "index.db"));
        var root = store.AddRoot(rootPath);
        var counts = new List<long>();
        var scanned = new IndexScanner(store).Scan(root, rootPath, CancellationToken.None, progress: (count, _) => counts.Add(count));
        check(scanned.Seen == 2 && counts.Count > 0 && counts[^1] == 2 && counts.SequenceEqual(counts.Order()),
            "directory progress includes the final count even for a short scan");

        var cachePath = Path.Combine(run, "progress-cache.sqlite");
        var rootId = FileIds.FromUInt64(1); var dirId = FileIds.FromUInt64(2); var fileId = FileIds.FromUInt64(3);
        using var cache = new DiskSnapshot(cachePath, new(rootPath, "progress-fixture", "NTFS", rootId), new(1, 0, 100, 0));
        cache.SaveBatch(new(10, [new(dirId, rootId, "docs", 0x10, 1), new(fileId, dirId, "first.txt", 0, 2),
            new(FileIds.FromUInt64(4), rootId, "excluded.txt", 0, 3)], true));
        cache.RebuildPaths(); cache.ApplyEvents([], cache.Checkpoint, true);
        check(cache.ExportCount(true) == cache.Export(true).LongCount(), "full progress total matches export rows");
        store.SetExclusions([Path.Combine(rootPath, "excluded.txt")]);
        using var session = new NativeIndexSession(cachePath, cache);
        var reports = new List<(long Done, long Total)>();
        var finalizing = false;
        var written = store.ImportNative(root, session, CancellationToken.None, (done, total) => reports.Add((done, total)), () => finalizing = true);
        check(written == 2 && reports[0] == (0, 3) && reports[^1] == (3, 3) && finalizing,
            "import progress counts filtered rows as processed and reports finalization separately");
        reports.Clear();
        store.ImportNative(root, session, CancellationToken.None, (done, total) => reports.Add((done, total)));
        check(reports.All(p => p == (0, 0)), "empty incremental import reports zero work");
        cache.ApplyEvents([new(fileId, dirId, "first.txt", 0, 101, 0x200)], cache.Checkpoint, true);
        check(cache.ExportCount(false) == 1 && cache.Export(false).LongCount() == 1, "incremental total includes a deletion");
        reports.Clear();
        store.ImportNative(root, session, CancellationToken.None, (done, total) => reports.Add((done, total)));
        check(reports[^1] == (1, 1) && store.Search("first.txt").Files.Count == 0, "deleted rows complete import progress without becoming searchable files");
    }
}
