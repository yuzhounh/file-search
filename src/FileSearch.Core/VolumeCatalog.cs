using System.Runtime.InteropServices;
using System.Text;

namespace FileSearch.Core;

public static class VolumeCatalog
{
    public static IReadOnlyList<VolumeInfo> LocalVolumes()
    {
        var result = new List<VolumeInfo>();
        foreach (var drive in DriveInfo.GetDrives())
        {
            if (drive.DriveType is not (DriveType.Fixed or DriveType.Removable)) continue;
            try
            {
                if (!drive.IsReady) continue;
                var identity = drive.Name;
                var buffer = new StringBuilder(1024);
                if (OperatingSystem.IsWindows())
                {
                    if (!GetVolumeNameForVolumeMountPoint(drive.Name, buffer, buffer.Capacity)) continue;
                    identity = buffer.ToString();
                }
                result.Add(new(drive.Name, identity, drive.VolumeLabel, drive.DriveType == DriveType.Fixed, true));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
        return result;
    }
    public static bool IsCurrent(string path, string identity)
    {
        if (identity.Length == 0) return true;
        var buffer = new StringBuilder(1024);
        var root = Path.GetPathRoot(path);
        return root != null && GetVolumeNameForVolumeMountPoint(root,buffer,buffer.Capacity) &&
            string.Equals(buffer.ToString(),identity,StringComparison.OrdinalIgnoreCase);
    }
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true, EntryPoint = "GetVolumeNameForVolumeMountPointW")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetVolumeNameForVolumeMountPoint(string mountPoint, StringBuilder name, int length);
}
