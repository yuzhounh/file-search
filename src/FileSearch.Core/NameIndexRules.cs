using System.Text.RegularExpressions;

namespace FileSearch.Core;

// Rules are ordered oldest first. Later matching operations override only their overlap.
public sealed record NameIndexRule(string Id, bool Include, string Directory = "", string Extensions = "",
    bool FilesOnly = true, bool NoExtension = false, string RawPattern = "", bool FoldersOnly = false,
    bool ExactFile = false, int? Depth = null, string Content = "keep", string Encoding = "auto",
    string TextExtensions = FileSearch.Contracts.ContentPolicy.DefaultTextExtensions, string Origin = "",
    bool NameEffect = true, long BackingScopeId = 0, string[]? ContentVolumes = null, string FilePatternOverride = "",bool RebuildContent = false, int? KeepLevels = null)
{
    public string Action => KeepLevels.HasValue ? "限层" : !NameEffect ? "内容设置" : Include ? "加入" : "排除";
    public string Scope => Directory.Length == 0 ? "所有磁盘" : Directory;
    public string Types => KeepLevels.HasValue ? "目录和文件" : RawPattern.Length > 0 ? "原有规则：" + RawPattern : NoExtension ? "无扩展名文件" :
        ExactFile ? "指定文件" : FoldersOnly ? "仅目录" : Extensions.Length > 0 ? Extensions : FilesOnly ? "全部文件（保留目录）" : "目录和文件";
    public string Range => KeepLevels is { } levels ? levels == 0 ? "仅保留目录本身" : $"保留至下 {levels} 层" : ExactFile || Directory.Length == 0 ? "—" : Depth == null ? "所有子目录" : Depth == 0 ? "仅此入口" : $"入口及下 {Depth} 层";
    public string ContentLabel => !Include || FoldersOnly ? "—" : Content switch { "body" => "名称和内容", "names" => "仅名称", _ => "保持原设置" };

    public static NameIndexRule Create(bool include, string directory, string extensions, bool filesOnly, bool noExtension = false)
    {
        directory = directory.Trim();
        if (directory.Length > 0)
        {
            if (!Path.IsPathFullyQualified(directory) || directory.Contains('"') || directory.Contains('\r') || directory.Contains('\n'))
                throw new ArgumentException("请输入完整目录路径。");
            directory = Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory));
        }
        extensions = string.Join(' ', extensions.Split([' ', ',', ';', '\r', '\n', '\t'], StringSplitOptions.RemoveEmptyEntries)
            .Select(x => "." + x.Trim().TrimStart('*', '.').ToLowerInvariant()).Distinct().Order());
        if (extensions.Split(' ', StringSplitOptions.RemoveEmptyEntries).Any(x => x.Length < 2 || x.Length > 32 || !x[1..].All(char.IsAsciiLetterOrDigit)))
            throw new ArgumentException("文件类型请输入 .pdf 这样的后缀，多个后缀可用空格或分号分隔。");
        if (noExtension && extensions.Length > 0) throw new ArgumentException("无扩展名与文件后缀请分别添加规则。");
        if (directory.Length == 0 && extensions.Length == 0 && !noExtension)
            throw new ArgumentException("请填写目录、文件类型，或选择无扩展名文件。");
        return new(Guid.NewGuid().ToString("N"), include, directory, extensions, filesOnly || noExtension || extensions.Length > 0, noExtension);
    }

    internal static string Escape(string value) => Regex.Escape(value).Replace(@"\ ", " ").Replace(";", @"\x3B").Replace("\"", @"\x22");
    public string Pattern => RawPattern.Length > 0 ? RawPattern :
        "^" + (Directory.Length > 0 ? "(?=" + Escape(Directory.TrimEnd('\\')) + @"(?:\\|$))" : "") +
        (NoExtension ? @"(?:.*\\)?[^.\\]*$" : Extensions.Length > 0
            ? @".*\.(?:" + string.Join('|', Extensions.Split(' ').Select(x => Escape(x.TrimStart('.')))) + ")$" : ".*$");
    public bool AppliesTo(bool folder) => folder ? !FilesOnly : !FoldersOnly;
    public bool Matches(string path, bool folder) => AppliesTo(folder) && Regex.IsMatch(path, Pattern,
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(200));
    public NameIndexRule NewOperation(bool include) => this with
    {
        Id = Guid.NewGuid().ToString("N"), Include = include, KeepLevels = null, RawPattern = KeepLevels.HasValue ? "" : RawPattern
    };

    internal static string BelowDepth(string path, int levels) =>
        "^" + Escape(path.TrimEnd('\\')) + @"(?:\\[^\\]+){" + (levels + 1) + @"}(?:\\.*)?$";

    public static NameIndexRule LimitDirectory(string path, int levels)
    {
        if (levels is < 0 or > 1000) throw new ArgumentException("保留层数请输入 0–1000。");
        var rule = Create(false, path, "", false);
        // Store the exclusion expression as well so older versions retain its exact meaning.
        return rule with { KeepLevels = levels, RawPattern = BelowDepth(rule.Directory, levels) };
    }

    public static NameIndexRule CreateUnified(bool include, string location, string path, string objects, string types,
        bool noExtension, int? depth, string content, string encoding = "auto", string? textExtensions = null)
    {
        if (location is not ("all" or "directory" or "file") || objects is not ("both" or "files" or "folders") ||
            content is not ("keep" or "names" or "body")) throw new ArgumentException("规则选项无效。");
        if(location=="file"){types="";noExtension=false;objects="files";}
        if (depth is < 0 or > 1000) throw new ArgumentException("目录层数请输入 0–1000，或选择所有子目录。");
        if(objects=="folders"){types="";noExtension=false;}
        if (!FileSearch.Contracts.ContentPolicy.Encodings.Contains(encoding)) throw new ArgumentException("不支持的文本编码。");
        path = location == "all" ? "" : path;
        var seed = location == "all" && types.Trim().Length == 0 && !noExtension
            ? new NameIndexRule(Guid.NewGuid().ToString("N"),include)
            : Create(include,path,location == "file" ? "" : types,objects != "both",noExtension && location != "file");
        var approved = FileSearch.Contracts.ContentPolicy.NormalizeExtensions(textExtensions ?? FileSearch.Contracts.ContentPolicy.DefaultTextExtensions);
        if (content == "body" && include && objects != "folders")
        {
            var requested = location == "file" ? Path.GetExtension(path) : seed.Extensions;
            if(noExtension || location=="file" && requested.Length==0)throw new ArgumentException("无扩展名文件暂不支持内容检索。");
            var supported = FileSearch.Contracts.ContentPolicy.AvailableExtensions.Split(' ').Concat(approved.Split(' ')).ToHashSet(StringComparer.OrdinalIgnoreCase);
            if (requested.Length > 0)
            {
                var selected = requested.Split(' ').Where(supported.Contains).ToArray();
                if (selected.Length == 0) throw new ArgumentException("所选文件类型不支持内容检索。");
                approved = string.Join(' ',selected);
            }
        }
        return seed with { ExactFile=location=="file",FilesOnly=location=="file" || objects=="files" || seed.Extensions.Length>0 || noExtension, FoldersOnly=objects=="folders" && location!="file",
            Depth=location=="directory" ? depth : null,Content=objects!="folders" ? content : "keep",Encoding=encoding,TextExtensions=approved };
    }
    public string MatchPattern(bool folder)
    {
        if(!folder && FilePatternOverride.Length>0)return FilePatternOverride;
        if (RawPattern.Length > 0) return RawPattern;
        if (ExactFile) return "^"+Escape(Directory)+"$";
        var boundary = Directory.Length == 0 ? ".*" : Escape(Directory.TrimEnd('\\')) +
            (Depth is { } depth ? @"(?!(?:\\[^\\]+){"+(depth+1)+@"}(?:\\|$))(?:\\[^\\]+)*\\?" : @"(?:\\.*)?");
        var suffix = folder || (Extensions.Length==0 && !NoExtension) ? "" : NoExtension
            ? @"(?=(?:.*\\)?[^.\\]*$)" : @"(?=.*\.(?:"+string.Join('|',Extensions.Split(' ').Select(x=>Escape(x.TrimStart('.'))))+")$)";
        return "^"+suffix+boundary+"$";
    }
    public bool Affects(bool folder) => folder ? !FilesOnly && !ExactFile : !FoldersOnly;
}

