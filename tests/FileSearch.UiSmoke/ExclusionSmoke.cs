using System.IO;
using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Markup;
using System.Xml.Linq;
using FileSearch.App;
using FileSearch.Core;

internal static class ExclusionSmoke
{
    public static int Run()
    {
        var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        var appSource=Path.GetFullPath(Path.Combine(AppContext.BaseDirectory,"../../../../../src/FileSearch.App/App.xaml"));
        XNamespace wpf="http://schemas.microsoft.com/winfx/2006/xaml/presentation";
        var resources=XDocument.Load(appSource).Root!.Element(wpf+"Application.Resources")!.Element(wpf+"ResourceDictionary")!;
        resources.SetAttributeValue(XNamespace.Xmlns+"x","http://schemas.microsoft.com/winfx/2006/xaml");
        resources.SetAttributeValue(XNamespace.Xmlns+"local","clr-namespace:FileSearch.App;assembly=FileSearch");
        app.Resources=(ResourceDictionary)XamlReader.Parse(resources.ToString(),new ParserContext{BaseUri=new Uri(appSource)});
        var failed = false;
        var passed = 0;
        void Check(bool value, string message)
        { if (!value) throw new Exception(message); passed++; Console.WriteLine("PASS: " + message); }
        app.Dispatcher.BeginInvoke(new Action(async () =>
        {
            try
            {
                var project = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../../../"));
                var run = Path.Combine(project, "tmp", "exclusions", Guid.NewGuid().ToString("N"));
                var files = Path.Combine(run, "files");
                var year = Path.Combine(files, "Google Photos", "2012");
                var month = Path.Combine(year, "03");
                Directory.CreateDirectory(month);
                var document = Path.Combine(month, "report.txt");
                File.WriteAllText(document, "exclusion-body-needle");
                var db = Path.Combine(run, "db", "content.db");
                var store = new IndexStore(db, bodyOnly: true);
                var root = store.AddRoot(files);
                store.SetContentScope(files, true, "auto", ".txt");
                new IndexScanner(store).Scan(root, files, default);
                var job = store.TakeContentJob() ?? throw new Exception("missing body job");
                store.CompleteContentJob(job, new("ready", "exclusion-body-needle", SourceSize: job.Size, SourceModified: job.Modified));
                Check(store.Search("exclusion-body-needle", includeContent: true).Files.Count == 1, "body fixture is searchable before exclusion");
                var folder = new FileEntry(month, "03", 0, 0, IsDirectory: true);
                var directories = store.ExclusionDirectories(folder);
                Check(directories[0].Path == month && directories[0].Description == "选中文件夹" && directories[1].Path == year,
                    "folder candidates distinguish selected folder and containing directory");
                Check(directories[^1].Path == Path.GetPathRoot(month) && directories[^1].Broad && directories.Single(d => d.Path == files).Broad,
                    "drive root and configured top-level scope require confirmation");
                Check(store.ExclusionDirectories(new(document, "report.txt", 1, 0))[0].Path == month, "file candidates start at containing directory");
                var child = directories.Single(d => d.Path == year);
                var parent = directories.Single(d => d.Path == Path.GetDirectoryName(year));
                Check(store.AddDirectoryExclusion(child), "exclude child directory");
                Check(!store.IsPathAllowed(year) && !store.IsPathAllowed(document) && store.IsPathAllowed(year + "0\\report.txt"),
                    "exclusion includes directory itself and descendants but preserves similar prefix");
                Check(store.Search("exclusion-body-needle", includeContent: true).Files.Count == 0 && !store.CompleteContentJob(job, new("ready", "stale")),
                    "excluded body results disappear and late extraction cannot restore them");
                Check(!store.AddDirectoryExclusion(child with { Path = child.Path.ToUpperInvariant() }) && store.Exclusions().Count == 1,
                    "duplicate exclusion is idempotent");
                Check(store.AddDirectoryExclusion(parent) && store.Exclusions().Count == 2, "parent exclusion retains existing child rule");
                store.RemoveDirectoryExclusion(parent);
                Check(store.Exclusions().Single() == year && !store.IsPathAllowed(document), "undo parent preserves previous child exclusion");
                Check(new IndexStore(db, bodyOnly: true).Exclusions().Single() == year, "exclusion persists across reopening");
                Check(File.Exists(document), "original file remains present");

                await using var writer = new IndexCoordinator(store);
                var main = new MainWindow();
                Set(main, "store", store); Set(main, "coordinator", writer);
                var results = (DataGrid)main.FindName("Results");
                results.ItemsSource = new[] { folder, new FileEntry(year, "2012", 0, 0, IsDirectory: true) };
                results.SelectAll();
                var menu = results.ContextMenu;
                Call(main, "ResultMenuOpened", menu, new RoutedEventArgs(ContextMenu.OpenedEvent, menu));
                var exclude = menu.Items.OfType<MenuItem>().Single(i => Equals(i.Tag, "ExcludeDirectories"));
                Check(exclude.Visibility == Visibility.Collapsed, "multi-selection completely hides exclusion menu");
                results.UnselectAll();
                Call(main, "ResultMenuOpened", menu, new RoutedEventArgs(ContextMenu.OpenedEvent, menu));
                Check(exclude.Visibility == Visibility.Collapsed, "empty selection hides exclusion menu");
                results.SelectedIndex = 0;
                Call(main, "ResultMenuOpened", menu, new RoutedEventArgs(ContextMenu.OpenedEvent, menu));
                Check(exclude.Visibility == Visibility.Visible, "single selection exposes exclusion menu");
                Call(main, "PopulateExclusionMenu", exclude, directories);
                Check(exclude.Items.OfType<MenuItem>().Count() == directories.Count + 1, "menu contains directory chain and management entry");
                // Create only an invisible native handle so WPF accepts this test owner.
                new System.Windows.Interop.WindowInteropHelper(main).EnsureHandle();
                var settings = new IndexSettingsWindow(main, store, writer, null, SettingsSection.IndexRules);
                await (Task)Call(settings, "LoadAsync")!;
                store.AddDirectoryExclusion(parent);
                await (Task)Call(settings, "RefreshExclusionsAsync")!;
                Check(settings.FindName("IndexRuleGrid") is DataGrid && settings.FindName("RuleDepthMode") is ComboBox,
                    "unified settings expose directory rules and depth without separate exclusion pages");
                Check(((FrameworkElement)settings.FindName("RulePage")).Visibility == Visibility.Visible &&
                    ((FrameworkElement)settings.FindName("GeneralPage")).Visibility == Visibility.Collapsed,
                    "the rule editor shows the standalone index settings page");
                // Exercise the actual apply/undo UI path without showing a window or dialog.
                store.RemoveDirectoryExclusion(parent);
                store.RemoveDirectoryExclusion(child);
                await (Task)Call(main, "ChangeDirectoryExclusionAsync", child, false)!;
                Check(!store.IsPathAllowed(document) && ((Border)main.FindName("ExclusionNoticeBar")).Visibility == Visibility.Visible && (int)Get(main, "pageIndex")! == 0,
                    "UI apply shows undo notice and resets pagination");
                await (Task)Call(main, "ChangeDirectoryExclusionAsync", child, true)!;
                Check(store.IsPathAllowed(document) && ((Button)main.FindName("UndoExclusionButton")).Visibility == Visibility.Collapsed,
                    "UI undo restores directory and clears undo action");
                var ini = Path.Combine(run, "Everything.ini");
                File.WriteAllText(ini, "[Everything]\nexclude_list_enabled=1\nexclude_files=*.dcm\nexclude_folders=\n");
                var manager = new EverythingRuleManager(store, ini, () => Task.CompletedTask, () => {});
                typeof(MainWindow).GetProperty("NameRules", BindingFlags.NonPublic | BindingFlags.Instance)!.SetValue(main, manager);
                var saved = manager.Read();
                saved = await manager.SaveAsync(saved, saved.Rules.Append(NameIndexRule.LimitDirectory(year, 1)).ToArray(),
                    updateCatalog: writer.UpdateCatalogAsync);
                var priorIds = saved.Rules.Select(rule => rule.Id).ToArray();
                await (Task)Call(main, "ChangeDirectoryExclusionAsync", child, false)!;
                Check(!store.IsNameEntryAllowed(Path.Combine(year, "new.txt"), false), "right-click exclusion applies to a newly named file in the subtree");
                var later = NameIndexRule.Create(false, Path.Combine(files,"later"), "", false);
                saved = manager.Read();
                await manager.SaveAsync(saved, saved.Rules.Append(later).ToArray(), updateCatalog: writer.UpdateCatalogAsync);
                await (Task)Call(main, "ChangeDirectoryExclusionAsync", child, true)!;
                Check(manager.Read().Rules.Select(rule=>rule.Id).SequenceEqual(priorIds.Append(later.Id)) &&
                    store.IsNameEntryAllowed(Path.Combine(year,"new.txt"), false) && !store.IsNameEntryAllowed(Path.Combine(month,"deep.txt"), false) &&
                    !store.IsNameEntryAllowed(Path.Combine(year,"old.dcm"), false),
                    "undo removes only the context operation, preserving earlier depth, type exclusions and a later edit");
                (Get(main, "searchCancellation") as CancellationTokenSource)?.Cancel();
                Set(main, "closing", true);
                ((System.Windows.Threading.DispatcherTimer)Get(main, "refreshTimer")!).Stop();
                settings.Close();

                var original = Path.Combine(run, "mount-one");
                var moved = Path.Combine(run, "mount-two");
                Directory.CreateDirectory(original); Directory.CreateDirectory(moved);
                var volume = new IndexStore(Path.Combine(run, "volume-db", "content.db"), bodyOnly: true);
                volume.RegisterVolumes([new(original, "fixture-volume", "Fixture", false, true)]);
                var item = new FileEntry(Path.Combine(original, "private"), "private", 0, 0, IsDirectory: true, VolumeId: "fixture-volume");
                var target = volume.ExclusionDirectories(item)[0];
                volume.AddDirectoryExclusion(target);
                volume.RegisterVolumes([new(moved, "fixture-volume", "Fixture", false, true), new(original, "another-volume", "Other", false, true)]);
                Check(!volume.IsPathAllowed(Path.Combine(moved, "private", "test.txt")) && volume.IsPathAllowed(Path.Combine(original, "private", "test.txt")),
                    "exclusion follows disk identity and does not affect replacement disk");
                volume.RemoveDirectoryExclusion(target);
                Check(volume.IsPathAllowed(Path.Combine(moved, "private", "test.txt")), "undo resolves against current disk mount");
                Console.WriteLine($"PASS: {passed} exclusion checks. Isolated fixtures: {run}");
            }
            catch (Exception ex) { failed = true; Console.Error.WriteLine(ex); }
            finally { app.Shutdown(); }
        }));
        app.Run();
        return failed ? 1 : 0;
    }

    private static object? Get(object target, string name) => target.GetType().GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(target);
    private static void Set(object target, string name, object value) => target.GetType().GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(target, value);
    private static object? Call(object target, string name, params object[] args) => target.GetType().GetMethod(name, BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(target, args);
}
