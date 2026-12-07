using System.Globalization;
using System.Text;

namespace MailBridge.Reporting;

/// <summary>
/// WinAnsiEncoding (Windows-1252 as PDF defines it) and the Adobe AFM advance widths of the standard
/// Helvetica and Helvetica-Bold fonts for character codes 32–255, in 1/1000 of the font size.
/// </summary>
public static class PdfText
{
    /// <summary>Helvetica.afm widths for WinAnsi codes 32..255. Undefined codes use the bullet width (350), as viewers do.</summary>
    private static readonly ushort[] Regular =
    [
        // 32 space ! " # $ % & ' ( ) * + , - . /
        278, 278, 355, 556, 556, 889, 667, 191, 333, 333, 389, 584, 278, 333, 278, 278,
        // 48 0-9 : ; < = > ?
        556, 556, 556, 556, 556, 556, 556, 556, 556, 556, 278, 278, 584, 584, 584, 556,
        // 64 @ A-O
        1015, 667, 667, 722, 722, 667, 611, 778, 722, 278, 500, 667, 556, 833, 722, 778,
        // 80 P-Z [ \ ] ^ _
        667, 778, 722, 667, 611, 722, 667, 944, 667, 667, 611, 278, 278, 278, 469, 556,
        // 96 ` a-o
        333, 556, 556, 500, 556, 556, 278, 556, 556, 222, 222, 500, 222, 833, 556, 556,
        // 112 p-z { | } ~ (127 undefined)
        556, 556, 333, 500, 278, 556, 500, 722, 500, 500, 500, 334, 260, 334, 584, 350,
        // 128 Euro . quotesinglbase florin quotedblbase ellipsis dagger daggerdbl circumflex perthousand Scaron guilsinglleft OE . Zcaron .
        556, 350, 222, 556, 333, 1000, 556, 556, 333, 1000, 667, 333, 1000, 350, 611, 350,
        // 144 . quoteleft quoteright quotedblleft quotedblright bullet endash emdash tilde trademark scaron guilsinglright oe . zcaron Ydieresis
        350, 222, 222, 333, 333, 350, 556, 1000, 333, 1000, 500, 333, 944, 350, 500, 667,
        // 160 nbsp exclamdown cent sterling currency yen brokenbar section dieresis copyright ordfeminine guillemotleft logicalnot hyphen registered macron
        278, 333, 556, 556, 556, 556, 260, 556, 333, 737, 370, 556, 584, 333, 737, 333,
        // 176 degree plusminus twosuperior threesuperior acute mu paragraph periodcentered cedilla onesuperior ordmasculine guillemotright onequarter onehalf threequarters questiondown
        400, 584, 333, 333, 333, 556, 537, 278, 333, 333, 365, 556, 834, 834, 834, 611,
        // 192 Agrave Aacute Acircumflex Atilde Adieresis Aring AE Ccedilla Egrave Eacute Ecircumflex Edieresis Igrave Iacute Icircumflex Idieresis
        667, 667, 667, 667, 667, 667, 1000, 722, 667, 667, 667, 667, 278, 278, 278, 278,
        // 208 Eth Ntilde Ograve Oacute Ocircumflex Otilde Odieresis multiply Oslash Ugrave Uacute Ucircumflex Udieresis Yacute Thorn germandbls
        722, 722, 778, 778, 778, 778, 778, 584, 778, 722, 722, 722, 722, 667, 667, 611,
        // 224 agrave aacute acircumflex atilde adieresis aring ae ccedilla egrave eacute ecircumflex edieresis igrave iacute icircumflex idieresis
        556, 556, 556, 556, 556, 556, 889, 500, 556, 556, 556, 556, 278, 278, 278, 278,
        // 240 eth ntilde ograve oacute ocircumflex otilde odieresis divide oslash ugrave uacute ucircumflex udieresis yacute thorn ydieresis
        556, 556, 556, 556, 556, 556, 556, 584, 611, 556, 556, 556, 556, 500, 556, 500,
    ];

