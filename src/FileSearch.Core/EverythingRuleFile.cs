using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace FileSearch.Core;

public sealed record EverythingRuleSnapshot(string Signature, NameIndexRule[] Rules, bool Unified = false,
    bool? AutoFixed = null, bool? AutoRemovable = null)
{
    [System.Text.Json.Serialization.JsonIgnore] public bool NeedsSave { get; init; }
}

public static class EverythingRuleFile
{
    public static readonly string[] Keys = ["exclude_list_enabled", "exclude_hidden_files_and_folders", "exclude_system_files_and_folders",
        "include_only_files", "exclude_files", "exclude_folders", "auto_include_fixed_volumes", "auto_include_removable_volumes",
        "auto_include_fixed_refs_volumes", "auto_include_removable_refs_volumes"];
    public static Dictionary<string, string> Values(string text)
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var active = false;
        foreach (var line in text.Split('\n').Select(x => x.TrimEnd('\r')))
        {
            if (line.Trim().StartsWith('[')) { active = line.Trim().Equals("[Everything]", StringComparison.OrdinalIgnoreCase); continue; }
            var split = line.IndexOf('=');
            if (active && split > 0 && Keys.Contains(line[..split], StringComparer.OrdinalIgnoreCase)) result[line[..split]] = line[(split + 1)..];
        }
        return result;
    }
    public static string Signature(string text)
    {
        var values = Values(text);
        foreach (var key in Keys) values.TryAdd(key,key == "exclude_list_enabled" || key.StartsWith("auto_include_fixed") ? "1" :
            key.StartsWith("exclude_hidden") || key.StartsWith("exclude_system") || key.StartsWith("auto_include_removable") ? "0" : "");
        values["exclude_folders"] = JsonSerializer.Serialize(SplitFolders(values["exclude_folders"]).ToArray());
        return JsonSerializer.Serialize(values.OrderBy(x => x.Key));
    }
    public static EverythingRuleSnapshot Load(string ini, string stateFile)
    {
        var signature = Signature(ini);
        if (File.Exists(stateFile))
        {
            var saved = JsonSerializer.Deserialize<EverythingRuleSnapshot>(File.ReadAllText(stateFile)) ?? throw new IOException("索引规则记录无法读取。");
            if (saved.Signature == signature) return saved;
            // An external name-index edit must not erase independently authorized content settings.
            if(saved.Unified)return new(signature,Import(ini).Concat(saved.Rules.Where(x=>x.Content!="keep")
                .Select(x=>x with{NameEffect=false})).ToArray(),true);
        }
        return new(signature, Import(ini));
    }

    public static NameIndexRule[] Import(string text)
    {
        var values = Values(text);
        if (values.GetValueOrDefault("exclude_list_enabled", "1") == "0") return [];
        var rules = new List<NameIndexRule>();
        foreach (var filter in values.GetValueOrDefault("exclude_files", "").Split(';', StringSplitOptions.RemoveEmptyEntries))
        {
            if (Regex.IsMatch(filter, @"^\*\.[a-zA-Z0-9]+$")) rules.Add(NameIndexRule.Create(false, "", filter[1..], true));
            else if (filter is "regex:^[^.]*$" or @"regex:^[^\.]*$") rules.Add(NameIndexRule.Create(false, "", "", true, true));
            else if (filter.StartsWith("regex:^") && filter.EndsWith(@"\\"))
            {
                var path = Regex.Unescape(filter[7..]);
                if (Path.IsPathFullyQualified(path) && NameIndexRule.Escape(path) == filter[7..]) rules.Add(NameIndexRule.Create(false, path, "", true));
                else rules.Add(PatternRule(filter, false));
            }
            else rules.Add(PatternRule(filter, false));
        }
        foreach (var filter in SplitFolders(values.GetValueOrDefault("exclude_folders", "")))
            rules.Add(Path.IsPathFullyQualified(filter) ? NameIndexRule.Create(false, filter, "", false) : PatternRule(filter, true));
        var only = values.GetValueOrDefault("include_only_files", "");
        if (only.Length > 0) rules.Add(new(Guid.NewGuid().ToString("N"), false, RawPattern: "^(?!(?:" +
            string.Join('|', only.Split(';', StringSplitOptions.RemoveEmptyEntries).Select(FilterPattern)) + ")).*$"));
        return rules.ToArray();
    }

    private static NameIndexRule PatternRule(string value, bool folders)
    {
        var pattern=FilterPattern(value);
        return new(Guid.NewGuid().ToString("N"),false,FilesOnly:!folders,RawPattern:pattern,Origin:folders?"native:folder":"",
            FilePatternOverride:folders?(pattern.EndsWith('$')?pattern[..^1]:pattern)+@"\\.+$":"");
    }
    public static string FilterPattern(string value)
    {
        if (value.StartsWith("regex:", StringComparison.OrdinalIgnoreCase))
        {
            var pattern = value[6..];
            // Everything matches name-only regexes against the leaf, path regexes against the full path.
            return pattern.Contains('\\') && (pattern.Contains(@"\\") || pattern.Contains(':')) ? pattern :
                @"^(?:.*\\)?(?:" + (pattern.StartsWith('^') ? pattern[1..] : @"[^\\]*" + pattern) + ")";
        }
        return "^" + (value.Contains('\\') ? "" : @"(?:.*\\)?") + NameIndexRule.Escape(value).Replace(@"\*", ".*").Replace(@"\?", ".") + "$";
    }
    private static IEnumerable<string> SplitFolders(string text)
    {
        // Everything's INI comma list doubles backslashes only inside quoted elements.
        foreach (Match match in Regex.Matches(text, "(?:^|,)(\"(?:\\\\.|[^\"])*\"|[^,]*)"))
        {
            var value = match.Groups[1].Value;
            if (value.StartsWith('"')) value = Regex.Replace(value[1..^1], @"\\(.)", "$1");
            if (value.Length > 0) yield return value;
        }
    }

    public static string Render(string original, IEnumerable<NameIndexRule> rules, bool? autoFixed = null, bool? autoRemovable = null)
    {
        var policy = new NameIndexPolicy(rules);
        // Everything can reject one large regex. Keep each exclusion and its later exceptions together.
        string[] Filters(bool folder) => policy.DeniedBranches(folder).Select(branch =>
        {
            var expression = "^" + branch + "$";
            _ = new Regex(expression, RegexOptions.IgnoreCase, TimeSpan.FromMilliseconds(200));
            return "regex:" + expression;
        }).ToArray();
        var files = Filters(false);
        var folders = Filters(true);
        var changes = new Dictionary<string, string> { ["exclude_list_enabled"] = "1", ["include_only_files"] = "",
            ["exclude_files"] = string.Join(';', files),
            ["exclude_folders"] = string.Join(',', folders.Select(FolderListValue)) };
        if(autoFixed is {} fixedValue)
            foreach(var key in new[]{"auto_include_fixed_volumes","auto_include_fixed_refs_volumes"})changes[key]=fixedValue?"1":"0";
        if(autoRemovable is {} removableValue)
            foreach(var key in new[]{"auto_include_removable_volumes","auto_include_removable_refs_volumes"})changes[key]=removableValue?"1":"0";
        var newline = original.Contains("\r\n") ? "\r\n" : "\n";
        var lines = original.Split(newline).ToList();
        var section = lines.FindIndex(x => x.Trim().Equals("[Everything]", StringComparison.OrdinalIgnoreCase));
        if (section < 0) throw new IOException("找不到 Everything 配置节。");
        var end = lines.FindIndex(section + 1, x => x.TrimStart().StartsWith('['));
        if (end < 0) end = lines.Count;
        foreach (var pair in changes)
        {
            var found = false;
            for (var i = section + 1; i < end; i++)
                if (lines[i].StartsWith(pair.Key + "=", StringComparison.OrdinalIgnoreCase)) { lines[i] = pair.Key + "=" + pair.Value; found = true; }
            if (!found) { lines.Insert(end++, pair.Key + "=" + pair.Value); }
        }
        return string.Join(newline, lines);
    }

    public static void WriteAtomic(string path, string text)
    {
        var temporary = path + ".filesearch-" + Guid.NewGuid().ToString("N") + ".tmp";
        try { File.WriteAllText(temporary, text, new UTF8Encoding(false)); File.Move(temporary, path, true); }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
    }
    private static string FolderListValue(string value) => "\"" + value.Replace("\\", "\\\\").Replace("\"", "\\\"") + "\"";
}
