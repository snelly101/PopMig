using System.Text;

namespace MailBridge.Reporting;

internal readonly record struct Rgb(double R, double G, double B)
{
    public static Rgb Hex(int rgb) => new(((rgb >> 16) & 255) / 255.0, ((rgb >> 8) & 255) / 255.0, (rgb & 255) / 255.0);
    public string Fill => $"{PdfDocument.Num3(R)} {PdfDocument.Num3(G)} {PdfDocument.Num3(B)} rg";
    public string Stroke => $"{PdfDocument.Num3(R)} {PdfDocument.Num3(G)} {PdfDocument.Num3(B)} RG";
}

internal sealed record PdfColumn(string Title, double Width, bool Right = false);

internal sealed record PdfRow(IReadOnlyList<string> Cells, string? Note = null, bool Bold = false);

/// <summary>Flowing page layout over <see cref="PdfDocument"/>: header band, footer, text, key/value blocks and tables.</summary>
internal sealed class PdfLayout
{
    public static readonly Rgb Navy = Rgb.Hex(0x0B1F3A);
    public static readonly Rgb Blue = Rgb.Hex(0x1E6BFF);
    public static readonly Rgb White = Rgb.Hex(0xFFFFFF);
    public static readonly Rgb Ink = Rgb.Hex(0x1A1F29);
    public static readonly Rgb Muted = Rgb.Hex(0x5B6472);
    public static readonly Rgb HeaderFill = Rgb.Hex(0xE4ECFA);
    public static readonly Rgb Zebra = Rgb.Hex(0xF4F6FA);
    public static readonly Rgb Hairline = Rgb.Hex(0xC9D1DE);

    public const double Left = 40;
    public const double Right = PdfDocument.PageWidth - 40;
    public const double Width = Right - Left;
    private const double BandHeight = 56;
    private const double Top = PdfDocument.PageHeight - BandHeight - 3 - 22;
    private const double Bottom = 58;

    private readonly PdfDocument _doc;
    private readonly string _bandRight;
    private readonly string _bandRightSub;
    private StringBuilder _ops = null!;

    public double Y { get; private set; }

    public PdfLayout(PdfDocument doc, string bandRight, string bandRightSub)
    {
        _doc = doc;
        _bandRight = PdfText.Sanitise(bandRight);
        _bandRightSub = PdfText.Sanitise(bandRightSub);
        NewPage();
    }

    private static string N(double v) => PdfDocument.Num(v);

    public void NewPage()
    {
        _ops = _doc.AddPage();
        var h = PdfDocument.PageHeight;
        Rect(0, h - BandHeight, PdfDocument.PageWidth, BandHeight, Navy);
        Rect(0, h - BandHeight - 3, PdfDocument.PageWidth, 3, Blue);
        Text(Left, h - 27, ReportModel.ProductName, true, 16, White);
        Text(Left, h - 43, ReportModel.ProductSubtitle, false, 9.5, White);
        TextRight(Right, h - 27, PdfText.Truncate(_bandRight, 220, true, 10), true, 10, White);
        TextRight(Right, h - 43, PdfText.Truncate(_bandRightSub, 220, false, 8.5), false, 8.5, White);
        Y = Top;
    }

    /// <summary>Footers need the page total, so they are added once the whole document is laid out.</summary>
    public void Finish(string generated, string reference)
    {
        generated = PdfText.Sanitise(generated);
        reference = PdfText.Sanitise(reference);
        for (var i = 0; i < _doc.PageCount; i++)
        {
            _ops = _doc.Page(i);
            Line(Left, 46, Right, 46, Blue, 0.75);
            var page = $"Page {i + 1} of {_doc.PageCount}";
            TextRight(Right, 33, page, false, 8, Muted);
            Text(Left, 33, PdfText.Truncate(generated, 230, false, 8), false, 8, Muted);
            var middle = PdfText.Truncate(reference, 190, false, 8);
            Text(Left + 240 + (190 - PdfText.Width(middle, false, 8)) / 2, 33, middle, false, 8, Muted);
        }
    }

    // ---- primitives ----------------------------------------------------------------------------------

    public void Rect(double x, double y, double w, double h, Rgb fill) =>
        _ops.Append(fill.Fill).Append('\n').Append($"{N(x)} {N(y)} {N(w)} {N(h)} re f\n");

