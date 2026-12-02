using System.Windows;
using System.Windows.Controls;
using FileSearch.Core;

namespace FileSearch.App;

public partial class MainWindow
{
    private ExclusionDirectory? undoExclusion;
    private string? undoRuleId;
    private bool exclusionBusy;
    private int exclusionMenuVersion;

    private async void ResultMenuOpened(object sender, RoutedEventArgs e)
    {
        if (sender is not ContextMenu menu || e.Source != menu) return;
        var item = menu.Items.OfType<MenuItem>().First(m => Equals(m.Tag, "ExcludeDirectories"));
        var limit = menu.Items.OfType<MenuItem>().First(i => Equals(i.Tag, "DirectoryDepth"));
        limit.Visibility = Results.SelectedItems.Count == 1 ? Visibility.Visible : Visibility.Collapsed;
        limit.IsEnabled = !closing && !exclusionBusy && NameRules != null && Selected is { IsOffline: false };
        var version = ++exclusionMenuVersion;
        item.Items.Clear();
        item.Visibility = Results.SelectedItems.Count == 1 ? Visibility.Visible : Visibility.Collapsed;
        item.IsEnabled = !closing && !exclusionBusy && coordinator != null && store != null;
        if (item.Visibility != Visibility.Visible || !item.IsEnabled || Selected is not { } file) return;
        try
        {
            var directories = await Task.Run(() => store!.ExclusionDirectories(file));
            if (closing || version != exclusionMenuVersion || !menu.IsOpen || Results.SelectedItems.Count != 1 || Selected != file) return;
            PopulateExclusionMenu(item, directories);
        }
        catch (Exception ex)
        {
            if (version == exclusionMenuVersion) item.Items.Add(new MenuItem { Header = "请刷新结果后重试", IsEnabled = false, ToolTip = ex.Message });
        }
    }

