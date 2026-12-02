using System.Diagnostics;
using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using FileSearch.Core;

namespace FileSearch.App;

public partial class IndexSettingsWindow
{
    private readonly Dictionary<string, DataGridLength> initialWidths = [];
    private Dictionary<string, double> savedWidths = [];
    private string RuleWidthsPath => Path.Combine(store.DataDirectory, "Rule Column Widths.json");

    private void InitializeRuleColumnWidths()
    {
        try
        {
            if (File.Exists(RuleWidthsPath))
                savedWidths = JsonSerializer.Deserialize<Dictionary<string, double>>(File.ReadAllText(RuleWidthsPath)) ?? [];
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        { Trace.WriteLine($"Read rule column widths: {ex.Message}"); }

        foreach (var column in IndexRuleGrid.Columns)
        {
            var key = column.SortMemberPath;
            if (savedWidths.TryGetValue(key, out var width) && double.IsFinite(width) && width > 0)
                column.Width = new DataGridLength(Math.Clamp(width, column.MinWidth, column.MaxWidth));
            initialWidths[key] = column.Width;
        }
        IndexRuleGrid.AddHandler(Thumb.DragCompletedEvent, new DragCompletedEventHandler((_, e) =>
        {
            if (e.OriginalSource is DependencyObject source && MainWindow.FindColumnHeader(source) != null)
                SaveRuleColumnWidths(afterDrag: true);
        }), true);
        Closed += (_, _) => SaveRuleColumnWidths(afterDrag: false);
    }

    private void SaveRuleColumnWidths(bool afterDrag)
    {
        var widths = new Dictionary<string, double>(savedWidths);
        var changed = false;
        foreach (var column in IndexRuleGrid.Columns)
        {
            var key = column.SortMemberPath;
            var length = column.Width;
            var initial = initialWidths[key];
            if (!afterDrag && length.UnitType == initial.UnitType && length.Value == initial.Value) continue;
            var width = length.IsAbsolute ? length.Value : column.ActualWidth;
            if (!double.IsFinite(width) || width <= 0) continue;
            if (widths.TryGetValue(key, out var previous) && previous == width) continue;
            widths[key] = width;
            changed = true;
        }
        if (!changed) return;
        try
        {
            EverythingRuleFile.WriteAtomic(RuleWidthsPath, JsonSerializer.Serialize(widths));
            savedWidths = widths;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        { Trace.WriteLine($"Save rule column widths: {ex.Message}"); }
    }
}
