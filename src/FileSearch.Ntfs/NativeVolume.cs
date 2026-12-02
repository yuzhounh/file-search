using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace FileSearch.Ntfs;

public enum VolumeReadAccess { Metadata, GenericRead }

[SupportedOSPlatform("windows10.0")]
public sealed class NativeVolume : IDisposable
{
    private const uint QueryUsnJournal = 0x000900f4;
    private const uint EnumerateUsnData = 0x000900b3;
    private readonly SafeFileHandle handle;
    public string RootPath { get; }
    public string VolumeId { get; }

    public static string ValidateDrive(string value)
    {
        if (value.Length is not (2 or 3) || !char.IsAsciiLetter(value[0]) || value[1] != ':' || value.Length == 3 && value[2] != '\\')
            throw new ArgumentException("仅接受本机盘符，例如 D: 或 D:\\；不接受网络或任意设备路径。");
        return char.ToUpperInvariant(value[0]) + ":\\";
    }

    public NativeVolume(string drive, VolumeReadAccess access = VolumeReadAccess.Metadata)
    {
        RootPath = ValidateDrive(drive);
        var info = new DriveInfo(RootPath);
        if (!info.IsReady) throw new IOException("磁盘未就绪。");
        if (!string.Equals(info.DriveFormat,"NTFS",StringComparison.OrdinalIgnoreCase)) throw new NotSupportedException("此原型仅支持本机 NTFS 卷，请回退目录扫描。");
        var volumeName = new StringBuilder(1024);
        if (!GetVolumeNameForVolumeMountPoint(RootPath,volumeName,volumeName.Capacity)) throw new Win32Exception(Marshal.GetLastWin32Error());
        VolumeId = volumeName.ToString();
        // Query and enumeration are FILE_ANY_ACCESS controls. Start with the
        // validated library's metadata-only FILE_TRAVERSE handle, not raw disk read.
        // No GENERIC_WRITE, service configuration or journal-creation control is exposed.
        handle = CreateFile(@"\\.\" + RootPath[..2], access == VolumeReadAccess.GenericRead ? 0x80000000u : 0x20u, 1|2|4,IntPtr.Zero,3,0x80,IntPtr.Zero);
        if (handle.IsInvalid) { var error=Marshal.GetLastWin32Error(); handle.Dispose(); throw new Win32Exception(error); }
    }

    public JournalWindow QueryJournal()
    {
        var output = new byte[128];
        if (!DeviceIoControl(handle,QueryUsnJournal,null,0,output,(uint)output.Length,out var returned,IntPtr.Zero)) throw new Win32Exception(Marshal.GetLastWin32Error());
        if (returned < 56) throw new InvalidDataException("日志信息长度无效。");
        return new(BitConverter.ToUInt64(output,0),BitConverter.ToInt64(output,8),BitConverter.ToInt64(output,16),BitConverter.ToInt64(output,24));
    }

    public MftBatch ReadMft(ulong startFileReference, long highUsn)
    {
        var input = new byte[24];
        BitConverter.GetBytes(startFileReference).CopyTo(input,0);
        BitConverter.GetBytes(0L).CopyTo(input,8);
        BitConverter.GetBytes(highUsn).CopyTo(input,16);
        var output = new byte[64*1024];
        if (!DeviceIoControl(handle,EnumerateUsnData,input,(uint)input.Length,output,(uint)output.Length,out var returned,IntPtr.Zero))
        {
            var error=Marshal.GetLastWin32Error();
            if (error == 38) return new(startFileReference,[],true); // ERROR_HANDLE_EOF
            throw new Win32Exception(error);
        }
        var result=MftRecordReader.Decode(output.AsSpan(0,checked((int)returned)));
        if (result.Records.Count == 0 || result.NextFileReference <= startFileReference)
            throw new InvalidDataException("MFT 枚举没有前进，停止以避免循环或误报完成。");
        return result;
    }

    public void Dispose() => handle.Dispose();
    [DllImport("kernel32.dll",CharSet=CharSet.Unicode,SetLastError=true,EntryPoint="CreateFileW")]
    private static extern SafeFileHandle CreateFile(string name,uint access,uint sharing,IntPtr security,uint disposition,uint flags,IntPtr template);
    [DllImport("kernel32.dll",SetLastError=true)]
    [return:MarshalAs(UnmanagedType.Bool)]
    private static extern bool DeviceIoControl(SafeFileHandle device,uint code,byte[]? input,uint inputLength,byte[] output,uint outputLength,out uint returned,IntPtr overlapped);
    [DllImport("kernel32.dll",CharSet=CharSet.Unicode,SetLastError=true,EntryPoint="GetVolumeNameForVolumeMountPointW")]
    [return:MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetVolumeNameForVolumeMountPoint(string mount,StringBuilder name,int length);
}
