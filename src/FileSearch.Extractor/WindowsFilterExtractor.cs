using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using FileSearch.Contracts;

namespace FileSearch.Extractor;

public static partial class DocumentExtractor
{
    private sealed class FilterFailure(string state, string message) : Exception(message)
    { public string State { get; } = state; }

    [SupportedOSPlatform("windows")]
    private static string ReadWindowsFilter(string path, Stream source, LimitedText output, bool validatedPackage = false)
    {
        if (!validatedPackage) ValidateFilterHeader(path, source);
        var registration = WindowsFilterCatalog.Describe(Path.GetExtension(path).ToLowerInvariant());
        if (!registration.Registered) throw new FilterFailure("unavailable", registration.Message);
        var initialized = false;
        NativeFilter? filter = null;
        try
        {
            var com = CoInitializeEx(IntPtr.Zero, 0); // This call and all filter calls stay on the same thread.
            if (com >= 0) initialized = true;
            else if (com != unchecked((int)0x80010106)) CheckFilterResult(com, "初始化 COM"); // Existing STA is also valid.
            CheckFilterResult(LoadIFilter(path, IntPtr.Zero, out filter), "加载解析器");
            if (filter == null) throw new FilterFailure("unavailable", "系统没有返回可用的 IFilter。");
            var contents = new FullPropertySpec
            {
                PropertySet = new Guid("b725f130-47ef-101a-a5f1-02608c9eebac"),
                Property = new PropertySpec { Kind = 1, Value = new IntPtr(19) } // PID_STG_CONTENTS, not document metadata.
            };
            // Canonical paragraph/line/space boundaries; no hyperlinks or embedded-document extraction.
            // CANON_HYPHENS is omitted because it can introduce NULs for optional hyphens.
            CheckFilterResult(filter.Init(1 | 2 | 8 | 2048, 1, [contents], out _), "初始化解析器");
            var buffer = new char[4096];
            var chunk = new FilterChunk();
            string reason = "";
            for (var index = 0; index < 200_000 && !output.Truncated; index++)
            {
                // Keep the previous structure: CHUNK_NO_BREAK may reuse its property description.
                var result = filter.GetChunk(ref chunk);
                if (result == unchecked((int)0x80041700)) return reason; // FILTER_E_END_OF_CHUNKS
                if (result is unchecked((int)0x80041707) or unchecked((int)0x80041708))
                { reason = "部分嵌入内容或链接未提取，仅索引已返回的正文。"; continue; }
                CheckFilterResult(result, "读取文字块");
                if ((chunk.Flags & 1) == 0 || chunk.Attribute.PropertySet != contents.PropertySet ||
                    chunk.Attribute.Property.Kind != 1 || chunk.Attribute.Property.Value != new IntPtr(19)) continue;
                if (chunk.BreakType == 1) output.Append(" ");
                else if (chunk.BreakType >= 2) output.Append("\n");
                while (!output.Truncated)
                {
                    uint count = (uint)buffer.Length;
                    result = filter.GetText(ref count, buffer);
                    if (result is unchecked((int)0x80041701) or unchecked((int)0x80041705)) break;
                    CheckFilterResult(result, "读取正文");
                    if (count > buffer.Length) throw new FilterFailure("failed", "解析器返回的文字长度超过缓冲区。");
                    var length = (int)count;
                    while (length > 0 && buffer[length - 1] == '\0') length--;
                    for (var i = 0; i < length; i++)
                        if (buffer[i] is '\u2028' or '\u2029') buffer[i] = '\n';
                    output.Append(buffer.AsSpan(0, length));
                    if (result == 0x00041709) break; // FILTER_S_LAST_TEXT
                    if (count == 0) throw new FilterFailure("failed", "解析器未返回文字且未报告结束，已停止此文件。");
                }
            }
            return output.Truncated ? reason : "文字块达到 200,000 项上限，仅索引已提取部分。";
        }
        catch (COMException ex) { throw CreateFilterFailure(ex.HResult, "调用系统解析器"); }
        catch (DllNotFoundException) { throw new FilterFailure("unavailable", "Windows IFilter 系统组件不可用。"); }
        catch (EntryPointNotFoundException) { throw new FilterFailure("unavailable", "Windows IFilter 系统入口不可用。"); }
        catch (BadImageFormatException) { throw new FilterFailure("unavailable", "解析器组件位数不匹配或格式无效。"); }
        finally
        {
            try { if (filter != null && Marshal.IsComObject(filter)) Marshal.ReleaseComObject(filter); }
            finally { if (initialized) CoUninitialize(); }
        }
    }

