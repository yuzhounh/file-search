using System.ComponentModel;
using System.Diagnostics;
using System.Windows;
using System.Windows.Navigation;

namespace FileSearch.App;

public partial class AboutWindow : Window
{
    public AboutWindow()
    {
        InitializeComponent();
        VersionText.Text = $"版本 {typeof(App).Assembly.GetName().Version?.ToString(3) ?? "未知"}";
    }

    private void OpenGuide(object sender, RequestNavigateEventArgs e)
    {
        e.Handled = true;
        try { Process.Start(new ProcessStartInfo(e.Uri.AbsoluteUri) { UseShellExecute = true })?.Dispose(); }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException)
        {
            MessageBox.Show(this, $"无法打开默认浏览器。\n{e.Uri.AbsoluteUri}", "使用说明",
                MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private void CloseAbout(object sender, RoutedEventArgs e) => Close();
}
