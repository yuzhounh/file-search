using System.Runtime.InteropServices;

namespace FileSearch.App;

internal static class PersonalDocumentFolders
{
    public static IReadOnlyList<string> Get()
    {
        var paths = new List<string>
        {
            Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments),
            Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory)
        };
        var downloads = new Guid("374DE290-123F-4565-9164-39C4925E467B");
        if (SHGetKnownFolderPath(ref downloads, 0, IntPtr.Zero, out var pointer) == 0)
        {
            try { paths.Add(Marshal.PtrToStringUni(pointer)!); }
            finally { Marshal.FreeCoTaskMem(pointer); }
        }
        return paths.Where(p => !string.IsNullOrWhiteSpace(p)).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
    }

    [DllImport("shell32.dll")]
    private static extern int SHGetKnownFolderPath(ref Guid folder, uint flags, IntPtr token, out IntPtr path);
}
