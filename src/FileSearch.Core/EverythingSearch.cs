using System.Text.RegularExpressions;
using System.Text;
using System.Runtime.InteropServices;

namespace FileSearch.Core;

public sealed record EverythingBatch(IReadOnlyList<FileEntry> Files,uint Total,uint Sort);
public enum EverythingReadiness { Ready, Loading, Unavailable }

public interface IEverythingClient
{
    EverythingReadiness Readiness => EverythingReadiness.Ready;
    Task<EverythingBatch> QueryAsync(string query,uint offset,uint limit,uint sort,CancellationToken token);
}

/// <summary>Queries the shared index; never persists or exports its full file catalog.</summary>
public sealed class EverythingSearch(IndexStore store,IEverythingClient client)
{
    public EverythingReadiness Readiness => client.Readiness;

    public static string Literal(string value)=>"regex:\""+Regex.Escape(value).Replace("\"","\\x22")+"\"";
    private static string PathScope(string path)=>"path:regex:\"^"+Regex.Escape(path.TrimEnd(Path.DirectorySeparatorChar,Path.AltDirectorySeparatorChar))+"(?:\\\\|$)\"";
    public Task<SearchPage> SearchAsync(string query,bool content,string? scope,SearchCursor? cursor,SearchSort sort,bool descending,CancellationToken token) =>
        SearchAsync(query,content,scope,cursor,sort,descending,token,countOnly:false);

    public async Task<long> CountRemainingAsync(string query,bool content,string? scope,SearchCursor cursor,SearchSort sort,bool descending,CancellationToken token)
    {
        var result=await SearchAsync(query,content,scope,cursor,sort,descending,token,countOnly:true).ConfigureAwait(false);
        return result.Total!.Value;
    }

