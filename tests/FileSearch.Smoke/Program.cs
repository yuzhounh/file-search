using System.Diagnostics;
using FileSearch.Core;

if (args.Contains("--protocol-peer")) { await ContentSmoke.ProtocolPeerAsync(); return; }

// All fixtures stay under this workspace. No real user folder is indexed.
var passed = 0;
var project = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../../../"));
var run = Path.Combine(project, "tmp", "smoke", DateTime.Now.ToString("yyyyMMdd_HHmmss") + "_" + Guid.NewGuid().ToString("N")[..6]);
if (args.Contains("--index-rules-only"))
{
    NameIndexRulesSmoke.Run(run,Check);
    Console.WriteLine($"PASS: all {passed} index rule checks. Fixtures: {run}");return;
}
if (args.Contains("--responsiveness-only"))
{
    await ResponsivenessSmoke.RunAsync(run,Check);
    Console.WriteLine($"PASS: all {passed} responsiveness and resume checks. Fixtures: {run}"); return;
}
if (args.Contains("--startup-only"))
{
    StartupSmoke.Run(run,Check);
    Console.WriteLine($"PASS: all {passed} startup checks. Fixtures: {run}"); return;
}
if (args.Contains("--scope-policy-only"))
{
    await ScopePolicySmoke.RunAsync(run,Check,Until);
    Console.WriteLine($"PASS: all {passed} scope policy checks. Fixtures: {run}"); return;
}
if (args.Contains("--progress-only"))
{
    ProgressSmoke.Run(run, Check);
    Console.WriteLine($"PASS: all {passed} progress checks. Fixtures: {run}"); return;
}
if (args.Contains("--interaction-only"))
{
    await InteractionSmoke.RunAsync(run, Check, Until);
    Console.WriteLine($"PASS: all {passed} interaction checks. Fixtures: {run}"); return;
}
if (args.Contains("--native-integration-only"))
{
    if(!OperatingSystem.IsWindowsVersionAtLeast(10)) throw new PlatformNotSupportedException();
    await NativeIntegrationSmoke.RunAsync(run,Check);
    Console.WriteLine($"PASS: all {passed} native integration checks. Fixtures: {run}"); return;
}
if (args.Contains("--ntfs-only"))
{
    NtfsSmoke.Run(run,Check);
    Console.WriteLine($"PASS: all {passed} NTFS prototype checks. Fixtures: {run}");
    return;
}
if (args.Contains("--content-wake-only"))
{
    await ContentWakeSmoke.RunAsync(run, Check, Until);
    Console.WriteLine($"PASS: all {passed} content wake checks. Fixtures: {run}"); return;
}
if (args.Contains("--content-only"))
{
    await ContentSmoke.RunAsync(run, Check, Until);
    Console.WriteLine($"PASS: all {passed} content checks. Fixtures: {run}");
    return;
}
if (args.Contains("--catalog-only"))
{
    await CatalogSmoke.RunAsync(run,Check);
    Console.WriteLine($"PASS: all {passed} catalog checks. Fixtures: {run}");
    return;
}
ProgressSmoke.Run(run, Check);
var rootPath = Path.Combine(run, "files");
var dataPath = Path.Combine(run, "database", "index.db");
Directory.CreateDirectory(Path.Combine(rootPath, "one"));
Directory.CreateDirectory(Path.Combine(rootPath, "two"));
foreach (var name in new[] { "基金申请.txt", "论文终稿.md", "Report_100%.txt", "literal[abc].txt", "A & B.txt", "emoji😀资料.txt" })
    await File.WriteAllTextAsync(Path.Combine(rootPath, name), "fixture");
await File.WriteAllTextAsync(Path.Combine(rootPath, "one", "same.txt"), "one");
await File.WriteAllTextAsync(Path.Combine(rootPath, "two", "same.txt"), "two");

var store = new IndexStore(dataPath);
var root = store.AddRoot(rootPath);
var scanner = new IndexScanner(store);
var initial = scanner.Scan(root, rootPath, CancellationToken.None);
Check(initial is { Seen: 8, Errors: 0 }, "initial scan metadata");
Check(store.Search("基").Files.Count == 1 && store.Search("基金").Files.Count == 1, "Chinese one/two character search");
Check(store.Search("论文终").Files.Count == 1, "Chinese trigram search");
Check(store.Search("report").Files.Count == 1, "case insensitive filename search");
Check(store.Search("100%").Files.Count == 1 && store.Search("_").Files.Count == 1, "literal wildcard characters");
Check(store.Search("[abc]").Files.Count == 1 && store.Search("A & B").Files.Count == 1, "punctuation and spaces");
Check(store.Search("😀资").Files.Count == 1 && store.Search("😀资料").Files.Count == 1, "Unicode scalar query length");
Check(store.Search("same").Files.Count == 2, "same filename in distinct directories");
Check(store.Search("same", limit: 1) is { HasMore: true, Files.Count: 1 }, "result cap");
Check(store.Search("fixture").Files.Count == 0, "filename mode does not search contents");
Check(new IndexStore(dataPath).Search("基金").Files.Count == 1, "persistent index reopen");
Throws<InvalidOperationException>(() => store.AddRoot(Path.Combine(rootPath, "one")), "overlapping scope rejected");
Throws<IOException>(() => store.AddRoot(Path.GetDirectoryName(dataPath)!), "own data directory rejected");
Check(FilePaths.Within(Path.Combine(rootPath, "one"), rootPath) && !FilePaths.Within(rootPath + "-sibling", rootPath), "directory boundary");