public sealed class NameIndexPolicy
{
    public NameIndexRule[] Rules { get; }
    public bool Unified { get; }
    public bool RequiresClientFiltering => operations.Length>48;
    private readonly NameIndexRule[] operations;
    private readonly (NameIndexRule Rule, Regex File, Regex Folder)[] matchers;
    private readonly (NameIndexRule Rule, Regex Matcher)[] contentMatchers;
    private static Regex Compile(string pattern) => new(pattern,RegexOptions.IgnoreCase | RegexOptions.CultureInvariant,TimeSpan.FromMilliseconds(200));
    public NameIndexPolicy(IEnumerable<NameIndexRule> rules, bool unified = false)
    {
        Rules=rules.ToArray(); Unified=unified;
        operations=Rules.Where(x=>x.NameEffect).SelectMany(Expand).ToArray();
        matchers=operations.Select(x=>(x,Compile(x.MatchPattern(false)),Compile(x.MatchPattern(true)))).ToArray();
        contentMatchers=Rules.Where(x=>x.Include && !x.FoldersOnly && x.Content!="keep").Select(x=>(x,Compile(x.MatchPattern(false)))).ToArray();
    }
    private static IEnumerable<NameIndexRule> Expand(NameIndexRule rule)
    {
        // A bounded inclusion limits its subtree; later child rules may restore deeper entries.
        if (rule.Include && rule.Depth is { } depth && rule.Directory.Length>0 && !rule.ExactFile && rule.RawPattern.Length==0)
        {
            var beyond=NameIndexRule.BelowDepth(rule.Directory, depth);
            if(rule.Affects(false))
            {
                var files=rule.Extensions.Length>0||rule.NoExtension?"^(?="+(rule with{Directory="",Depth=null}).MatchPattern(false)+")"+beyond[1..]:beyond;
                yield return rule with{Include=false,Depth=null,RawPattern=files,Content="keep",FilesOnly=true,FoldersOnly=false};
            }
            if(rule.Affects(true))yield return rule with{Include=false,Depth=null,RawPattern=beyond,Content="keep",FilesOnly=false,FoldersOnly=true,
                Origin=rule.Affects(false)?"virtual:subtree-boundary":"virtual:folder-boundary"};
        }
        yield return rule;
    }
    public bool? Decide(string path, bool folder)
    {
        for (var i = matchers.Length - 1; i >= 0; i--)
            if (matchers[i].Rule.Affects(folder) && (folder ? matchers[i].Folder : matchers[i].File).IsMatch(path)) return matchers[i].Rule.Include;
        return null;
    }
    public NameIndexRule? ContentRule(string path)
    {
        if (Decide(path,false)==false) return null;
        for(var i=contentMatchers.Length-1;i>=0;i--)if(contentMatchers[i].Matcher.IsMatch(path))return contentMatchers[i].Rule;
        return null;
    }
    public bool CanReach(string path)
    {
        if (Decide(path,true)!=false || Decide(path,false)!=false) return true;
        return Rules.Any(x=>x.Include && x.Directory.Length>0 && FilePaths.Within(x.ExactFile ? Path.GetDirectoryName(x.Directory)! : x.Directory,path));
    }

