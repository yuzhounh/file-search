using System.ComponentModel;
using System.Reflection;
using System.Text.Json;
using FileSearch.Ntfs;

if (args.Length==0 || args[0] is "--help" or "help")
{
    Console.WriteLine("""
        File Search — read-only NTFS prototype (not integrated into the desktop app)
        status  --volume D:
        capture --volume D: --out NEW.json [--batches 4 --entries 100000 --seconds 5] [--generic-read]
        resume  --volume D: --state OLD.json --out NEW.json [same limits]
        replay  --volume D: --state OLD.json --out NEW.json [--events 10000 --seconds 5] [--unprivileged]
        fixture --directory EXISTING_TEST_DIRECTORY
        full --volume D: --directory NEW_RESULT_DIRECTORY [--seed PARTIAL.json] [--seconds 480] [--resume-db]
        All native volume operations are read-only. No service/UAC changes, no journal create/delete.
        Outputs use CreateNew. Bounded/partial capture is explicitly marked incomplete.
        """);
    return 0;
}
using var cancellation=new CancellationTokenSource();
Console.CancelKeyPress+=(_,e)=>{e.Cancel=true;cancellation.Cancel();};
var options=new Dictionary<string,string>(StringComparer.Ordinal);
var stage="arguments";
try
{
    if (!OperatingSystem.IsWindowsVersionAtLeast(10,0)) throw new PlatformNotSupportedException("原型仅支持 Windows 10 及更高版本。");
    for (var i=1;i<args.Length;i++)
    {
        if (args[i] is "--unprivileged" or "--generic-read" or "--resume-db") { options.Add(args[i],"true"); continue; }
        if (!args[i].StartsWith("--",StringComparison.Ordinal) || i+1>=args.Length) throw new ArgumentException("参数缺少值。");
        options.Add(args[i],args[++i]);
    }
    var command=args[0];
    var allowed=command switch
    {
        "status"=>new[] {"--volume"},
        "capture"=>new[] {"--volume","--out","--batches","--entries","--seconds","--generic-read"},
        "resume"=>new[] {"--volume","--state","--out","--batches","--entries","--seconds","--generic-read"},
        "replay"=>new[] {"--volume","--state","--out","--events","--seconds","--unprivileged"},
        "fixture"=>new[] {"--directory"},
        "full"=>new[] {"--volume","--directory","--seed","--seconds","--resume-db"},
        _=>[]
    };
    if (options.Keys.Any(key=>!allowed.Contains(key))) throw new ArgumentException("命令包含不支持的选项。");
    string Need(string key)=>options.TryGetValue(key,out var value) ? value : throw new ArgumentException($"需要 {key}。");
    int Number(string key,int fallback)=>options.TryGetValue(key,out var value) ? int.Parse(value,System.Globalization.CultureInfo.InvariantCulture) : fallback;
    object result;
    switch(command)
    {
        case "status":
            stage="native_volume_open";
            using (var volume=new NativeVolume(Need("--volume")))
            {
                stage="native_journal_query";
                var nativeJournal=volume.QueryJournal();
                stage="meziantou_journal_open";
                using var library=new JournalReader(volume.RootPath,unprivileged:true);
                stage="meziantou_journal_query";
                var libraryJournal=library.Window;
                result=new { Code="ok",ReadOnly=true,volume.RootPath,volume.VolumeId,FileSystem="NTFS",
                    NativeJournal=nativeJournal,LibraryJournal=libraryJournal,
                    MeziantouVersion=typeof(Meziantou.Framework.Win32.ChangeJournal).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion,
                    MftEnumerationPerformed=false,ServiceInstalled=false,JournalConfigurationChanged=false };
            }
            break;
        case "capture":
        case "resume":
            stage="mft_volume_open";
            using (var source=new WindowsMftSource(Need("--volume"),options.ContainsKey("--generic-read")))
            {
                stage="mft_enumeration";
                var previous=command=="resume" ? SnapshotFile.Load(Need("--state")) : null;
                var snapshot=PrototypeEngine.Capture(source,new(Number("--batches",4),Number("--entries",100_000),Number("--seconds",5)),previous,cancellation.Token);
                SnapshotFile.SaveNew(Need("--out"),snapshot);
                result=new { Code="ok",ReadOnly=true,StatePath=Path.GetFullPath(Need("--out")),Summary=PrototypeEngine.Summary(snapshot) };
            }
            break;
        case "replay":
            stage="journal_open";
            using (var source=new WindowsJournalSource(Need("--volume"),options.ContainsKey("--unprivileged")))
            {
                stage="journal_replay";
                var snapshot=SnapshotFile.Load(Need("--state"));
                PrototypeEngine.Replay(source,snapshot,Number("--events",10_000),Number("--seconds",5),cancellation.Token);
                SnapshotFile.SaveNew(Need("--out"),snapshot);
                result=new { Code="ok",ReadOnly=true,StatePath=Path.GetFullPath(Need("--out")),Summary=PrototypeEngine.Summary(snapshot) };
            }
            break;
        case "full":
            stage="full_validation";
            var duration=Number("--seconds",480);
            if(duration is <1 or >540) throw new ArgumentException("完整验证的单次运行限额为 1..540 秒，游标逐批持久化。");
            using(var fullCancellation=CancellationTokenSource.CreateLinkedTokenSource(cancellation.Token))
            {
                fullCancellation.CancelAfter(TimeSpan.FromSeconds(duration));
                var progressPath=Path.Combine(Need("--directory"),"progress-live-"+Guid.NewGuid().ToString("N")[..8]+".jsonl");
                using var progressFile=new StreamWriter(new FileStream(progressPath,FileMode.CreateNew,FileAccess.Write,FileShare.Read),new System.Text.UTF8Encoding(false)) {AutoFlush=true};
                result=FullValidation.Run(Need("--volume"),Need("--directory"),options.GetValueOrDefault("--seed"),options.ContainsKey("--resume-db"),
                    progress=> { var line=JsonSerializer.Serialize(progress);progressFile.WriteLine(line);Console.Error.WriteLine(line); },fullCancellation.Token);
            }
            break;
        case "fixture": stage="generated_fixture"; result=LiveFixture.Run(Need("--directory"),cancellation.Token); break;
        default: throw new ArgumentException("不支持的命令；运行 --help 查看只读命令。");
    }
    Console.WriteLine(JsonSerializer.Serialize(result,new JsonSerializerOptions { WriteIndented=true }));
    return 0;
}
catch (Exception ex)
{
    var failure=ex switch
    {
        NtfsProbeException probe=>new ProbeFailure(probe.Code,probe.Message),
        Win32Exception {NativeErrorCode:5}=>new ProbeFailure("access_denied","当前权限无法读取所需卷信息。未自动提权或改动系统，可继续使用主程序目录扫描。",5),
        Win32Exception {NativeErrorCode:1314}=>new ProbeFailure("privilege_required","所需卷读取权限未授予。原型不会自动提升权限。",1314),
        Win32Exception {NativeErrorCode:1179}=>new ProbeFailure("journal_unavailable","卷未启用 USN 日志；未自动创建。",1179),
        Win32Exception win32=>new ProbeFailure("win32_error",win32.Message,win32.NativeErrorCode),
        OperationCanceledException=>new ProbeFailure("cancelled","操作已取消；现有快照和磁盘日志保留。"),
        NotSupportedException=>new ProbeFailure("unsupported",ex.Message),
        ArgumentException or FormatException or OverflowException=>new ProbeFailure("invalid_argument",ex.Message),
        _=>new ProbeFailure("failed",ex.Message)
    };
    Console.WriteLine(JsonSerializer.Serialize(new {Stage=stage,Failure=failure},new JsonSerializerOptions { WriteIndented=true }));
    return ex is OperationCanceledException ? 130 : 2;
}
