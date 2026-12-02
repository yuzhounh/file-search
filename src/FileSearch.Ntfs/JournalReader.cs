using System.Runtime.Versioning;
using Meziantou.Framework.Win32;

namespace FileSearch.Ntfs;

[SupportedOSPlatform("windows10.0")]
public sealed class JournalReader : IDisposable
{
    private readonly ChangeJournal journal;
    public JournalReader(string root, bool unprivileged = false)
    {
        journal = ChangeJournal.Open(new DriveInfo(root),unprivileged);
        if (!journal.Data.IsActive) { journal.Dispose(); throw new NtfsProbeException("journal_unavailable","卷未启用 USN 日志；原型不会自动创建，请回退目录扫描。"); }
    }
    public JournalWindow Window
    {
        get
        {
            journal.RefreshJournalData(); var data=journal.Data;
            if (!data.IsActive) throw new NtfsProbeException("journal_unavailable","USN 日志已停用；需要重新枚举。");
            return new(data.ID,data.FirstUSN.Value,data.NextUSN.Value,data.LowestValidUSN.Value);
        }
    }
    public IEnumerable<NtfsRecord> Read(long fromUsn)
    {
        // Zero timeout/zero wait: read existing data and return, never wait for a new change.
        foreach (var entry in journal.GetEntries(new Usn(fromUsn),ChangeReason.All,returnOnlyOnClose:false,TimeSpan.Zero))
        {
            if (entry is ChangeJournalEntryVersion2or3 value)
                yield return new(FileIds.Canonical(value.ReferenceNumber.ToString()),FileIds.Canonical(value.ParentReferenceNumber.ToString()),
                    value.Name,(uint)value.Attributes,value.UniqueSequenceNumber.Value,(uint)value.Reason);
            else if (entry is ChangeJournalEntryVersion4 range)
                yield return new(FileIds.Canonical(range.ReferenceNumber.ToString()),FileIds.Canonical(range.ParentReferenceNumber.ToString()),
                    "",0,range.UniqueSequenceNumber.Value,(uint)range.Reason);
            else throw new NotSupportedException($"不支持的日志版本 {entry.Version}。");
        }
    }
    public static string RootId(string root) => FileIds.Canonical(FileIdentifier.FromFile(root).ToString());
    public static NtfsRecord FileEntry(string path)
    {
        var value=ChangeJournal.GetEntry(path);
        return new(FileIds.Canonical(value.ReferenceNumber.ToString()),FileIds.Canonical(value.ParentReferenceNumber.ToString()),value.Name,(uint)value.Attributes,value.UniqueSequenceNumber.Value,(uint)value.Reason);
    }
    public void Dispose() => journal.Dispose();
}
