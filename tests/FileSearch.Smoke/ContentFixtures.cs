using System.Security.Cryptography;
using System.Text;
using DocumentFormat.OpenXml;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Wordprocessing;

internal static class ContentFixtures
{
    public static void Docx(string path)
    {
        using var doc = WordprocessingDocument.Create(path, WordprocessingDocumentType.Document);
        var main = doc.AddMainDocumentPart();
        const string ns = "http://schemas.openxmlformats.org/wordprocessingml/2006/main";
        var xml = $$"""
            <w:document xmlns:w="{{ns}}" xmlns:v="urn:schemas-microsoft-com:vml" xmlns:mc="http://schemas.openxmlformats.org/markup-compatibility/2006" xmlns:w14="http://schemas.microsoft.com/office/word/2010/wordml">
            <w:body>
              <w:p><w:r><w:t>DOCX基</w:t></w:r><w:r><w:rPr><w:b/></w:rPr><w:t>金文字 共享标记</w:t></w:r></w:p>
              <w:tbl><w:tr><w:tc><w:p><w:r><w:t>表格内容</w:t></w:r></w:p></w:tc></w:tr></w:tbl>
              <w:p><w:del><w:r><w:delText>删除的禁用词</w:delText></w:r></w:del><w:ins><w:r><w:t>插入的保留词</w:t></w:r></w:ins>
                <w:r><w:rPr><w:vanish/></w:rPr><w:t>隐藏的禁用词</w:t></w:r>
                <w:r><w:instrText>字段指令禁用词</w:instrText></w:r><w:r><w:t>字段结果保留词</w:t></w:r>
                <w:r><w:pict><v:shape><v:textbox><w:txbxContent><w:p><w:r><w:t>文本框内容</w:t></w:r></w:p></w:txbxContent></v:textbox></v:shape></w:pict></w:r>
              </w:p>
              <mc:AlternateContent><mc:Choice Requires="w14"><w:p><w:r><w:t>另一分支禁用词</w:t></w:r></w:p></mc:Choice>
                <mc:Fallback><w:p><w:r><w:t>兼容分支文字</w:t></w:r></w:p></mc:Fallback></mc:AlternateContent>
            </w:body></w:document>
            """;
        main.FeedData(new MemoryStream(Encoding.UTF8.GetBytes(xml)));
        var header = main.AddNewPart<HeaderPart>();
        header.Header = new Header(new Paragraph(new Run(new Text("页眉内容"))));
        var footer = main.AddNewPart<FooterPart>();
        footer.Footer = new Footer(new Paragraph(new Run(new Text("页脚内容"))));
        var notes = main.AddNewPart<FootnotesPart>();
        notes.Footnotes = new Footnotes(new Footnote(new Paragraph(new Run(new Text("脚注内容")))) { Id = 1 });
        var endnotes = main.AddNewPart<EndnotesPart>();
        endnotes.Endnotes = new Endnotes(new Endnote(new Paragraph(new Run(new Text("尾注内容")))) { Id = 1 });
    }

    public static void UnicodePdf(string path)
    {
        const string left = "PDF正文基金论文";
        const string right = "Second column searchable";
        var all = left + right;
        var map = string.Join('\n', all.Distinct().Select(c => $"<{(int)c:X4}> <{(int)c:X4}>"));
        var cmap = $"/CIDInit /ProcSet findresource begin 12 dict begin begincmap /CIDSystemInfo << /Registry (Adobe) /Ordering (UCS) /Supplement 0 >> def /CMapName /Test def /CMapType 2 def 1 begincodespacerange <0000> <FFFF> endcodespacerange {all.Distinct().Count()} beginbfchar\n{map}\nendbfchar endcmap CMapName currentdict /CMap defineresource pop end end";
        string Hex(string value) => Convert.ToHexString(Encoding.BigEndianUnicode.GetBytes(value));
        var content = $"BT /F1 12 Tf 50 700 Td <{Hex(left)}> Tj ET BT /F1 12 Tf 300 650 Td <{Hex(right)}> Tj ET";
        WritePdf(path, [
            "<< /Type /Catalog /Pages 2 0 R >>", "<< /Type /Pages /Kids [3 0 R] /Count 1 >>",
            "<< /Type /Page /Parent 2 0 R /MediaBox [0 0 600 800] /Resources << /Font << /F1 5 0 R >> >> /Contents 4 0 R >>",
            PdfStream(content), "<< /Type /Font /Subtype /Type0 /BaseFont /STSong-Light /Encoding /Identity-H /DescendantFonts [6 0 R] /ToUnicode 7 0 R >>",
            "<< /Type /Font /Subtype /CIDFontType0 /BaseFont /STSong-Light /CIDSystemInfo << /Registry (Adobe) /Ordering (GB1) /Supplement 4 >> /FontDescriptor 8 0 R /DW 1000 >>",
            PdfStream(cmap), "<< /Type /FontDescriptor /FontName /STSong-Light /Flags 6 /FontBBox [0 -200 1000 900] /ItalicAngle 0 /Ascent 900 /Descent -200 /CapHeight 700 /StemV 80 >>"]);
    }

