using System.ComponentModel;
using FileSearch.Ntfs;
using Microsoft.Data.Sqlite;

namespace FileSearch.Core;

public interface INtfsIndexer
{
    NativeIndexSession? Open(SearchRoot root, IndexStore store, CancellationToken token, Action<string> progress);
}

public sealed record NativeIndexSession(string CachePath, DiskSnapshot Snapshot) : IDisposable
{
    public void Dispose() => Snapshot.Dispose();
}

/// <summary>Uses only existing journals. Never elevates, installs a service or changes the journal.</summary>
public sealed class NtfsIndexer : INtfsIndexer
{
    public NativeIndexSession? Open(SearchRoot root, IndexStore store, CancellationToken token, Action<string> progress)
    {
        if (store.RequiresDirectoryScan(root) || !OperatingSystem.IsWindowsVersionAtLeast(10) || root.Kind is not ("fixed" or "removable") ||
            !string.Equals(Path.GetPathRoot(root.Path), root.Path, StringComparison.OrdinalIgnoreCase) ||
            new DriveInfo(root.Path).DriveFormat != "NTFS") return null;
        using var journal = new WindowsJournalSource(root.Path, unprivileged: true);
        var path = store.NativeCachePath(root.Id);
        DiskSnapshot? cache = null;
        try
        {
            if (path != null && File.Exists(path))
            {
                try { cache = new(path); cache.Validate(journal.Volume,journal.Window); cache.Rebase(journal.Volume); }
                catch (Exception ex) when (!token.IsCancellationRequested && ex is (NtfsProbeException or InvalidDataException or SqliteException))
                { cache?.Dispose(); cache = null; }
            }
            if (cache == null || !cache.EnumerationComplete)
            {
                using var mft = new WindowsMftSource(root.Path, genericRead: true);
                if (cache == null)
                {
                    var directory = Path.Combine(store.DataDirectory,"ntfs-cache"); Directory.CreateDirectory(directory);
                    path = Path.Combine(directory,Guid.NewGuid().ToString("N")+".sqlite");
                    cache = new(path,mft.Volume,mft.Window); store.SaveNativeCache(root.Id,path);
                }
                cache.Validate(mft.Volume,mft.Window);
                var batches=0;
                long records = 0;
                var progressClock=System.Diagnostics.Stopwatch.StartNew();
                while (!cache.EnumerationComplete)
                {
                    token.ThrowIfCancellationRequested();
                    var batch=mft.Read(cache.NextReference,cache.Baseline.NextUsn);
                    if (!batch.End && (batch.NextFileReference<=cache.NextReference || batch.Records.Count==0)) throw new InvalidDataException("MFT 游标未前进。");
                    cache.SaveBatch(batch);
                    SqliteWorkScope.Yield();
                    records += batch.Records.Count;
                    batches++;
                    if(progressClock.ElapsedMilliseconds>=250)
                    {
                        progress($"NTFS 枚举：{root.Path} · 本次已读取 {records:N0} 项");
                        progressClock.Restart();
                    }
                }
            }
            // Finish the frozen export before advancing its journal checkpoint. The next poll catches up.
            if (store.CanResumeNative(root.Id,path!,cache) && cache.PathsReady && cache.CaughtUp)
            {
                progress($"继续未完成的索引导入：{root.Path}");
                return new(path!,cache);
            }
            progress($"NTFS 增量续读：{root.Path}");
            DiskReplay.CatchUp(journal,cache,token);
            if (cache.HasUnreliableChanges) { cache.MarkGap(); throw new InvalidDataException("日志存在需目录核对的硬链接或未完成重命名。"); }
            progress($"NTFS 路径解析：{root.Path}");
            if (!cache.PathsReady) cache.RebuildPaths(token); else cache.ResolveDirty(token);
            return new(path!,cache);
        }
        catch { cache?.Dispose(); throw; }
    }

    public static bool CanFallback(Exception ex) => !SqliteWorkScope.Token.IsCancellationRequested &&
        ex is (IOException or InvalidDataException or UnauthorizedAccessException or
        Win32Exception or NotSupportedException or NtfsProbeException or SqliteException);
}
