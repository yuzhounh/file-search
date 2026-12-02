using System.Collections.Specialized;
using System.IO;
using System.Windows;
using System.Windows.Input;
using FileSearch.Core;

namespace FileSearch.App;

public partial class MainWindow
{
    private void BindFileCommands()
    {
        void Bind(RoutedUICommand command, Action action, bool selection = true) => CommandBindings.Add(new CommandBinding(command,
            (_, e) => { try { action(); } catch (Exception ex) { Error("操作失败", ex); } e.Handled = true; },
            (_, e) => { e.CanExecute = !closing && (selection ? Selected != null : Results.Items.Count > 0); e.Handled = true; }));
        Bind(FileCommands.Open, () => OpenSelected(false));
        Bind(FileCommands.Reveal, () => OpenSelected(true));
        Bind(FileCommands.CopyFiles, CopyFiles);
        Bind(FileCommands.CopyPath, () => CopyText(f => f.DisplayPath));
        Bind(FileCommands.CopyName, () => CopyText(f => f.Name));
        Bind(FileCommands.CopyDirectory, () => CopyText(f => f.Directory));
        Bind(FileCommands.SelectAll, () => { if (SearchBox.IsKeyboardFocusWithin) SearchBox.SelectAll(); else Results.SelectAll(); }, false);
        Bind(FileCommands.Invert, () =>
        {
            var before = Results.SelectedItems.Cast<FileEntry>().ToHashSet();
            Results.UnselectAll(); foreach (FileEntry file in Results.Items) if (!before.Contains(file)) Results.SelectedItems.Add(file);
        }, false);
        // Context menus live in a separate visual tree; explicitly route to this window.
        foreach (var item in Results.ContextMenu.Items.OfType<System.Windows.Controls.MenuItem>()) item.CommandTarget = this;
    }
    private void CopyText(Func<FileEntry, string> getText)
    {
        var text = Results.SelectedItems.OfType<FileEntry>().Select(getText).Distinct(StringComparer.OrdinalIgnoreCase);
        Clipboard.SetText(string.Join(Environment.NewLine, text));
    }
    private void CopyFiles()
    {
        try
        {
            var files = new StringCollection();
            foreach (var file in Results.SelectedItems.OfType<FileEntry>())
            {
                if (file.IsOffline || !VolumeCatalog.IsCurrent(file.Path,file.VolumeId)) throw new IOException($"请连接磁盘 {file.VolumeLabel} 后重新搜索。");
                if (File.Exists(file.Path) || Directory.Exists(file.Path)) files.Add(file.Path);
            }
            if (files.Count == 0) return;
            var data = new DataObject(); data.SetFileDropList(files);
            data.SetData("Preferred DropEffect", new MemoryStream(BitConverter.GetBytes(1)));
            Clipboard.SetDataObject(data, true);
        }
        catch (Exception ex) { Error("复制失败", ex); }
    }
}