    private async Task<SearchPage> SearchAsync(string query,bool content,string? scope,SearchCursor? cursor,SearchSort sort,bool descending,CancellationToken token,bool countOnly)
    {
        query=query.Trim();
        var nameQuery=NameQuery.Compile(query);
        var nameTerm=nameQuery.EverythingTerm;
        var snapshot=await Task.Run(()=>(Roots:store.Roots(),Scopes:store.NameScopes(),Excludes:store.Exclusions(),Rules:store.DirectoryRules.ToArray(),
            Body:content && query.Length>0 ? BodyMatches(query,scope,token) : new List<FileEntry>()),token).ConfigureAwait(false);
        var roots=snapshot.Roots.Where(r=>r.Enabled).ToArray();
        string Display(string path)
        {
            var root=roots.FirstOrDefault(r=>!r.Online && FilePaths.Within(path,r.Path));
            return root==null ? path : root.DisplayPath.TrimEnd('\\')+path[root.Path.TrimEnd('\\').Length..];
        }
        var unified=store.NameIndexPolicy.Unified;
        var allowed=(store.NameScoped && !unified ? snapshot.Scopes.Select(s=>Display(s.Path)) : roots.Select(r=>r.DisplayPath)).ToArray();
        var policy=allowed.Length==0 ? "regex:\"(?!)\"" : "<"+string.Join('|',allowed.Select(PathScope))+">";
        if(store.NameScoped && !unified) policy+=" <folder:"+(store.NameExtensions.Length>0 ? "|ext:"+string.Join(';',store.NameExtensions.Split(' ').Select(s=>s.TrimStart('.'))) : "")+">";
        foreach(var excluded in unified ? Array.Empty<string>() : snapshot.Excludes)policy+=" !"+PathScope(Display(excluded));
        if(store.PruneToolDirectories && !unified)policy+=" !path:regex:\"(?:^|\\\\)(?:\\.[^\\\\]*|node_modules|__pycache__|venv|System Volume Information|\\$RECYCLE\\.BIN)(?:\\\\|$)\"";
        foreach(var rule in snapshot.Rules.Where(r=>r.Depth>=0 && !unified))
        {
            var children=snapshot.Rules.Where(r=>r.Key!=rule.Key && FilePaths.Within(r.Path,rule.Path)).Select(r=>PathScope(Display(r.Path))).ToArray();
            policy+=" !<path:regex:\"^"+Regex.Escape(Path.TrimEndingDirectorySeparator(Display(rule.Path)))+"(?:\\\\[^\\\\]+){"+(rule.Depth+1)+"}(?:\\\\|$)\""+
                (children.Length>0 ? " !<"+string.Join('|',children)+">" : "")+">";
        }
        var localFiltering=store.NameIndexPolicy.RequiresClientFiltering;
        policy=store.NameIndexPolicy.OverlaySearch(policy,roots.Select(r=>r.DisplayPath));
        policy+=" !<folder: regex:\"^\\s*[\\p{P}\\p{S}]\">";
        policy+=" !"+PathScope(store.DataDirectory);
        if(scope!=null)policy+=" "+PathScope(Display(scope));
        var body=snapshot.Body.GroupBy(f=>FilePaths.Key(f.DisplayPath)).ToDictionary(g=>g.Key,g=>g.First(),StringComparer.OrdinalIgnoreCase);
        var bodyTerm=body.Count==0 ? "regex:\"(?!)\"" : "filelist:\""+string.Join('|',snapshot.Body.Select(f=>f.DisplayPath))+"\"";
        // Body search remains usable for scopes which Everything has not indexed (or has just dropped).
        var indexedBody=new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if(body.Count>0)
        {
            uint position=0;
            while(true)
            {
                var available=await client.QueryAsync(bodyTerm,position,512,1,token).ConfigureAwait(false);
                foreach(var file in available.Files)indexedBody.Add(FilePaths.Key(file.Path));
                position+=(uint)available.Files.Count;
                if(position>=available.Total || available.Files.Count==0)break;
            }
        }
        var supplemental=body.Values.Where(f=>!indexedBody.Contains(FilePaths.Key(f.DisplayPath)) && store.IsNameEntryAllowed(f.Path,f.IsDirectory)).ToList();
        int Order(FileEntry a,FileEntry b) => Compare(a,b,sort,descending);
        supplemental.Sort(Order);
        var extra=cursor?.SupplementalOffset??0;
        // Everything performs the union, deduplication and global sorting, before pagination.
        var union=body.Count>0 ? "<"+nameTerm+"|"+bodyTerm+">" : nameTerm;
        var phases=sort==SearchSort.Source && body.Count>0
            ? descending ? new[]{bodyTerm+" !"+nameTerm,nameTerm} : new[]{nameTerm,bodyTerm+" !"+nameTerm}
            : new[]{union};
        var stage=cursor?.Phase??0;var offset=checked((uint)(cursor?.Value??0));
        var requested=(uint)(sort switch {SearchSort.Path=>3,SearchSort.Size=>5,SearchSort.Modified=>13,_=>1})+(descending?1u:0u);
        long total=!countOnly && phases.Length>1 ? (await client.QueryAsync(policy+" "+union,0,0,requested,token).ConfigureAwait(false)).Total : 0;
        var filtered=cursor?.Unknown??0;
        var returned=cursor?.Returned??0;
        var results=new List<FileEntry>();SearchCursor? next=null;
        SearchPage Page(bool more) => more
            ? new(results,true,Next:next,Total:total+supplemental.Count-filtered,TotalIsUpperBound:localFiltering||filtered>0)
            : new(results,false,Total:returned);
        void Accept(FileEntry entry)
        {
            returned++;
            if(countOnly)return;
            results.Add(entry);
            next=new(stage,"","",offset,Unknown:filtered,Sort:sort,Descending:descending,SupplementalOffset:extra,Returned:returned);
        }
        bool AddExtra()
        {
            if(results.Count==500)return false;
            Accept(supplemental[extra++]);return true;
        }
        var batchLimit = countOnly ? 2048u : localFiltering ? 1024u : 512u;
        if (localFiltering && !countOnly && filtered > returned) batchLimit = 4096;
        while(stage<phases.Length)
        {
            token.ThrowIfCancellationRequested();
            var returnedBeforeBatch = returned;
            var batch=await client.QueryAsync(policy+" "+phases[stage],offset,batchLimit,requested,token).ConfigureAwait(false);
            if(phases.Length==1)total=batch.Total;
            if(batch.Sort!=requested)throw new InvalidOperationException("Everything 未支持所选排序，请在 Everything 中启用对应属性索引。");
            foreach(var entry in batch.Files)
            {
                token.ThrowIfCancellationRequested();
                var first=entry.Name.TrimStart().EnumerateRunes().FirstOrDefault();
                if(entry.IsDirectory && (Rune.IsPunctuation(first) || Rune.IsSymbol(first))) {offset++;filtered++;continue;}
                var root=roots.Where(r=>FilePaths.Within(entry.Path,r.DisplayPath)).OrderByDescending(r=>r.Online).ThenByDescending(r=>r.DisplayPath.Length).FirstOrDefault();
                var policyPath=root is {Online:false} ? root.Path.TrimEnd('\\')+entry.Path[root.DisplayPath.TrimEnd('\\').Length..] : entry.Path;
                if(root==null || !store.IsNameEntryAllowed(policyPath,entry.IsDirectory)) {offset++;filtered++;continue;}
                var nameMatch=nameQuery.Matches(entry.Name);
                body.TryGetValue(FilePaths.Key(entry.Path),out var matched);
                if(!nameMatch && matched==null) {offset++;filtered++;continue;}
                var labeled=entry with {MatchSource=nameMatch ? "文件名" : matched!.MatchSource};
                while(extra<supplemental.Count && Order(supplemental[extra],labeled)<=0)
                    if(!AddExtra())return Page(true);
                if(results.Count==500) return Page(true);
                offset++;
                Accept(countOnly ? labeled : labeled with {Path=policyPath,VolumeId=root.VolumeId,VolumeLabel=root.Label,IsOffline=!root.Online,SavedDisplayPath=entry.Path});
            }
            // Sparse matches need fewer round trips; dense pages can use a smaller UI-thread reply.
            if (localFiltering && !countOnly)
                batchLimit = (returned - returnedBeforeBatch) * 2 < batch.Files.Count ? 4096u : 1024u;
            if(offset>=batch.Total || batch.Files.Count==0)
            {
                if(phases.Length==1 || stage==(descending?0:1))
                    while(extra<supplemental.Count)
                        if(!AddExtra())return Page(true);
                stage++;offset=0;
            }
        }
        return Page(false);
    }

