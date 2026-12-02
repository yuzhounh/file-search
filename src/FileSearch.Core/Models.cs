namespace FileSearch.Core;

public sealed record SearchRoot(long Id, string Path, string State, long FileCount, bool ContentEnabled = false,
    string TextEncoding = "auto", string TextExtensions = FileSearch.Contracts.ContentPolicy.DefaultTextExtensions,
    string ContentSummary = "", bool Enabled = true, string Kind = "folder", string VolumeId = "", string Label = "", long DirectoryCount = 0,
    bool Online = true, string LastPath = "", bool CountsKnown = true)
{
    public string DisplayPath => !Online && LastPath.Length > 0 ? LastPath : Path;
    public string Summary => CountsKnown ? $"{FileCount:N0} 个文件 · {DirectoryCount:N0} 个文件夹 · {State}" : State;
}

public sealed record FileEntry(string Path, string Name, long Size, long ModifiedUtcTicks, string MatchSource = "文件名", bool IsDirectory = false, bool MetadataKnown = true,
    string VolumeId = "", string VolumeLabel = "", bool IsOffline = false, string SavedDisplayPath = "")
{
    public string DisplayPath => SavedDisplayPath.Length > 0 ? SavedDisplayPath : Path;
    public string Directory => System.IO.Path.GetDirectoryName(DisplayPath) ?? "";
    public string Location => VolumeLabel + (IsOffline ? "（离线）" : "");
    public string Modified => !MetadataKnown ? "" : new DateTime(ModifiedUtcTicks, DateTimeKind.Utc).ToLocalTime().ToString("yyyy-MM-dd HH:mm");
    public string DisplaySize => IsDirectory || !MetadataKnown ? "" : Size < 1024 ? $"{Size} B" : Size < 1048576 ? $"{Size / 1024d:N1} KB" : Size < 1073741824 ? $"{Size / 1048576d:N1} MB" : $"{Size / 1073741824d:N1} GB";
    public string Type => IsDirectory ? "文件夹" : "文件";
}

public enum SearchSort { Name, Path, Size, Modified, Source }
public sealed record SearchCursor(int Phase, string NameKey, string PathKey, long Value = 0, int Unknown = 0,
    SearchSort Sort = SearchSort.Name, bool Descending = false, int SupplementalOffset = 0, long Returned = 0);
public sealed record SearchPage(IReadOnlyList<FileEntry> Files, bool HasMore, ContentStats? Content = null, SearchCursor? Next = null,
    long? Total = null, bool TotalIsUpperBound = false);
public sealed record ContentScope(long Id, string Path, bool Enabled, string EncodingName, string TextExtensions, string VolumeId = "")
{
    public string Status => Enabled ? "开启" : "排除正文";
}
public sealed record VolumeInfo(string Path, string Identity, string Label, bool Fixed, bool Ready);
public sealed record ContentStats(long EnabledRoots, long Ready, long Partial, long Pending, long Skipped)
{
    public string Summary => EnabledRoots == 0 ? "未为目录开启内容索引" : $"正文：完成 {Ready:N0} · 部分 {Partial:N0} · 待处理 {Pending:N0} · 跳过／失败 {Skipped:N0}";
    public bool Incomplete => Pending + Partial + Skipped > 0;
}
public sealed record ContentJob(long FileId, long RootId, string Path, string RootPath, long Revision, string RequestId,
    long Size, long Modified, string EncodingName, string TextExtensions, long ScopeId = 0);
public sealed record ContentProblem(string Path, string Status, string Reason);
public sealed record IndexProgress(string Message, bool Busy, string? Scope = null, string? Stage = null,
    long? Completed = null, long? Total = null, Guid OperationId = default,
    bool Background = false, bool HasIssues = false, string Unit = "项");

public static class FilePaths
{
    public static string Normalize(string path) => System.IO.Path.TrimEndingDirectorySeparator(System.IO.Path.GetFullPath(path));
    public static string Key(string path) => Normalize(path).ToUpperInvariant();
    public static string Prefix(string path) => System.IO.Path.EndsInDirectorySeparator(path) ? path : path + System.IO.Path.DirectorySeparatorChar;
    public static bool Within(string path, string parent) => Key(path) == Key(parent) || Key(path).StartsWith(Prefix(Key(parent)), StringComparison.Ordinal);
}
