using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows.Interop;
using System.Windows.Threading;
using FileSearch.Core;

internal static class IndexRulesNativeSmoke
{
    public static int Run()
    {
        var project = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory,"../../../../../"));
        var run = Path.Combine(project,"tmp","Everything Rule Check",Guid.NewGuid().ToString("N"));
        var files = Path.Combine(run,"Files"); var keep = Path.Combine(files,"Keep","Nested"); var other = Path.Combine(files,"Other");
        Directory.CreateDirectory(keep); Directory.CreateDirectory(other);
        File.WriteAllText(Path.Combine(keep,"inside.dcm"),"fixture"); File.WriteAllText(Path.Combine(keep,"inside.jpg"),"fixture");
        File.WriteAllText(Path.Combine(other,"outside.dcm"),"fixture"); File.WriteAllText(Path.Combine(other,"outside.jpg"),"fixture");
        var executable = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),"Everything","Everything.exe");
        var passed = 0;
        void Check(bool condition,string message) { if (!condition) throw new Exception(message); passed++; Console.WriteLine("PASS: "+message); }
        Process Start(params string[] arguments)
        {
            var info = new ProcessStartInfo(executable) { UseShellExecute=false,CreateNoWindow=true,WindowStyle=ProcessWindowStyle.Hidden };
            foreach (var value in arguments) info.ArgumentList.Add(value);
            return Process.Start(info)!;
        }
        uint Count(string query)
        {
            return Native.Count(query);
        }
        try
        {
            var deny = NameIndexRule.Create(false,"",".dcm",true);
            var include = NameIndexRule.Create(true,Path.GetDirectoryName(keep)!,".dcm",true);
            var tree = NameIndexRule.Create(false,files,"",false);
            var bounded=NameIndexRule.CreateUnified(true,"directory",files,"both","",false,2,"keep");
            var exact=NameIndexRule.CreateUnified(true,"file",Path.Combine(keep,"inside.dcm"),"files","",false,null,"keep");
            var global=NameIndexRule.CreateUnified(true,"all","","files",".dcm",false,null,"keep");
            var includeAll=NameIndexRule.CreateUnified(true,"directory",files,"both","",false,null,"keep");
            var onlyFolders=NameIndexRule.CreateUnified(false,"directory",other,"folders","",false,null,"keep");
            var cases = new[] { new[] {deny,include}, new[] {deny,tree,include}, new[] {deny,include,deny.NewOperation(false)},
                new[]{tree,bounded},new[]{tree,exact},new[]{tree,global},new[]{includeAll,onlyFolders},
                Enumerable.Range(0,240).Select(n=>NameIndexRule.Create(false,Path.Combine(files,$"Unrelated-{n}-{new string('x',160)}"),"",true)).Append(deny).ToArray(),
                new[]{deny,NameIndexRule.LimitDirectory(files,2)},new[]{deny,NameIndexRule.LimitDirectory(files,2),exact} };
            uint[] expectedDcm=[1,1,0,1,1,2,2,0,0,1],expectedJpg=[2,0,2,1,0,0,2,2,1,1],expectedOutside=[0,0,0,1,0,1,1,0,0,0],expectedOverlay=[1,1,0,2,1,2,4];
            for (var i=0;i<cases.Length;i++)
            {
                var instance = "FileSearchRuleCheck"+Guid.NewGuid().ToString("N");
                var iniPath=Path.Combine(run,$"case-{i}.ini"); var db=Path.Combine(run,$"case-{i}.db");
                var baseline="[Everything]\r\napp_data=0\r\nrun_in_background=1\r\nshow_tray_icon=0\r\n"+
                    "auto_include_fixed_volumes=0\r\nauto_include_removable_volumes=0\r\nauto_include_fixed_refs_volumes=0\r\nauto_include_removable_refs_volumes=0\r\n"+
                    "ntfs_volume_guids=\r\nntfs_volume_paths=\r\nntfs_volume_includes=\r\nfolders="+files+"\r\nfolder_monitor_changes=0\r\n";
                if (i == 8) baseline = baseline.Replace("folder_monitor_changes=0", "folder_monitor_changes=1");
                var rendered=EverythingRuleFile.Render(baseline,cases[i]);
                File.WriteAllText(iniPath,rendered);
                Native.Instance = instance;
                using var process=Start("-instance",instance,"-config",iniPath,"-db",db,"-startup");
                try
                {
                    var watch=Stopwatch.StartNew();
                    while (Native.Everything_IsDBLoaded()==0 && watch.Elapsed<TimeSpan.FromSeconds(15)) Thread.Sleep(100);
                    Check(Native.Everything_IsDBLoaded()!=0,"isolated instance loads only the fixture index");
                    // Folder indexing may finish shortly after DB-loaded becomes true.
                    while (Count("folder:")==0 && watch.Elapsed<TimeSpan.FromSeconds(15)) Thread.Sleep(100);
                    var actualDcm=Count("file: ext:dcm");
                    Check(actualDcm==expectedDcm[i],"native Everything honors include/exclude, depth and exact-file rules (case "+i+", actual "+actualDcm+", expected "+expectedDcm[i]+")");
                    Check(Count("file: ext:jpg")==expectedJpg[i],"native Everything preserves unrelated types and descendant-file semantics (case "+i+")");
                    Check(Count("file: outside.dcm")==expectedOutside[i],"native Everything applies the expected sibling boundary");
                    if (i == 8)
                    {
                        File.WriteAllText(Path.Combine(keep, "later-hidden.txt"), "fixture");
                        File.WriteAllText(Path.Combine(other, "later-visible.txt"), "fixture");
                        var updates = Stopwatch.StartNew();
                        while (Count("file: later-visible.txt") == 0 && updates.Elapsed < TimeSpan.FromSeconds(12)) Thread.Sleep(100);
                        Check(Count("file: later-visible.txt") == 1 && Count("file: later-hidden.txt") == 0,
                            "already-applied depth rules filter new files without reapplying or restarting");
                    }
                    if(i<expectedOverlay.Length)
                    {
                        var overlay=new NameIndexPolicy(cases[i]).OverlaySearch("regex:\"(?!)\"");
                        Check(Count("file: "+overlay)==expectedOverlay[i],"query overlay agrees with the physical index for the selected scope");
                    }
                }
                finally
                {
                    using var exit=Start("-instance",instance,"-exit");
                    Check(process.WaitForExit(15000),"isolated client exits normally");
                }
                Check(EverythingRuleFile.Signature(File.ReadAllText(iniPath))==EverythingRuleFile.Signature(rendered),"Everything preserves the managed exclusion configuration on exit");
                Check(EverythingRuleFile.Values(File.ReadAllText(iniPath)).GetValueOrDefault("exclude_files","")==EverythingRuleFile.Values(rendered).GetValueOrDefault("exclude_files",""),"exclusion expressions remain saved");
            }
            Console.WriteLine($"PASS: {passed} native index rule checks. Fixture: {run}"); return 0;
        }
        catch (Exception ex) { Console.Error.WriteLine(ex); return 1; }
    }
    private static class Native
    {
        // Official Everything_IPC.h v1 protocol. The bundled 1.4 DLL cannot target named instances.
        internal static string Instance = "";
        private static IntPtr Target => FindWindow("EVERYTHING_TASKBAR_NOTIFICATION_("+Instance+")",null);
        internal static int Everything_IsDBLoaded() => Target==IntPtr.Zero ? 0 : (int)SendMessage(Target,0x400,(IntPtr)401,IntPtr.Zero);
        internal static uint Count(string query)
        {
            using var window=new HwndSource(new HwndSourceParameters("File Search Rule Fixture") { ParentWindow=new IntPtr(-3),WindowStyle=0 });
            uint? total=null;
            var frame=new DispatcherFrame();
            window.AddHook((IntPtr hwnd,int message,IntPtr wp,IntPtr lp,ref bool handled)=>
            {
                if(message==0x4A)
                {
                    var reply=Marshal.PtrToStructure<CopyData>(lp);
                    if(reply.Tag==(IntPtr)123) { total=unchecked((uint)Marshal.ReadInt32(reply.Data,8));handled=true;frame.Continue=false;return (IntPtr)1; }
                }
                return IntPtr.Zero;
            });
            var search=Encoding.Unicode.GetBytes(query+'\0');
            var data=Marshal.AllocHGlobal(20+search.Length);
            try
            {
                Marshal.WriteInt32(data,0,unchecked((int)window.Handle.ToInt64()));
                Marshal.WriteInt32(data,4,123); Marshal.WriteInt32(data,8,0); Marshal.WriteInt32(data,12,0); Marshal.WriteInt32(data,16,0);
                Marshal.Copy(search,0,data+20,search.Length);
                var request=new CopyData {Tag=(IntPtr)2,Size=20+search.Length,Data=data};
                var accepted=SendQuery(Target,0x4A,window.Handle,ref request);
                if(accepted==IntPtr.Zero)throw new Exception("Isolated IPC query rejected");
                var timer=new DispatcherTimer {Interval=TimeSpan.FromSeconds(10)};
                timer.Tick+=(_,_)=>frame.Continue=false;
                if(total==null) { timer.Start(); Dispatcher.PushFrame(frame); timer.Stop(); }
                return total ?? throw new TimeoutException("Isolated IPC query timed out");
            }
            finally { Marshal.FreeHGlobal(data); }
        }
        [StructLayout(LayoutKind.Sequential)] private struct CopyData { public IntPtr Tag; public int Size; public IntPtr Data; }
        [DllImport("user32.dll",CharSet=CharSet.Unicode)] private static extern IntPtr FindWindow(string name,string? title);
        [DllImport("user32.dll",CharSet=CharSet.Unicode,EntryPoint="SendMessageW")] private static extern IntPtr SendMessage(IntPtr hwnd,int message,IntPtr wp,IntPtr lp);
        [DllImport("user32.dll",CharSet=CharSet.Unicode,EntryPoint="SendMessageW")] private static extern IntPtr SendQuery(IntPtr hwnd,int message,IntPtr wp,ref CopyData data);
    }
}
