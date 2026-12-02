using System.Collections.ObjectModel;
using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using FileSearch.Contracts;
using FileSearch.Core;
using Microsoft.Win32;

namespace FileSearch.App;

public partial class IndexSettingsWindow
{
    private readonly ObservableCollection<NameIndexRule> indexRules=[];
    private EverythingRuleSnapshot? indexRuleSnapshot;
    private readonly DispatcherTimer indexRuleTimer=new(){Interval=TimeSpan.FromSeconds(2)};
    private bool waitingForEverything,loadingEditor=true,editorDirty;
    private string savedEditorState="";
    private string EditorState() => SimpleDirectory
        ? JsonSerializer.Serialize(new { Action = RuleAction.SelectedIndex, Path = RuleDirectory.Text, Depth = LimitDepth ? RuleDepthMode.SelectedIndex : -1,
            CustomDepth = LimitDepth && RuleDepthMode.SelectedIndex == 4 ? RuleDepthNumber.Text : "" })
        : JsonSerializer.Serialize(new{Action=RuleAction.SelectedIndex,Objects=RuleObjects.SelectedIndex,
        Location=RuleLocation.SelectedIndex,Directory=RuleDirectory.Text,Type=RuleTypeMode.SelectedIndex,Extensions=RuleExtensions.Text,
        Depth=RuleDepthMode.SelectedIndex,DepthNumber=RuleDepthNumber.Text,Content=RuleContent.SelectedIndex,
        Encoding=advancedEncoding,TextExtensions=advancedExtensions,Rebuild=advancedRebuild});
    private bool SimpleDirectory => RuleAction.SelectedIndex is 0 or 1;
    private bool LimitDepth => RuleAction.SelectedIndex == 1;
    private bool HasEditorChanges => Section == SettingsSection.IndexRules && editorDirty && savedEditorState != EditorState() &&
        (editingRule != null || !string.IsNullOrWhiteSpace(RuleDirectory.Text) || (!SimpleDirectory && RuleLocation.SelectedIndex == 2));
    private NameIndexRule? editingRule;
    private string advancedEncoding="auto",advancedExtensions=ContentPolicy.DefaultTextExtensions;
    private bool advancedRebuild;
    private string savedRuleState="";
    private string RuleState() => Section == SettingsSection.General
        ? JsonSerializer.Serialize(new { AutoFixedBox.IsChecked, Removable = AutoRemovableBox.IsChecked })
        : JsonSerializer.Serialize(indexRules.ToArray());
    private bool HasRuleChanges=>rulesManager!=null&&ready&&savedRuleState!=RuleState();

