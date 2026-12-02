using System.Collections;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;

namespace FileSearch.App;

internal static class SettingsListActions
{
    internal static void Attach(Selector list, Func<object, string> path, Action remove,
        string removeLabel = "移除选中目录", Action? edit = null, Action<bool>? enable = null)
    {
        IList Selected() => list is DataGrid grid ? grid.SelectedItems : ((ListBox)list).SelectedItems;
        void SelectAll() { if (list is DataGrid grid) grid.SelectAll(); else ((ListBox)list).SelectAll(); }
        void Guard(Action action)
        {
            try { action(); }
            catch (Exception ex) { MessageBox.Show(Window.GetWindow(list), ex.Message, "列表操作", MessageBoxButton.OK, MessageBoxImage.Warning); }
        }
        var menu = new ContextMenu();
        MenuItem Add(string label, Action action)
        {
            var item = new MenuItem { Header = label };
            item.Click += (_, _) => Guard(action); menu.Items.Add(item); return item;
        }
        MenuItem? editItem = edit == null ? null : Add("编辑规则…", edit);
        MenuItem? enableItem = enable == null ? null : Add("启用正文索引", () => enable(true));
        MenuItem? disableItem = enable == null ? null : Add("停用正文索引", () => enable(false));
        var copy = Add("复制完整路径", () => Clipboard.SetText(string.Join(Environment.NewLine, Selected().Cast<object>().Select(path))));
        var open = Add("打开所在位置", () =>
        {
            var selectedPath = path(Selected()[0]!);
            if (!Directory.Exists(selectedPath) && !File.Exists(selectedPath)) throw new IOException("该位置当前不可访问。");
            var info = new ProcessStartInfo("explorer.exe") { UseShellExecute = false };
            if (File.Exists(selectedPath)) info.Arguments = "/select,\"" + selectedPath + "\"";
            else info.ArgumentList.Add(selectedPath);
            Process.Start(info);
        });
        menu.Items.Add(new Separator());
        var delete = Add(removeLabel, remove);
        Add("全选", SelectAll);
        menu.Opened += (_, _) =>
        {
            var count = Selected().Count;
            copy.IsEnabled = delete.IsEnabled = count > 0;
            open.IsEnabled = count == 1;
            if (editItem != null) editItem.IsEnabled = count == 1;
            if (enableItem != null) enableItem.IsEnabled = count > 0;
            if (disableItem != null) disableItem.IsEnabled = count > 0;
        };
        list.ContextMenu = menu;
        list.PreviewMouseRightButtonDown += (_, e) =>
        {
            var container = ItemsControl.ContainerFromElement(list, e.OriginalSource as DependencyObject);
            if (container is DataGridRow row && !row.IsSelected) { list.SelectedItem = row.Item; row.Focus(); }
            else if (container is ListBoxItem item && !item.IsSelected) { list.SelectedItem = item.DataContext; item.Focus(); }
            else if (container == null) e.Handled = true;
        };
        list.PreviewKeyDown += (_, e) =>
        {
            // Leave editing keys and Ctrl+A in text fields to the text editor.
            if (e.OriginalSource is TextBoxBase) return;
            if (e.Key == Key.A && Keyboard.Modifiers == ModifierKeys.Control) { SelectAll(); e.Handled = true; }
            else if (e.Key == Key.Delete && Keyboard.Modifiers == ModifierKeys.None)
            { if (Selected().Count > 0) Guard(remove); e.Handled = true; }
        };
    }
}
