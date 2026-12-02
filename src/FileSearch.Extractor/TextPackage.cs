using System.IO.Compression;
using System.Text;
using System.Xml;
using System.Xml.Linq;
using FileSearch.Contracts;

namespace FileSearch.Extractor;

public static partial class DocumentExtractor
{
    private const long MaxPackageTextEntry = 8 * 1024 * 1024;

    /// <summary>Bounds local ZIP reads; never extracts files or resolves external XML resources.</summary>
    private sealed class TextPackage : IDisposable
    {
        private readonly ZipArchive zip;
        private readonly XmlBudget budget;
        public Dictionary<string, ZipArchiveEntry> Entries { get; } = new(StringComparer.Ordinal);

        public TextPackage(Stream source, ExtractionRequest request, string expectedMime)
        {
            zip = new ZipArchive(source, ZipArchiveMode.Read, leaveOpen: true);
            budget = new(request.MaxXmlBytes);
            try
            {
                if (zip.Entries.Count > request.MaxZipEntries) throw new QuotaException("文档包条目超过上限。");
                long declared = 0;
                foreach (var entry in zip.Entries)
                {
                    if (entry.FullName.EndsWith('/')) continue;
                    var path = ResolvePackagePath("", entry.FullName, decode: false);
                    if (!Entries.TryAdd(path, entry)) throw new InvalidDataException("文档包存在重复或歧义路径。");
                    if (IsPackageText(path))
                    {
                        declared = checked(declared + entry.Length);
                        if (declared > request.MaxXmlBytes) throw new QuotaException("文档包声明的文本／结构资源展开总量超过上限。");
                    }
                }
                var mime = Encoding.ASCII.GetString(ReadBytes("mimetype", 256)).Trim();
                if (mime != expectedMime) throw new InvalidDataException("包内 mimetype 与文件后缀不匹配。");
            }
            catch { zip.Dispose(); throw; }
        }

        public byte[] ReadBytes(string path, long limit = MaxPackageTextEntry)
        {
            if (!Entries.TryGetValue(path, out var entry)) throw new InvalidDataException($"文档包缺少资源：{path}");
            if (entry.Length > limit) throw new QuotaException($"文本／结构资源超过单项上限：{path}");
            using var input = entry.Open();
            using var output = new MemoryStream();
            var bytes = new byte[8192];
            int read;
            while ((read = input.Read(bytes)) > 0)
            {
                budget.Remaining -= read;
                if (budget.Remaining < 0) throw new QuotaException("文档实际文本／结构资源展开总量超过上限。");
                if (output.Length + read > limit) throw new QuotaException($"文本／结构资源实际展开超过单项上限：{path}");
                output.Write(bytes, 0, read);
            }
            return output.ToArray();
        }

        public XDocument ReadXml(string path)
        {
            using var stream = new MemoryStream(ReadBytes(path));
            using var xml = XmlReader.Create(stream, SafePackageXmlSettings(MaxPackageTextEntry));
            return XDocument.Load(xml);
        }

        public void CheckXmlEntries(IReadOnlySet<string>? encrypted = null)
        {
            foreach (var (path, entry) in Entries)
            {
                if (!IsPackageXml(path) || encrypted?.Contains(path) == true) continue;
                // Stream-check the metadata the EPUB library/native filter can parse itself.
                // DTD declarations are ignored, and no external entities are resolved.
                using var input = entry.Open();
                using var counted = new CountedStream(input, budget);
                using var xml = XmlReader.Create(counted, SafePackageXmlSettings(budget.Remaining));
                while (xml.Read()) { }
            }
        }

        public void Dispose() => zip.Dispose();
    }

    private static XmlReaderSettings SafePackageXmlSettings(long limit) => new()
    {
        DtdProcessing = DtdProcessing.Ignore, XmlResolver = null,
        MaxCharactersInDocument = Math.Max(1, limit)
    };

    private static bool IsPackageXml(string path) => Path.GetExtension(path).ToLowerInvariant() is ".xml" or ".opf" or ".ncx" or ".smil";
    private static bool IsPackageText(string path) => IsPackageXml(path) || Path.GetExtension(path).ToLowerInvariant() is ".html" or ".htm" or ".xhtml";

    private static string ResolvePackagePath(string directory, string reference, bool decode = true)
    {
        var path = decode ? reference.Split('#', 2)[0] : reference;
        if (decode) path = Uri.UnescapeDataString(path);
        if (path.StartsWith('/') || path.Contains('\\') || path.Contains(':') || path.Contains('\0') || path.Contains('?'))
            throw new InvalidDataException("文档资源必须位于当前包内部，不能是外部地址或绝对路径。");
        var parts = directory.Split('/', StringSplitOptions.RemoveEmptyEntries).ToList();
        foreach (var part in path.Split('/', StringSplitOptions.RemoveEmptyEntries))
        {
            if (part == ".") continue;
            if (part == "..")
            {
                if (parts.Count == 0) throw new InvalidDataException("文档资源路径越出包根目录。");
                parts.RemoveAt(parts.Count - 1);
            }
            else parts.Add(part);
        }
        if (parts.Count == 0) throw new InvalidDataException("文档资源路径为空。");
        return string.Join('/', parts);
    }

    private static string PackageDirectory(string path) => path.LastIndexOf('/') is var index && index >= 0 ? path[..index] : "";

    private static void CheckOpenDocumentPackage(Stream source, ExtractionRequest request)
    {
        var expectedMime = Path.GetExtension(request.Path).ToLowerInvariant() switch
        {
            ".odt" => "application/vnd.oasis.opendocument.text",
            ".ods" => "application/vnd.oasis.opendocument.spreadsheet",
            ".odp" => "application/vnd.oasis.opendocument.presentation",
            _ => throw new InvalidDataException("不是受支持的 OpenDocument 类型。")
        };
        using var package = new TextPackage(source, request, expectedMime);
        var manifest = package.ReadXml("META-INF/manifest.xml");
        XNamespace ns = "urn:oasis:names:tc:opendocument:xmlns:manifest:1.0";
        var encrypted = new HashSet<string>(StringComparer.Ordinal);
        foreach (var entry in manifest.Descendants(ns + "file-entry").Where(x => x.Element(ns + "encryption-data") != null))
        {
            var path = (string?)entry.Attribute(ns + "full-path");
            if (path is null or "/" || path.EndsWith('/')) continue;
            encrypted.Add(ResolvePackagePath("", path));
        }
        if (encrypted.Contains("content.xml")) throw new FilterFailure("password", "OpenDocument 正文已加密，需要密码，本次不提取。");
        if (!package.Entries.ContainsKey("content.xml")) throw new InvalidDataException("OpenDocument 缺少 content.xml。");
        package.CheckXmlEntries(encrypted);
    }
}
