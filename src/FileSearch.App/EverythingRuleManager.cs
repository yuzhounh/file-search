using System.Diagnostics;
using System.IO;
using System.Text.Json;
using FileSearch.Core;

namespace FileSearch.App;

public sealed class EverythingRuleManager(IndexStore store, string? configurationPath = null,
    Func<Task>? stopClient = null, Action? startClient = null)
{
    private EverythingRuleSnapshot? loaded;
    private readonly string executable = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Everything", "Everything.exe");
    private string StatePath => Path.Combine(store.DataDirectory, "Everything Index Rules.json");
    private string IniPath
    {
        get
        {
            if(configurationPath!=null)return configurationPath;
            var installed = Path.Combine(Path.GetDirectoryName(executable)!, "Everything.ini");
            var appData = !File.Exists(installed) || !File.ReadAllLines(installed).Any(x => x.Trim().Equals("app_data=0", StringComparison.OrdinalIgnoreCase));
            return appData ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Everything", "Everything.ini") : installed;
        }
    }
    public EverythingRuleSnapshot Read()
    {
        var text=File.ReadAllText(IniPath);
        if(loaded!=null && loaded.Signature==EverythingRuleFile.Signature(text))
        {
            var merged=store.MergeAutomaticIndexRules(loaded.Rules);
            if(JsonSerializer.Serialize(merged)!=JsonSerializer.Serialize(loaded.Rules))
            {loaded=loaded with{Rules=merged,NeedsSave=true};store.NameIndexPolicy=new(merged,true);}
            return loaded;
        }
        var snapshot = EverythingRuleFile.Load(text, StatePath);
        var needsMigration=!snapshot.Unified;
        var values=EverythingRuleFile.Values(text);
        snapshot=snapshot with{AutoFixed=snapshot.AutoFixed??(store.AutoFixed&&values.GetValueOrDefault("auto_include_fixed_volumes","1")=="1"),
            AutoRemovable=snapshot.AutoRemovable??(store.AutoRemovable&&values.GetValueOrDefault("auto_include_removable_volumes","0")=="1")};
        snapshot=snapshot with{Rules=needsMigration?store.ImportLegacyIndexRules(snapshot.Rules):store.BindContentVolumes(store.MergeAutomaticIndexRules(snapshot.Rules)),Unified=true,NeedsSave=needsMigration};
        store.ActivateUnifiedRules(snapshot.Rules);
        snapshot=snapshot with{Rules=store.NameIndexPolicy.Rules};
        loaded=snapshot;
        return snapshot;
    }
    public EverythingRuleSnapshot Reload() {loaded=null;return Read();}
    public static bool IsReady => EverythingClient.GetReadiness() == EverythingReadiness.Ready;
    internal EverythingReadiness ClientReadiness => configurationPath != null ? EverythingReadiness.Ready : EverythingClient.GetReadiness();
    public bool ClientIsReady => ClientReadiness == EverythingReadiness.Ready;

    public async Task<EverythingRuleSnapshot> SaveAsync(EverythingRuleSnapshot expected, NameIndexRule[] rules,
        bool? autoFixed = null, bool? autoRemovable = null, bool? autoData = null,
        Func<Action<IndexStore>,Task>? updateCatalog = null)
    {
        if(configurationPath!=null && (stopClient==null || startClient==null))throw new InvalidOperationException("隔离配置必须同时提供独立的客户端生命周期。");
        _ = EverythingRuleFile.Render(File.ReadAllText(IniPath), rules,autoFixed,autoRemovable);
        return await EverythingClient.ChangeConfigurationAsync(async () =>
        {
            var path = IniPath;
            var before = File.ReadAllText(path);
            if (EverythingRuleFile.Signature(before) != expected.Signature)
                throw new IOException("Everything 的排除设置已在其他地方改变，请重新载入后再应用；你的草稿仍保留。");
            if (!File.Exists(executable)) throw new FileNotFoundException("找不到 Everything 程序。", executable);
            var stopped = false;
            var previousPolicy=store.NameIndexPolicy;
            var previousRoots=store.Roots().ToArray();
            var previousFixed=store.AutoFixed;var previousRemovable=store.AutoRemovable;var previousAutoData=store.AutoDataDetection;
            try
            {
                var session = Process.GetCurrentProcess().SessionId;
                var clients = Process.GetProcessesByName("Everything").Where(p => p.SessionId == session).ToArray();
                try
                {
                    if (stopClient!=null)await stopClient();
                    else if (clients.Length > 0)
                    {
                        using var exit = Process.Start(new ProcessStartInfo(executable, "-exit") { UseShellExecute = false, CreateNoWindow = true });
                        foreach (var client in clients)
                            try { await client.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(15)); }
                            catch (TimeoutException) { throw new IOException("Everything 尚未正常退出，未修改其设置。请稍后重试。"); }
                    }
                }
                finally { foreach (var client in clients) client.Dispose(); }
                stopped = true;
                var current = File.ReadAllText(path);
                if (EverythingRuleFile.Signature(current) != expected.Signature)
                    throw new IOException("Everything 退出时保存了新的排除设置，请重新载入后再应用。");
                if (stopClient==null && Process.GetProcessesByName("Everything").Any(p => { using (p) return p.SessionId == session; }))
                    throw new IOException("另一个程序重新启动了 Everything，本次未修改设置，请稍后重试。");
                var rendered = EverythingRuleFile.Render(current, rules,autoFixed,autoRemovable);
                var saved = new EverythingRuleSnapshot(EverythingRuleFile.Signature(rendered), rules, true,
                    autoFixed ?? expected.AutoFixed, autoRemovable ?? expected.AutoRemovable);
                var previousState = File.Exists(StatePath) ? File.ReadAllText(StatePath) : null;
                EverythingRuleFile.WriteAtomic(path, rendered);
                try
                {
                    EverythingRuleFile.WriteAtomic(StatePath, JsonSerializer.Serialize(saved, new JsonSerializerOptions { WriteIndented = true }));
                    void Commit(IndexStore _)
                    {
                        if(rules.Any(r=>r.NameEffect&&r.Include&&r.Directory.Length==0))
                            foreach(var root in store.Roots().Where(r=>!r.Enabled))store.SetRootEnabled(root.Id,true);
                        foreach(var rule in rules.Where(r=>r.NameEffect&&r.Include&&r.Directory.Length>0))
                        {
                            var directory=rule.ExactFile?Path.GetDirectoryName(rule.Directory)!:rule.Directory;
                            var root=store.Roots().FirstOrDefault(r=>FilePaths.Within(directory,r.Path));
                            if(root!=null){if(!root.Enabled)store.SetRootEnabled(root.Id,true);}
                            else if(Directory.Exists(directory)&&!store.Roots().Any(r=>FilePaths.Within(r.Path,directory)))store.AddRoot(directory);
                        }
                        rules=store.BindContentVolumes(rules);
                        if(autoFixed is {} af)store.SetAutoFixed(af);
                        if(autoRemovable is {} ar)store.SetAutoRemovable(ar);
                        if(autoData is {} ad)store.SetAutoDataDetection(ad);
                        rules=store.ReconcileAutomaticIndexRules(rules);
                        store.ActivateUnifiedRules(rules,true);
                    }
                    if(updateCatalog!=null)await updateCatalog(Commit);else await Task.Run(()=>Commit(store));
                    saved=saved with{Rules=store.NameIndexPolicy.Rules};
                    EverythingRuleFile.WriteAtomic(StatePath,JsonSerializer.Serialize(saved,new JsonSerializerOptions{WriteIndented=true}));
                }
                catch
                {
                    EverythingRuleFile.WriteAtomic(path, current);
                    if (previousState != null) EverythingRuleFile.WriteAtomic(StatePath, previousState);
                    else if(File.Exists(StatePath))File.Delete(StatePath);
                    store.SetAutoFixed(previousFixed);store.SetAutoRemovable(previousRemovable);store.SetAutoDataDetection(previousAutoData);
                    foreach(var root in store.Roots())
                    {
                        var previous=previousRoots.FirstOrDefault(r=>r.Id==root.Id);
                        if(previous==null)store.RemoveRoot(root.Id);else if(previous.Enabled!=root.Enabled)store.SetRootEnabled(root.Id,previous.Enabled);
                    }
                    if(previousPolicy.Unified)store.ActivateUnifiedRules(previousPolicy.Rules);else store.NameIndexPolicy=previousPolicy;
                    throw;
                }
                loaded=saved;
                return saved;
            }
            finally
            {
                if (stopped)
                {
                    if(startClient!=null)startClient();
                    else EverythingClient.StartBackground(executable);
                }
            }
        });
    }
}
