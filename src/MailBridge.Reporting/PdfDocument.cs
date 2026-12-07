using System.Globalization;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;

namespace MailBridge.Reporting;

/// <summary>
/// A minimal PDF 1.4 file: A4 portrait pages whose content streams use only the standard Helvetica (F1) and
/// Helvetica-Bold (F2) fonts with WinAnsiEncoding, a classic cross-reference table and a trailer. Output is a
/// pure function of the page contents and the metadata: no clock, no random identifiers.
/// </summary>
public sealed class PdfDocument
{
    public const double PageWidth = 595.28;
    public const double PageHeight = 841.89;

    private readonly List<StringBuilder> _pages = [];

    public string Title { get; set; } = "";
    public string Producer { get; set; } = "";
    public DateTimeOffset Created { get; set; }
    public bool Compress { get; set; } = true;
    public int PageCount => _pages.Count;

    /// <summary>Add a page and return its content stream (PDF operators, ASCII only).</summary>
    public StringBuilder AddPage()
    {
        var sb = new StringBuilder();
        _pages.Add(sb);
        return sb;
    }

    public StringBuilder Page(int index) => _pages[index];

    public byte[] ToBytes()
    {
        using var ms = new MemoryStream();
        var offsets = new List<long>();
        var latin = Encoding.Latin1;

        void Raw(string s) { var b = latin.GetBytes(s); ms.Write(b, 0, b.Length); }
        void Begin(int number)
        {
            if (number != offsets.Count + 1) throw new InvalidOperationException("PDF objects must be written in order.");
            offsets.Add(ms.Position);
            Raw($"{number} 0 obj\n");
        }
        void Obj(int number, string body) { Begin(number); Raw(body); Raw("\nendobj\n"); }

        // Header; the second line marks the file as binary for transfer tools.
        Raw("%PDF-1.4\n%âãÏÓ\n");

        var n = Math.Max(1, _pages.Count);
        if (_pages.Count == 0) AddPage();
        const int firstPage = 6;
        var kids = string.Join(" ", Enumerable.Range(0, n).Select(i => $"{firstPage + i * 2} 0 R"));
        Obj(1, "<< /Type /Catalog /Pages 2 0 R >>");
        Obj(2, $"<< /Type /Pages /Kids [{kids}] /Count {n} >>");
        Obj(3, "<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica /Encoding /WinAnsiEncoding >>");
        Obj(4, "<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica-Bold /Encoding /WinAnsiEncoding >>");
        Obj(5, $"<< /Title {PdfText.Literal(Ascii(Title))} /Producer {PdfText.Literal(Ascii(Producer))} /Creator {PdfText.Literal(Ascii(Producer))} /CreationDate (D:{Created.ToUniversalTime().ToString("yyyyMMddHHmmss", CultureInfo.InvariantCulture)}Z) >>");

        var media = $"[0 0 {Num(PageWidth)} {Num(PageHeight)}]";
        for (var i = 0; i < n; i++)
        {
            var pageNo = firstPage + i * 2;
            Obj(pageNo, $"<< /Type /Page /Parent 2 0 R /MediaBox {media} /Resources << /ProcSet [/PDF /Text] /Font << /F1 3 0 R /F2 4 0 R >> >> /Contents {pageNo + 1} 0 R >>");
            var content = Encoding.ASCII.GetBytes(_pages[i].ToString());
            var data = Compress ? Deflate(content) : content;
            Begin(pageNo + 1);
            Raw(Compress ? $"<< /Length {data.Length} /Filter /FlateDecode >>\nstream\n" : $"<< /Length {data.Length} >>\nstream\n");
            ms.Write(data, 0, data.Length);
            Raw("\nendstream\nendobj\n");
        }

        // Identifier derived from the body, so equal reports are byte-identical and different ones differ.
        var id = Convert.ToHexString(SHA256.HashData(ms.GetBuffer().AsSpan(0, (int)ms.Length)), 0, 16);
        var xref = ms.Position;
        var size = offsets.Count + 1;
        Raw($"xref\n0 {size}\n");
        Raw("0000000000 65535 f \n");
        foreach (var offset in offsets) Raw(offset.ToString("D10", CultureInfo.InvariantCulture) + " 00000 n \n");
        Raw($"trailer\n<< /Size {size} /Root 1 0 R /Info 5 0 R /ID [<{id}> <{id}>] >>\nstartxref\n{xref}\n%%EOF\n");
        return ms.ToArray();
    }

    public static string Num(double value)
    {
        var s = Math.Round(value, 2).ToString("0.##", CultureInfo.InvariantCulture);
        return s == "-0" ? "0" : s;
    }

    internal static string Num3(double value) => Math.Round(value, 3).ToString("0.###", CultureInfo.InvariantCulture);

    private static string Ascii(string text)
    {
        var sb = new StringBuilder();
        foreach (var c in PdfText.Sanitise(text)) sb.Append(c is >= ' ' and <= '~' ? c : '?');
        return sb.ToString();
    }

    private static byte[] Deflate(byte[] content)
    {
        using var ms = new MemoryStream();
        using (var z = new ZLibStream(ms, CompressionLevel.Optimal, leaveOpen: true)) z.Write(content, 0, content.Length);
        return ms.ToArray();
    }
}
