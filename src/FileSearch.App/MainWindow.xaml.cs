using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using FileSearch.Core;
using Microsoft.Win32;

namespace FileSearch.App;

public partial class MainWindow : Window
{
    private IndexStore? store;
    private EverythingClient? everything;
    private EverythingSearch? externalSearch;
    internal EverythingRuleManager? NameRules { get; private set; }
    private IndexCoordinator? coordinator;
    private ContentIndexer? contentIndexer;
    private readonly Dictionary<SettingsSection, IndexSettingsWindow> settingsWindows = [];
    private readonly SemaphoreSlim settingsSaveGate = new(1, 1);
    private AboutWindow? aboutWindow;
    private CancellationTokenSource? searchCancellation;
    private CancellationTokenSource windowLifetime = new();
    private Task? startupTask;
    private Task? refreshingEverything;
    private Task searchDrain = Task.CompletedTask;
    private Task? activeSearch;
    private readonly SemaphoreSlim queryGate = new(1, 1);
    private readonly DispatcherTimer refreshTimer = new() { Interval = TimeSpan.FromSeconds(1) };
    private readonly DispatcherTimer everythingReadyTimer = new() { Interval = TimeSpan.FromSeconds(2) };
    private readonly List<SearchCursor?> pages = [null];
    private int pageIndex;
    private SearchCursor? next;
    private long searchVersion;
    private long? exactSearchTotal;
    private bool closing, mayClose, searchRunning, includeContent, refreshLoop, refreshRequested;
    private bool metadataQueued, initializing;
    private bool refreshPending, exitRequested;
    private bool closeToTray = true;
    private SearchSort sort = SearchSort.Name;
    private bool descending;
    private bool explicitSort;
    private bool applyingResults;
    private string? scopePath;
    public string IndexMessage { get; private set; } = "正在初始化…";
    public string ContentMessage { get; private set; } = "正在读取正文队列…";
    internal string SearchMessage => EmptySearchText.Text;
    internal bool CanStopBodyScan => coordinator is { Paused: false } && (Scanning || refreshLoop);
    internal bool CanPauseContent => ContentIndexBusy || bodyProgress.Current?.Stage == "待处理";
    public bool Scanning { get; private set; }
    public event Action? IndexStateChanged;

    public MainWindow()
    {
        InitializeComponent();
        InitializeIndexStatus();
        InitializeResultDragSelection();
        UpdateSortGlyph();
        Results.AddHandler(ScrollViewer.ScrollChangedEvent,new ScrollChangedEventHandler((_,_)=>QueueVisibleMetadata()));
        refreshTimer.Tick += (_, _) =>
        {
            if (searchRunning) return;
            refreshTimer.Stop();
            if (refreshPending) { refreshPending = false; ScheduleSearch(false, false); }
        };
        BindFileCommands();
        everythingReadyTimer.Tick += (_, _) =>
        {
            if (closing) { everythingReadyTimer.Stop(); return; }
            if (!WaitingForEverything()) ScheduleSearch(false, false);
        };
    }
    internal void RefreshNameResults() => ScheduleSearch(true, false);

    private void WindowLoaded(object sender, RoutedEventArgs e)
    {
        if (closing || initializing || coordinator != null) return;
        initializing = true;
        startupTask = InitializeAsync();
    }