    private static int Compare(FileEntry a,FileEntry b,SearchSort sort,bool reverse)
    {
        int value;
        if(sort is SearchSort.Size or SearchSort.Modified)
        {
            var au=!a.MetadataKnown || sort==SearchSort.Size && a.IsDirectory;
            var bu=!b.MetadataKnown || sort==SearchSort.Size && b.IsDirectory;
            if(au!=bu)return au?1:-1;
            value=sort==SearchSort.Size ? a.Size.CompareTo(b.Size) : a.ModifiedUtcTicks.CompareTo(b.ModifiedUtcTicks);
        }
        else if(sort==SearchSort.Source)value=(a.MatchSource=="文件名"?0:1).CompareTo(b.MatchSource=="文件名"?0:1);
        else value=StrCmpLogicalW(sort==SearchSort.Path?a.Directory:a.Name,sort==SearchSort.Path?b.Directory:b.Name);
        if(value==0)value=StrCmpLogicalW(a.DisplayPath,b.DisplayPath);
        return reverse ? -Math.Sign(value) : Math.Sign(value);
    }
    [DllImport("shlwapi.dll",CharSet=CharSet.Unicode)] private static extern int StrCmpLogicalW(string left,string right);

    private List<FileEntry> BodyMatches(string query,string? scope,CancellationToken token)
    {
        var matches=new List<FileEntry>();SearchCursor? cursor=null;
        do
        {
            var page=store.Search(query,limit:5000,token:token,includeContent:true,scopePath:scope,cursor:cursor);
            matches.AddRange(page.Files);cursor=page.Next;
        } while(cursor!=null);
        return matches;
    }
}
