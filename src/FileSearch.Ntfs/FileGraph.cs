namespace FileSearch.Ntfs;

public sealed class FileGraph
{
    private readonly string rootId;
    private readonly Dictionary<string,NtfsRecord> records = new(StringComparer.Ordinal);
    private readonly Dictionary<string,HashSet<string>> children = new(StringComparer.Ordinal);
    public HashSet<string> PendingRenames { get; } = new(StringComparer.Ordinal);
    public HashSet<string> RequiresReconcile { get; } = new(StringComparer.Ordinal);
    public IReadOnlyCollection<NtfsRecord> Records => records.Values;

    public FileGraph(string rootId, IEnumerable<NtfsRecord>? seed = null)
    {
        this.rootId=FileIds.Canonical(rootId);
        if (seed != null) foreach (var record in seed) Seed(record);
    }
    internal static bool SafeComponent(string name) => name.Length > 0 && name is not ("." or "..") &&
        !name.Any(c => c < 32 || c is '/' or '\\' or ':' or '<' or '>' or '"' or '|' or '?' or '*');

    public void Seed(NtfsRecord record)
    {
        if (record.FileId != rootId && !SafeComponent(record.Name)) { RequiresReconcile.Add(record.FileId); return; }
        if (records.TryGetValue(record.FileId,out var previous))
        {
            if (previous.Name != record.Name || previous.ParentId != record.ParentId) RequiresReconcile.Add(record.FileId);
            if (previous.Usn > record.Usn) return;
        }
        Upsert(record);
    }
    private void Upsert(NtfsRecord record)
    {
        if (records.TryGetValue(record.FileId,out var previous) && children.TryGetValue(previous.ParentId,out var siblings)) siblings.Remove(record.FileId);
        records[record.FileId]=record;
        if (!children.TryGetValue(record.ParentId,out var list)) children[record.ParentId]=list=[];
        list.Add(record.FileId);
    }

    public void Apply(NtfsRecord change)
    {
        if (change.FileId == rootId) return;
        if (records.TryGetValue(change.FileId,out var current) && current.Usn >= change.Usn) return;
        if ((change.Reason & 0x200) != 0) { RemoveSubtree(change.FileId); return; } // FILE_DELETE
        if ((change.Reason & 0x10000) != 0) RequiresReconcile.Add(change.FileId); // HARD_LINK_CHANGE
        if ((change.Reason & 0x1000) != 0 && (change.Reason & 0x2000) == 0)
        { PendingRenames.Add(change.FileId); return; }
        if (!SafeComponent(change.Name)) { RequiresReconcile.Add(change.FileId); return; }
        Upsert(change);
        if ((change.Reason & 0x2000) != 0) PendingRenames.Remove(change.FileId);
    }

    private void RemoveSubtree(string id)
    {
        var pending=new Stack<string>(); var seen=new HashSet<string>(); pending.Push(id);
        while (pending.TryPop(out var current))
        {
            if (!seen.Add(current)) continue;
            if (children.Remove(current,out var descendants)) foreach (var child in descendants) pending.Push(child);
            if (records.Remove(current,out var old) && children.TryGetValue(old.ParentId,out var siblings)) siblings.Remove(current);
            PendingRenames.Remove(current); RequiresReconcile.Remove(current);
        }
    }

    public string? Resolve(string fileId,string rootPath)
    {
        var parts=new List<string>(); var visited=new HashSet<string>(); var current=fileId;
        while (current != rootId)
        {
            if (parts.Count >= 1024 || !visited.Add(current) || PendingRenames.Contains(current) || RequiresReconcile.Contains(current) || !records.TryGetValue(current,out var node) || !SafeComponent(node.Name)) return null;
            if (parts.Count > 0 && node.IsReparsePoint) return null;
            parts.Add(node.Name); current=node.ParentId;
        }
        parts.Reverse();
        return parts.Aggregate(rootPath,Path.Combine);
    }
    public static FileGraph FromSnapshot(NtfsSnapshot snapshot)
    {
        var graph=new FileGraph(snapshot.Volume.RootFileId,snapshot.Records);
        graph.PendingRenames.UnionWith(snapshot.PendingRenames);
        graph.RequiresReconcile.UnionWith(snapshot.RequiresReconcile);
        return graph;
    }
    public void StoreIn(NtfsSnapshot snapshot)
    {
        snapshot.Records=records.Values.OrderBy(r=>r.FileId,StringComparer.Ordinal).ToList();
        snapshot.PendingRenames=PendingRenames.Order(StringComparer.Ordinal).ToList();
        snapshot.RequiresReconcile=RequiresReconcile.Order(StringComparer.Ordinal).ToList();
    }
}