    private async Task InitializeAsync()
    {
        SetSearchMessage("正在准备搜索…");
        if (windowLifetime.IsCancellationRequested) { windowLifetime.Dispose(); windowLifetime = new(); }
        var operation=Guid.NewGuid();
        void StartupProgress(string stage) => Dispatch(() =>
        {
            IndexMessage=stage;
            UpdateIndexStatus(new(stage,true,"启动",stage,OperationId:operation));
        });
        IndexMessage="正在打开索引库";
        UpdateIndexStatus(new(IndexMessage,true,"启动","打开索引库",OperationId:operation));
        try
        {
            store = await Task.Run(() =>
            {
                using var work = new FileSearch.Ntfs.SqliteWorkScope(windowLifetime.Token);
                var index = BodyIndexMigration.Open(App.DataDirectory,windowLifetime.Token);
                if (!App.NoScan)
                {
                    var volumes = VolumeCatalog.LocalVolumes();
                    index.InitializeDocumentDefaults(volumes, PersonalDocumentFolders.Get(),deferCleanup:true,progress:StartupProgress);
                    StartupProgress("更新磁盘状态");
                    index.RegisterVolumes(volumes,deferCacheCleanup:true);
                }
                return index;
            });
            if (closing) return;
            if (!App.NoScan)
            {
                NameRules = new(store);
                try { await Task.Run(NameRules.Read); }
                catch (Exception ex) { IndexMessage = "无法载入 Everything 排除规则：" + ex.Message; NameRules = null; }
            }
            if (closing) return;
            closeToTray = store.CloseToTray;
            everything = new EverythingClient(); externalSearch = new(store,everything);
            string? connectionError = null;
            if (!App.NoScan)
            {
                try { await Task.Run(EverythingClient.EnsureBackground); }
                catch (Exception ex) { connectionError = ex.Message; }
            }
            if (closing) return;
            coordinator = new(store, discoverVolumes: App.NoScan ? null : VolumeCatalog.LocalVolumes);
            coordinator.Progress += progress => Dispatch(() =>
            {
                IndexMessage = progress.Message + (progress.Completed is { } done ? $" · 已处理 {done:N0} {progress.Unit}"
                    + (progress.Total is { } total ? $" / {total:N0}" : "") : "");
                Scanning = progress.Busy;
                UpdateIndexStatus(progress);
                IndexStateChanged?.Invoke();
            });
            coordinator.VolumesChanged += () => Dispatch(RequestRefresh);
            coordinator.Changed += () => Dispatch(() =>
            {
                if (externalSearch == null || (includeContent && !string.IsNullOrWhiteSpace(SearchBox.Text))) RequestRefresh();
                IndexStateChanged?.Invoke();
            });
            contentIndexer = new(store, coordinator, new ExtractorClient(Path.Combine(AppContext.BaseDirectory, "Extractor", "FileSearch.Extractor.exe")));
            coordinator.VolumeUnavailable += contentIndexer.CancelRoot;
            contentIndexer.Progress += message => Dispatch(() => { ContentMessage = message; IndexStateChanged?.Invoke(); });
            contentIndexer.DetailedProgress += progress => Dispatch(() => UpdateContentStatus(progress));
            UpdateIndexStatus(new("名称检索由 Everything 提供；正文仅处理已开启目录", false));
            SearchBox.IsEnabled = true;
            SearchBox.Focus();
            InitializeTray();
            if (connectionError == null) ScheduleSearch();
            else ShowSearchProblem("无法连接 Everything", connectionError);
            if (!App.NoScan) RefreshBody();
        }
        catch (Exception) when (windowLifetime.IsCancellationRequested)
        {
            if (!closing) StartupFailed("初始化已取消", "可重试打开索引库。");
        }
        catch (Exception ex) { if (!closing) StartupFailed("初始化失败", ex.Message); }
        finally { initializing = false; }
    }

    private void StartupFailed(string message, string detail)
    {
        IndexMessage = message + "。" + detail;
        UpdateIndexStatus(new(IndexMessage, false, Stage: message, HasIssues: true));
        ShowSearchProblem(message, detail);
    }

    private void Dispatch(Action action)
    {
        if (!closing && !Dispatcher.HasShutdownStarted)
            Dispatcher.BeginInvoke(new Action(() => { if (!closing) action(); }));
    }

