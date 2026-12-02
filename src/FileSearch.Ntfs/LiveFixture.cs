using System.Diagnostics;
using System.Runtime.Versioning;

namespace FileSearch.Ntfs;

[SupportedOSPlatform("windows10.0")]
public static class LiveFixture
{
    public static object Run(string parent,CancellationToken token=default)
    {
        parent=Path.GetFullPath(parent);
        if (!Directory.Exists(parent)) throw new DirectoryNotFoundException("请先准备测试输出目录。");
        var root=Path.GetPathRoot(parent)!;
        using var source=new WindowsJournalSource(root,unprivileged:true);
        var before=source.Window;
        var directory=Path.Combine(parent,"ntfs-fixture-"+Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        var original=Path.Combine(directory,"只读原型_中文样例.txt");
        var renamed=Path.Combine(directory,"重命名_样例.txt");
        File.WriteAllText(original,"File Search NTFS test fixture");
        var entry=JournalReader.FileEntry(original);
        File.Move(original,renamed);
        var renamedEntry=JournalReader.FileEntry(renamed);
        File.Delete(renamed);
        var matched=new Dictionary<long,uint>(); var clock=Stopwatch.StartNew(); var seen=0;
        for (var attempt=0;attempt<4;attempt++)
        {
            token.ThrowIfCancellationRequested();
            if (before.JournalId!=source.Window.JournalId) throw new NtfsProbeException("journal_recreated","测试期间日志身份改变。");
            foreach (var change in source.Read(before.NextUsn))
            {
                token.ThrowIfCancellationRequested();
                if (++seen>20_000 || clock.Elapsed>TimeSpan.FromSeconds(4)) break;
                if (change.FileId==entry.FileId) matched[change.Usn]=change.Reason;
            }
            var reasons=matched.Values.Aggregate(0u,(all,value)=>all|value);
            if ((reasons&0x3300)==0x3300 || seen>20_000 || clock.Elapsed>TimeSpan.FromSeconds(4)) break;
            token.WaitHandle.WaitOne(200);
        }
        var flags=matched.Values.Aggregate(0u,(all,value)=>all|value);
        return new { FixtureDirectory=directory, DirectFileRead=entry.Name==Path.GetFileName(original),
            RenamePreservedFileId=entry.FileId==renamedEntry.FileId,
            DirectUnicodeRenameRead=renamedEntry.Name==Path.GetFileName(renamed),
            JournalMatchedRecords=matched.Count, SawCreate=(flags&0x100)!=0,
            SawRenameOld=(flags&0x1000)!=0,SawRenameNew=(flags&0x2000)!=0,SawDelete=(flags&0x200)!=0,
            JournalFixtureComplete=(flags&0x3300)==0x3300,
            Note="仅创建、改名、删除本次生成的测试文件；不改变 USN 日志配置，不枚举整个卷。" };
    }
}