    private static void ValidateFilterHeader(string path, Stream source)
    {
        if (Path.GetExtension(path).Equals(".eml", StringComparison.OrdinalIgnoreCase))
        {
            ValidateEmlHeader(source);
            return;
        }
        Span<byte> header = stackalloc byte[64];
        var length = source.Read(header); source.Position = 0;
        if (!Path.GetExtension(path).Equals(".rtf", StringComparison.OrdinalIgnoreCase))
        {
            if (!header[..length].StartsWith(new byte[] { 0xD0, 0xCF, 0x11, 0xE0, 0xA1, 0xB1, 0x1A, 0xE1 }))
                throw new InvalidDataException("DOC／XLS／PPT／MSG 文件头不是 OLE2 格式；可能是其他格式改名，本次不按文本读取。");
            return;
        }
        var offset = length >= 3 && header[..3].SequenceEqual(new byte[] { 0xEF, 0xBB, 0xBF }) ? 3 : 0;
        while (offset < length && header[offset] is 9 or 10 or 13 or 32) offset++;
        if (!header[offset..length].StartsWith("{\\rtf"u8))
            throw new InvalidDataException("RTF 文件头无效，本次不按普通文本索引。");
    }

    private static void ValidateEmlHeader(Stream source)
    {
        // Only identify the RFC-style header boundary here. MIME decoding belongs to the filter.
        // Do not demand Subject, From, Date or MIME-Version, or interpret the attachment tree.
        Span<byte> prefix = stackalloc byte[4096];
        var length = source.Read(prefix); source.Position = 0;
        var offset = length >= 3 && prefix[..3].SequenceEqual(new byte[] { 0xEF, 0xBB, 0xBF }) ? 3 : 0;
        var firstLine = prefix[offset..length];
        var end = firstLine.IndexOfAny((byte)'\r', (byte)'\n');
        if (end >= 0) firstLine = firstLine[..end];
        var separator = firstLine.IndexOf((byte)':');
        if (separator <= 0) throw new InvalidDataException("EML 未识别到有效邮件头，本次不按普通文本索引。");
        for (var i = 0; i < separator; i++)
            if (firstLine[i] is < 33 or > 126)
                throw new InvalidDataException("EML 邮件头字段名无效，本次不按普通文本索引。");
    }

    private static void CheckFilterResult(int result, string operation)
    { if (result < 0) throw CreateFilterFailure(result, operation); }

    private static FilterFailure CreateFilterFailure(int result, string operation)
    {
        var code = $"0x{unchecked((uint)result):X8}";
        return result switch
        {
            unchecked((int)0x8004170B) => new("password", $"{operation}：文档需要密码或受访问保护（{code}）。"),
            unchecked((int)0x80040154) or unchecked((int)0x800401F8) or unchecked((int)0x800401F9) or unchecked((int)0x800401E6)
                or unchecked((int)0x8007000B) or unchecked((int)0x800700C1)
                => new("unavailable", $"{operation}：未找到可用解析器，可能未注册或位数不匹配（{code}）。"),
            unchecked((int)0x80041703) or unchecked((int)0x80070005) => new("failed", $"{operation}：访问被拒绝（{code}）。"),
            unchecked((int)0x8004170C) => new("failed", $"{operation}：解析器不识别该文档格式（{code}）。"),
            unchecked((int)0x80041705) => new("no_text", $"{operation}：没有可提取文字（{code}）。"),
            _ => new("failed", $"{operation}失败（{code}）。")
        };
    }

    // ABI declarations follow the installed Windows SDK filter.h/ntquery.h; no third-party wrapper.
    [StructLayout(LayoutKind.Sequential)]
    private struct PropertySpec { public uint Kind; public IntPtr Value; }
    [StructLayout(LayoutKind.Sequential)]
    private struct FullPropertySpec { public Guid PropertySet; public PropertySpec Property; }
    [StructLayout(LayoutKind.Sequential)]
    private struct FilterChunk
    {
        public uint Id, BreakType, Flags, Locale;
        public FullPropertySpec Attribute;
        public uint SourceId, SourceStart, SourceLength;
    }
    [StructLayout(LayoutKind.Sequential)]
    private struct FilterRegion { public uint ChunkId, Start, Length; }

    [ComImport, Guid("89BCB740-6119-101A-BCB7-00DD010655AF"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface NativeFilter
    {
        [PreserveSig] int Init(uint flags, uint count,
            [In, MarshalAs(UnmanagedType.LPArray, SizeParamIndex = 1)] FullPropertySpec[] attributes, out uint outputFlags);
        [PreserveSig] int GetChunk([In, Out] ref FilterChunk chunk);
        [PreserveSig] int GetText(ref uint count,
            [Out, MarshalAs(UnmanagedType.LPArray, ArraySubType = UnmanagedType.U2, SizeParamIndex = 0)] char[] text);
        [PreserveSig] int GetValue(out IntPtr value);
        [PreserveSig] int BindRegion(FilterRegion region, ref Guid interfaceId, out IntPtr value);
    }

    [DllImport("query.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int LoadIFilter(string path, IntPtr outer,
        [MarshalAs(UnmanagedType.Interface)] out NativeFilter? filter);
    [DllImport("ole32.dll", ExactSpelling = true)]
    private static extern int CoInitializeEx(IntPtr reserved, uint mode);
    [DllImport("ole32.dll", ExactSpelling = true)]
    private static extern void CoUninitialize();
}
