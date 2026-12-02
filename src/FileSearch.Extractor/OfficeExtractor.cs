using System.Globalization;
using System.IO.Compression;
using System.Xml;
using DocumentFormat.OpenXml.Packaging;
using FileSearch.Contracts;

namespace FileSearch.Extractor;

public static partial class DocumentExtractor
{
    private const int MaxOfficeSections = 2000;
    private const int MaxSpreadsheetCells = 1_000_000;
    private const int MaxSharedStrings = 200_000;
    private const int MaxSharedStringCharacters = 8_000_000;
    private sealed record OfficeSection(string Name, string RelationshipId);

    private static bool IsSpreadsheet(string ns) => ns is
        "http://schemas.openxmlformats.org/spreadsheetml/2006/main" or "http://purl.oclc.org/ooxml/spreadsheetml/main";
    private static bool IsPresentation(string ns) => ns is
        "http://schemas.openxmlformats.org/presentationml/2006/main" or "http://purl.oclc.org/ooxml/presentationml/main";
    private static bool IsDrawing(string ns) => ns is
        "http://schemas.openxmlformats.org/drawingml/2006/main" or "http://purl.oclc.org/ooxml/drawingml/main";

    private static void CheckOfficePackage(Stream stream, ExtractionRequest request)
    {
        using (var zip = new ZipArchive(stream, ZipArchiveMode.Read, leaveOpen: true))
        {
            if (zip.Entries.Count > request.MaxZipEntries) throw new QuotaException("Office 包条目超过上限。");
            long expanded = 0;
            foreach (var entry in zip.Entries)
            {
                if (!entry.FullName.EndsWith(".xml", StringComparison.OrdinalIgnoreCase) &&
                    !entry.FullName.EndsWith(".rels", StringComparison.OrdinalIgnoreCase)) continue;
                expanded = checked(expanded + entry.Length);
                if (expanded > request.MaxXmlBytes) throw new QuotaException("Office 声明的 XML／关系展开总量超过上限。");
            }
        }
        stream.Position = 0;
    }

    private static void ReadOfficePart(OpenXmlPart part, XmlBudget budget, ExtractionRequest request, Action<XmlReader> read)
    {
        using var stream = part.GetStream(FileMode.Open, FileAccess.Read);
        using var counted = new CountedStream(stream, budget);
        using var xml = XmlReader.Create(counted, new XmlReaderSettings
        {
            DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null,
            MaxCharactersInDocument = request.MaxXmlBytes
        });
        read(xml);
    }

    private static string RelationshipId(XmlReader reader) =>
        reader.GetAttribute("id", "http://schemas.openxmlformats.org/officeDocument/2006/relationships") ??
        reader.GetAttribute("id", "http://purl.oclc.org/ooxml/officeDocument/relationships") ??
        throw new InvalidDataException("Office 文档缺少内部部件关系。");

    private static string ReadXlsx(Stream stream, ExtractionRequest request, LimitedText output)
    {
        CheckOfficePackage(stream, request);
        using var document = SpreadsheetDocument.Open(stream, false,
            new OpenSettings { AutoSave = false, MaxCharactersInPart = request.MaxXmlBytes });
        var workbook = document.WorkbookPart ?? throw new InvalidDataException("XLSX 缺少工作簿。");
        var budget = new XmlBudget(request.MaxXmlBytes);
        var sheets = new List<OfficeSection>();
        ReadOfficePart(workbook, budget, request, xml =>
        {
            while (xml.Read())
            {
                if (xml.NodeType != XmlNodeType.Element || !IsSpreadsheet(xml.NamespaceURI) || xml.LocalName != "sheet") continue;
                sheets.Add(new(xml.GetAttribute("name") ?? "", RelationshipId(xml)));
                if (sheets.Count > MaxOfficeSections) break;
            }
        });
        var strings = new List<string>();
        if (workbook.SharedStringTablePart is { } sharedPart)
        {
            var characters = 0;
            ReadOfficePart(sharedPart, budget, request, xml =>
            {
                while (xml.Read())
                {
                    if (xml.NodeType != XmlNodeType.Element || !IsSpreadsheet(xml.NamespaceURI) || xml.LocalName != "si") continue;
                    if (strings.Count == MaxSharedStrings) throw new QuotaException("XLSX 共享字符串超过 200,000 项。");
                    var text = ReadOfficeRichText(xml, request.MaxCharacters);
                    characters = checked(characters + text.Length);
                    if (characters > MaxSharedStringCharacters) throw new QuotaException("XLSX 共享字符串缓存超过 800 万字符。");
                    strings.Add(text);
                }
            });
        }
        var cells = 0;
        string reason = sheets.Count > MaxOfficeSections ? "仅处理前 2,000 张工作表。" : "";
        foreach (var sheet in sheets.Take(MaxOfficeSections))
        {
            if (output.Truncated) break;
            output.Append(sheet.Name); output.Append("\n");
            if (workbook.GetPartById(sheet.RelationshipId) is not WorksheetPart worksheet)
            {
                reason = "部分工作表类型没有可读取的单元格正文，仅索引工作表名称。";
                continue;
            }
            var cellLimit = false;
            ReadOfficePart(worksheet, budget, request, xml =>
            {
                // Walk actual cells, never the declared used range of a sparse sheet.
                while (!output.Truncated && xml.Read())
                {
                    if (!IsSpreadsheet(xml.NamespaceURI)) continue;
                    if (xml.NodeType == XmlNodeType.Element && xml.LocalName == "c")
                    {
                        if (++cells > MaxSpreadsheetCells) { cellLimit = true; break; }
                        output.Append(ReadSpreadsheetCell(xml, strings, request.MaxCharacters));
                        output.Append("\t");
                    }
                    else if (xml.NodeType == XmlNodeType.EndElement && xml.LocalName == "row") output.Append("\n");
                }
            });
            output.Append("\n");
            if (cellLimit) return "已处理前 1,000,000 个实际单元格，其余未索引。";
        }
        return reason;
    }