    private void PopulateExclusionMenu(MenuItem menu, IReadOnlyList<ExclusionDirectory> directories)
    {
        double Measure(string text) => new System.Windows.Media.FormattedText(text,
            System.Globalization.CultureInfo.CurrentUICulture, FlowDirection.LeftToRight,
            new System.Windows.Media.Typeface(menu.FontFamily, menu.FontStyle, menu.FontWeight, menu.FontStretch),
            menu.FontSize, System.Windows.Media.Brushes.Black, System.Windows.Media.VisualTreeHelper.GetDpi(menu).PixelsPerDip).WidthIncludingTrailingWhitespace;
        var longestPath = directories.Select(d => Measure(d.DisplayPath + (d.Description.Contains("已排除") ? "  （已排除）" : ""))).DefaultIfEmpty(0).Max();
        var pathWidth = Math.Max(100, Math.Min(Math.Ceiling(longestPath) + 2, SystemParameters.WorkArea.Width - 220));
        var seenAncestors = false;
        foreach (var directory in directories)
        {
            var category = directory.Description.Split('，')[0];
            var firstAncestor = category == "上级目录" && !seenAncestors;
            if (menu.Items.Count > 0 && (category == "整个磁盘" || firstAncestor)) menu.Items.Add(new Separator());
            var categoryText = category == "上级目录" && seenAncestors ? "" : category;
            if (category == "上级目录") seenAncestors = true;
            var path = directory.DisplayPath;
            var suffix = directory.Description.Contains("已排除") ? "  （已排除）" : "";
            var label = new Grid { Width = pathWidth + 92 };
            label.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(92) });
            label.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            label.Children.Add(new TextBlock { Text = categoryText, Opacity = 0.72, VerticalAlignment = VerticalAlignment.Center });
            var pathLabel = new TextBlock { Text = path + suffix, TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center };
            Grid.SetColumn(pathLabel, 1);
            label.Children.Add(pathLabel);
            var item = new MenuItem { Header = label, ToolTip = directory.DisplayPath, IsEnabled = !directory.Description.Contains("已排除"), Tag = directory };
            item.Click += async (_, _) => await ExcludeDirectoryAsync(directory);
            menu.Items.Add(item);
        }
        menu.Items.Add(new Separator());
        var manage = new MenuItem { Header = "管理排除目录…" };
        manage.Click += (_, _) => OpenSettings(SettingsSection.IndexRules);
        menu.Items.Add(manage);
    }

    private void DirectoryDepthClick(object sender, RoutedEventArgs e)
    {
        if (Selected is not { IsOffline: false } entry || Results.SelectedItems.Count != 1) return;
        var path = entry.IsDirectory ? entry.DisplayPath : System.IO.Path.GetDirectoryName(entry.DisplayPath);
        if (string.IsNullOrEmpty(path)) return;
        OpenSettings(SettingsSection.IndexRules)?.PrepareDirectoryLimit(path);
    }

    private async Task ExcludeDirectoryAsync(ExclusionDirectory directory)
    {
        if (closing || exclusionBusy || coordinator == null) return;
        if (directory.Broad && MessageBox.Show(this,
            $"排除以下目录及其全部子目录？\n\n{directory.DisplayPath}\n\nFile Search 将不再显示这些结果，并停止相关正文索引。原始文件保留。",
            "排除目录", MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) != MessageBoxResult.Yes) return;
        await ChangeDirectoryExclusionAsync(directory, false);
    }

    private async Task ChangeDirectoryExclusionAsync(ExclusionDirectory directory, bool undo)
    {
        if (closing || exclusionBusy || coordinator == null) return;
        exclusionBusy = true;
        UndoExclusionButton.IsEnabled = false;
        try
        {
            var changed = false;
            if (NameRules != null)
            {
                var snapshot = await Task.Run(NameRules.Read);
                var path = store!.ResolveExclusionDirectory(directory);
                var rule = undo ? null : NameIndexRule.Create(false, path, "", false);
                var rules = rule == null ? snapshot.Rules.Where(r => r.Id != undoRuleId).ToArray() : snapshot.Rules.Append(rule).ToArray();
                if (rules.Length == snapshot.Rules.Length)
                    throw new InvalidOperationException("这条排除已被修改或移除，请重新查看索引规则。");
                await NameRules.SaveAsync(snapshot, rules, updateCatalog: action => coordinator.UpdateCatalogAsync(action));
                undoRuleId = rule?.Id;
                changed = true;
            }
            else
            {
                await coordinator.UpdateCatalogAsync(s =>
                {
                    if (undo) { s.RemoveDirectoryExclusion(directory); changed = true; }
                    else changed = s.AddDirectoryExclusion(directory);
                });
            }
            contentIndexer?.CancelCurrent();
            if (closing) return;
            if (changed)
            {
                undoExclusion = undo ? null : directory;
                ExclusionNotice.Text = undo ? "已撤销排除：" + directory.DisplayPath : "已排除：" + directory.DisplayPath + " 及其子目录";
                ExclusionNotice.ToolTip = ExclusionNotice.Text;
                ExclusionNoticeBar.Visibility = Visibility.Visible;
                UndoExclusionButton.Visibility = undo ? Visibility.Collapsed : Visibility.Visible;
            }
            ScheduleSearch(true, false);
            await RefreshSettingsAsync();
            // Resume only explicitly enabled body scopes. Everything manages its own name-index rebuild.
            RefreshBody();
        }
        catch (Exception ex) { if (!closing) Error(undo ? "撤销排除失败" : "排除目录失败", ex); }
        finally { exclusionBusy = false; UndoExclusionButton.IsEnabled = true; }
    }

    private async void UndoExclusionClick(object sender, RoutedEventArgs e)
    {
        if (undoExclusion is { } directory) await ChangeDirectoryExclusionAsync(directory, true);
    }

    private void DismissExclusionNotice(object sender, RoutedEventArgs e) => ExclusionNoticeBar.Visibility = Visibility.Collapsed;
}
