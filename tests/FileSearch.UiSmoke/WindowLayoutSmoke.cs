using System.ComponentModel;
using System.IO;
using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Interop;
using FileSearch.App;
using Forms = System.Windows.Forms;

internal static class WindowLayoutSmoke
{
    private const BindingFlags Instance = BindingFlags.Instance | BindingFlags.NonPublic;

    public static int Run()
    {
        var app = new App();
        app.InitializeComponent();
        try
        {
            var project = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../../../"));
            var directory = Path.Combine(project, "tmp", "layout-smoke", Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(directory);

            var first = Open(directory);
            var columns = ((DataGrid)first.FindName("Results")).Columns;
            var sizeColumn = columns.OfType<DataGridTextColumn>().Single(column => column.SortMemberPath == "Size");
            var sizeCell = new TextBlock { Style = sizeColumn.ElementStyle };
            var sizeHeader = new DataGridColumnHeader { Style = sizeColumn.HeaderStyle };
            Check(sizeCell.TextAlignment == TextAlignment.Right && sizeHeader.HorizontalContentAlignment == HorizontalAlignment.Right,
                "size values and column header are right-aligned");
            var workArea = SystemParameters.WorkArea;
            first.Left = workArea.Left + 80;
            first.Top = workArea.Top + 90;
            first.Width = 820;
            first.Height = 470;
            _ = new WindowInteropHelper(first).EnsureHandle();
            var normalBounds = first.RestoreBounds;
            Check(!normalBounds.IsEmpty, "native window has restorable bounds");
            columns[1].DisplayIndex = 0;
            columns[1].Width = new DataGridLength(280);
            columns[2].Visibility = Visibility.Collapsed;
            columns[3].Width = DataGridLength.Auto;
            columns[5].Visibility = Visibility.Visible;
            typeof(MainWindow).GetMethod("SetStatusBarShown", Instance)!.Invoke(first, [false]);
            first.WindowState = WindowState.Maximized;
            first.RequestExit();

            var restored = Open(directory);
            var restoredColumns = ((DataGrid)restored.FindName("Results")).Columns;
            Check(((Border)restored.FindName("StatusBar")).Visibility == Visibility.Collapsed, "status bar preference survives a fresh window");
            Check(restored.WindowState == WindowState.Maximized, "maximized state survives reopening");
            Check(restored.Left == normalBounds.Left && restored.Top == normalBounds.Top &&
                restored.Width == normalBounds.Width && restored.Height == normalBounds.Height,
                "normal window size and position survive closing while maximized");
            Check(restoredColumns[1].DisplayIndex == 0 && restoredColumns[1].Width == new DataGridLength(280) &&
                restoredColumns[2].Visibility == Visibility.Collapsed && restoredColumns[3].Width.IsAuto &&
                restoredColumns[5].Visibility == Visibility.Visible, "column order, width modes and visibility survive reopening");

            var path = Path.Combine(directory, "Main Window Layout.json");
            File.WriteAllText(path, """{"Window":{"Left":100000,"Top":100000,"Width":820,"Height":470}}""");
            var legacy = Open(directory);
            Check(legacy.WindowStartupLocation == WindowStartupLocation.CenterScreen, "off-screen window recenters");
            Check(((Border)legacy.FindName("StatusBar")).Visibility == Visibility.Visible, "legacy layout without a status preference defaults to visible");
            File.WriteAllText(path, "{");
            Check(Open(directory).Width == 1080, "invalid layout falls back to defaults");
            CheckTrayPadding();
            return 0;
        }
        catch (Exception ex) { Console.Error.WriteLine(ex); return 1; }
        finally { app.Shutdown(); }
    }

    private static MainWindow Open(string directory)
    {
        var window = new MainWindow();
        typeof(MainWindow).GetMethod("InitializeLayout", Instance)!.Invoke(window, [directory]);
        return window;
    }

    private static void CheckTrayPadding()
    {
        var popupType = typeof(MainWindow).GetNestedType("TrayPopup", BindingFlags.NonPublic)!;
        using var menu = (IDisposable)Activator.CreateInstance(popupType)!;
        var items = (Forms.ToolStripItemCollection)popupType.GetProperty("Items")!.GetValue(menu)!;
        items.Add("显示窗口");
        items.Add(new Forms.ToolStripSeparator());
        items.Add("暂停名称索引").Available = false;
        items.Add("暂停正文索引");
        items.Add(new Forms.ToolStripSeparator());
        items.Add("设置…");
        items.Add("退出");
        var popup = (System.Windows.Controls.ContextMenu)popupType.GetMethod("CreatePopup", Instance)!.Invoke(menu, null)!;
        popup.ApplyTemplate();
        popup.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        popup.Arrange(new Rect(popup.DesiredSize));
        popup.UpdateLayout();
        var surface = (System.Windows.Controls.Border)popup.Template.FindName("Surface", popup);
        Check(surface.CornerRadius == new CornerRadius(12), "tray surface uses 12 DIP corners");
        Check(surface.Padding.Top == 8 && surface.Padding.Bottom == 8, "tray menu retains balanced 8 DIP padding");
        Check(popup.Items.Count == 6, "hidden tray commands do not reserve a row");
        var first = (System.Windows.Controls.MenuItem)popup.Items[0];
        first.ApplyTemplate();
        var row = (System.Windows.Controls.Border)first.Template.FindName("Row", first);
        Check(row.CornerRadius == new CornerRadius(6), "tray highlight uses 6 DIP corners");
    }

    private static void Check(bool condition, string description)
    {
        if (!condition) throw new InvalidOperationException(description);
        Console.WriteLine("PASS: " + description);
    }
}