    public static void ImagePdf(string path) => WritePdf(path, [
        "<< /Type /Catalog /Pages 2 0 R >>", "<< /Type /Pages /Kids [3 0 R] /Count 1 >>",
        "<< /Type /Page /Parent 2 0 R /MediaBox [0 0 600 800] /Resources << /XObject << /I1 5 0 R >> >> /Contents 4 0 R >>",
        PdfStream("q 100 0 0 100 50 600 cm /I1 Do Q"),
        "<< /Type /XObject /Subtype /Image /Width 1 /Height 1 /ColorSpace /DeviceRGB /BitsPerComponent 8 /Length 3 >>\nstream\n\0\0\0\nendstream"]);

    // A minimal Standard Security Handler revision-2 fixture with a nonempty
    // user password. Hashes here construct the PDF format, not copy verification.
    public static void PasswordPdf(string path)
    {
        var padding = Convert.FromHexString("28BF4E5E4E758A4164004E56FFFA01082E2E00B6D0683E802F0CA9FE6453697A");
        byte[] Pad(string password) => Encoding.ASCII.GetBytes(password).Concat(padding).Take(32).ToArray();
        byte[] Rc4(byte[] key, byte[] data)
        {
            var state = Enumerable.Range(0, 256).Select(x => (byte)x).ToArray();
            var j = 0;
            for (var i = 0; i < 256; i++) { j = (j + state[i] + key[i % key.Length]) & 255; (state[i], state[j]) = (state[j], state[i]); }
            var result = new byte[data.Length]; var a = 0; j = 0;
            for (var i = 0; i < data.Length; i++) { a = (a + 1) & 255; j = (j + state[a]) & 255; (state[a], state[j]) = (state[j], state[a]); result[i] = (byte)(data[i] ^ state[(state[a] + state[j]) & 255]); }
            return result;
        }
        var owner = Rc4(MD5.HashData(Pad("owner"))[..5], Pad("secret"));
        var id = Convert.FromHexString("0102030405060708090A0B0C0D0E0F10");
        var key = MD5.HashData(Pad("secret").Concat(owner).Concat(BitConverter.GetBytes(-4)).Concat(id).ToArray())[..5];
        var user = Rc4(key, padding);
        var objectKey = MD5.HashData(key.Concat(new byte[] { 4, 0, 0, 0, 0 }).ToArray())[..10];
        var encrypted = Rc4(objectKey, Encoding.ASCII.GetBytes("BT /F1 12 Tf 50 700 Td (secret content) Tj ET"));
        var encryptedStream = $"<< /Length {encrypted.Length} >>\nstream\n{Encoding.Latin1.GetString(encrypted)}\nendstream";
        WritePdf(path, ["<< /Type /Catalog /Pages 2 0 R >>", "<< /Type /Pages /Kids [3 0 R] /Count 1 >>",
            "<< /Type /Page /Parent 2 0 R /MediaBox [0 0 600 800] /Resources << /Font << /F1 5 0 R >> >> /Contents 4 0 R >>", encryptedStream,
            "<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica >>",
            $"<< /Filter /Standard /V 1 /R 2 /Length 40 /O <{Convert.ToHexString(owner)}> /U <{Convert.ToHexString(user)}> /P -4 >>"],
            $"/Encrypt 6 0 R /ID [<{Convert.ToHexString(id)}> <{Convert.ToHexString(id)}>]");
    }

    private static string PdfStream(string content) => $"<< /Length {Encoding.ASCII.GetByteCount(content)} >>\nstream\n{content}\nendstream";
    private static void WritePdf(string path, string[] objects, string extraTrailer = "")
    {
        var text = new StringBuilder("%PDF-1.4\n");
        var offsets = new List<int> { 0 };
        for (var i = 0; i < objects.Length; i++)
        {
            offsets.Add(Encoding.Latin1.GetByteCount(text.ToString()));
            text.Append($"{i + 1} 0 obj\n{objects[i]}\nendobj\n");
        }
        var xref = Encoding.Latin1.GetByteCount(text.ToString());
        text.Append($"xref\n0 {objects.Length + 1}\n0000000000 65535 f \n");
        foreach (var offset in offsets.Skip(1)) text.Append($"{offset:0000000000} 00000 n \n");
        text.Append($"trailer\n<< /Size {objects.Length + 1} /Root 1 0 R {extraTrailer} >>\nstartxref\n{xref}\n%%EOF\n");
        File.WriteAllBytes(path, Encoding.Latin1.GetBytes(text.ToString()));
    }
}