    /// <summary>Helvetica-Bold.afm widths for WinAnsi codes 32..255.</summary>
    private static readonly ushort[] Bold =
    [
        278, 333, 474, 556, 556, 889, 722, 238, 333, 333, 389, 584, 278, 333, 278, 278,
        556, 556, 556, 556, 556, 556, 556, 556, 556, 556, 333, 333, 584, 584, 584, 611,
        975, 722, 722, 722, 722, 667, 611, 778, 722, 278, 556, 722, 611, 833, 722, 778,
        667, 778, 722, 667, 611, 722, 667, 944, 667, 667, 611, 333, 278, 333, 584, 556,
        333, 556, 611, 556, 611, 556, 333, 611, 611, 278, 278, 556, 278, 889, 611, 611,
        611, 611, 389, 556, 333, 611, 556, 778, 556, 556, 500, 389, 280, 389, 584, 350,
        556, 350, 278, 556, 500, 1000, 556, 556, 333, 1000, 667, 333, 1000, 350, 611, 350,
        350, 278, 278, 500, 500, 350, 556, 1000, 333, 1000, 556, 333, 944, 350, 500, 667,
        278, 333, 556, 556, 556, 556, 280, 556, 333, 737, 370, 556, 584, 333, 737, 333,
        400, 584, 333, 333, 333, 611, 556, 278, 333, 333, 365, 556, 834, 834, 834, 611,
        722, 722, 722, 722, 722, 722, 1000, 722, 667, 667, 667, 667, 278, 278, 278, 278,
        722, 722, 778, 778, 778, 778, 778, 584, 778, 722, 722, 722, 722, 667, 667, 611,
        556, 556, 556, 556, 556, 556, 889, 556, 556, 556, 556, 556, 278, 278, 278, 278,
        611, 611, 611, 611, 611, 611, 611, 584, 611, 611, 611, 611, 611, 556, 611, 556,
    ];

    /// <summary>Unicode for WinAnsi codes 0x80..0x9F; 0 where the code is undefined.</summary>
    private static readonly char[] High =
    [
        '€', '\0', '‚', 'ƒ', '„', '…', '†', '‡', 'ˆ', '‰', 'Š', '‹', 'Œ', '\0', 'Ž', '\0',
        '\0', '‘', '’', '“', '”', '•', '–', '—', '˜', '™', 'š', '›', 'œ', '\0', 'ž', 'Ÿ',
    ];

    private static readonly Dictionary<char, byte> HighCodes = High.Select((c, i) => (c, i)).Where(x => x.c != '\0').ToDictionary(x => x.c, x => (byte)(0x80 + x.i));

    /// <summary>Plain replacements for common characters WinAnsi lacks.</summary>
    private static readonly Dictionary<int, string> Transliterations = new()
    {
        [0x2192] = "->", [0x2190] = "<-", [0x21D2] = "=>", [0x2264] = "<=", [0x2265] = ">=", [0x2260] = "!=",
        [0x2010] = "-", [0x2011] = "-", [0x2012] = "-", [0x2015] = "-", [0x2212] = "-", [0x2043] = "-",
        [0x2032] = "'", [0x2033] = "\"", [0x2044] = "/", [0x2215] = "/", [0x2713] = "v", [0x2714] = "v", [0x2717] = "x", [0x2718] = "x",
        [0x0141] = "L", [0x0142] = "l", [0x0110] = "D", [0x0111] = "d", [0x0131] = "i", [0x2116] = "No.",
    };

    public const char Ellipsis = '…';

    /// <summary>The WinAnsi code of a character, if it has one.</summary>
    public static bool TryEncode(char c, out byte code)
    {
        if (c is >= ' ' and <= '~' or >= ' ' and <= 'ÿ') { code = (byte)c; return true; }
        return HighCodes.TryGetValue(c, out code);
    }

    /// <summary>
    /// Reduce any text to characters WinAnsi can show: white space and controls become a space, accents WinAnsi
    /// lacks are dropped from their base letter, a few symbols are spelt out, and everything else (CJK, emoji…)
    /// becomes one '?' per character. Line feeds are kept for the wrapper.
    /// </summary>
    public static string Sanitise(string? text)
    {
        if (string.IsNullOrEmpty(text)) return "";
        var sb = new StringBuilder(text.Length);
        foreach (var rune in text.EnumerateRunes())
        {
            if (rune.Value == '\n') { sb.Append('\n'); continue; }
            if (rune.Value == '\r') continue;
            if (rune.IsBmp && TryEncode((char)rune.Value, out _)) { sb.Append((char)rune.Value); continue; }
            var category = Rune.GetUnicodeCategory(rune);
            if (Rune.IsWhiteSpace(rune) || category == UnicodeCategory.Control) { sb.Append(' '); continue; }
            // Joiners, variation selectors and combining marks carry no glyph of their own.
            if (category is UnicodeCategory.Format or UnicodeCategory.NonSpacingMark or UnicodeCategory.EnclosingMark or UnicodeCategory.SpacingCombiningMark) continue;
            if (Transliterations.TryGetValue(rune.Value, out var plain)) { sb.Append(plain); continue; }
            var before = sb.Length;
            string decomposed;
            try { decomposed = rune.ToString().Normalize(NormalizationForm.FormKD); }
            catch (ArgumentException) { decomposed = ""; }
            foreach (var d in decomposed)
                if (TryEncode(d, out _)) sb.Append(d);
            if (sb.Length == before) sb.Append('?');
        }
        return sb.ToString();
    }

    /// <summary>Advance width in points of already sanitised text.</summary>
    public static double Width(string text, bool bold, double size)
    {
        var table = bold ? Bold : Regular;
        long units = 0;
        foreach (var c in text) units += TryEncode(c, out var code) ? table[code - 32] : table['?' - 32];
        return units * size / 1000.0;
    }