    public string DeniedPattern(bool folder)
    {
        var branches = DeniedBranches(folder);
        return branches.Count == 0 ? "" : "^(?:" + string.Join('|', branches) + ")$";
    }

    internal List<string> DeniedBranches(bool folder)
    {
        var branches = new List<string>();
        for (var i = 0; i < operations.Length; i++)
        {
            var rule = operations[i];
            if (rule.Include || !rule.Affects(folder)) continue;
            // A finite exclusion must leave ancestors indexed so deeper, unaffected entries remain reachable.
            if (folder && rule.Depth!=null) continue;
            if(folder && rule.FoldersOnly && rule.Origin is not ("native:folder" or "virtual:subtree-boundary"))continue;
            var allows = operations.Skip(i + 1).Where(x => x.Include && x.Id!=rule.Id &&
                (rule.Directory.Length==0||x.Directory.Length==0||FilePaths.Within(rule.Directory,x.Directory)||FilePaths.Within(x.Directory,rule.Directory))).ToArray();
            if (folder && allows.Any(x=>x.Directory.Length==0)) continue;
            var exceptions = allows.Where(x => x.Affects(folder)).Select(x => x.MatchPattern(folder)).ToList();
            if (folder)
            {
                // Keep ancestors traversable when restoring a descendant of an excluded directory.
                foreach (var allow in allows.Where(x => x.Directory.Length > 0))
                {
                    if (!allow.ExactFile) exceptions.Add((allow with{Extensions="",NoExtension=false}).MatchPattern(true));
                    for (var path = allow.ExactFile ? Path.GetDirectoryName(allow.Directory) : allow.Directory; !string.IsNullOrEmpty(path); path = Path.GetDirectoryName(path))
                        exceptions.Add("^" + NameIndexRule.Escape(path.TrimEnd('\\')) + @"\\?$");
                }
            }
            branches.Add("(?=" + rule.MatchPattern(folder) + ")" + (exceptions.Count == 0 ? "" : "(?!(?:" + string.Join('|', exceptions.Distinct(StringComparer.OrdinalIgnoreCase)) + "))") + ".*");
        }
        return branches;
    }

