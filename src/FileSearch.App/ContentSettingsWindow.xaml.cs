using System.Windows;
using FileSearch.Contracts;
using FileSearch.Core;

namespace FileSearch.App;

public partial class ContentSettingsWindow : Window
{
    private sealed record EncodingChoice(string Id, string Label);
    public sealed class TypeChoice(string extension, bool selected)
    {
        public string Extension { get; } = extension;
        public bool Selected { get; set; } = selected;
    }
    private readonly TypeChoice[] types;
    public bool ContentEnabled { get; private set; }
    public string EncodingName { get; private set; } = "auto";
    public string TextExtensions { get; private set; } = ContentPolicy.DefaultTextExtensions;
    public bool Rebuild { get; private set; }

    public ContentSettingsWindow(SearchRoot root)
    {
        InitializeComponent();
        MaxHeight=Math.Max(360,SystemParameters.WorkArea.Height-32);
        Height=Math.Min(600,MaxHeight);
        RootPath.Text = root.Path;
        EnabledBox.IsChecked = root.ContentEnabled;
        var encodings = new EncodingChoice[] { new("auto", "自动（BOM → UTF-8 → GB18030）"), new("utf-8", "UTF-8"), new("gb18030", "GB18030／GBK"), new("utf-16", "UTF-16 LE"), new("utf-16BE", "UTF-16 BE") };
        EncodingBox.ItemsSource = encodings;
        EncodingBox.SelectedItem = encodings.First(x => x.Id == root.TextEncoding);
        var enabled = root.TextExtensions.Split(' ', StringSplitOptions.RemoveEmptyEntries).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var builtIn = ContentPolicy.AvailableExtensions.Split(' ').Distinct().ToArray();
        types = builtIn.Select(x => new TypeChoice(x, enabled.Contains(x))).ToArray();
        TypeList.ItemsSource = types;
        FilterStatusText.Text = string.Join("；", new[] { ".doc", ".xls", ".ppt", ".rtf", ".odt", ".ods", ".odp", ".eml", ".msg" }
            .Select(x => { var info = WindowsFilterCatalog.Describe(x); return $"{x}：{info.Message}"; }));
        ExtensionsBox.Text = string.Join(' ', enabled.Except(builtIn, StringComparer.OrdinalIgnoreCase));
        SummaryText.Text = root.ContentEnabled ? root.ContentSummary : "此范围尚未开启正文索引";
    }
    public void ConfigureAdvanced(string rawPattern,bool canRebuild)
    {
        Title="高级设置";EnabledBox.Visibility=Visibility.Collapsed;RebuildButton.IsEnabled=canRebuild;
        OriginalPattern.Text=rawPattern;OriginalPatternPanel.Visibility=rawPattern.Length>0?Visibility.Visible:Visibility.Collapsed;
    }

    private void SaveClick(object sender, RoutedEventArgs e) => Save(false);
    private void AllTypesClick(object sender, RoutedEventArgs e) => SelectTypes(true);
    private void ClearTypesClick(object sender, RoutedEventArgs e) => SelectTypes(false);
    private void SelectTypes(bool selected) { foreach (var type in types) type.Selected = selected; TypeList.Items.Refresh(); }
    private void RebuildClick(object sender, RoutedEventArgs e)
    {
        EnabledBox.IsChecked = true;
        Save(true);
    }
    private void Save(bool rebuild)
    {
        try
        {
            TextExtensions = ContentPolicy.NormalizeExtensions(string.Join(' ', types.Where(x => x.Selected).Select(x => x.Extension)) + " " + ExtensionsBox.Text);
            EncodingName = ((EncodingChoice)EncodingBox.SelectedItem).Id;
            ContentEnabled = EnabledBox.IsChecked == true;
            Rebuild = rebuild;
            DialogResult = true;
        }
        catch (ArgumentException ex) { MessageBox.Show(this, ex.Message, "检查设置", MessageBoxButton.OK, MessageBoxImage.Information); }
    }
}