    /// <summary>Advance width of one WinAnsi code in 1/1000 em.</summary>
    public static int GlyphWidth(byte code, bool bold) => code < 32 ? 0 : (bold ? Bold : Regular)[code - 32];

    /// <summary>
    /// A PDF literal string, parentheses included. Only printable ASCII is emitted: ( ) and \ are escaped with
    /// a backslash and every other code is written as a three-digit octal escape, so the result is always valid.
    /// </summary>
    public static string Literal(string text)
    {
        var sb = new StringBuilder(text.Length + 2).Append('(');
        foreach (var c in text)
        {
            var code = TryEncode(c, out var b) ? b : (byte)'?';
            if (code is (byte)'(' or (byte)')' or (byte)'\\') sb.Append('\\').Append((char)code);
            else if (code is < 32 or > 126) sb.Append('\\').Append(Convert.ToString(code, 8).PadLeft(3, '0'));
            else sb.Append((char)code);
        }
        return sb.Append(')').ToString();
    }

    /// <summary>Shorten text to fit a width, ending in an ellipsis when anything was cut.</summary>
    public static string Truncate(string text, double maxWidth, bool bold, double size)
    {
        if (Width(text, bold, size) <= maxWidth) return text;
        var ellipsis = Ellipsis.ToString();
        var budget = maxWidth - Width(ellipsis, bold, size);
        var table = bold ? Bold : Regular;
        double used = 0;
        var n = 0;
        foreach (var c in text)
        {
            var w = (TryEncode(c, out var code) ? table[code - 32] : table['?' - 32]) * size / 1000.0;
            if (used + w > budget) break;
            used += w;
            n++;
        }
        return text[..n].TrimEnd() + ellipsis;
    }

    /// <summary>
    /// Wrap sanitised text into lines no wider than <paramref name="maxWidth"/>. Breaks at spaces and after
    /// / \ - _ @ and ; a token with no break opportunity that is still too wide is cut with an ellipsis.
    /// At most <paramref name="maxLines"/> lines are returned, the last ending in an ellipsis if text was dropped.
    /// </summary>
    public static List<string> Wrap(string text, double maxWidth, bool bold, double size, int maxLines = int.MaxValue)
    {
        var lines = new List<string>();
        foreach (var paragraph in text.Split('\n'))
        {
            var line = new StringBuilder();
            double lineWidth = 0;
            var spaceWidth = Width(" ", bold, size);
            foreach (var word in paragraph.Split(' ', StringSplitOptions.RemoveEmptyEntries))
            {
                var wordWidth = Width(word, bold, size);
                var gap = line.Length > 0 ? spaceWidth : 0;
                if (lineWidth + gap + wordWidth <= maxWidth)
                {
                    if (gap > 0) line.Append(' ');
                    line.Append(word);
                    lineWidth += gap + wordWidth;
                    continue;
                }
                if (wordWidth <= maxWidth)
                {
                    Flush();
                    line.Append(word);
                    lineWidth = wordWidth;
                    continue;
                }
                // The word is wider than a whole line: place it piece by piece at its break opportunities.
                var first = true;
                foreach (var raw in Pieces(word))
                {
                    var piece = raw;
                    var pieceWidth = Width(piece, bold, size);
                    if (pieceWidth > maxWidth) { piece = Truncate(piece, maxWidth, bold, size); pieceWidth = Width(piece, bold, size); }
                    gap = first && line.Length > 0 ? spaceWidth : 0;
                    if (lineWidth + gap + pieceWidth > maxWidth) { Flush(); gap = 0; }
                    if (gap > 0) line.Append(' ');
                    line.Append(piece);
                    lineWidth += gap + pieceWidth;
                    first = false;
                }
            }
            Flush(force: true);

            void Flush(bool force = false)
            {
                if (line.Length > 0 || force) lines.Add(line.ToString());
                line.Clear();
                lineWidth = 0;
            }
        }
        while (lines.Count > 1 && lines[^1].Length == 0) lines.RemoveAt(lines.Count - 1);
        if (lines.Count > maxLines)
        {
            lines.RemoveRange(maxLines, lines.Count - maxLines);
            var last = lines[^1].TrimEnd(Ellipsis) + Ellipsis;
            lines[^1] = Width(last, bold, size) <= maxWidth ? last : Truncate(last, maxWidth, bold, size);
        }
        return lines;
    }

    private static IEnumerable<string> Pieces(string word)
    {
        var start = 0;
        for (var i = 0; i < word.Length - 1; i++)
        {
            if (word[i] is '/' or '\\' or '-' or '_' or '@' or ';')
            {
                yield return word[start..(i + 1)];
                start = i + 1;
            }
        }
        yield return word[start..];
    }
}
