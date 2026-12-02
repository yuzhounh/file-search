using System.Text.Json;

namespace FileSearch.Ntfs;

public static class SnapshotFile
{
    private const int MaxBytes=64*1024*1024;
    public static void SaveNew(string path,NtfsSnapshot snapshot)
    {
        var bytes=JsonSerializer.SerializeToUtf8Bytes(snapshot);
        if (bytes.Length>MaxBytes) throw new IOException("快照超过原型的 64 MiB 保存上限，请缩小枚举范围限额。");
        using var output=new FileStream(path,FileMode.CreateNew,FileAccess.Write,FileShare.None);
        output.Write(bytes); output.Flush(flushToDisk:true);
    }
    public static NtfsSnapshot Load(string path)
    {
        using var input=new FileStream(path,FileMode.Open,FileAccess.Read,FileShare.Read);
        if (input.Length>MaxBytes) throw new InvalidDataException("快照超过原型上限。");
        var snapshot=JsonSerializer.Deserialize<NtfsSnapshot>(input) ?? throw new InvalidDataException("快照为空。");
        if (snapshot.Format!="FileSearch.NtfsPrototype/1" || snapshot.Records==null || snapshot.PendingRenames==null || snapshot.RequiresReconcile==null
            || snapshot.Volume==null || snapshot.Baseline==null || snapshot.Checkpoint==null || snapshot.Records.Count>1_000_000)
            throw new InvalidDataException("快照格式不受支持或数据不完整。");
        if (snapshot.Checkpoint.VolumeId!=snapshot.Volume.VolumeId || snapshot.Checkpoint.JournalId!=snapshot.Baseline.JournalId)
            throw new InvalidDataException("快照数据与检查点身份不一致。");
        foreach (var id in snapshot.Records.SelectMany(r=>new[] {r.FileId,r.ParentId}).Append(snapshot.Volume.RootFileId).Concat(snapshot.PendingRenames).Concat(snapshot.RequiresReconcile))
            if (id.Length!=32 || FileIds.Canonical(id)!=id) throw new InvalidDataException("快照文件引用号无效。");
        return snapshot;
    }
}
