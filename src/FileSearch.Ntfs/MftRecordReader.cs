using System.Buffers.Binary;
using System.Text;

namespace FileSearch.Ntfs;

/// <summary>Decodes the documented FSCTL_ENUM_USN_DATA V2 layout; no raw-MFT disk parsing.</summary>
public static class MftRecordReader
{
    public static MftBatch Decode(ReadOnlySpan<byte> data)
    {
        if (data.Length < 8) throw new InvalidDataException("MFT 枚举响应缺少下一个文件引用号。");
        var next = BinaryPrimitives.ReadUInt64LittleEndian(data);
        var records = new List<NtfsRecord>();
        for (var offset = 8; offset < data.Length;)
        {
            var remaining = data[offset..];
            if (remaining.Length < 8) throw new InvalidDataException("USN 记录头不完整。");
            var length = BinaryPrimitives.ReadUInt32LittleEndian(remaining);
            if (length < 60 || length > remaining.Length || length % 8 != 0) throw new InvalidDataException("USN 记录长度无效。");
            var record = remaining[..(int)length];
            var major = BinaryPrimitives.ReadUInt16LittleEndian(record[4..]);
            if (major != 2) throw new NotSupportedException($"MFT 枚举返回 USN V{major}，原型只解码明确支持的 V2，需回退扫描。");
            var nameLength = BinaryPrimitives.ReadUInt16LittleEndian(record[56..]);
            var nameOffset = BinaryPrimitives.ReadUInt16LittleEndian(record[58..]);
            if (nameLength % 2 != 0 || nameOffset < 60 || nameOffset % 2 != 0 || nameOffset + nameLength > length)
                throw new InvalidDataException("USN 文件名边界无效。");
            var name = new UnicodeEncoding(false,false,true).GetString(record.Slice(nameOffset,nameLength));
            records.Add(new(FileIds.FromUInt64(BinaryPrimitives.ReadUInt64LittleEndian(record[8..])),
                FileIds.FromUInt64(BinaryPrimitives.ReadUInt64LittleEndian(record[16..])),name,
                BinaryPrimitives.ReadUInt32LittleEndian(record[52..]),BinaryPrimitives.ReadInt64LittleEndian(record[24..]),
                BinaryPrimitives.ReadUInt32LittleEndian(record[40..])));
            offset += (int)length;
        }
        return new(next,records,false);
    }
}