    public void Line(double x1, double y1, double x2, double y2, Rgb colour, double width) =>
        _ops.Append(colour.Stroke).Append('\n').Append($"{N(width)} w {N(x1)} {N(y1)} m {N(x2)} {N(y2)} l S\n");

    /// <summary>Draw one line of already sanitised text with its baseline at y.</summary>
    public void Text(double x, double y, string text, bool bold, double size, Rgb colour)
    {
        if (text.Length == 0) return;
        _ops.Append("BT ").Append(colour.Fill).Append(bold ? " /F2 " : " /F1 ").Append(N(size)).Append(" Tf ")
            .Append(N(x)).Append(' ').Append(N(y)).Append(" Td ").Append(PdfText.Literal(text)).Append(" Tj ET\n");
    }

    public void TextRight(double right, double y, string text, bool bold, double size, Rgb colour) =>
        Text(right - PdfText.Width(text, bold, size), y, text, bold, size, colour);

    public void Need(double height)
    {
        if (Y - height < Bottom) NewPage();
    }

    public void Gap(double points) => Y -= points;

    // ---- blocks --------------------------------------------------------------------------------------

    public void Section(string title)
    {
        Need(70);
        Y -= 6;
        Text(Left, Y - 12, PdfText.Sanitise(title), true, 13, Navy);
        Y -= 18;
        Rect(Left, Y - 1.5, Width, 1.5, Blue);
        Y -= 12;
    }

    public void SubHeading(string title)
    {
        Need(44);
        Y -= 4;
        foreach (var line in PdfText.Wrap(PdfText.Sanitise(title), Width, true, 10, 2))
        {
            Text(Left, Y - 9, line, true, 10, Navy);
            Y -= 13;
        }
        Y -= 2;
    }

    public void Paragraph(string text, double size = 9, bool bold = false, Rgb? colour = null, double indent = 0)
    {
        var lineHeight = size * 1.35;
        foreach (var line in PdfText.Wrap(PdfText.Sanitise(text), Width - indent, bold, size))
        {
            Need(lineHeight);
            Text(Left + indent, Y - size, line, bold, size, colour ?? Ink);
            Y -= lineHeight;
        }
        Y -= 3;
    }

    public void Bullets(IEnumerable<string> items, double size = 9)
    {
        var lineHeight = size * 1.35;
        foreach (var item in items)
        {
            var first = true;
            foreach (var line in PdfText.Wrap(PdfText.Sanitise(item), Width - 14, false, size))
            {
                Need(lineHeight);
                if (first) Text(Left + 3, Y - size, "•", false, size, Blue);
                Text(Left + 14, Y - size, line, false, size, Ink);
                Y -= lineHeight;
                first = false;
            }
            Y -= 1.5;
        }
        Y -= 3;
    }

    public void KeyValues(IEnumerable<(string Key, string Value)> pairs, double keyWidth = 150, double size = 9)
    {
        var lineHeight = size * 1.4;
        foreach (var (key, value) in pairs)
        {
            var keyLines = PdfText.Wrap(PdfText.Sanitise(key), keyWidth - 8, true, size, 3);
            var valueLines = PdfText.Wrap(PdfText.Sanitise(value.Length == 0 ? "-" : value), Width - keyWidth, false, size, 12);
            var rows = Math.Max(keyLines.Count, valueLines.Count);
            Need(rows * lineHeight + 3);
            for (var i = 0; i < rows; i++)
            {
                if (i < keyLines.Count) Text(Left, Y - size, keyLines[i], true, size, Muted);
                if (i < valueLines.Count) Text(Left + keyWidth, Y - size, valueLines[i], false, size, Ink);
                Y -= lineHeight;
            }
            Line(Left, Y - 0.5, Right, Y - 0.5, Hairline, 0.3);
            Y -= 3;
        }
        Y -= 5;
    }

    /// <summary>A filled banner. The state is always spelt out in the text; colour only reinforces it.</summary>
    public void Banner(Rgb fill, string headline, string detail)
    {
        var detailLines = PdfText.Wrap(PdfText.Sanitise(detail), Width - 28, false, 9.5, 4);
        var height = 34 + detailLines.Count * 13 + 8;
        Need(height + 10);
        Rect(Left, Y - height, Width, height, fill);
        Rect(Left, Y - height, 6, height, Navy);
        // The headline is never cut: it shrinks until the whole state fits.
        headline = PdfText.Sanitise(headline);
        var headSize = 17.0;
        while (headSize > 9 && PdfText.Width(headline, true, headSize) > Width - 36) headSize -= 0.5;
        Text(Left + 18, Y - 25, PdfText.Truncate(headline, Width - 36, true, headSize), true, headSize, White);
        var y = Y - 42;
        foreach (var line in detailLines)
        {
            Text(Left + 18, y, line, false, 9.5, White);
            y -= 13;
        }
        Y -= height + 12;
    }