    private static string Term(NameIndexRule rule)
    {
        var kind = rule.FoldersOnly ? "folder:" : rule.FilesOnly ? "file:" : "";
        if (rule.Directory.Length == 0 && rule.RawPattern.Length == 0 && rule.Depth==null)
        {
            if (rule.NoExtension) return kind + "ext:";
            if (rule.Extensions.Length > 0) return kind + "ext:" + string.Join(';',rule.Extensions.Split(' ').Select(x=>x.TrimStart('.')));
        }
        if (!rule.FilesOnly && !rule.FoldersOnly && (rule.Extensions.Length>0 || rule.NoExtension || rule.FilePatternOverride.Length>0))
            return "<file:path:regex:\""+rule.MatchPattern(false)+"\"|folder:path:regex:\""+rule.MatchPattern(true)+"\">";
        return kind + "path:regex:\"" + rule.MatchPattern(rule.FoldersOnly) + "\"";
    }
    public string OverlaySearch(string baseline,IEnumerable<string>? roots = null)
    {
        if (operations.Length == 0) return baseline;
        if(RequiresClientFiltering && roots!=null)return CandidateSearch(baseline,roots);
        // Include: E OR rule. Exclude: E AND NOT rule. Each predicate appears once,
        // preserving last-operation precedence without quadratic suffix duplication.
        var groups=new List<(bool Include,List<string> Terms)>();
        foreach(var operation in operations)
        {
            if(groups.Count==0 || groups[^1].Include!=operation.Include)groups.Add((operation.Include,[]));
            groups[^1].Terms.Add(Term(operation));
        }
        var expression=new System.Text.StringBuilder();expression.Append('<',groups.Count).Append(baseline);
        foreach(var group in groups)
            expression.Append(group.Include?"|<":" !<").Append(string.Join('|',group.Terms)).Append(">>");
        return expression.ToString();
    }
    private string CandidateSearch(string baseline,IEnumerable<string> roots)
    {
        // Query a compact superset, then apply Decide() to retrieved rows. Native result
        // ordering and paging remain global; only the conservative total is an upper bound.
        var candidates=Rules.Where(r=>r.NameEffect&&r.Include).Select(r=>r with{Depth=null}).ToList();
        foreach(var root in roots)
            foreach(var folder in new[]{false,true})
                if(!operations.Any(r=>!r.Include&&r.Affects(folder)&&!r.ExactFile&&r.Depth==null&&r.RawPattern.Length==0&&
                    r.Extensions.Length==0&&!r.NoExtension&&(r.Directory.Length==0||FilePaths.Within(root,r.Directory))))
                    candidates.Add(new(Guid.NewGuid().ToString("N"),true,root,FilesOnly:!folder,FoldersOnly:folder));
        var terms=candidates.Where(r=>r.RawPattern.Length>0||r.ExactFile).Select(Term).ToList();
        var structured=candidates.Where(r=>r.RawPattern.Length==0&&!r.ExactFile).SelectMany(r=>new[]{false,true}
            .Where(r.Affects).Select(folder=>r with{FilesOnly=!folder,FoldersOnly=folder,Extensions=folder?"":r.Extensions,NoExtension=!folder&&r.NoExtension}));
        foreach(var group in structured.GroupBy(r=>(r.FilesOnly,r.FoldersOnly,r.Extensions,r.NoExtension)))
        {
            var directories=group.Select(r=>r.Directory).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
            var prefix=directories.Contains("")?"":" <"+string.Join('|',directories.Where(p=>!directories.Any(a=>!a.Equals(p,StringComparison.OrdinalIgnoreCase)&&FilePaths.Within(p,a)))
                .Select(p=>"path:regex:\"^"+NameIndexRule.Escape(p.TrimEnd('\\'))+"(?:\\\\|$)\""))+">";
            var types=group.Key.FoldersOnly?"":group.Key.NoExtension?" ext:":group.Key.Extensions.Length>0?
                " ext:"+string.Join(';',group.Key.Extensions.Split(' ').Select(x=>x.TrimStart('.'))):"";
            terms.Add("<"+(group.Key.FoldersOnly?"folder:":"file:")+prefix+types+">");
        }
        if(terms.Count==0)return "regex:\"(?!)\"";
        var candidate="<"+baseline+"> <"+string.Join('|',terms)+">";
        var lastInclude=Array.FindLastIndex(operations,r=>r.Include);
        var finalExcludes=operations.Skip(lastInclude+1).Where(r=>!r.Include&&r.Directory.Length>0&&r.RawPattern.Length==0&&
            r.Depth==null&&r.Extensions.Length==0&&!r.NoExtension).Select(Term).Distinct().ToArray();
        return finalExcludes.Length==0?candidate:candidate+" !<"+string.Join('|',finalExcludes)+">";
    }
}

public sealed partial class IndexStore
{
    private NameIndexPolicy nameIndexPolicy = new([]);
    public NameIndexPolicy NameIndexPolicy { get => Volatile.Read(ref nameIndexPolicy); set => Volatile.Write(ref nameIndexPolicy, value); }
    public bool IsNameEntryAllowed(string path, bool directory) => !FilePaths.Within(path, DataDirectory) &&
        (NameIndexPolicy.Decide(path, directory) ?? (NameIndexPolicy.Unified || IsEntryAllowed(path, directory)));
}
