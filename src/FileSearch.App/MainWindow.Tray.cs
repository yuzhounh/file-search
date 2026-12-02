using System.Windows;
using System.ComponentModel;
using System.IO;
using FileSearch.Core;
using Forms = System.Windows.Forms;
using Drawing = System.Drawing;

namespace FileSearch.App;

public partial class MainWindow
{
    private Forms.NotifyIcon? tray;
    private TrayPopup? trayMenu;
    private Drawing.Icon? trayImage;
    public bool CloseToTray => closeToTray;
    private void InitializeTray()
    {
        trayImage = LoadTrayIcon();
        trayMenu = new TrayPopup();
        trayMenu.Items.Add("显示窗口", null, (_, _) => QueueTrayAction(RestoreWindow));
        trayMenu.Items.Add(new Forms.ToolStripSeparator());
        var names = trayMenu.Items.Add("暂停名称索引", null, (_, _) => QueueTrayAction(() => _ = ToggleNamesAsync()));
        names.Visible=store?.BodyOnly!=true;
        var body = trayMenu.Items.Add("暂停正文索引", null, (_, _) => QueueTrayAction(() => _ = ToggleContentAsync()));
        trayMenu.Items.Add(new Forms.ToolStripSeparator());
        trayMenu.Items.Add("设置…", null, (_, _) => QueueTrayAction(() => { RestoreWindow(); OpenSettings(SettingsSection.General); }));
        trayMenu.Items.Add("退出", null, (_, _) => QueueTrayAction(RequestExit));
        trayMenu.Opening += (_, _) => { names.Text = coordinator?.Paused == true ? "继续名称索引" : "暂停名称索引"; body.Text = contentIndexer?.Paused == true ? "继续正文索引" : "暂停正文索引"; };
        tray = new Forms.NotifyIcon { Icon = trayImage, Text = "File Search", Visible = true };
        tray.MouseUp += (_, e) => { if (e.Button == Forms.MouseButtons.Left) QueueTrayAction(RestoreWindow); else if (e.Button == Forms.MouseButtons.Right) trayMenu?.Show(); };
    }
    private void QueueTrayAction(Action action)
    {
        if (!closing) Dispatcher.BeginInvoke(new Action(() => { if (!closing) action(); }));
    }
    private static Drawing.Icon LoadTrayIcon()
    {
        try
        {
            var resource = Application.GetResourceStream(new Uri("pack://application:,,,/Assets/FileSearch.ico"));
            if (resource != null)
            {
                using var stream = resource.Stream;
                using var icon = new Drawing.Icon(stream, Forms.SystemInformation.SmallIconSize);
                return (Drawing.Icon)icon.Clone();
            }
        }
        catch (Exception ex) when (ex is IOException or ArgumentException or InvalidOperationException or Win32Exception) { }
        try { return Drawing.Icon.ExtractAssociatedIcon(Environment.ProcessPath!) ?? (Drawing.Icon)Drawing.SystemIcons.Application.Clone(); }
        catch (Exception ex) when (ex is IOException or ArgumentException or Win32Exception)
        { return (Drawing.Icon)Drawing.SystemIcons.Application.Clone(); }
    }

    private sealed class TrayPopup : RoundedTrayMenu { }

    private async Task ToggleNamesAsync()
    {
        try { if (coordinator != null) { await coordinator.PauseAsync(!coordinator.Paused); IndexStateChanged?.Invoke(); } }
        catch (Exception ex) { if (!closing) Error("名称索引设置失败", ex); }
    }
    private async Task ToggleContentAsync()
    {
        try { if (contentIndexer != null) { await contentIndexer.PauseAsync(!contentIndexer.Paused); IndexStateChanged?.Invoke(); } }
        catch (Exception ex) { if (!closing) Error("正文索引设置失败", ex); }
    }
    public async Task SetCloseToTrayAsync(bool value)
    {
        if (coordinator == null) return;
        await coordinator.WriteContentAsync(s => { s.SetCloseToTray(value); return true; }); closeToTray = value;
    }
    private void DisposeTray()
    {
        if (tray != null) { tray.Visible = false; tray.Dispose(); tray = null; }
        trayMenu?.Dispose(); trayMenu = null; trayImage?.Dispose(); trayImage = null;
    }
}
