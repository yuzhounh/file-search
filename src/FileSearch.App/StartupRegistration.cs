using System.IO;
using Microsoft.Win32;

namespace FileSearch.App;

internal static class StartupRegistration
{
    private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string PreferencesKey = @"Software\FileSearch";
    private const string ValueName = "FileSearch";
    internal sealed record State(bool Registered, bool Hidden, bool Disabled);

    internal static State Read()
    {
        using var run = Registry.CurrentUser.OpenSubKey(RunKey);
        using var preferences = Registry.CurrentUser.OpenSubKey(PreferencesKey);
        using var approval = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\Run");
        var state = approval?.GetValue(ValueName) as byte[];
        // Read Windows' approval state only; never overwrite a system/user startup decision.
        var disabled = state is { Length: >= 4 } && (state[0] == 3 || state[0] == 7);
        return new(run?.GetValue(ValueName) is string, (int?)preferences?.GetValue("StartHidden") != 0, disabled);
    }

    internal static void Save(bool enabled, bool hidden)
    {
        if (enabled && Read().Disabled)
            throw new InvalidOperationException("Windows 已禁用此启动项，请先在系统设置的“应用 → 启动”中启用 File Search。");
        var executable = Environment.ProcessPath ?? throw new InvalidOperationException("无法确定程序路径。");
        if (!Path.GetFileName(executable).Equals("FileSearch.exe", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("请从 FileSearch.exe 设置开机启动。");
        using var run = Registry.CurrentUser.CreateSubKey(RunKey);
        if (enabled) run.SetValue(ValueName, $"\"{executable}\" --startup" + (hidden ? " --hidden" : ""));
        else run.DeleteValue(ValueName, false);
        using var preferences = Registry.CurrentUser.CreateSubKey(PreferencesKey);
        preferences.SetValue("StartHidden", hidden ? 1 : 0, RegistryValueKind.DWord);
    }
}