    public void StartRefreshNames()
    {
        if (closing) return;
        if (coordinator == null) { WindowLoaded(this,new RoutedEventArgs()); return; }
        if (externalSearch != null)
        {
            if (refreshingEverything is not { IsCompleted: false }) refreshingEverything = RefreshEverythingAsync();
            return;
        }
        RefreshBody();
    }
    private async Task RefreshEverythingAsync()
    {
        var version = searchVersion;
        try
        {
            await Task.Run(EverythingClient.EnsureBackground);
            if (!closing && version == searchVersion) ScheduleSearch();
        }
        catch (Exception ex) { if (!closing && version == searchVersion) ShowSearchProblem("无法连接 Everything", ex.Message); }
    }
    public void RefreshBody()
    {
        if (closing || store is { BodyOnly: true, HasContentScopes: false }) return;
        refreshRequested = true;
        if (!refreshLoop) _ = RefreshNamesAsync();
    }
    private async Task RefreshNamesAsync()
    {
        refreshLoop = true;
        IndexStateChanged?.Invoke();
        try
        {
            while (refreshRequested && !closing && coordinator != null)
            {
                refreshRequested = false;
                try
                {
                    await coordinator.RefreshAsync();
                    if(store is {BodyOnly:false,NameCleanupPending:true}) await coordinator.CleanupNameCacheAsync();
                }
                catch (OperationCanceledException) { }
                catch (Exception ex) { if (!closing) Error("目录扫描失败", ex); }
            }
        }
        finally { refreshLoop = false; if (!closing) IndexStateChanged?.Invoke(); }
    }

    private void SearchChanged(object sender, TextChangedEventArgs e) => BeginSearch(true, true, debounce: true);
    private void ClearSearchClick(object sender, RoutedEventArgs e) => ClearSearch();
    private void ClearSearch()
    {
        SearchBox.Clear();
        SearchBox.Focus();
    }
    private void RequestRefresh() { refreshPending = true; if (!refreshTimer.IsEnabled) refreshTimer.Start(); }
    private void SetSearchMessage(string message, bool retry = false)
    {
        var changed = SearchMessage != message;
        EmptySearchText.Text = message;
        EmptySearchPanel.Visibility = Results.Items.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        RetrySearchButton.Visibility = retry ? Visibility.Visible : Visibility.Collapsed;
        if (changed) IndexStateChanged?.Invoke();
    }

    private void ShowSearchProblem(string message, string detail)
    {
        ResultStatus.Text = message;
        ResultStatus.ToolTip = detail;
        SetSearchMessage(detail.Length == 0 ? message : $"{message}。{detail}", retry: true);
    }

