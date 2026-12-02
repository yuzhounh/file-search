using System.Diagnostics;
using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using FileSearch.Core;
using Forms = System.Windows.Forms;

namespace FileSearch.App;

public partial class MainWindow
{
    private sealed record Layout(WindowPlacement? Window, Dictionary<string, ColumnPlacement>? Columns, bool? ShowStatusBar = null);
    private sealed record WindowPlacement(double Left, double Top, double Width, double Height, bool Maximized);
    private sealed record ColumnPlacement(int Order, bool Visible, double Width, DataGridLengthUnitType WidthUnit);

    private string? layoutPath;
    private WindowState lastVisibleState;

    internal void InitializeLayout(string dataDirectory)
    {
        layoutPath = Path.Combine(dataDirectory, "Main Window Layout.json");
        Results.AddHandler(Thumb.DragCompletedEvent, new DragCompletedEventHandler((_, e) =>
        {
            if (e.OriginalSource is DependencyObject source && FindColumnHeader(source) != null) SaveLayout();
        }), true);
        StateChanged += (_, _) =>
        {
            if (WindowState != WindowState.Minimized) lastVisibleState = WindowState;
        };

        if (!File.Exists(layoutPath)) return;
        try
        {
            var layout = JsonSerializer.Deserialize<Layout>(File.ReadAllText(layoutPath));
            if (layout?.Window is { } window) RestoreWindowPlacement(window);
            if (layout?.Columns is { } columns) RestoreColumnPlacement(columns);
            if (layout?.ShowStatusBar == false) StatusBar.Visibility = Visibility.Collapsed;
            lastVisibleState = WindowState;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        { Trace.WriteLine($"Restore layout: {ex.Message}"); }
    }

    private void RestoreWindowPlacement(WindowPlacement window)
    {
        if (!double.IsFinite(window.Left) || !double.IsFinite(window.Top) ||
            !double.IsFinite(window.Width) || !double.IsFinite(window.Height) || window.Width <= 0 || window.Height <= 0)
            return;

        var dpi = VisualTreeHelper.GetDpi(this);
        var titleBar = new Rect(window.Left, window.Top, Math.Max(MinWidth, window.Width), 32);
        var onScreen = Forms.Screen.AllScreens.Any(screen =>
        {
            var area = screen.WorkingArea;
            var bounds = new Rect(area.Left / dpi.DpiScaleX, area.Top / dpi.DpiScaleY,
                area.Width / dpi.DpiScaleX, area.Height / dpi.DpiScaleY);
            var visible = Rect.Intersect(bounds, titleBar);
            return visible.Width >= 80 && visible.Height >= 24;
        });

        Width = Math.Max(MinWidth, onScreen ? window.Width : Math.Min(window.Width, SystemParameters.WorkArea.Width));
        Height = Math.Max(MinHeight, onScreen ? window.Height : Math.Min(window.Height, SystemParameters.WorkArea.Height));
        WindowStartupLocation = onScreen ? WindowStartupLocation.Manual : WindowStartupLocation.CenterScreen;
        if (onScreen) { Left = window.Left; Top = window.Top; }
        WindowState = window.Maximized ? WindowState.Maximized : WindowState.Normal;
    }

    private void RestoreColumnPlacement(Dictionary<string, ColumnPlacement> saved)
    {
        var columns = Results.Columns.Select(column => (Column: column, Placement: saved.GetValueOrDefault(column.SortMemberPath)))
            .OrderBy(pair => pair.Placement?.Order ?? pair.Column.DisplayIndex).ToArray();
        for (var index = 0; index < columns.Length; index++)
        {
            var (column, placement) = columns[index];
            column.DisplayIndex = index;
            if (placement == null) continue;
            SetColumnVisible(column, placement.Visible);
            if (double.IsFinite(placement.Width) && placement.Width >= 0 && Enum.IsDefined(placement.WidthUnit))
                column.Width = new DataGridLength(placement.Width, placement.WidthUnit);
        }
    }

    private void SaveLayout()
    {
        if (layoutPath == null) return;
        var bounds = RestoreBounds;
        var state = WindowState == WindowState.Minimized ? lastVisibleState : WindowState;
        var window = bounds.IsEmpty ? null : new WindowPlacement(bounds.Left, bounds.Top, bounds.Width, bounds.Height,
            state == WindowState.Maximized);
        var columns = Results.Columns.ToDictionary(column => column.SortMemberPath, column =>
            new ColumnPlacement(column.DisplayIndex, column.Visibility == Visibility.Visible, column.Width.Value, column.Width.UnitType));
        try { EverythingRuleFile.WriteAtomic(layoutPath, JsonSerializer.Serialize(new Layout(window, columns, StatusBarShown))); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        { Trace.WriteLine($"Save layout: {ex.Message}"); }
    }
}