using (var canceled = new CancellationTokenSource())
{
    canceled.Cancel();
    Throws<OperationCanceledException>(() => scanner.Scan(root, rootPath, canceled.Token), "scan cancellation");
    Check(store.Search("same").Files.Count == 2, "cancellation preserves old index");
}

// Incomplete enumeration must not prune a previously known entry.
var failedScan = scanner.Scan(root, Path.Combine(rootPath, "missing-subtree"), CancellationToken.None);
Check(failedScan.Errors > 0 && store.Search("基金").Files.Count == 1, "unreadable subtree preserves index");

await using (var service = new IndexCoordinator(store))
{
    await service.RefreshAsync();
    var created = Path.Combine(rootPath, "new-created.txt");
    await File.WriteAllTextAsync(created, "first");
    await Until(() => store.Search("new-created").Files.Count == 1, "watch create");
    await File.WriteAllTextAsync(created, "second value is longer");
    await Until(() => store.Search("new-created").Files.SingleOrDefault()?.Size == new FileInfo(created).Length, "watch metadata change");
    var renamed = Path.Combine(rootPath, "renamed-result.txt");
    File.Move(created, renamed);
    await Until(() => store.Search("new-created").Files.Count == 0 && store.Search("renamed-result").Files.Count == 1, "watch rename");
    var moved = Path.Combine(rootPath, "two", "renamed-result.txt");
    File.Move(renamed, moved);
    await Until(() =>
    {
        var files = store.Search("renamed-result").Files;
        return files.Count == 1 && files[0].Path == moved;
    }, "watch file move");
    File.Delete(moved);
    await Until(() => store.Search("renamed-result").Files.Count == 0, "watch delete");

    var oldDirectory = Path.Combine(rootPath, "two");
    var newDirectory = Path.Combine(rootPath, "moved-directory");
    Directory.Move(oldDirectory, newDirectory);
    await Until(() => store.Search("same").Files.Any(f => f.Directory == newDirectory)
        && store.Search("same").Files.All(f => f.Directory != oldDirectory), "watch subtree rename");

    // Simulate a removed/reconnected scope using only this generated test directory.
    var offline = rootPath + "-offline";
    Directory.Move(rootPath, offline);
    await service.RefreshAsync();
    Check(store.Roots().Single().State.Contains("离线") && store.Search("same").Files.Count == 2, "offline scope retains index");
    Directory.Move(offline, rootPath);
    await service.RefreshAsync();
    Check(store.Search("same").Files.Count == 2, "scope recovery refresh");
}

// Startup/manual reconciliation covers changes made while the app was stopped.
File.Delete(Path.Combine(rootPath, "基金申请.txt"));
await using (var restarted = new IndexCoordinator(new IndexStore(dataPath)))
{
    await restarted.RefreshAsync();
    Check(store.Search("基金").Files.Count == 0, "startup removes stale entries");
    var otherPath = Path.Combine(run, "other");
    Directory.CreateDirectory(otherPath);
    await File.WriteAllTextAsync(Path.Combine(otherPath, "same.txt"), "other");
    await restarted.AddRootAsync(otherPath);
    var other = store.Roots().Single(r => r.Path == otherPath);
    Check(store.Search("same", other.Id).Files.Count == 1 && store.Search("same").Files.Count == 3, "scope filter");
    await restarted.RemoveRootAsync(other.Id);
    Check(store.Search("same").Files.Count == 2 && File.Exists(Path.Combine(otherPath, "same.txt")), "remove scope leaves original file");
}

await ContentSmoke.RunAsync(run, Check, Until);
await CatalogSmoke.RunAsync(run,Check);
Console.WriteLine($"PASS: all {passed} focused checks. Fixtures: {run}");
return;

void Check(bool condition, string name)
{
    if (!condition) throw new InvalidOperationException("FAIL: " + name);
    passed++;
    Console.WriteLine("PASS: " + name);
}

void Throws<T>(Action action, string name) where T : Exception
{
    try { action(); }
    catch (T) { Check(true, name); return; }
    throw new InvalidOperationException("FAIL: " + name);
}

async Task Until(Func<bool> condition, string name)
{
    var clock = Stopwatch.StartNew();
    while (!condition())
    {
        if (clock.Elapsed > TimeSpan.FromSeconds(12)) throw new TimeoutException("FAIL: " + name);
        await Task.Delay(150);
    }
    Check(true, name);
}
