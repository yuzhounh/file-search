using System.Text;
using System.Xml.Linq;
using HtmlAgilityPack;
using VersOne.Epub;
using VersOne.Epub.Options;
using FileSearch.Contracts;

namespace FileSearch.Extractor;

public static partial class DocumentExtractor
{
    private static string ReadEpub(Stream source, ExtractionRequest request, LimitedText output)
    {
        using var package = new TextPackage(source, request, "application/epub+zip");
        var encrypted = ReadEpubEncryption(package);
        var container = package.ReadXml("META-INF/container.xml");
        XNamespace containerNs = "urn:oasis:names:tc:opendocument:xmlns:container";
        var rootPath = (string?)container.Descendants(containerNs + "rootfile").FirstOrDefault()?.Attribute("full-path")
            ?? throw new InvalidDataException("EPUB 缺少 package 路径。");
        var packagePath = ResolvePackagePath("", rootPath);
        if (encrypted.Contains(packagePath)) throw new FilterFailure("password", "EPUB 结构文件受加密保护，本次不提取。");
        var contentDirectory = PackageDirectory(packagePath);
        var packageXml = package.ReadXml(packagePath);
        XNamespace opf = "http://www.idpf.org/2007/opf";
        var spineIds = packageXml.Descendants(opf + "itemref").Select(x => (string?)x.Attribute("idref")).ToHashSet();
        foreach (var item in packageXml.Descendants(opf + "item"))
        {
            var href = (string?)item.Attribute("href");
            var needed = spineIds.Contains((string?)item.Attribute("id")) ||
                ((string?)item.Attribute("properties") ?? "").Split(' ').Contains("nav");
            if (!needed || string.IsNullOrEmpty(href) || Uri.TryCreate(href, UriKind.Absolute, out _)) continue;
            if (encrypted.Contains(ResolvePackagePath(contentDirectory, href)))
                throw new FilterFailure("password", "EPUB 章节或导航正文受加密／DRM 保护，本次不提取。");
        }
        // Check XML structures before the library opens them, then let the library interpret EPUB semantics.
        package.CheckXmlEntries(encrypted);
        source.Position = 0;
        var options = new EpubReaderOptions();
        options.PackageReaderOptions.IgnoreMissingToc = true;
        options.ContentReaderOptions.IgnoreMissingFileError = true;
        options.SpineReaderOptions.IgnoreMissingContentFiles = true;
        options.SpineReaderOptions.IgnoreMissingManifestItems = true;
        options.SpineReaderOptions.SkipSpineItemsReferencingRemoteContent = true;
        using var book = EpubReader.OpenBook(source, options) ?? throw new InvalidDataException("EPUB 没有可读取的结构。");
        var spine = book.Schema.Package.Spine.Items;
        spine.RemoveAll(item => !item.IsLinear);
        var limited = spine.Count > 2000;
        if (limited) spine.RemoveRange(2000, spine.Count - 2000);
        var chapters = book.GetReadingOrder();
        string reason = limited ? "仅处理前 2,000 个主阅读章节。" : "";
        if (chapters.Count < spine.Count) reason += "部分章节缺失、位于远程或不是可读取的 HTML 正文。";
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var htmlFiles = book.Content.Html.Local.ToDictionary(x => x.Key, StringComparer.Ordinal);
        var missing = 0;
        var oversized = 0;
        foreach (var chapter in chapters)
        {
            if (output.Truncated) break;
            // References are resolved against OPF, not the system filesystem or network.
            var path = ResolvePackagePath(contentDirectory, chapter.Key);
            if (!seen.Add(path)) continue;
            if (encrypted.Contains(path)) throw new FilterFailure("password", "EPUB 正文资源受加密／DRM 保护，本次不提取。");
            if (!htmlFiles.ContainsKey(chapter.Key) || !package.Entries.TryGetValue(path, out var entry))
            { missing++; continue; }
            if (entry.Length > MaxPackageTextEntry)
            { oversized++; continue; }
            var bytes = package.ReadBytes(path);
            using var input = new MemoryStream(bytes);
            // EPUB HTML uses UTF-8/UTF-16. Preserve BOM-based decoding; don't guess ANSI encodings.
            using var reader = new StreamReader(input, new UTF8Encoding(false, true), detectEncodingFromByteOrderMarks: true);
            var html = new HtmlDocument { OptionMaxNestedChildNodes = 256, OptionUseIdAttribute = false };
            html.LoadHtml(reader.ReadToEnd());
            AppendEpubHtml(html.DocumentNode, output);
            output.Append("\n");
        }
        if (missing > 0) reason += $"{missing} 个本地章节缺失。";
        if (oversized > 0) reason += $"{oversized} 个章节超过 8 MiB，已跳过。";
        return reason;
    }

    private static HashSet<string> ReadEpubEncryption(TextPackage package)
    {
        var result = new HashSet<string>(StringComparer.Ordinal);
        if (!package.Entries.ContainsKey("META-INF/encryption.xml")) return result;
        var encryption = package.ReadXml("META-INF/encryption.xml");
        XNamespace ns = "http://www.w3.org/2001/04/xmlenc#";
        foreach (var item in encryption.Descendants(ns + "EncryptedData"))
        {
            var uri = (string?)item.Descendants(ns + "CipherReference").FirstOrDefault()?.Attribute("URI");
            if (string.IsNullOrEmpty(uri)) throw new InvalidDataException("EPUB 加密资源缺少路径。");
            var path = ResolvePackagePath("", uri);
            var algorithm = (string?)item.Element(ns + "EncryptionMethod")?.Attribute("Algorithm");
            var fontObfuscation = algorithm is "http://www.idpf.org/2008/embedding" or "http://ns.adobe.com/pdf/enc#RC";
            if (fontObfuscation && Path.GetExtension(path).ToLowerInvariant() is ".otf" or ".ttf" or ".woff" or ".woff2") continue;
            result.Add(path);
        }
        return result;
    }

    private static void AppendEpubHtml(HtmlNode root, LimitedText output)
    {
        var stack = new Stack<(HtmlNode Node, bool Exit)>();
        stack.Push((root, false));
        while (stack.TryPop(out var item) && !output.Truncated)
        {
            var node = item.Node;
            if (node.NodeType == HtmlNodeType.Comment) continue;
            if (node.NodeType == HtmlNodeType.Text)
            { output.Append(HtmlEntity.DeEntitize(((HtmlTextNode)node).Text)); continue; }
            var name = node.Name.ToLowerInvariant();
            if (name is "head" or "script" or "style" or "noscript" or "template" || node.Attributes["hidden"] != null) continue;
            var boundary = name is "p" or "div" or "section" or "article" or "li" or "tr" or "td" or "th"
                or "h1" or "h2" or "h3" or "h4" or "h5" or "h6" or "blockquote" or "pre" or "br" or "hr";
            if (boundary) output.Append("\n");
            if (item.Exit) continue;
            if (boundary) stack.Push((node, true));
            for (var i = node.ChildNodes.Count - 1; i >= 0; i--) stack.Push((node.ChildNodes[i], false));
        }
    }
}
