# Keep this file encoded as UTF-8 with BOM for Windows PowerShell 5.1.
# Run with: powershell.exe -NoProfile -File .\scripts\create-desktop-shortcut.ps1
# Existing shortcuts keep their launch settings; missing shortcuts use local defaults.
[CmdletBinding()]
param(
    [string]$ShortcutDirectory = [Environment]::GetFolderPath('Desktop')
)

$ErrorActionPreference = 'Stop'
# IShellLinkW uses UTF-16 explicitly; WScript.Shell loses Chinese on this system.
# https://learn.microsoft.com/windows/win32/api/shobjidl_core/nn-shobjidl_core-ishelllinkw
if (-not ('LocalShortcut.UnicodeDescription' -as [type])) {
    Add-Type -TypeDefinition @'
using System;
using System.Text;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;
namespace LocalShortcut {
    public static class UnicodeDescription {
        // Preserve the native vtable order through SetDescription.
        [ComImport, Guid("000214F9-0000-0000-C000-000000000046"),
         InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IShellLinkW {
            void GetPath([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder path,
                         int length, IntPtr findData, uint flags);
            void GetIDList(out IntPtr idList);
            void SetIDList(IntPtr idList);
            void GetDescription([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder text,
                                int length);
            void SetDescription([MarshalAs(UnmanagedType.LPWStr)] string text);
        }
        public static void Write(string path, string text) {
            object instance = Activator.CreateInstance(Type.GetTypeFromCLSID(
                new Guid("00021401-0000-0000-C000-000000000046")));
            try {
                IPersistFile file = (IPersistFile)instance;
                file.Load(path, 2);
                ((IShellLinkW)instance).SetDescription(text);
                file.Save(path, true);
            } finally { Marshal.ReleaseComObject(instance); }
        }
        public static string Read(string path) {
            object instance = Activator.CreateInstance(Type.GetTypeFromCLSID(
                new Guid("00021401-0000-0000-C000-000000000046")));
            try {
                ((IPersistFile)instance).Load(path, 0);
                StringBuilder text = new StringBuilder(1024);
                ((IShellLinkW)instance).GetDescription(text, text.Capacity);
                return text.ToString();
            } finally { Marshal.ReleaseComObject(instance); }
        }
    }
}
'@
}
$root = Split-Path -Parent $PSScriptRoot
$description = '搜索本机文件'
if (-not (Test-Path -LiteralPath $ShortcutDirectory -PathType Container)) {
    throw "Shortcut directory does not exist: $ShortcutDirectory"
}
$linkPath = Join-Path $ShortcutDirectory 'File Search.lnk'
$exists = Test-Path -LiteralPath $linkPath
$shell = New-Object -ComObject WScript.Shell
$link = $null
try {
    $link = $shell.CreateShortcut($linkPath)
    if (-not $exists) {
        $executable = Join-Path $root 'src\FileSearch.App\bin\Release\net10.0-windows\FileSearch.exe'
        $link.TargetPath = $executable
        $link.WorkingDirectory = Split-Path -Parent $executable
        $link.IconLocation = $executable + ',0'
        $link.WindowStyle = 1
        if (-not (Test-Path -LiteralPath $link.TargetPath -PathType Leaf)) {
            throw "Shortcut target does not exist: $($link.TargetPath)"
        }
    }
    if (-not $exists) { $link.Save() }
    [LocalShortcut.UnicodeDescription]::Write($linkPath, $description)
    $savedDescription = [LocalShortcut.UnicodeDescription]::Read($linkPath)
    if ($savedDescription -cne $description) {
        throw "Shortcut description did not round-trip: $linkPath"
    }
    [pscustomobject]@{ Path = $linkPath; Description = $savedDescription }
}
finally {
    foreach ($comObject in @($link, $shell)) {
        if ($null -ne $comObject) {
            [void][Runtime.InteropServices.Marshal]::ReleaseComObject($comObject)
        }
    }
}