    private void InitializeIndexRules()
    {
        SettingsListActions.Attach(IndexRuleGrid,x=>((NameIndexRule)x).Directory,
            ()=>RemoveIndexRulesClick(this,new()),"移除规则",edit:()=>EditIndexRuleClick(this,new()));
        IndexRuleGrid.ContextMenu.Opened+=(_,_)=>
        {
            var located=IndexRuleGrid.SelectedItems.Cast<NameIndexRule>().All(r=>r.Directory.Length>0);
            foreach(var item in IndexRuleGrid.ContextMenu.Items.OfType<MenuItem>().Where(i=>Equals(i.Header,"复制完整路径")||Equals(i.Header,"打开所在位置")))
                item.IsEnabled=item.IsEnabled&&located;
        };
        indexRuleTimer.Tick+=(_,_)=>UpdateEverythingStatus();
        ResetEditor();RenderRules();
    }
    private async Task LoadIndexRulesAsync()
    {
        if(rulesManager==null)return;
        var snapshot=await Task.Run(rulesManager.Read);
        if(closed)return;
        indexRuleSnapshot = snapshot;
        if (Section == SettingsSection.General)
        {
            loadingEditor = true;
            AutoFixedBox.IsChecked = snapshot.AutoFixed ?? store.AutoFixed;
            AutoRemovableBox.IsChecked = snapshot.AutoRemovable ?? store.AutoRemovable;
            loadingEditor = false;
        }
        else
        {
            indexRules.Clear();
            foreach (var rule in snapshot.Rules) indexRules.Add(rule);
            ResetEditor();
            RenderRules();
        }
        savedRuleState = RuleState();
        IndexRuleStatus.Text = "";
    }
    private void RenderRules(string? selected=null)
    {
        IndexRuleGrid.ItemsSource=indexRules.Reverse().ToArray();
        if(selected!=null)IndexRuleGrid.SelectedItem=indexRules.FirstOrDefault(r=>r.Id==selected);
    }
    private void ResetEditor()
    {
        loadingEditor=true;editingRule=null;
        RuleAction.SelectedIndex=0;RuleObjects.SelectedIndex=1;RuleLocation.SelectedIndex=0;RuleDirectory.Clear();
        RuleTypeMode.SelectedIndex=0;RuleExtensions.Clear();RuleDepthMode.SelectedIndex=5;RuleDepthNumber.Text="4";
        RuleContent.SelectedIndex=0;advancedEncoding="auto";advancedExtensions=ContentPolicy.DefaultTextExtensions;advancedRebuild=false;
        SaveRuleButton.Content="添加到列表";
        loadingEditor=false;editorDirty=false;SyncEditor();savedEditorState=EditorState();
    }
    private void SyncEditor()
    {
        if(RuleLocation==null||RuleDirectory==null||RuleAdvancedButton==null)return;
        var simple = SimpleDirectory;
        var raw = !simple && editingRule is { KeepLevels: null, RawPattern.Length: > 0 };
        var file = !simple && RuleLocation.SelectedIndex == 1;
        RuleObjectsField.Visibility = RuleContentField.Visibility = RuleLocation.Visibility = RuleAdvancedButton.Visibility =
            simple ? Visibility.Collapsed : Visibility.Visible;
        RuleObjectsColumn.Width = simple ? new GridLength(0) : new GridLength(1.25, GridUnitType.Star);
        RuleContentColumn.Width = simple ? new GridLength(0) : new GridLength(1.05, GridUnitType.Star);
        RuleLocationColumn.Width = new GridLength(simple ? 0 : 112);
        RuleLocationLabel.Text = simple ? "目录" : "位置";
        RuleDepthLabel.Text = LimitDepth ? "保留层数" : "递归范围";
        ((ComboBoxItem)RuleDepthMode.Items[5]).Visibility = LimitDepth ? Visibility.Collapsed : Visibility.Visible;
        if (LimitDepth && RuleDepthMode.SelectedIndex == 5)
        {
            loadingEditor = true; RuleDepthMode.SelectedIndex = 1; loadingEditor = false;
        }
        if(file&&RuleObjects.SelectedIndex!=1){loadingEditor=true;RuleObjects.SelectedIndex=1;loadingEditor=false;}
        if(!raw && RuleTypeMode.SelectedIndex!=0 && RuleLocation.SelectedIndex!=1 && RuleObjects.SelectedIndex==0)
        {loadingEditor=true;RuleObjects.SelectedIndex=1;loadingEditor=false;}
        RuleAction.IsEnabled=editingRule?.NameEffect!=false;
        RuleLocation.IsEnabled=!raw;RuleObjects.IsEnabled=!raw&&!file;
        RuleDirectory.IsEnabled=BrowseRuleButton.IsEnabled=!raw&&(simple||RuleLocation.SelectedIndex!=2);
        RuleTypeRow.IsEnabled=!raw&&RuleLocation.SelectedIndex!=1&&RuleObjects.SelectedIndex!=2;
        RuleTypeLabel.Visibility=RuleTypeRow.Visibility=simple||file?Visibility.Collapsed:Visibility.Visible;
        RuleTypeField.Visibility=simple||file?Visibility.Collapsed:Visibility.Visible;
        RuleTypeColumn.Width = simple || file ? new GridLength(0) : new GridLength(1.55, GridUnitType.Star);
        RuleExtensions.IsEnabled=RuleTypeMode.SelectedIndex==1;
        var showDepth = LimitDepth || (!simple && RuleLocation.SelectedIndex == 0);
        RuleDepthRow.IsEnabled = showDepth && !raw;
        RuleDepthLabel.Visibility = RuleDepthRow.Visibility = RuleDepthField.Visibility = showDepth ? Visibility.Visible : Visibility.Collapsed;
        RuleDetails.Visibility = simple && !showDepth ? Visibility.Collapsed : Visibility.Visible;
        RuleDepthColumn.Width = !showDepth ? new GridLength(0) : LimitDepth ? new GridLength(192) : new GridLength(1.25, GridUnitType.Star);
        RuleDepthNumber.Visibility=RuleDepthMode.SelectedIndex==4?Visibility.Visible:Visibility.Collapsed;
        RuleContent.IsEnabled=RuleAction.SelectedIndex==2&&RuleObjects.SelectedIndex!=2&&(file||RuleTypeMode.SelectedIndex!=2);
    }
    private void RuleEditorChanged(object sender,RoutedEventArgs e)
    {
        if(loadingEditor)return;
        editorDirty=true;SyncEditor();if(ready)IndexRuleStatus.Text="正在编辑规则";
    }
    private void RuleOptionsChanged(object sender,RoutedEventArgs e)
    {
        if (loadingEditor || !ready) return;
        IndexRuleStatus.Text = "有未应用的修改";
    }
    private void BrowseIndexRuleClick(object sender,RoutedEventArgs e)
    {
        if(!SimpleDirectory && RuleLocation.SelectedIndex==1)
        {
            var dialog=new OpenFileDialog{Title="选择文件",CheckFileExists=true};
            if(dialog.ShowDialog(this)==true)RuleDirectory.Text=dialog.FileName;
        }
        else
        {
            var dialog=new OpenFolderDialog{Title="选择目录"};
            if(dialog.ShowDialog(this)==true)RuleDirectory.Text=dialog.FolderName;
        }
    }
    private int? EditorDepth()
    {
        if(RuleDepthMode.SelectedIndex==5)return null;
        if(RuleDepthMode.SelectedIndex<4)return Math.Max(0,RuleDepthMode.SelectedIndex);
        if(!int.TryParse(RuleDepthNumber.Text,out var depth)||depth is <0 or >1000)throw new ArgumentException("目录层数请输入 0–1000。");
        return depth;
    }
    private void AddIndexRuleClick(object sender,RoutedEventArgs e)=>TrySaveEditorToList();
    private bool TrySaveEditorToList()
    {
        try
        {
            if (SimpleDirectory)
            {
                if (string.IsNullOrWhiteSpace(RuleDirectory.Text)) throw new ArgumentException("请选择目录或输入完整路径。");
                var directoryRule = LimitDepth
                    ? NameIndexRule.LimitDirectory(RuleDirectory.Text, EditorDepth() ?? 1)
                    : NameIndexRule.Create(false, RuleDirectory.Text, "", false);
                if (editingRule != null) indexRules.Remove(editingRule);
                indexRules.Add(directoryRule);
                RenderRules(directoryRule.Id);
                IndexRuleGrid.ScrollIntoView(directoryRule);
                IndexRuleStatus.Text = "有未应用的修改";
                ResetEditor();
                return true;
            }
            var mode=new[]{"keep","names","body"}[Math.Max(0,RuleContent.SelectedIndex)];
            var encoding=advancedEncoding;
            var rule=editingRule is {KeepLevels:null,RawPattern.Length:>0} raw
                ? raw with{Id=Guid.NewGuid().ToString("N"),Include=RuleAction.SelectedIndex==2,Content=mode,Encoding=encoding,
                    TextExtensions=ContentPolicy.NormalizeExtensions(advancedExtensions),Origin=""}
                : NameIndexRule.CreateUnified(RuleAction.SelectedIndex==2,new[]{"directory","file","all"}[RuleLocation.SelectedIndex],
                    RuleDirectory.Text,new[]{"both","files","folders"}[RuleObjects.SelectedIndex],
                    RuleTypeMode.SelectedIndex==1&&RuleObjects.SelectedIndex!=2?RuleExtensions.Text:"",
                    RuleTypeMode.SelectedIndex==2&&RuleObjects.SelectedIndex!=2,RuleLocation.SelectedIndex==0?EditorDepth():null,mode,encoding,advancedExtensions);
            if(editingRule!=null)rule=rule with{NameEffect=editingRule.NameEffect};
            rule=rule with{RebuildContent=advancedRebuild};
            AppendIndexRule(rule,editingRule);
            ResetEditor();
            return true;
        }
        catch(ArgumentException ex){MessageBox.Show(this,ex.Message,"索引规则");return false;}
    }
    private static bool SameTarget(NameIndexRule a,NameIndexRule b)=>a.Directory.Equals(b.Directory,StringComparison.OrdinalIgnoreCase)&&
        a.Extensions.Equals(b.Extensions,StringComparison.OrdinalIgnoreCase)&&a.ExactFile==b.ExactFile&&a.FilesOnly==b.FilesOnly&&
        a.FoldersOnly==b.FoldersOnly&&a.NoExtension==b.NoExtension&&a.RawPattern==b.RawPattern&&a.NameEffect==b.NameEffect;
    private void AppendIndexRule(NameIndexRule rule,NameIndexRule? edited=null)
    {
        var prior=edited??indexRules.LastOrDefault(r=>SameTarget(r,rule));
        if(prior!=null)
        {
            if(rule.Content=="keep")rule=rule with{Content=prior.Content,Encoding=prior.Encoding,TextExtensions=prior.TextExtensions};
            if(rule.Directory.Equals(prior.Directory,StringComparison.OrdinalIgnoreCase))
                rule=rule with{BackingScopeId=prior.BackingScopeId,ContentVolumes=prior.ContentVolumes};
            indexRules.Remove(prior);
        }
        indexRules.Add(rule);RenderRules(rule.Id);IndexRuleGrid.ScrollIntoView(rule);IndexRuleStatus.Text="有未应用的修改";
    }
    private string? requestedLimitPath;
    internal void PrepareDirectoryLimit(string path)
    {
        if (!ready) { requestedLimitPath = path; return; }
        if (busy || HasEditorChanges)
        {
            IndexRuleStatus.Text = "请先完成当前规则的编辑，再设置所选目录。";
            return;
        }
        ResetEditor();
        RuleAction.SelectedIndex = 1;
        RuleDirectory.Text = path;
        RuleDepthMode.Focus();
    }

