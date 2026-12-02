using System.Diagnostics;

namespace FileSearch.Core;

public sealed record ScanResult(long Seen, int Errors, string? LastError);

public sealed class IndexScanner(IndexStore store)
{
    public ScanResult Scan(SearchRoot root, string scope, CancellationToken token, Action<string>? report = null,
        Action<long, string>? progress = null)
    {
        using var work=new FileSearch.Ntfs.SqliteWorkScope(token);
        try { return ScanCore(root,scope,token,report,progress); }
        catch(Microsoft.Data.Sqlite.SqliteException) when(token.IsCancellationRequested) { throw new OperationCanceledException(token); }
    }

    private ScanResult ScanCore(SearchRoot root,string scope,CancellationToken token,Action<string>? report,Action<long,string>? progress)
    {
        var generation = Guid.NewGuid().ToString("N");
        var directories = new Stack<string>();
        var starts = store.ScanPaths(root, scope);
        foreach (var path in starts) directories.Push(path);
        var batch = new List<FileEntry>(500);
        long seen = 0;
        var errors = 0;
        string? lastError = null;
        var clock = Stopwatch.StartNew();
        while (directories.TryPop(out var directory))
        {
            token.ThrowIfCancellationRequested();
            var complete = true;
            try
            {
                if (!store.IsPathAllowed(directory)) continue;
                if (starts.Contains(directory) && HasReparseAncestor(directory,root.Path)) continue;
                if ((File.GetAttributes(directory) & FileAttributes.ReparsePoint) != 0) continue;
                if (directory != root.Path) batch.Add(ReadEntry(directory));
                if (!store.CanDescend(directory))
                {
                    store.Upsert(root.Id,batch,generation); batch.Clear();
                    FileSearch.Ntfs.SqliteWorkScope.Yield(changed:true);
                    continue;
                }
                foreach (var info in new DirectoryInfo(directory).EnumerateFileSystemInfos())
                {
                    var path=info.FullName;
                    token.ThrowIfCancellationRequested();
                    if (!store.IsPathAllowed(path)) continue;
                    try
                    {
                        var attributes = info.Attributes;
                        if ((attributes & FileAttributes.ReparsePoint) != 0) continue;
                        if ((attributes & FileAttributes.Directory) != 0 ? !store.CanTraverse(path) : !store.IsEntryAllowed(path,false)) continue;
                        batch.Add(new(path,info.Name,info is FileInfo file ? file.Length : 0,info.LastWriteTimeUtc.Ticks,IsDirectory:info is DirectoryInfo));
                        if ((attributes & FileAttributes.Directory) != 0) directories.Push(path);
                        else seen++;
                        if (batch.Count >= 500)
                        {
                            store.Upsert(root.Id, batch, generation);
                            batch.Clear();
                            FileSearch.Ntfs.SqliteWorkScope.Yield(changed:true);
                        }
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                    {
                        errors++;
                        complete = false;
                        lastError = $"{path}: {ex.Message}";
                    }
                    if (clock.ElapsedMilliseconds >= 250)
                    {
                        report?.Invoke($"正在扫描 · {seen:N0} 个文件 · {directory}");
                        progress?.Invoke(seen, directory);
                        clock.Restart();
                    }
                }
                token.ThrowIfCancellationRequested();
                store.Upsert(root.Id,batch,generation); batch.Clear();
                if (complete) store.PruneDirectory(root.Id,directory,generation);
                FileSearch.Ntfs.SqliteWorkScope.Yield(changed:true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                errors++;
                lastError = $"{directory}: {ex.Message}";
            }
        }
        token.ThrowIfCancellationRequested();
        store.Upsert(root.Id, batch, generation);
        if(store.BodyOnly && errors==0)
            foreach(var start in starts) store.Prune(root.Id,start,generation);
        progress?.Invoke(seen, scope);
        // Only fully enumerated directories are pruned. An unreadable subtree
        // must not keep deleted files in every other directory forever.
        return new(seen, errors, lastError);
    }

    public static bool HasReparseAncestor(string path,string root)
    {
        var current=path;
        while(FilePaths.Within(current,root))
        {
            if((File.GetAttributes(current)&FileAttributes.ReparsePoint)!=0) return true;
            if(FilePaths.Key(current)==FilePaths.Key(root)) break;
            current=Path.GetDirectoryName(current)!;
        }
        return false;
    }

    public static FileEntry ReadEntry(string path)
    {
        if ((File.GetAttributes(path) & FileAttributes.Directory) != 0)
        {
            var directory = new DirectoryInfo(path);
            return new(directory.FullName, directory.Name, 0, directory.LastWriteTimeUtc.Ticks, IsDirectory: true);
        }
        var file = new FileInfo(path);
        return new(file.FullName, file.Name, file.Length, file.LastWriteTimeUtc.Ticks);
    }
}
