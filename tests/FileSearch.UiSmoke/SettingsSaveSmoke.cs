using System.Collections.ObjectModel;
using System.IO;
using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using System.Windows.Interop;
using System.Windows.Threading;
using System.Windows.Markup;
using System.Xml.Linq;
using FileSearch.App;
using FileSearch.Core;

internal static class SettingsSaveSmoke
{
    public static int Run()
    {
        // Load the real application resources without running App.OnStartup or opening the daily index.
        var app = new Application();
        var project = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../../../"));
        var appSource = Path.Combine(project, "src/FileSearch.App/App.xaml");
        XNamespace wpf = "http://schemas.microsoft.com/winfx/2006/xaml/presentation";
        var resources = XDocument.Load(appSource).Root!.Element(wpf + "Application.Resources")!.Element(wpf + "ResourceDictionary")!;
        resources.SetAttributeValue(XNamespace.Xmlns + "x", "http://schemas.microsoft.com/winfx/2006/xaml");
        resources.SetAttributeValue(XNamespace.Xmlns + "local", "clr-namespace:FileSearch.App;assembly=FileSearch");
        app.Resources = (ResourceDictionary)XamlReader.Parse(resources.ToString(), new ParserContext { BaseUri = new Uri(appSource) });
        var frame = new DispatcherFrame();
        var failed = false; var passed = 0;
        void Check(bool condition, string message)
        { if (!condition) throw new Exception(message); passed++; Console.WriteLine("PASS: " + message); }
        app.Dispatcher.BeginInvoke(new Action(async () =>
        {
            try
            {
                var run=Path.GetFullPath(Path.Combine(project,"tmp/settings-save",Guid.NewGuid().ToString("N")));
                var files=Path.Combine(run,"files");Directory.CreateDirectory(files);
                File.WriteAllText(Path.Combine(files,"one.txt"),"fixture");
                var store=new IndexStore(Path.Combine(run,"db/content.db"),bodyOnly:true);
                store.AddRoot(files);store.SetNamePolicy([files],".txt",false);
                var ini=Path.Combine(run,"Everything.ini");
                File.WriteAllText(ini,"[Everything]\nexclude_list_enabled=1\nexclude_files=*.dcm\nexclude_folders=\ninclude_only_files=\n");
                var stops=0;var starts=0;
                var manager=new EverythingRuleManager(store,ini,()=>{stops++;return Task.CompletedTask;},()=>starts++);
                await using var writer=new IndexCoordinator(store);
                var main=new MainWindow();Set(main,"store",store);Set(main,"coordinator",writer);
                new WindowInteropHelper(main).EnsureHandle();
                var settings=new IndexSettingsWindow(main,store,writer,null,SettingsSection.IndexRules,manager);
                await (Task)Call(settings,"LoadAsync")!;
                var widthWindow = new IndexSettingsWindow(main,store,writer,null,SettingsSection.IndexRules,manager);
                var widthGrid = (DataGrid)widthWindow.FindName("IndexRuleGrid");
                var widths = new double[] {81, 293, 147, 132, 114};
                for (var i = 0; i < widths.Length; i++) widthGrid.Columns[i].Width = new DataGridLength(widths[i]);
                widthGrid.ApplyTemplate(); widthGrid.Measure(new Size(840, 300)); widthGrid.Arrange(new Rect(0, 0, 840, 300)); widthGrid.UpdateLayout();
                var gripper = FindRightGripper(widthGrid) ?? throw new Exception("Rule column resize thumb was not realized");
                gripper.RaiseEvent(new DragCompletedEventArgs(10, 0, false) { RoutedEvent = Thumb.DragCompletedEvent });
                Check(File.Exists(Path.Combine(store.DataDirectory, "Rule Column Widths.json")) && stops==0,
                    "finishing a rule-header resize persists widths before closing or applying rules");
                widthWindow.Close();
                var otherMain = new MainWindow(); new WindowInteropHelper(otherMain).EnsureHandle();
                var restoredWindow = new IndexSettingsWindow(otherMain,store,writer,null,SettingsSection.IndexRules,manager);
                var restoredGrid = (DataGrid)restoredWindow.FindName("IndexRuleGrid");
                Check(restoredGrid.Columns.Select(c => c.Width.Value).SequenceEqual(widths) && stops==0,
                    "every rule column width survives a fresh owner and settings window without Apply");
                restoredWindow.Close();
                var general = new IndexSettingsWindow(main, store, writer, null, SettingsSection.General, manager);
                await (Task)Call(general, "LoadAsync")!;
                var about = new AboutWindow();
                var menu = (MenuItem)main.FindName("SettingsMenu");
                Check(menu.Items.OfType<MenuItem>().Select(item => item.Header).SequenceEqual(
                    new object[] { "常规…", "索引规则…", "关于…" }), "Settings menu exposes three entries");
                Check(((FrameworkElement)general.FindName("GeneralPage")).Visibility == Visibility.Visible &&
                    ((FrameworkElement)general.FindName("RulePage")).Visibility == Visibility.Collapsed &&
                    ((FrameworkElement)settings.FindName("GeneralPage")).Visibility == Visibility.Collapsed &&
                    ((FrameworkElement)settings.FindName("RulePage")).Visibility == Visibility.Visible,
                    "General and Index Rules each show only their own page");
                Check(about.Width < general.Width && general.Width < settings.Width && about.SizeToContent == SizeToContent.Height,
                    "settings windows are sized for their individual content");
                Check(((Image)about.FindName("AboutLogo")).Source is DrawingImage &&
                    ((System.Windows.Documents.Hyperlink)about.FindName("UserGuideLink")).NavigateUri.AbsoluteUri == "https://yuzhounh.github.io/file-search/",
                    "About displays the vector logo and links to the published manual");
                about.Close();
                Check(settings.FindName("RuleAdvancedButton") is Button&&settings.FindName("RuleAdvanced")==null,
                    "advanced settings use a button instead of an expanding editor");
                var advanced=new ContentSettingsWindow(new(0,files,"",0,false));
                advanced.ConfigureAdvanced("example",false);
                var advancedRoot=(DockPanel)advanced.Content;
                Check(advancedRoot.Children.OfType<ScrollViewer>().Count()==1&&advancedRoot.Children.OfType<StackPanel>().Any(p=>DockPanel.GetDock(p)==Dock.Bottom),
                    "advanced dialog scrolls its body while keeping confirmation actions at the bottom");
                Check(((CheckBox)advanced.FindName("EnabledBox")).Visibility==Visibility.Collapsed&&!((Button)advanced.FindName("RebuildButton")).IsEnabled,
                    "opening advanced settings cannot implicitly enable content or rebuild it");
                Call(settings,"RuleEditorChanged",settings,new RoutedEventArgs());
                Check(!((bool)Get(settings,"HasEditorChanges")!),"an unchanged editor does not block applying or closing");
                var action=(ComboBox)settings.FindName("RuleAction");
                var directory = (TextBox)settings.FindName("RuleDirectory");
                var primary = (Grid)settings.FindName("RulePrimaryRow");
                var details = (Grid)settings.FindName("RuleDetails");
                var editor = (FrameworkElement)settings.FindName("RuleEditor");
                editor.Measure(new Size(640, double.PositiveInfinity));
                editor.Arrange(new Rect(0, 0, 640, editor.DesiredSize.Height));
                var actionCenter = action.TranslatePoint(new Point(action.ActualWidth / 2, action.ActualHeight / 2), primary);
                var directoryCenter = directory.TranslatePoint(new Point(directory.ActualWidth / 2, directory.ActualHeight / 2), primary);
                Check(Math.Abs(actionCenter.Y - directoryCenter.Y) <= 2 && directoryCenter.X > actionCenter.X &&
                    directory.ActualWidth > 300 && details.Visibility == Visibility.Collapsed,
                    "simple rule editor uses one aligned row with a wide directory field at the minimum width");
                var footer = (Grid)settings.FindName("SettingsActions");
                var reloadButton = (Button)settings.FindName("ReloadRulesButton");
                var saveRuleButton = (Button)settings.FindName("SaveRuleButton");
                var ruleActions = (StackPanel)reloadButton.Parent;
                Check(ruleActions.Parent == footer && saveRuleButton.Parent == ruleActions &&
                    ruleActions.Children.OfType<Button>().TakeLast(4).Select(button => button.Content).SequenceEqual(
                        new object[] { "设为加入", "设为排除", "重新载入", "添加到列表" }),
                    "reload and add follow the rule actions on the same bottom row");
                var autoFixed = (CheckBox)general.FindName("AutoFixedBox");
                var autoRemovable = (CheckBox)general.FindName("AutoRemovableBox");
                Check(autoFixed.Parent == autoRemovable.Parent && LogicalTreeHelper.GetParent(
                    LogicalTreeHelper.GetParent(LogicalTreeHelper.GetParent(autoFixed.Parent))) == general.FindName("GeneralPage"),
                    "both disk options belong to General");
                autoFixed.IsChecked = false;
                Check(!autoRemovable.IsEnabled, "turning off automatic inclusion disables its removable option");
                Check(action.SelectedIndex==0 && settings.FindName("AutoDataBox")==null && ((FrameworkElement)settings.FindName("RuleObjectsField")).Visibility==Visibility.Collapsed,
                    "default exclusion needs only a folder and has no research detector");
                action.SelectedIndex=1;
                Check(details.Visibility == Visibility.Visible, "limit mode expands the depth controls");
                action.SelectedIndex=0;
                Check(!((bool)Get(settings,"HasEditorChanges")!),"reverting editor fields clears the effective draft change");
                action.SelectedIndex=2;
                ((TextBox)settings.FindName("RuleDirectory")).Text=files;
                ((ComboBox)settings.FindName("RuleTypeMode")).SelectedIndex=1;
                ((TextBox)settings.FindName("RuleExtensions")).Text=".txt";
                ((ComboBox)settings.FindName("RuleDepthMode")).SelectedIndex=1;
                ((ComboBox)settings.FindName("RuleContent")).SelectedIndex=2;
                Call(settings,"AddIndexRuleClick",settings,new RoutedEventArgs());
                var draft=((ObservableCollection<NameIndexRule>)Get(settings,"indexRules")!).Last();
                Check(draft.Directory==files&&draft.Depth==1&&draft.Content=="body","one editor stages location, type, depth and content together");
                Check(stops==0&&File.ReadAllText(ini).Contains("exclude_files=*.dcm"),"editing a draft leaves the live configuration untouched");
                autoFixed.IsChecked = true;
                Check(autoRemovable.IsEnabled, "automatic inclusion re-enables the removable option");
                autoRemovable.IsChecked = true;
                Check(await (Task<bool>)Call(general,"SaveAllAsync",false)! && store.AutoFixed && store.AutoRemovable,
                    "General saves only disk options");
                Check(!store.IsBodyFileAllowed(Path.Combine(files,"one.txt")) && ((bool)Get(settings,"HasRuleChanges")!),
                    "General applies without publishing the draft in the other window");
                autoRemovable.IsChecked = false;
                Check(await (Task<bool>)Call(settings,"SaveAllAsync",false)! && store.AutoRemovable && stops==2 && starts==2,
                    "Index Rules preserves the last saved disk setting and the unapplied General draft");
                autoRemovable.IsChecked = true;
                general.Close();
                Check(!((bool)Get(settings,"HasRuleChanges")!)&&!((bool)Get(settings,"editorDirty")!),"successful save clears pending state");
                var persisted=store.NameIndexPolicy.Rules.Last();
                Check(persisted.Depth==1&&persisted.Content=="body"&&persisted.BackingScopeId>0,"content permission is persisted with a backing scope");
                Check(store.IsBodyFileAllowed(Path.Combine(files,"one.txt"))&&!store.IsBodyFileAllowed(Path.Combine(files,"child","nested.txt")),
                    "body eligibility follows the same finite depth");
                action.SelectedIndex=2;
                ((ComboBox)settings.FindName("RuleLocation")).SelectedIndex=1;
                Check(((Grid)settings.FindName("RuleDepthRow")).Visibility==Visibility.Collapsed&&((Grid)settings.FindName("RuleTypeRow")).Visibility==Visibility.Collapsed,
                    "single-file mode hides directory depth and type selection");
                Call(settings,"NewIndexRuleClick",settings,new RoutedEventArgs());
                var grid=(DataGrid)settings.FindName("IndexRuleGrid");
                grid.SelectedItem=grid.Items.Cast<NameIndexRule>().Single(r=>r.Id==persisted.Id);
                Call(settings,"EditIndexRuleClick",settings,new RoutedEventArgs());
                ((ComboBox)settings.FindName("RuleContent")).SelectedIndex=1;
                Call(settings,"AddIndexRuleClick",settings,new RoutedEventArgs());
                Check(await (Task<bool>)Call(settings,"SaveAllAsync",false)!&&!store.IsBodyFileAllowed(Path.Combine(files,"one.txt")),
                    "editing the same rule to names-only removes content permission");
                Check(store.ContentStatistics().EnabledRoots==0,"names-only rules do not report orphaned backing scopes as enabled content");
                var configBefore=File.ReadAllText(ini);
                var expected=manager.Read();
                File.WriteAllText(ini,configBefore.Replace("exclude_list_enabled=1","exclude_list_enabled=0"));
                var pending=((ObservableCollection<NameIndexRule>)Get(settings,"indexRules")!).ToArray();
                try{await manager.SaveAsync(expected,pending);throw new Exception("stale save was accepted");}
                catch(IOException){Check(stops==3&&starts==3,"external changes are rejected before stopping the client");}
                Check(File.ReadAllText(ini).Contains("exclude_list_enabled=0"),"external configuration remains intact");
                await (Task)Call(settings,"LoadAsync")!;
                ((TextBox)settings.FindName("RuleDirectory")).Text=files;
                var stagedRules=((ObservableCollection<NameIndexRule>)Get(settings,"indexRules")!).ToArray();
                Check(!((bool)Call(settings,"ResolveEditorDraft",MessageBoxResult.Cancel)!)&&((bool)Get(settings,"HasEditorChanges")!),
                    "canceling draft resolution retains the editable draft");
                Check(((bool)Call(settings,"ResolveEditorDraft",MessageBoxResult.No)!)&&!((bool)Get(settings,"HasEditorChanges")!)&&
                    stagedRules.SequenceEqual(((ObservableCollection<NameIndexRule>)Get(settings,"indexRules")!)),
                    "discarding only the editor preserves every staged rule");
                ((TextBox)settings.FindName("RuleDirectory")).Text=files;
                ((ComboBox)settings.FindName("RuleTypeMode")).SelectedIndex=1;
                action.SelectedIndex=2;
                ((TextBox)settings.FindName("RuleExtensions")).Text=".jpg";
                Check(((bool)Call(settings,"ResolveEditorDraft",MessageBoxResult.Yes)!)&&!((bool)Get(settings,"HasEditorChanges")!)&&
                    ((ObservableCollection<NameIndexRule>)Get(settings,"indexRules")!).Last().Extensions==".jpg",
                    "saving the editor stages the draft before the shared apply action");
                ((TextBox)settings.FindName("RuleDirectory")).Text=Path.Combine(files, "Excluded");
                Check((bool)Call(settings,"TrySaveEditorToList")!, "whole-directory exclusion stages with only a path");
                var quickRules=(ObservableCollection<NameIndexRule>)Get(settings,"indexRules")!;
                Check(!quickRules.Last().Include && quickRules.Last().Directory.EndsWith("Excluded") && !quickRules.Last().FilesOnly,
                    "quick exclusion covers the directory and all descendants");
                var limitPath=Path.Combine(files, "Limited");
                Call(settings,"PrepareDirectoryLimit",limitPath);
                Check(action.SelectedIndex==1 && ((TextBox)settings.FindName("RuleDirectory")).Text==limitPath,
                    "results shortcut preselects the target folder and limit mode");
                ((ComboBox)settings.FindName("RuleDepthMode")).SelectedIndex=0;
                Check((bool)Call(settings,"TrySaveEditorToList")! && quickRules.Last().KeepLevels==0, "zero levels is saved as a restriction");
                var limitId=quickRules.Last().Id;
                grid.SelectedItem=quickRules.Last(); Call(settings,"EditIndexRuleClick",settings,new RoutedEventArgs());
                Check(action.SelectedIndex==1 && ((ComboBox)settings.FindName("RuleDepthMode")).SelectedIndex==0, "saved depth restriction reopens in simple mode");
                Call(settings,"NewIndexRuleClick",settings,new RoutedEventArgs());
                var closed=false;settings.Closed+=(_,_)=>closed=true;
                Check(await (Task<bool>)Call(settings,"SaveAllAsync",true)!&&closed,"OK closes after a successful coordinated save");
                var reloaded = manager.Reload();
                Check(reloaded.Rules.Any(rule=>rule.Id==limitId && rule.KeepLevels==0) &&
                    !store.IsNameEntryAllowed(Path.Combine(limitPath,"created-later.txt"),false), "saved depth applies automatically to future entries");
                Set(main,"closing",true);
                (Get(main,"searchCancellation") as CancellationTokenSource)?.Cancel();
                ((DispatcherTimer)Get(main,"refreshTimer")!).Stop();
                Console.WriteLine($"PASS: {passed} settings save checks; isolated fixture {run}");
            }
            catch (Exception ex) { failed = true; Console.Error.WriteLine(ex); }
            finally { frame.Continue = false; }
        }));
        Dispatcher.PushFrame(frame);
        return failed ? 1 : 0;
    }

    private static Thumb? FindRightGripper(DependencyObject root)
    {
        if (root is Thumb { Name: "PART_RightHeaderGripper" } thumb) return thumb;
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
            if (FindRightGripper(VisualTreeHelper.GetChild(root, i)) is { } found) return found;
        return null;
    }

    private static object? Get(object target, string name) => target.GetType().GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)?.GetValue(target)
        ?? target.GetType().GetProperty(name, BindingFlags.Instance | BindingFlags.NonPublic)?.GetValue(target);
    private static void Set(object target, string name, object value) => target.GetType().GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(target, value);
    private static object? Call(object target, string name, params object?[] args) => target.GetType().GetMethods(BindingFlags.Instance | BindingFlags.NonPublic)
        .Single(m => m.Name == name && m.GetParameters().Length == args.Length).Invoke(target, args);
}
