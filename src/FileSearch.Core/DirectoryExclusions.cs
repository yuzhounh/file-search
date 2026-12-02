namespace FileSearch.Core;

public sealed record ExclusionDirectory(string DisplayPath, string Path, string Description, bool Broad,
    string VolumeId = "", string RelativePath = "");

public sealed partial class IndexStore
{
    public IReadOnlyList<ExclusionDirectory> ExclusionDirectories(FileEntry file)
    {
        var roots = Roots();
        var root = file.VolumeId.Length == 0 ? null : roots.FirstOrDefault(r => r.VolumeId == file.VolumeId && FilePaths.Within(file.Path, r.Path));
        if (file.VolumeId.Length > 0 && root == null)
            throw new InvalidOperationException("磁盘位置已变化，请刷新结果后再排除目录。");
        var scopes = NameScoped ? NameScopes().Select(s => s.Path).ToArray() : roots.Where(r => r.Enabled).Select(r => r.Path).ToArray();
        var excluded = Exclusions();
        var result = new List<ExclusionDirectory>();
        var current = file.IsDirectory ? file.DisplayPath : System.IO.Path.GetDirectoryName(file.DisplayPath);
        while (!string.IsNullOrEmpty(current))
        {
            current = FilePaths.Normalize(current);
            var bound = root != null && FilePaths.Within(current, root.DisplayPath);
            // An offline volume namespace has no meaningful ancestors above its mount.
            if (file.IsOffline && !bound) break;
            var relative = bound ? System.IO.Path.GetRelativePath(root!.DisplayPath, current) : "";
            var path = bound ? FilePaths.Normalize(System.IO.Path.Combine(root!.Path, relative)) : current;
            var disk = FilePaths.Key(current) == FilePaths.Key(System.IO.Path.GetPathRoot(current)!);
            var description = disk ? "整个磁盘" : result.Count == 0 && file.IsDirectory ? "选中文件夹" :
                FilePaths.Key(current) == FilePaths.Key(file.Directory) ? "所在目录" : "上级目录";
            if (NameIndexPolicy.Unified ? !NameIndexPolicy.CanReach(path) : excluded.Any(p => FilePaths.Within(path, p))) description += "，已排除";
            result.Add(new(current, path, description, disk || scopes.Any(s => FilePaths.Within(s, path)),
                bound ? root!.VolumeId : "", relative));
            if (disk) break;
            current = System.IO.Path.GetDirectoryName(current);
        }
        return result;
    }

    public string ResolveExclusionDirectory(ExclusionDirectory directory)
    {
        if (directory.VolumeId.Length == 0) return directory.Path;
        var root = Roots().FirstOrDefault(r => r.VolumeId == directory.VolumeId)
            ?? throw new InvalidOperationException("找不到此排除规则所属的磁盘，请刷新后重试。");
        return FilePaths.Normalize(System.IO.Path.Combine(root.Path, directory.RelativePath));
    }

    public bool AddDirectoryExclusion(ExclusionDirectory directory)
    {
        var path = ResolveExclusionDirectory(directory);
        var paths = Exclusions();
        if (paths.Any(p => FilePaths.Within(path, p))) return false;
        SetExclusions(paths.Append(path));
        return true;
    }

    public void RemoveDirectoryExclusion(ExclusionDirectory directory)
    {
        var path = ResolveExclusionDirectory(directory);
        SetExclusions(Exclusions().Where(p => FilePaths.Key(p) != FilePaths.Key(path)));
    }
}