    private bool WaitingForEverything()
    {
        EverythingReadiness readiness;
        try { readiness = externalSearch?.Readiness ?? EverythingReadiness.Ready; }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException or BadImageFormatException)
        {
            everythingReadyTimer.Stop();
            ShowSearchProblem("无法加载 Everything SDK", ex.Message);
            return true;
        }
        if (readiness == EverythingReadiness.Ready) { everythingReadyTimer.Stop(); return false; }
        everythingReadyTimer.Start();
        if (readiness == EverythingReadiness.Loading)
        {
            ResultStatus.Text = "正在等待 Everything 加载索引…";
            ResultStatus.ToolTip = null;
            SetSearchMessage(ResultStatus.Text);
        }
        else ShowSearchProblem("无法连接 Everything", "请检查 Everything 客户端是否正在运行。");
        return true;
    }

    private void ScheduleSearch(bool resetPage = true, bool clearResults = true) => BeginSearch(resetPage, clearResults, debounce: false);

    private void BeginSearch(bool resetPage, bool clearResults, bool debounce)
    {
        if (store == null || closing) return;
        var version = ++searchVersion;
        searchCancellation?.Cancel();
        searchCancellation?.Dispose();
        searchCancellation = null;
        refreshPending = false;
        refreshTimer.Stop();
        if (resetPage || !clearResults) exactSearchTotal = null;
        if (resetPage) { pages.Clear(); pages.Add(null); pageIndex = 0; }
        if (clearResults)
        {
            SetResults(null);
            next = null;
            PageStatus.Text = "";
            PreviousPageItem.IsEnabled = NextPageItem.IsEnabled = false;
        }
        searchRunning = false;
        if (WaitingForEverything()) return;
        searchCancellation = new();
        searchRunning = true;
        var message = pageIndex == 0 ? "正在读取第一页…" : $"正在读取第 {pageIndex + 1} 页…";
        if (Results.Items.Count == 0) { ResultStatus.Text = message; ResultStatus.ToolTip = null; }
        SetSearchMessage(message);
        activeSearch = SearchAsync(SearchBox.Text, scopePath, includeContent, pages[pageIndex], version, sort, descending, debounce, searchCancellation.Token);
        searchDrain = searchDrain.IsCompletedSuccessfully ? activeSearch : Task.WhenAll(searchDrain, activeSearch);
    }

    private async Task SearchAsync(string query, string? scope, bool content, SearchCursor? cursor, long version, SearchSort order, bool reverse, bool debounce, CancellationToken token)
    {
        SearchCursor? countFrom = null;
        try
        {
            if (debounce) await Task.Delay(180, token);
            await queryGate.WaitAsync(token);
            SearchPage page;
            try { page = externalSearch!=null
                ? await externalSearch.SearchAsync(query,content,scope,cursor,order,reverse,token)
                : await Task.Run(() => store!.Search(query, token: token, includeContent: content, scopePath: scope, cursor: cursor, sort: order, descending: reverse), token); }
            finally { queryGate.Release(); }
            if (closing || version != searchVersion || token.IsCancellationRequested) return;
            var selected = Results.SelectedItems.OfType<FileEntry>().Select(f => f.Path).ToHashSet(StringComparer.OrdinalIgnoreCase);
            SetResults(page.Files);
            SetSearchMessage(page.Files.Count == 0 ? "没有匹配项" : $"第 {pageIndex + 1} 页已显示 {page.Files.Count:N0} 项");
            foreach (var file in page.Files.Where(f => selected.Contains(f.Path))) Results.SelectedItems.Add(file);
            QueueVisibleMetadata();
            if (page.Files.Count > 0 && Results.SelectedItems.Count == 0) Results.SelectedIndex = 0;
            next = page.Next;
            PreviousPageItem.IsEnabled = pageIndex > 0;
            NextPageItem.IsEnabled = page.HasMore;
            if (page.Total is { } total && !page.TotalIsUpperBound) exactSearchTotal = total;
            else if (!page.HasMore) exactSearchTotal = (long)pageIndex * 500 + page.Files.Count;
            if (string.IsNullOrWhiteSpace(query))
            {
                ResultStatus.Text = exactSearchTotal is { } browseTotal ? $"共 {browseTotal:N0} 项"
                    : page.Total is { } upperBound ? $"最多 {upperBound:N0} 项" : "总数暂不可用";
            }
            else if (exactSearchTotal is { } exact) ShowSearchTotal(exact);
            else
            {
                if (externalSearch != null) countFrom = page.Next;
                ResultStatus.Text = countFrom == null ? "总数暂不可用" : "正在统计…";
            }
            PageStatus.Text = pageIndex == 0 && page.Files.Count == 0 ? "" : $"第 {pageIndex+1} 页";
            ResultStatus.ToolTip = (page.HasMore ? "还有结果，Ctrl+PageDown 下一页；Ctrl+PageUp 上一页。" : "已是最后一页；Ctrl+PageUp 上一页。")
                + (page.Content == null ? "" : "\n" + page.Content.Summary);
            if(order is SearchSort.Size or SearchSort.Modified) ResultStatus.ToolTip+="\n按已知属性排序；未知值置后，不计算文件夹体积。";
            if(content) ResultStatus.ToolTip+="\n正文仅覆盖手动开启的目录和类型；一到两字词可能较慢。";
            CommandManager.InvalidateRequerySuggested();
            Title = "File Search" + (scope == null ? "" : " — " + scope) + (content ? " · 名称和正文" : "");
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            if (!closing && version == searchVersion)
            {
                SetResults(null);
                next = null;
                NextPageItem.IsEnabled = false;
                PreviousPageItem.IsEnabled = pageIndex > 0;
                PageStatus.Text = "";
                if (ex is FormatException)
                {
                    ResultStatus.Text = $"搜索语法：{ex.Message}";
                    ResultStatus.ToolTip = ex.Message;
                    SetSearchMessage(ResultStatus.Text);
                }
                else if (ex is EverythingDisconnectedException)
                {
                    ShowSearchProblem("无法连接 Everything", ex.Message);
                    everythingReadyTimer.Start();
                }
                else ShowSearchProblem(ex is TimeoutException ? "查询超时" : "搜索失败", ex.Message);
            }
        }
        finally { if (version == searchVersion) searchRunning = false; }

        if (countFrom != null && externalSearch is { } search)
        {
            try
            {
                // Let the current page render before requesting more results.
                await Dispatcher.InvokeAsync(() => { }, DispatcherPriority.Background, token);
                var total = await search.CountRemainingAsync(query, content, scope, countFrom, order, reverse, token);
                if (!closing && version == searchVersion && !token.IsCancellationRequested)
                {
                    exactSearchTotal = total;
                    ShowSearchTotal(total);
                }
            }
            catch (OperationCanceledException) { }
            catch (Exception ex)
            {
                if (!closing && version == searchVersion && !token.IsCancellationRequested)
                {
                    ResultStatus.Text = "总数暂不可用";
                    ResultStatus.ToolTip += "\n统计失败：" + ex.Message;
                }
            }
        }
    }

    private void ShowSearchTotal(long total) => ResultStatus.Text = $"共 {total:N0} 项 · 共 {(total+499)/500:N0} 页";

    private void QueueVisibleMetadata()
    {
        if(metadataQueued || closing || coordinator==null || externalSearch!=null) return;
        metadataQueued=true;
        Dispatcher.BeginInvoke(DispatcherPriority.Loaded,new Action(async () =>
        {
            try
            {
                if(closing || coordinator==null) return;
                var paths=Results.Items.OfType<FileEntry>().Where(f=>!f.MetadataKnown &&
                    Results.ItemContainerGenerator.ContainerFromItem(f) is DataGridRow { IsVisible:true }).Take(64).Select(f=>f.Path).ToArray();
                if(paths.Length>0) await coordinator.HydrateResultsAsync(paths);
            }
            catch(OperationCanceledException) { }
            catch(Exception ex) { if(!closing) ResultStatus.Text=$"元数据暂不可读：{ex.Message}"; }
            finally { metadataQueued=false; }
        }));
    }

    private void NextPageClick(object sender, RoutedEventArgs e)
    {
        if (next == null || closing) return;
        if (pages.Count > pageIndex + 1) pages.RemoveRange(pageIndex + 1, pages.Count - pageIndex - 1);
        pages.Add(next); pageIndex++; ScheduleSearch(false);
    }
    private void PreviousPageClick(object sender, RoutedEventArgs e)
    { if (pageIndex > 0 && !closing) { pageIndex--; ScheduleSearch(false); } }
    private void NameModeClick(object sender, RoutedEventArgs e) { includeContent = false; SetMode(); }
    private void ContentModeClick(object sender, RoutedEventArgs e) { includeContent = ContentModeItem.IsChecked; SetMode(); }
    private void SetMode() { NameModeItem.IsChecked = !includeContent; ContentModeItem.IsChecked = includeContent; ScheduleSearch(); }

    private async void ScopeMenuOpened(object sender, RoutedEventArgs e)
    {
        if (store == null || !ReferenceEquals(e.Source, ScopeMenu)) return;
        try
        {
            var snapshot = await Task.Run(() => (Roots: store.Roots(), Bookmarks: store.SearchBookmarks()));
            var roots = snapshot.Roots;
            ScopeMenu.Items.Clear();
            var all = new MenuItem { Header = "全部已索引范围", IsChecked = scopePath == null };
            all.Click += (_, _) => { scopePath = null; ScheduleSearch(); }; ScopeMenu.Items.Add(all);
            foreach (var root in roots.Where(r => r.Enabled))
            {
                var item = new MenuItem { Header = root.Path, IsChecked = scopePath == root.Path };
                item.Click += (_, _) => { scopePath = root.Path; ScheduleSearch(); }; ScopeMenu.Items.Add(item);
            }
            ScopeMenu.Items.Add(new Separator());
            foreach (var path in snapshot.Bookmarks)
            {
                var item = new MenuItem { Header = path, IsChecked = scopePath == path };
                item.Click += (_, _) => { scopePath = path; ScheduleSearch(); }; ScopeMenu.Items.Add(item);
            }
            var save = new MenuItem { Header = "保存为常用范围", IsEnabled = scopePath != null };
            save.Click += async (_, _) =>
            {
                var path = scopePath;
                if (path == null || coordinator == null) return;
                try { await coordinator.WriteContentAsync(s => { s.SaveSearchBookmark(path); return true; }); }
                catch (Exception ex) { Error("保存范围失败",ex); }
            };
            ScopeMenu.Items.Add(save);
            var clear = new MenuItem { Header = "清空常用范围", IsEnabled = snapshot.Bookmarks.Count > 0 };
            clear.Click += async (_, _) =>
            {
                if (coordinator == null) return;
                try { await coordinator.WriteContentAsync(s => { s.ClearSearchBookmarks(); return true; }); }
                catch (Exception ex) { Error("清除范围失败",ex); }
            };
            ScopeMenu.Items.Add(clear);
            ScopeMenu.Items.Add(new Separator());
            var folder = new MenuItem { Header = "选择已索引的子文件夹…" };
            folder.Click += (_, _) =>
            {
                var dialog = new OpenFolderDialog { Title = "限定本次搜索范围" };
                if (dialog.ShowDialog(this) == true) { scopePath = dialog.FolderName; ScheduleSearch(); }
            };
            ScopeMenu.Items.Add(folder);
        }
        catch (Exception ex) { Error("读取范围失败", ex); }
    }

    private void GeneralSettingsClick(object sender, RoutedEventArgs e) => OpenSettings(SettingsSection.General);
    private void IndexRulesSettingsClick(object sender, RoutedEventArgs e) => OpenSettings(SettingsSection.IndexRules);

    private IndexSettingsWindow? OpenSettings(SettingsSection section)
    {
        if (closing) return null;
        if (store == null || coordinator == null)
        {
            MessageBox.Show(this, $"{IndexMessage}\n已用 {ElapsedDuration(nameProgress.Elapsed(indexStatusClock.Elapsed))}", "索引进度");
            return null;
        }
        if (section == SettingsSection.IndexRules && NameRules == null)
        {
            MessageBox.Show(this, "当前无法读取 Everything 的索引规则。", "索引规则");
            return null;
        }
        if (!settingsWindows.TryGetValue(section, out var window))
        {
            window = new(this, store, coordinator, contentIndexer, section);
            settingsWindows.Add(section, window);
            window.Closed += (_, _) => settingsWindows.Remove(section);
            window.Show();
        }
        else
        {
            if (window.WindowState == WindowState.Minimized) window.WindowState = WindowState.Normal;
            window.Activate();
        }
        return window;
    }

    private void AboutClick(object sender, RoutedEventArgs e)
    {
        if (closing) return;
        if (aboutWindow != null)
        {
            if (aboutWindow.WindowState == WindowState.Minimized) aboutWindow.WindowState = WindowState.Normal;
            aboutWindow.Activate();
            return;
        }

        aboutWindow = new AboutWindow { Owner = this };
        aboutWindow.Closed += (_, _) => aboutWindow = null;
        aboutWindow.Show();
    }

    internal async Task SaveSettingsAsync(Func<Task> save)
    {
        await settingsSaveGate.WaitAsync();
        try { await save(); }
        finally { settingsSaveGate.Release(); }
    }

    internal async Task RefreshSettingsAsync(IndexSettingsWindow? source = null)
    {
        foreach (var window in settingsWindows.Values.ToArray())
            if (window != source) await window.RefreshExclusionsAsync();
    }

    private void ResultsSorting(object sender, DataGridSortingEventArgs e)
    {
        e.Handled = true;
        if (applyingResults) return;
        var requested = Enum.Parse<SearchSort>(e.Column.SortMemberPath);
        if (!explicitSort || requested != sort) { sort = requested; descending = false; explicitSort = true; }
        else if (!descending) descending = true;
        else { sort = SearchSort.Name; descending = false; explicitSort = false; }
        UpdateSortGlyph();
        ScheduleSearch();
    }
    private void UpdateSortGlyph()
    {
        foreach (var column in Results.Columns) column.SortDirection = explicitSort && column.SortMemberPath == sort.ToString() ? descending ? ListSortDirection.Descending : ListSortDirection.Ascending : null;
    }
    private void SetResults(IReadOnlyList<FileEntry>? files)
    {
        ClearResultDrag();
        applyingResults = true;
        try { Results.ItemsSource = files; UpdateSortGlyph(); }
        finally { applyingResults = false; }
    }
    private void RefreshClick(object sender, RoutedEventArgs e) => StartRefreshNames();
    public void CancelNames()
    {
        refreshRequested = false;
        if (coordinator == null) windowLifetime.Cancel(); else coordinator.CancelScan();
    }
    internal bool StatusBarShown => StatusBar.Visibility == Visibility.Visible;
    internal void SetStatusBarShown(bool visible)
    {
        if (StatusBarShown == visible) return;
        StatusBar.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
        SaveLayout();
    }
    private void ExitClick(object sender, RoutedEventArgs e) => RequestExit();
    public void RequestExit()
    {
        if (closing) return;
        exitRequested = true;
        Close();
    }
    public void RestoreWindow()
    {
        if (closing) return;
        Show(); if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
        Activate(); SearchBox.Focus();
    }

    private FileEntry? Selected => Results.SelectedItem as FileEntry;
    private void OpenClick(object sender, RoutedEventArgs e) => OpenSelected(false);
    private void RevealClick(object sender, RoutedEventArgs e) => OpenSelected(true);
    private void CopyClick(object sender, RoutedEventArgs e)
    {
        if (Selected is not { } file) return;
        try { CopyText(f => f.DisplayPath); ResultStatus.Text = "已复制完整路径"; }
        catch (Exception ex) { Error("复制失败", ex); }
    }
    private void OpenSelected(bool reveal)
    {
        if (closing || Selected is not { } file) return;
        OpenEntry(file,reveal);
    }
    internal void OpenEntry(FileEntry file,bool reveal)
    {
        if(closing)return;
        try
        {
            if (file.IsOffline || !VolumeCatalog.IsCurrent(file.Path,file.VolumeId)) throw new IOException($"请连接磁盘 {file.VolumeLabel} 后重新搜索。");
            if (!File.Exists(file.Path) && !Directory.Exists(file.Path)) throw new IOException("目标不存在或磁盘暂时离线。");
            if (reveal)
            {
                var start = new ProcessStartInfo(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "explorer.exe")) { UseShellExecute = false, CreateNoWindow = true };
                start.ArgumentList.Add("/select,"); start.ArgumentList.Add(file.Path);
                Process.Start(start)?.Dispose();
            }
            else Process.Start(new ProcessStartInfo(file.Path) { UseShellExecute = true })?.Dispose();
        }
        catch (Exception ex) { Error("无法打开目标", ex); }
    }
    private void ResultDoubleClick(object sender, MouseButtonEventArgs e)
    {
        var source=e.OriginalSource as DependencyObject;
        for(var current=source;current is System.Windows.Media.Visual && current!=Results;current=System.Windows.Media.VisualTreeHelper.GetParent(current))
            if(current is Button)return;
        if (ItemsControl.ContainerFromElement(Results, source) is DataGridRow) OpenSelected(false);
    }
    private void ResultRightClick(object sender, MouseButtonEventArgs e)
    {
        if(FindColumnHeader(e.OriginalSource as DependencyObject)!=null)return;
        var row = ItemsControl.ContainerFromElement(Results, e.OriginalSource as DependencyObject) as DataGridRow;
        if (row == null) Results.UnselectAll();
        else if (!row.IsSelected) Results.SelectedItem = row.Item;
        Results.Focus();
    }
    private void ResultKeyDown(object sender, KeyEventArgs e)
    {
        if (sender == SearchBox && e.Key == Key.Enter) { ScheduleSearch(); e.Handled = true; }
        else if (e.Key == Key.Enter && Selected != null) { OpenSelected((Keyboard.Modifiers & ModifierKeys.Control) != 0); e.Handled = true; }
        else if (sender == Results && e.Key == Key.C && Keyboard.Modifiers == ModifierKeys.Control) { CopyFiles(); e.Handled = true; }
        else if (sender == Results && e.Key == Key.A && Keyboard.Modifiers == ModifierKeys.Control) { Results.SelectAll(); e.Handled = true; }
        else if (e.Key == Key.C && Keyboard.Modifiers == (ModifierKeys.Control | ModifierKeys.Shift)) { CopyClick(sender, e); e.Handled = true; }
        else if (sender == SearchBox && e.Key == Key.Down && Results.Items.Count > 0) { Results.Focus(); e.Handled = true; }
    }
    private void WindowKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape && SearchBox.IsEnabled) { ClearSearch(); e.Handled = true; }
        else if (Keyboard.Modifiers == ModifierKeys.Control && e.Key == Key.PageDown) { NextPageClick(sender, e); e.Handled = true; }
        else if (Keyboard.Modifiers == ModifierKeys.Control && e.Key == Key.PageUp) { PreviousPageClick(sender, e); e.Handled = true; }
        else if (Keyboard.Modifiers == ModifierKeys.Control && e.Key == Key.F) { SearchBox.Focus(); SearchBox.SelectAll(); e.Handled = true; }
        else if (Keyboard.Modifiers == ModifierKeys.Control && e.Key == Key.Add) { AutoSizeColumns(); e.Handled = true; }
    }
    private void Error(string title, Exception ex) => MessageBox.Show(this, ex.Message, title, MessageBoxButton.OK, MessageBoxImage.Warning);
    private void WindowClosing(object? sender, CancelEventArgs e)
    {
        if (mayClose) return;
        e.Cancel = true;
        if (closing) return;
        SaveLayout();
        if (!exitRequested && closeToTray && tray != null) { Hide(); return; }
        foreach (var window in settingsWindows.Values.ToArray())
        {
            window.Close();
            if (!settingsWindows.ContainsKey(window.Section)) continue;
            exitRequested = false;
            return;
        }

        closing = true;
        Title = "File Search · 正在退出";
        IndexStatus.Text = "正在停止索引并保存已提交进度…";
        _ = Dispatcher.InvokeAsync(ShutdownAsync);
    }

    private async Task ShutdownAsync()
    {
        try
        {
            windowLifetime.Cancel();
            refreshTimer.Stop();
            everythingReadyTimer.Stop();
            indexStatusTimer.Stop();
            searchCancellation?.Cancel();
            contentIndexer?.RequestStop();
            coordinator?.RequestStop();
            var stops = new List<Task> { searchDrain };
            if (Application.Current is App app)
            {
                stops.Add(app.StopActivationAsync());
                stops.Add(SystemFileIcon.StopAsync().WaitAsync(TimeSpan.FromSeconds(2)));
            }
            if (contentIndexer != null) stops.Add(contentIndexer.DisposeAsync().AsTask());
            if (coordinator != null) stops.Add(coordinator.DisposeAsync().AsTask());
            if (startupTask != null) stops.Add(startupTask);
            if (refreshingEverything != null) stops.Add(refreshingEverything);
            await Task.WhenAll(stops);
        }
        catch (Exception ex) { Trace.WriteLine($"Shutdown workers: {ex}"); }
        finally
        {
            try { DisposeTray(); }
            catch (Exception ex) { Trace.WriteLine($"Shutdown tray: {ex}"); }
            try { everything?.Dispose(); }
            catch (Exception ex) { Trace.WriteLine($"Shutdown Everything SDK: {ex}"); }
            searchCancellation?.Dispose();
            windowLifetime.Dispose();
            mayClose = true;
            Application.Current.Shutdown();
        }
    }
}