    private static string ReadSpreadsheetCell(XmlReader source, IReadOnlyList<string> shared, int limit)
    {
        var type = source.GetAttribute("t");
        string? value = null;
        var inline = "";
        using var xml = source.ReadSubtree();
        xml.Read();
        while (!xml.EOF)
        {
            if (xml.NodeType == XmlNodeType.Element && IsSpreadsheet(xml.NamespaceURI))
            {
                if (xml.LocalName == "v") { value = xml.ReadElementContentAsString(); continue; }
                if (xml.LocalName == "is") inline = ReadOfficeRichText(xml, limit);
                // Formula expressions are deliberately ignored. Only the stored result is used.
            }
            xml.Read();
        }
        if (type == "inlineStr") return inline;
        if (string.IsNullOrEmpty(value)) return "";
        if (type == "s")
        {
            if (!int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var index) || index < 0 || index >= shared.Count)
                throw new InvalidDataException("XLSX 单元格引用了无效的共享字符串。");
            return shared[index];
        }
        return type == "b" ? value switch { "0" => "FALSE", "1" => "TRUE", _ => throw new InvalidDataException("XLSX 布尔单元格值无效。") } : value;
    }

    private static string ReadOfficeRichText(XmlReader source, int limit)
    {
        var text = new LimitedText(limit);
        using var xml = source.ReadSubtree();
        xml.Read();
        while (!text.Truncated && !xml.EOF)
        {
            if (xml.NodeType == XmlNodeType.Element && IsSpreadsheet(xml.NamespaceURI))
            {
                // Phonetic guides are annotations, not the visible cell text.
                if (xml.LocalName == "rPh") { xml.Skip(); continue; }
                if (xml.LocalName == "t") { text.Append(xml.ReadElementContentAsString()); continue; }
            }
            xml.Read();
        }
        return text.Finish();
    }

    private static string ReadPptx(Stream stream, ExtractionRequest request, LimitedText output)
    {
        CheckOfficePackage(stream, request);
        using var document = PresentationDocument.Open(stream, false,
            new OpenSettings { AutoSave = false, MaxCharactersInPart = request.MaxXmlBytes });
        var presentation = document.PresentationPart ?? throw new InvalidDataException("PPTX 缺少演示文稿。");
        var budget = new XmlBudget(request.MaxXmlBytes);
        var slides = new List<string>();
        ReadOfficePart(presentation, budget, request, xml =>
        {
            while (xml.Read())
            {
                if (xml.NodeType != XmlNodeType.Element || !IsPresentation(xml.NamespaceURI) || xml.LocalName != "sldId") continue;
                slides.Add(RelationshipId(xml));
                if (slides.Count > MaxOfficeSections) break;
            }
        });
        foreach (var id in slides.Take(MaxOfficeSections))
        {
            if (output.Truncated) break;
            if (presentation.GetPartById(id) is not SlidePart slide) throw new InvalidDataException("PPTX 幻灯片关系类型不正确。");
            ReadPresentationText(slide, budget, request, output, notes: false);
            if (!output.Truncated && slide.NotesSlidePart is { } notes)
                ReadPresentationText(notes, budget, request, output, notes: true);
            output.Append("\n");
        }
        return slides.Count > MaxOfficeSections ? "仅处理前 2,000 张幻灯片及其备注。" : "";
    }

    private static void ReadPresentationText(OpenXmlPart part, XmlBudget budget, ExtractionRequest request, LimitedText output, bool notes)
    {
        ReadOfficePart(part, budget, request, xml =>
        {
            var shapeDepth = -1;
            var excludedShape = false;
            xml.Read();
            while (!output.Truncated && !xml.EOF)
            {
                if (notes && IsPresentation(xml.NamespaceURI))
                {
                    if (xml.NodeType == XmlNodeType.Element && xml.LocalName == "sp") { shapeDepth = xml.Depth; excludedShape = false; }
                    if (xml.NodeType == XmlNodeType.Element && xml.LocalName == "ph" && shapeDepth >= 0 &&
                        xml.GetAttribute("type") is "sldImg" or "sldNum" or "hdr" or "ftr" or "dt") excludedShape = true;
                    if (xml.NodeType == XmlNodeType.EndElement && xml.LocalName == "sp" && xml.Depth == shapeDepth)
                    { shapeDepth = -1; excludedShape = false; }
                }
                if (!excludedShape && IsDrawing(xml.NamespaceURI))
                {
                    if (xml.NodeType == XmlNodeType.Element && xml.LocalName == "t")
                    { output.Append(xml.ReadElementContentAsString()); continue; }
                    if ((xml.NodeType == XmlNodeType.EndElement && xml.LocalName is "p" or "tc") ||
                        (xml.NodeType == XmlNodeType.Element && xml.LocalName is "br" or "tab")) output.Append("\n");
                }
                xml.Read();
            }
        });
        output.Append("\n");
    }
}
