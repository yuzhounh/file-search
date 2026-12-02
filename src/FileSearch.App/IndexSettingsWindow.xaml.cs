using System.Windows;
using System.Windows.Controls;
using FileSearch.Core;

namespace FileSearch.App;

public enum SettingsSection { General, IndexRules }

public partial class IndexSettingsWindow : Window
{
    private readonly MainWindow main;
    public SettingsSection Section { get; }
    private readonly IndexStore store;
    private readonly IndexCoordinator writer;
    private readonly ContentIndexer? content;
    private readonly EverythingRuleManager? rulesManager;
    private bool ready, busy, closingAllowed, closed, loadingGeneral = true;

    public IndexSettingsWindow(MainWindow main, IndexStore store, IndexCoordinator writer, ContentIndexer? content,
        SettingsSection section, EverythingRuleManager? ruleManager = null)
    {
        Section = section;
        InitializeComponent();
        Owner = main;
        this.main = main;
        this.store = store;
        this.writer = writer;
        this.content = content;
        rulesManager = ruleManager ?? main.NameRules;
        var general = Section == SettingsSection.General;
        Title = general ? "常规 · File Search" : "索引规则 · File Search";
        GeneralPage.Visibility = GeneralActions.Visibility = general ? Visibility.Visible : Visibility.Collapsed;
        RulePage.Visibility = RuleActions.Visibility = general ? Visibility.Collapsed : Visibility.Visible;
        if (general)
        {
            MinWidth = 600;
            MinHeight = 420;
            Width = 660;
            Height = 540;
            DiskOptions.IsEnabled = rulesManager != null;
            indexRuleTimer.Tick += (_, _) => UpdateEverythingStatus();
            main.IndexStateChanged += UpdateProgress;
            UpdateProgress();
        }
        else
        {
            InitializeIndexRules();
            InitializeRuleColumnWidths();
        }
        Closing+=(_,e)=>
        {
            if (busy && !closingAllowed) { e.Cancel = true; return; }
            if(ready && (HasRuleChanges||HasEditorChanges) &&
                MessageBox.Show(this,"存在尚未应用的修改。关闭并放弃这些修改？","未应用的修改",MessageBoxButton.OKCancel,MessageBoxImage.Question)!=MessageBoxResult.OK)e.Cancel=true;
        };
        Closed+=(_,_)=>{closed=true;main.IndexStateChanged-=UpdateProgress;indexRuleTimer.Stop();};
    }
    private async void SettingsLoaded(object sender,RoutedEventArgs e)=>await RunAsync(LoadAsync, allowClose: true);
    private async Task LoadAsync()
    {
        await LoadIndexRulesAsync();
        if(closed)return;
        if (Section == SettingsSection.General)
        {
            CloseTrayBox.IsChecked = main.CloseToTray;
            ShowStatusBarBox.IsChecked = main.StatusBarShown;
            ReadStartup();
            loadingGeneral = false;
            UpdateProgress();
        }
        ready = true;
    }
    private async Task<bool> RunAsync(Func<Task> action, bool allowClose = false)
    {
        if(busy)return false;
        closingAllowed = allowClose;
        busy=true;SettingsBody.IsEnabled=SettingsActions.IsEnabled=false;
        try{await action();return true;}
        catch(Exception ex){if(!closed)MessageBox.Show(this,ex.Message,Title,MessageBoxButton.OK,MessageBoxImage.Warning);return false;}
        finally
        {
            busy = false;
            if (!closed)
            {
                SettingsBody.IsEnabled = true; SettingsActions.IsEnabled = ready;
                if (ready && requestedLimitPath is { } path)
                {
                    requestedLimitPath = null;
                    PrepareDirectoryLimit(path);
                }
            }
        }
    }
    private void UpdateProgress()
    {
        if(closed)return;
        var enabled = store.HasContentScopes;
        FileSearchStatus.Text = main.SearchMessage;
        BodyDisabledHint.Visibility = enabled ? Visibility.Collapsed : Visibility.Visible;
        BodyActivity.Visibility = enabled ? Visibility.Visible : Visibility.Collapsed;
        RefreshBodyButton.IsEnabled = enabled;
        StopBodyButton.IsEnabled = enabled && main.CanStopBodyScan;
        PauseButton.Content = enabled && content?.Paused == true ? "继续正文索引" : "暂停正文索引";
        PauseButton.IsEnabled = content != null && enabled && (content.Paused || main.CanPauseContent);
        if (!enabled) return;
        var progress=main.NameIndexProgress;
        var message=progress?.Message??main.IndexMessage;
        NameProgress.Text=main.ContentIndexBusy?"正在提取正文":progress is {Busy:false,Stage:"完成"}
            ?progress.HasIssues?"部分完成 · "+message:"已完成":progress is {Busy:false,Stage:null}?"空闲"
            :message.StartsWith("目录扫描：",StringComparison.Ordinal)?message[5..]:message;
        NameProgress.ToolTip=progress is {Busy:false,Stage:"完成"}?progress.Scope+"\n"+message:NameProgress.Text;
        ProcessedLabel.Text=main.NameCountProgress==null||main.NameCountProgress.Unit=="个文件"?"本次已扫描：":"本次已处理条目：";
        ProcessedCount.Text=main.NameCountProgress?.Completed is {} count?$"{count:N0}":"尚未扫描";
        var summary = main.ContentMessage.TrimEnd('。','.');
        BodyProgress.Text = summary.StartsWith("正文：", StringComparison.Ordinal) ? summary[3..] : summary;
    }
    private void ReadStartup()
    {
        try
        {
            var state=StartupRegistration.Read();StartupBox.IsChecked=state.Registered;StartHiddenBox.IsChecked=state.Hidden;StartHiddenBox.IsEnabled=state.Registered;
            StartupStatus.Text=state.Disabled&&state.Registered?"此启动项已被 Windows 禁用，请在系统“应用 → 启动”中启用。":"";
        }
        catch(Exception ex){StartupStatus.Text="无法读取启动设置："+ex.Message;StartupBox.IsEnabled=StartHiddenBox.IsEnabled=false;}
    }
    private void StartupChanged(object sender,RoutedEventArgs e)
    {
        if(loadingGeneral||!ready)return;
        try{StartupRegistration.Save(StartupBox.IsChecked==true,StartHiddenBox.IsChecked==true);}
        catch(Exception ex){MessageBox.Show(this,ex.Message,"保存启动设置失败",MessageBoxButton.OK,MessageBoxImage.Warning);}
        loadingGeneral=true;ReadStartup();loadingGeneral=false;
    }
    private void StatusBarChanged(object sender,RoutedEventArgs e)
    {if(!loadingGeneral&&!closed)main.SetStatusBarShown(ShowStatusBarBox.IsChecked==true);}
    private async void CloseTrayChanged(object sender,RoutedEventArgs e)
    {
        if(loadingGeneral||closed)return;
        var value=CloseTrayBox.IsChecked==true;CloseTrayBox.IsEnabled=false;
        try{await main.SetCloseToTrayAsync(value);}
        catch(Exception ex)
        {
            if(!closed){loadingGeneral=true;CloseTrayBox.IsChecked=main.CloseToTray;loadingGeneral=false;MessageBox.Show(this,ex.Message,"保存关闭行为失败");}
        }
        finally{if(!closed)CloseTrayBox.IsEnabled=true;}
    }
    private void RefreshBodyClick(object sender,RoutedEventArgs e)=>main.RefreshBody();
    private void CancelClick(object sender,RoutedEventArgs e)=>main.CancelNames();
    private async void PauseClick(object sender,RoutedEventArgs e)
    {if(content!=null)await RunAsync(async()=>{await content.PauseAsync(!content.Paused);UpdateProgress();});}
    internal async Task RefreshExclusionsAsync()
    {
        if (closed || busy || !ready) return;
        if (HasRuleChanges || HasEditorChanges)
        {
            IndexRuleStatus.Text = "其他窗口已保存设置，当前修改仍保留。";
            return;
        }
        await RunAsync(LoadIndexRulesAsync, allowClose: true);
    }
}
