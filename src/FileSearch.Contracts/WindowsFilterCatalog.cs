using System.Security;
using Microsoft.Win32;

namespace FileSearch.Contracts;

public sealed record WindowsFilterRegistration(string Extension, bool Registered, string Message);

/// <summary>Read-only discovery. Registration is not proof that a document can be extracted.</summary>
public static class WindowsFilterCatalog
{
    public static WindowsFilterRegistration Describe(string extension)
    {
        if (!OperatingSystem.IsWindows()) return new(extension, false, "仅支持 Windows 系统解析器");
        if (extension is not (".doc" or ".xls" or ".ppt" or ".rtf" or ".odt" or ".ods" or ".odp" or ".eml" or ".msg")) return new(extension, false, "未启用的系统解析格式");
        try
        {
            using var classes = RegistryKey.OpenBaseKey(RegistryHive.ClassesRoot,
                Environment.Is64BitProcess ? RegistryView.Registry64 : RegistryView.Registry32);
            using var handler = classes.OpenSubKey(extension + @"\PersistentHandler");
            if (!Guid.TryParse(handler?.GetValue("") as string, out var handlerId))
                return new(extension, false, "未找到对应位数的解析器注册");
            using var addin = classes.OpenSubKey($@"CLSID\{handlerId:B}\PersistentAddinsRegistered\{{89BCB740-6119-101A-BCB7-00DD010655AF}}");
            if (!Guid.TryParse(addin?.GetValue("") as string, out var filterId))
                return new(extension, false, "未找到 IFilter 注册");
            using var server = classes.OpenSubKey($@"CLSID\{filterId:B}\InprocServer32");
            var module = Environment.ExpandEnvironmentVariables((server?.GetValue("") as string ?? "").Trim('"'));
            if (module.Length == 0) return new(extension, false, "未找到解析器 DLL 注册");
            if (!Path.IsPathFullyQualified(module)) module = Path.Combine(Environment.SystemDirectory, module);
            return File.Exists(module)
                ? new(extension, true, $"已注册（{(Environment.Is64BitProcess ? "64" : "32")} 位），尚未验证提取")
                : new(extension, false, "解析器已注册，但 DLL 不存在");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SecurityException or ArgumentException)
        { return new(extension, false, "无法读取系统解析器注册：" + ex.Message); }
    }
}
