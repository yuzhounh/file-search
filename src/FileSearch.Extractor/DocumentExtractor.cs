using System.IO.Compression;
using System.Text;
using System.Xml;
using System.Xml.Linq;
using DocumentFormat.OpenXml;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Wordprocessing;
using FileSearch.Contracts;
using UglyToad.PdfPig;
using UglyToad.PdfPig.DocumentLayoutAnalysis.TextExtractor;
using UglyToad.PdfPig.Exceptions;

namespace FileSearch.Extractor;

public static partial class DocumentExtractor
{
    private const string WordNamespace = "http://schemas.openxmlformats.org/wordprocessingml/2006/main";

    public static ExtractionResult Extract(ExtractionRequest request)
    {
        try
        {
            if (request.MaxCharacters is < 1 or > 2_000_000 || request.MaxFileBytes is < 1 or > 50 * 1024 * 1024
                || request.MaxPdfPages is < 1 or > 2000 || request.MaxXmlBytes is < 1 or > 64 * 1024 * 1024 || request.MaxZipEntries is < 1 or > 10_000)
                return new("failed", Reason: "无效的提取限额。");
            ValidatePath(request.Path, request.RootPath);
            var file = new FileInfo(request.Path);
            var size = file.Length;
            var modified = file.LastWriteTimeUtc.Ticks;
            if (size > request.MaxFileBytes) return new("skipped", Reason: "文件超过大小上限（默认 50 MiB）。");
            if (!ContentPolicy.Supported(request.Path, request.TextExtensions)) return new("skipped", Reason: "不在已启用的格式白名单中。");
            using var stream = new FileStream(request.Path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            var text = new LimitedText(request.MaxCharacters);
            string encoding = "", reason = "";
            switch (Path.GetExtension(request.Path).ToLowerInvariant())
            {
                case ".docx": ReadDocx(stream, request, text); break;
                case ".xlsx": reason = ReadXlsx(stream, request, text); break;
                case ".pptx": reason = ReadPptx(stream, request, text); break;
                case ".odt": case ".ods": case ".odp":
                    if (!OperatingSystem.IsWindows()) return new("unavailable", Reason: "OpenDocument 需要已注册的 Windows Office ODF 过滤器。");
                    CheckOpenDocumentPackage(stream, request);
                    reason = ReadWindowsFilter(request.Path, stream, text, validatedPackage: true); encoding = "Office ODF IFilter"; break;
                case ".epub": reason = ReadEpub(stream, request, text); break;
                case ".eml": case ".msg":
                    if (!OperatingSystem.IsWindows()) return new("unavailable", Reason: "邮件正文需要已注册的 Windows 邮件 IFilter。");
                    reason = ReadWindowsFilter(request.Path, stream, text); encoding = "Windows 邮件 IFilter"; break;
                case ".doc": case ".xls": case ".ppt": case ".rtf":
                    if (!OperatingSystem.IsWindows()) return new("unavailable", Reason: "旧 Office／RTF 的系统解析器仅支持 Windows。");
                    reason = ReadWindowsFilter(request.Path, stream, text); encoding = "Windows IFilter"; break;
                case ".pdf":
                    using (var pdf = PdfDocument.Open(stream))
                    {
                        var pages = Math.Min(pdf.NumberOfPages, request.MaxPdfPages);
                        for (var page = 1; page <= pages && !text.Truncated; page++)
                        {
                            text.Append(ContentOrderTextExtractor.GetText(pdf.GetPage(page)));
                            text.Append("\n");
                        }
                        if (pages < pdf.NumberOfPages) reason = $"仅处理前 {pages:N0} 页（达到页数上限）。";
                    }
                    break;
                default: encoding = ReadText(stream, request, text); break;
            }
            var body = text.Finish();
            if (body.Contains('\0')) return new("skipped", Reason: "解码后包含 NUL，未作为普通文本索引。", EncodingName: encoding);
            // Reject invalid Unicode instead of normalizing corrupt data into a hit.
            _ = body.Normalize(NormalizationForm.FormC);
            file.Refresh();
            if (!file.Exists || file.Length != size || file.LastWriteTimeUtc.Ticks != modified)
                return new("changed", Reason: "提取期间文件发生变化，重新排队。", Transient: true);
            if (text.Truncated) reason += "正文达到字符上限，仅索引已提取部分。";
            var state = text.Truncated || reason.Length > 0 ? "partial" : string.IsNullOrWhiteSpace(body) ? "no_text" : "ready";
            if (state == "no_text") reason = "无可提取文字；可能为空文档、图片页或缺少可用字符映射。";
            return new(state, body, reason, encoding, size, modified);
        }
        catch (PdfDocumentEncryptedException) { return new("password", Reason: "PDF 需要密码，本次不提取。"); }
        catch (FilterFailure ex) { return new(ex.State, Reason: ex.Message); }
        catch (QuotaException ex) { return new("skipped", Reason: ex.Message); }
        catch (DecoderFallbackException) { return new("failed", Reason: "文本编码无法严格解码，请在内容设置中指定编码。"); }
        catch (InvalidDataException ex) { return new("failed", Reason: $"文档格式无效或损坏：{ex.Message}"); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        { return new("failed", Reason: $"暂时无法读取：{ex.Message}", Transient: true); }
        catch (Exception ex) { return new("failed", Reason: $"提取失败：{ex.Message}"); }
    }

    private static void ValidatePath(string path, string root)
    {
        var relative = Path.GetRelativePath(Path.GetFullPath(root), Path.GetFullPath(path));
        if (Path.IsPathRooted(relative) || relative == ".." || relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal))
            throw new IOException("文件不在授权搜索范围内。");
        string? current = Path.GetFullPath(path);
        var rootKey = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
        while (current != null)
        {
            if ((File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0) throw new IOException("不跟随链接或重解析点读取正文。");
            if (string.Equals(Path.TrimEndingDirectorySeparator(current), rootKey, StringComparison.OrdinalIgnoreCase)) return;
            current = Path.GetDirectoryName(current);
        }
        throw new IOException("无法确定文件范围。");
    }

    private static string ReadText(Stream stream, ExtractionRequest request, LimitedText output)
    {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        var prefix = new byte[4];
        var count = stream.Read(prefix);
        stream.Position = 0;
        var bom = 0;
        Encoding encoding;
        var name = request.EncodingName;
        if (name != "auto") encoding = StrictEncoding(name);
        else if (count >= 4 && prefix.AsSpan(0, 4).SequenceEqual(new byte[] { 0xFF, 0xFE, 0, 0 })) { encoding = new UTF32Encoding(false, false, true); bom = 4; }
        else if (count >= 4 && prefix.AsSpan(0, 4).SequenceEqual(new byte[] { 0, 0, 0xFE, 0xFF })) { encoding = new UTF32Encoding(true, false, true); bom = 4; }
        else if (count >= 3 && prefix.AsSpan(0, 3).SequenceEqual(new byte[] { 0xEF, 0xBB, 0xBF })) { encoding = new UTF8Encoding(false, true); bom = 3; }
        else if (count >= 2 && prefix[0] == 0xFF && prefix[1] == 0xFE) { encoding = new UnicodeEncoding(false, false, true); bom = 2; }
        else if (count >= 2 && prefix[0] == 0xFE && prefix[1] == 0xFF) { encoding = new UnicodeEncoding(true, false, true); bom = 2; }
        else encoding = new UTF8Encoding(false, true);
        stream.Position = bom;
        try { ReadDecoded(stream, encoding, output); }
        catch (DecoderFallbackException) when (name == "auto" && bom == 0)
        {
            output.Clear();
            stream.Position = 0;
            encoding = StrictEncoding("gb18030");
            ReadDecoded(stream, encoding, output);
            return "gb18030（推测）";
        }
        return encoding.WebName + (name == "auto" && bom == 0 ? "（推测）" : "");
    }

    private static Encoding StrictEncoding(string name) => name switch
    {
        "utf-8" => new UTF8Encoding(false, true), "utf-16" => new UnicodeEncoding(false, false, true),
        "utf-16BE" => new UnicodeEncoding(true, false, true),
        "gb18030" => Encoding.GetEncoding("GB18030", EncoderFallback.ExceptionFallback, DecoderFallback.ExceptionFallback),
        _ => throw new ArgumentException("不支持的编码设置。")
    };

    private static void ReadDecoded(Stream stream, Encoding encoding, LimitedText output)
    {
        using var reader = new StreamReader(stream, encoding, detectEncodingFromByteOrderMarks: false, bufferSize: 8192, leaveOpen: true);
        var buffer = new char[8192];
        while (!output.Truncated)
        {
            var read = reader.Read(buffer, 0, buffer.Length);
            if (read == 0) break;
            output.Append(buffer.AsSpan(0, read));
        }
    }

    private static void ReadDocx(Stream stream, ExtractionRequest request, LimitedText output)
    {
        using (var zip = new ZipArchive(stream, ZipArchiveMode.Read, leaveOpen: true))
        {
            if (zip.Entries.Count > request.MaxZipEntries) throw new QuotaException("DOCX 包条目超过上限。");
            long declared = 0;
            foreach (var entry in zip.Entries.Where(e => e.FullName.EndsWith(".xml", StringComparison.OrdinalIgnoreCase)))
            {
                declared = checked(declared + entry.Length);
                if (declared > request.MaxXmlBytes) throw new QuotaException("DOCX 声明的 XML 展开总量超过上限。");
            }
        }
        stream.Position = 0;
        using var doc = WordprocessingDocument.Open(stream, false, new OpenSettings { AutoSave = false, MaxCharactersInPart = request.MaxXmlBytes });
        var main = doc.MainDocumentPart ?? throw new InvalidDataException("DOCX 缺少正文。");
        var parts = new List<OpenXmlPart> { main };
        parts.AddRange(main.HeaderParts);
        parts.AddRange(main.FooterParts);
        if (main.FootnotesPart != null) parts.Add(main.FootnotesPart);
        if (main.EndnotesPart != null) parts.Add(main.EndnotesPart);
        var budget = new XmlBudget(request.MaxXmlBytes);
        foreach (var part in parts)
        {
            if (output.Truncated) break;
            using var partStream = part.GetStream(FileMode.Open, FileAccess.Read);
            using var counted = new CountedStream(partStream, budget);
            using var reader = XmlReader.Create(counted, new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null, MaxCharactersInDocument = request.MaxXmlBytes });
            var excludedDepth = -1;
            reader.Read();
            while (!output.Truncated && !reader.EOF)
            {
                if (excludedDepth >= 0)
                {
                    if (reader.NodeType == XmlNodeType.EndElement && reader.Depth == excludedDepth) excludedDepth = -1;
                    reader.Read();
                    continue;
                }
                if (reader.NodeType == XmlNodeType.Element)
                {
                    if (IsWord(reader.NamespaceURI) && reader.LocalName is "del" or "moveFrom" && !reader.IsEmptyElement)
                        excludedDepth = reader.Depth;
                    else if ((IsWord(reader.NamespaceURI) && reader.LocalName == "r") || reader.NamespaceURI == "http://schemas.openxmlformats.org/markup-compatibility/2006" && reader.LocalName == "AlternateContent")
                    {
                        Walk((XElement)XNode.ReadFrom(reader), output);
                        continue;
                    }
                }
                else if (reader.NodeType == XmlNodeType.EndElement && IsWord(reader.NamespaceURI) && reader.LocalName is "p" or "tc") output.Append("\n");
                reader.Read();
            }
            output.Append("\n");
        }
    }

    private static bool IsWord(string ns) => ns == WordNamespace || ns == "http://purl.oclc.org/ooxml/wordprocessingml/main";

    private static void Walk(XElement? element, LimitedText output)
    {
        if (element == null || output.Truncated) return;
        if (element.Name.NamespaceName == "http://schemas.openxmlformats.org/markup-compatibility/2006" && element.Name.LocalName == "AlternateContent")
        {
            Walk(element.Elements().FirstOrDefault(x => x.Name.LocalName == "Fallback") ?? element.Elements().FirstOrDefault(x => x.Name.LocalName == "Choice"), output);
            return;
        }
        if (IsWord(element.Name.NamespaceName))
        {
            if (element.Name.LocalName is "del" or "moveFrom" or "delText" or "instrText" or "commentReference") return;
            if (element.Name.LocalName == "r" && element.Elements().Where(x => x.Name.LocalName == "rPr").Elements().Any(x => x.Name.LocalName is "vanish" or "webHidden"
                && !x.Attributes().Any(a => a.Name.LocalName == "val" && a.Value is "false" or "0" or "off"))) return;
            if (element.Name.LocalName == "t") { output.Append(element.Value); return; }
            if (element.Name.LocalName is "tab" or "br" or "cr") { output.Append("\n"); return; }
        }
        foreach (var child in element.Elements()) Walk(child, output);
        if (IsWord(element.Name.NamespaceName) && element.Name.LocalName is "p" or "tc") output.Append("\n");
    }

    private sealed class QuotaException(string message) : Exception(message);
    private sealed class XmlBudget(long limit) { public long Remaining = limit; }
    private sealed class CountedStream(Stream inner, XmlBudget budget) : Stream
    {
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));
        public override int Read(Span<byte> buffer)
        {
            var read = inner.Read(buffer);
            budget.Remaining -= read;
            if (budget.Remaining < 0) throw new QuotaException("文档实际文本／结构资源展开总量超过上限。");
            return read;
        }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    private sealed class LimitedText(int limit)
    {
        private readonly StringBuilder value = new();
        private int count;
        private char? high;
        public bool Truncated { get; private set; }
        public void Clear() { value.Clear(); count = 0; high = null; Truncated = false; }
        public void Append(string text) => Append(text.AsSpan());
        public void Append(ReadOnlySpan<char> text)
        {
            if (Truncated || text.Length == 0) return;
            if (high.HasValue) { text = string.Concat(high.Value.ToString(), text.ToString()).AsSpan(); high = null; }
            if (char.IsHighSurrogate(text[^1])) { high = text[^1]; text = text[..^1]; }
            Span<char> characters = stackalloc char[2];
            foreach (var rune in text.EnumerateRunes())
            {
                if (count == limit) { Truncated = true; high = null; break; }
                var length = rune.EncodeToUtf16(characters);
                value.Append(characters[..length]); count++;
            }
        }
        public string Finish()
        {
            if (high.HasValue && !Truncated) throw new DecoderFallbackException("未配对的 Unicode 代理字符。");
            return value.ToString().TrimStart('\uFEFF');
        }
    }
}
