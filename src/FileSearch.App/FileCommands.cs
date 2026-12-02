using System.Windows.Input;

namespace FileSearch.App;

public static class FileCommands
{
    public static RoutedUICommand Open { get; } = new("打开", nameof(Open), typeof(FileCommands));
    public static RoutedUICommand Reveal { get; } = new("打开所在文件夹", nameof(Reveal), typeof(FileCommands));
    public static RoutedUICommand CopyFiles { get; } = new("复制文件", nameof(CopyFiles), typeof(FileCommands));
    public static RoutedUICommand CopyPath { get; } = new("复制完整路径", nameof(CopyPath), typeof(FileCommands));
    public static RoutedUICommand CopyName { get; } = new("复制文件名", nameof(CopyName), typeof(FileCommands));
    public static RoutedUICommand CopyDirectory { get; } = new("复制所在目录", nameof(CopyDirectory), typeof(FileCommands));
    public static RoutedUICommand SelectAll { get; } = new("全选", nameof(SelectAll), typeof(FileCommands));
    public static RoutedUICommand Invert { get; } = new("反选", nameof(Invert), typeof(FileCommands));
}