    private void NewIndexRuleClick(object sender,RoutedEventArgs e){ResetEditor();IndexRuleGrid.UnselectAll();RuleDirectory.Focus();}
    private void EditIndexRuleClick(object sender,RoutedEventArgs e)
    {
        if(IndexRuleGrid.SelectedItem is not NameIndexRule rule)return;
        loadingEditor=true;editingRule=rule;
        RuleAction.SelectedIndex = rule.KeepLevels != null ? 1 : IsWholeDirectoryExclusion(rule) ? 0 : rule.Include ? 2 : 3;
        RuleObjects.SelectedIndex=rule.FoldersOnly?2:rule.FilesOnly?1:0;
        RuleLocation.SelectedIndex=rule.ExactFile?1:rule.Directory.Length==0?2:0;RuleDirectory.Text=rule.Directory;
        RuleTypeMode.SelectedIndex=rule.NoExtension?2:rule.Extensions.Length>0?1:0;RuleExtensions.Text=rule.Extensions;
        var levels = rule.KeepLevels ?? rule.Depth;
        RuleDepthMode.SelectedIndex=levels==null?5:levels<=3?levels.Value:4;RuleDepthNumber.Text=(levels??4).ToString();
        RuleContent.SelectedIndex=rule.Content=="body"?2:rule.Content=="names"?1:0;
        advancedEncoding=rule.Encoding;advancedExtensions=rule.TextExtensions;advancedRebuild=rule.RebuildContent;
        SaveRuleButton.Content="保存到列表";loadingEditor=false;editorDirty=false;SyncEditor();savedEditorState=EditorState();RuleDirectory.Focus();
    }
    private static bool IsWholeDirectoryExclusion(NameIndexRule rule) => rule.NameEffect && !rule.Include &&
        rule.Directory.Length > 0 && !rule.ExactFile && !rule.FilesOnly && !rule.FoldersOnly && rule.Extensions.Length == 0 &&
        !rule.NoExtension && rule.RawPattern.Length == 0 && rule.Depth == null && rule.Content == "keep";