    /// <summary>A table whose column headers are repeated at the top of every page it runs on to.</summary>
    public void Table(IReadOnlyList<PdfColumn> columns, IEnumerable<PdfRow> rows, double size = 8, int maxCellLines = 8, string emptyText = "None.", double pad = 3)
    {
        var scale = Width / columns.Sum(c => c.Width);
        var widths = columns.Select(c => c.Width * scale).ToArray();
        var lineHeight = size * 1.3;
        var headerSize = Math.Min(size, 7.5);
        var headerLines = columns.Select((c, i) => PdfText.Wrap(PdfText.Sanitise(c.Title), widths[i] - pad * 2, true, headerSize, 3)).ToArray();
        var headerHeight = headerLines.Max(l => l.Count) * headerSize * 1.3 + pad * 2;

        void Header()
        {
            Rect(Left, Y - headerHeight, Width, headerHeight, HeaderFill);
            var x = Left;
            for (var i = 0; i < columns.Count; i++)
            {
                var y = Y - pad - headerSize;
                foreach (var line in headerLines[i])
                {
                    if (columns[i].Right) TextRight(x + widths[i] - pad, y, line, true, headerSize, Navy);
                    else Text(x + pad, y, line, true, headerSize, Navy);
                    y -= headerSize * 1.3;
                }
                x += widths[i];
            }
            Y -= headerHeight;
            Line(Left, Y, Right, Y, Blue, 0.75);
        }

        Need(headerHeight + lineHeight * 3 + pad * 2);
        Header();
        var index = 0;
        foreach (var row in rows)
        {
            var cells = new List<string>[columns.Count];
            for (var i = 0; i < columns.Count; i++)
            {
                var cell = PdfText.Sanitise(i < row.Cells.Count ? row.Cells[i] : "");
                // Right-aligned cells hold figures: they are never wrapped or cut (they shrink instead, below).
                cells[i] = columns[i].Right ? [cell.Replace('\n', ' ')] : PdfText.Wrap(cell, widths[i] - pad * 2, row.Bold, size, maxCellLines);
            }
            var note = string.IsNullOrEmpty(row.Note) ? [] : PdfText.Wrap(PdfText.Sanitise(row.Note), Width - pad * 2 - 8, false, size - 0.5, 14);
            var height = cells.Max(c => c.Count) * lineHeight + note.Count * lineHeight + pad * 2;
            if (Y - height < Bottom)
            {
                NewPage();
                Header();
            }
            if (index % 2 == 1) Rect(Left, Y - height, Width, height, Zebra);
            var x = Left;
            for (var i = 0; i < columns.Count; i++)
            {
                var y = Y - pad - size;
                foreach (var line in cells[i])
                {
                    if (columns[i].Right)
                    {
                        // A truncated figure would be a wrong figure: reduce the type size until it fits.
                        var fit = size;
                        while (fit > 3 && PdfText.Width(line, row.Bold, fit) > widths[i] - pad * 2) fit -= 0.25;
                        TextRight(x + widths[i] - pad, y, line, row.Bold, fit, Ink);
                    }
                    else Text(x + pad, y, line, row.Bold, size, Ink);
                    y -= lineHeight;
                }
                x += widths[i];
            }
            var noteY = Y - pad - size - cells.Max(c => c.Count) * lineHeight;
            foreach (var line in note)
            {
                Text(Left + pad + 8, noteY, line, false, size - 0.5, Muted);
                noteY -= lineHeight;
            }
            Y -= height;
            Line(Left, Y, Right, Y, Hairline, 0.3);
            index++;
        }
        if (index == 0)
        {
            Need(lineHeight + pad * 2);
            Text(Left + pad, Y - pad - size, PdfText.Sanitise(emptyText), false, size, Muted);
            Y -= lineHeight + pad * 2;
            Line(Left, Y, Right, Y, Hairline, 0.3);
        }
        Y -= 10;
    }
}
