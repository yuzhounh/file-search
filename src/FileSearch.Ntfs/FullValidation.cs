using System.ComponentModel;
using System.Runtime.Versioning;
using System.Text;
using System.Text.Json;

namespace FileSearch.Ntfs;

[SupportedOSPlatform("windows10.0")]
public static class FullValidation
{
    public static object Run(string drive,string directory,string? seedPath=null,bool resume=false,Action<object>? progress=null,CancellationToken token=default)
    {
        directory=Path.GetFullPath(directory);
        if(!Directory.Exists(directory)) throw new DirectoryNotFoundException("请先建立项目内的结果目录。");
        var dbPath=Path.Combine(directory,"volume.sqlite");
        var tag=Guid.NewGuid().ToString("N")[..8];
        var started=DateTimeOffset.UtcNow;
        bool seedUsed=false; string? seedRejected=null;
        object captureStats,initialReplay,pathStats,pathValidation;
        using(var source=new WindowsMftSource(drive,genericRead:true))
        {
            DiskSnapshot store;
            if(resume) store=new DiskSnapshot(dbPath);
            else
            {
                NtfsSnapshot? seed=seedPath==null ? null : SnapshotFile.Load(seedPath);
                var now=source.Window;
                if(seed!=null)
                {
                    seedRejected=seed.Checkpoint.Validate(source.Volume,now);
                    if(seed.EnumerationComplete) seedRejected="seed_already_complete";
                    if(seed.Volume.RootFileId!=source.Volume.RootFileId) seedRejected="root_changed";
                    if(seedRejected!=null) seed=null;
                }
                seedUsed=seed!=null;
                store=new(dbPath,source.Volume,seed?.Baseline ?? now,seed);
            }
            using(store)
            {
                store.Validate(source.Volume,source.Window);
                var batches=0; long processed=0;
                progress?.Invoke(new {Stage="mft_capture",SeedUsed=seedUsed,SeedRejected=seedRejected,Resume=resume});
                while(!store.EnumerationComplete)
                {
                    token.ThrowIfCancellationRequested();
                    var batch=source.Read(store.NextReference,store.Baseline.NextUsn);
                    if(!batch.End && (batch.NextFileReference<=store.NextReference || batch.Records.Count==0)) throw new InvalidDataException("MFT 枚举游标未前进。");
                    store.SaveBatch(batch);batches++;processed+=batch.Records.Count;
                    if(batches%128==0) progress?.Invoke(new {Stage="mft_capture",BatchesThisRun=batches,RecordsProcessedThisRun=processed,Next=store.NextReference});
                }
                store.Validate(source.Volume,source.Window);
                captureStats=store.Statistics();WriteNew(Path.Combine(directory,$"capture-summary.{tag}.json"),captureStats);
                progress?.Invoke(new {Stage="initial_usn_replay"});
                using(var journal=new WindowsJournalSource(drive)) initialReplay=DiskReplay.CatchUp(journal,store,token);
                progress?.Invoke(new {Stage="path_reconstruction"});
                store.RebuildPaths(token); pathStats=store.Statistics();
                WriteNew(Path.Combine(directory,$"path-summary.{tag}.json"),pathStats);
                progress?.Invoke(new {Stage="path_identity_validation"});
                var checks=new List<object>(); var matched=0;var mismatch=0;var unavailable=0;
                foreach(var sample in store.Samples(directory))
                {
                    token.ThrowIfCancellationRequested();
                    try
                    {
                        var actual=JournalReader.RootId(@"\\?\"+sample.Path);
                        var correct=actual==sample.Id;
                        if(correct)matched++;else mismatch++;
                        checks.Add(new {sample.Path,ExpectedId=sample.Id,ActualId=actual,Status=correct ? "match" : "mismatch"});
                    }
                    catch(Win32Exception ex) {unavailable++;checks.Add(new {sample.Path,ExpectedId=sample.Id,Status="unavailable",Error=ex.NativeErrorCode});}
                }
                pathValidation=new {Samples=checks.Count,Matched=matched,Mismatched=mismatch,Unavailable=unavailable};
                WriteNew(Path.Combine(directory,$"path-validation.{tag}.json"),new {Summary=pathValidation,Details=checks});
                if(matched==0) throw new NtfsProbeException("path_validation_empty","没有可核对成功的路径样本，不能声明路径验证通过。");
                if(mismatch>0) throw new NtfsProbeException("path_identity_mismatch","抽样路径引用号不一致，停止增量验证。");
            }
        }

        // The cache and checkpoint are reopened between real fixture stages.
        var originalDirectory=Path.Combine(directory,$"增量验证_{tag}_原目录");
        var movedDirectory=Path.Combine(directory,$"增量验证_{tag}_改名目录");
        var original=Path.Combine(originalDirectory,"新建_中文😀.txt");
        var moved=Path.Combine(movedDirectory,"移动后_中文😀.txt");
        if(Directory.Exists(originalDirectory)||Directory.Exists(movedDirectory)) throw new IOException("本次增量测试目录已存在，请使用新的输出目录。");
        Directory.CreateDirectory(originalDirectory);File.WriteAllText(original,"File Search controlled incremental fixture",new UTF8Encoding(false));
        var folder=JournalReader.FileEntry(originalDirectory);var file=JournalReader.FileEntry(original);
        var stages=new List<object>();JournalCheckpoint saved;
        progress?.Invoke(new {Stage="fixture_create_replay"});
        using(var store=new DiskSnapshot(dbPath))
        using(var journal=new WindowsJournalSource(drive))
        {
            var replay=DiskReplay.CatchUp(journal,store,token);store.ResolveDirty(token);
            var valid=store.PathFor(file.FileId)==original && store.PathFor(folder.FileId)==originalDirectory;
            stages.Add(new {Stage="create",Valid=valid,Replay=replay});
            if(!valid) throw new NtfsProbeException("fixture_create_failed","新建记录未还原为正确路径。");
            saved=store.Checkpoint;
        }
        Directory.Move(originalDirectory,movedDirectory);
        File.Move(Path.Combine(movedDirectory,Path.GetFileName(original)),moved);
        var sameIdentity=JournalReader.FileEntry(moved).FileId==file.FileId;
        progress?.Invoke(new {Stage="fixture_rename_replay"});
        using(var store=new DiskSnapshot(dbPath))
        using(var journal=new WindowsJournalSource(drive))
        {
            var restored=store.Checkpoint==saved;
            var replay=DiskReplay.CatchUp(journal,store,token);store.ResolveDirty(token);
            var valid=restored && sameIdentity && store.PathFor(file.FileId)==moved && store.PathFor(folder.FileId)==movedDirectory;
            stages.Add(new {Stage="rename_and_move",Valid=valid,CheckpointRestored=restored,SameFileId=sameIdentity,Replay=replay});
            if(!valid) throw new NtfsProbeException("fixture_rename_failed","持久化检查点或重命名路径验证失败。");
        }
        File.Delete(moved);Directory.Delete(movedDirectory);
        progress?.Invoke(new {Stage="fixture_delete_replay"});
        using(var store=new DiskSnapshot(dbPath))
        using(var journal=new WindowsJournalSource(drive))
        {
            var replay=DiskReplay.CatchUp(journal,store,token);store.ResolveDirty(token);
            var valid=!store.Contains(file.FileId)&&!store.Contains(folder.FileId);
            stages.Add(new {Stage="delete",Valid=valid,Replay=replay});
            if(!valid) throw new NtfsProbeException("fixture_delete_failed","删除事件未清除测试条目。");
        }
        object finalStats;
        progress?.Invoke(new {Stage="reopened_checkpoint_replay"});
        using(var store=new DiskSnapshot(dbPath))
        using(var journal=new WindowsJournalSource(drive))
        {
            var replay=DiskReplay.CatchUp(journal,store,token);store.ResolveDirty(token);
            var valid=!store.Contains(file.FileId)&&!store.Contains(folder.FileId);
            stages.Add(new {Stage="reopen_and_replay",Valid=valid,Replay=replay});
            if(!valid) throw new NtfsProbeException("fixture_reappeared","续读后已删除测试条目错误重现。");
            finalStats=store.Statistics();
        }
        var report=new {Code="completed",StartedUtc=started,FinishedUtc=DateTimeOffset.UtcNow,Database=dbPath,SeedUsed=seedUsed,SeedRejected=seedRejected,
            Capture=captureStats,InitialReplay=initialReplay,PathCoverage=pathStats,PathValidation=pathValidation,PathValidationFile=$"path-validation.{tag}.json",FixtureStages=stages,
            Final=finalStats,AppIntegration=false,ServiceInstallationPerformed=false,JournalConfigurationPerformed=false,
            CoverageNote="完整 MFT 引用号枚举，不保证全部硬链接别名；路径抽样只读取文件身份，不读取正文。结果文件写入产生的普通文件系统事件不属于日志配置操作。"};
        WriteNew(Path.Combine(directory,$"full-validation.{tag}.json"),report);return report;
    }
    private static void WriteNew(string path,object value)
    {
        using var stream=new FileStream(path,FileMode.CreateNew,FileAccess.Write,FileShare.None);
        JsonSerializer.Serialize(stream,value,new JsonSerializerOptions {WriteIndented=true});stream.Flush(true);
    }
}