    private void IndexRuleDoubleClick(object sender,MouseButtonEventArgs e)=>EditIndexRuleClick(sender,e);
    private async void ContentRuleOptionsClick(object sender,RoutedEventArgs e)
    {
        await RunAsync(async()=>
        {
            var scope=editingRule?.BackingScopeId??0;
            var summary=await Task.Run(()=>store.ContentStatistics().Summary);
            if(closed)return;
            var encoding=advancedEncoding;
            var dialog=new ContentSettingsWindow(new(scope,RuleDirectory.Text.Length>0?RuleDirectory.Text:"所有磁盘","",0,
                RuleContent.SelectedIndex==2,encoding,advancedExtensions,summary)){Owner=this};
            ((ComboBox)dialog.FindName("EncodingBox")).Style=(Style)FindResource("RuleActionStyle");
            dialog.ConfigureAdvanced(editingRule?.RawPattern??"",RuleContent.IsEnabled&&RuleContent.SelectedIndex==2);
            if(dialog.ShowDialog()!=true)return;
            advancedEncoding=dialog.EncodingName;advancedExtensions=dialog.TextExtensions;advancedRebuild=dialog.Rebuild||advancedRebuild;
            editorDirty=true;IndexRuleStatus.Text="正在编辑规则";
        });
    }
    private void RestoreIndexRulesClick(object sender,RoutedEventArgs e)=>SetSelectedIndexRules(true);
    private void ExcludeIndexRulesClick(object sender,RoutedEventArgs e)=>SetSelectedIndexRules(false);
    private void SetSelectedIndexRules(bool include)
    {
        foreach(var rule in IndexRuleGrid.SelectedItems.Cast<NameIndexRule>().ToArray())
            AppendIndexRule(rule.NewOperation(include) with{NameEffect=true,Origin=""},rule);
        ResetEditor();
    }
    private void RemoveIndexRulesClick(object sender,RoutedEventArgs e)
    {
        foreach(var rule in IndexRuleGrid.SelectedItems.Cast<NameIndexRule>().ToArray())indexRules.Remove(rule);
        ResetEditor();RenderRules();IndexRuleStatus.Text="有未应用的修改";
    }
    private async void ReloadIndexRulesClick(object sender,RoutedEventArgs e)
    {
        if((HasRuleChanges||HasEditorChanges)&&MessageBox.Show(this,"重新载入将放弃未应用的规则修改，是否继续？","重新载入",MessageBoxButton.OKCancel)!=MessageBoxResult.OK)return;
        await RunAsync(async()=>{if(rulesManager!=null)await Task.Run(rulesManager.Reload);if(!closed)await LoadIndexRulesAsync();}, allowClose: true);
    }
    private async Task SaveIndexRulesAsync()
    {
        if (rulesManager == null || indexRuleSnapshot is not { } baseline) return;
        var general = Section == SettingsSection.General;
        if (!HasRuleChanges && (general || !baseline.NeedsSave)) return;

        await main.SaveSettingsAsync(async () =>
        {
            var latest = await Task.Run(rulesManager.Read);
            if (!general && JsonSerializer.Serialize(latest.Rules) != JsonSerializer.Serialize(baseline.Rules))
                throw new IOException("索引规则已在其他位置改变，请重新载入。当前草稿仍保留。");

            content?.CancelCurrent();
            IndexRuleStatus.Text = "正在应用设置…";
            indexRuleSnapshot = await rulesManager.SaveAsync(latest,
                general ? latest.Rules : indexRules.ToArray(),
                general ? AutoFixedBox.IsChecked == true : null,
                general ? AutoFixedBox.IsChecked == true && AutoRemovableBox.IsChecked == true : null,
                updateCatalog: action => writer.UpdateCatalogAsync(action));
            if (!general)
            {
                indexRules.Clear();
                foreach (var rule in indexRuleSnapshot.Rules) indexRules.Add(rule);
                RenderRules();
            }
            savedRuleState = RuleState();
            waitingForEverything = true;
            indexRuleTimer.Start();
            UpdateEverythingStatus();
            main.RefreshNameResults();
            main.RefreshBody();
            await main.RefreshSettingsAsync(this);
        });
    }

    private void UpdateEverythingStatus()
    {
        if(!waitingForEverything||closed)return;
        EverythingReadiness? readiness;
        try { readiness = rulesManager?.ClientReadiness; }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException or BadImageFormatException)
        {
            waitingForEverything = false;
            indexRuleTimer.Stop();
            IndexRuleStatus.Text = "无法加载 Everything SDK。";
            return;
        }
        if (readiness == EverythingReadiness.Ready)
        {
            waitingForEverything = false;
            indexRuleTimer.Stop();
            IndexRuleStatus.Text = "已生效";
        }
        else IndexRuleStatus.Text = readiness == EverythingReadiness.Loading ? "Everything 索引更新中…" : "无法连接 Everything 客户端";
    }
}
