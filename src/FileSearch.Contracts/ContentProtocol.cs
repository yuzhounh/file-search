using System.Text;

namespace FileSearch.Contracts;

public static class ContentPolicy
{
    public const string Version = "2.0-openxml3.5.1-pdfpig0.1.16";
    public const string DefaultTextExtensions = ".txt .md .markdown .tex .bib .csv .tsv .json .jsonl .xml .yaml .yml .toml .ini .cfg .conf .log .rst .cs .py .r .js .jsx .ts .tsx .html .htm .css .scss .sql .c .cpp .h .hpp .java .go .rs .sh .ps1 .pdf .docx";
    // Newly supported formats are offered in settings but never added to existing scope permissions.
    public const string AvailableExtensions = DefaultTextExtensions + " .xlsx .pptx .doc .xls .ppt .rtf .odt .ods .odp .epub .eml .msg";
    public static string NormalizeExtensions(string value)
    {
        var extensions = value.Split([' ', ',', ';', '\r', '\n', '\t'], StringSplitOptions.RemoveEmptyEntries)
            .Select(x => x.Trim().ToLowerInvariant()).Distinct().Order().ToArray();
        if (extensions.Length > 100 || extensions.Any(x => x.Length is < 2 or > 16 || x[0] != '.' || !x[1..].All(char.IsAsciiLetterOrDigit)))
            throw new ArgumentException("纯文本扩展名须为 .txt 这样的形式，最多 100 项。");
        if (extensions.Any(x => x is ".exe" or ".dll" or ".zip" or ".db"))
            throw new ArgumentException("未支持的二进制格式不能作为文本扩展名。");
        return string.Join(' ', extensions);
    }
    public static bool IsText(string path, string extensions) => extensions.Split(' ', StringSplitOptions.RemoveEmptyEntries)
        .Contains(Path.GetExtension(path), StringComparer.OrdinalIgnoreCase);
    public static bool Supported(string path, string extensions) => IsText(path, extensions);
    public static string NormalizeText(string value) => value.Replace("\r\n", "\n").Replace('\r', '\n').Normalize(NormalizationForm.FormC).ToUpperInvariant();
    public static readonly string[] Encodings = ["auto", "utf-8", "gb18030", "utf-16", "utf-16BE"];
}

public sealed record ExtractionRequest(string RequestId, string Path, string RootPath, string TextExtensions,
    string EncodingName = "auto", int MaxCharacters = 2_000_000, long MaxFileBytes = 50 * 1024 * 1024,
    int MaxPdfPages = 2000, long MaxXmlBytes = 64 * 1024 * 1024, int MaxZipEntries = 10_000);
public sealed record ExtractionResult(string State, string Text = "", string Reason = "", string EncodingName = "",
    long SourceSize = -1, long SourceModified = -1, bool Transient = false);
public sealed record ExtractionResponse(string RequestId, ExtractionResult Result);
