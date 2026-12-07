using System.Buffers.Binary;
using System.Text;

namespace MailBridge.Connectors.Pst;

/// <summary>Decompression of PR_RTF_COMPRESSED ([MS-OXRTFCP]). Independent of the PST reader in use.</summary>
internal static class CompressedRtf
{
    private const uint Compressed = 0x75465A4C;   // "LZFu"
    private const uint Uncompressed = 0x414C454D; // "MELA"
    private const int MaxOutput = 64 * 1024 * 1024;

    internal static readonly byte[] Prebuffer = Encoding.ASCII.GetBytes(
        "{\\rtf1\\ansi\\mac\\deff0\\deftab720{\\fonttbl;}{\\f0\\fnil \\froman \\fswiss \\fmodern \\fscript \\fdecor MS Sans SerifSymbolArialTimes New RomanCourier" +
        "{\\colortbl\\red0\\green0\\blue0\r\n\\par \\pard\\plain\\f0\\fs20\\b\\i\\u\\tab\\tx");

    /// <summary>Returns the raw RTF bytes, or null when the data is not a valid compressed-RTF stream.</summary>
    public static byte[]? Decompress(byte[]? data)
    {
        if (data == null || data.Length < 16) return null;
        var rawSize = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(4));
        var type = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(8));
        if (type == Uncompressed)
        {
            var n = (int)Math.Min(rawSize, (uint)(data.Length - 16));
            return data.AsSpan(16, n).ToArray();
        }
        if (type != Compressed || rawSize > MaxOutput) return null;

        var dictionary = new byte[4096];
        Prebuffer.CopyTo(dictionary, 0);
        var write = Prebuffer.Length;
        var output = new MemoryStream((int)rawSize);
        var pos = 16;
        while (pos < data.Length)
        {
            int control = data[pos++];
            for (var bit = 0; bit < 8; bit++)
            {
                if ((control & (1 << bit)) == 0)
                {
                    if (pos >= data.Length) return output.ToArray();
                    var literal = data[pos++];
                    output.WriteByte(literal);
                    dictionary[write] = literal;
                    write = (write + 1) & 0xFFF;
                    continue;
                }
                if (pos + 1 >= data.Length) return output.ToArray();
                var reference = (data[pos] << 8) | data[pos + 1];
                pos += 2;
                var offset = reference >> 4;
                var length = (reference & 0xF) + 2;
                if (offset == write) return output.ToArray(); // end-of-stream marker
                for (var i = 0; i < length; i++)
                {
                    var b = dictionary[(offset + i) & 0xFFF];
                    output.WriteByte(b);
                    dictionary[write] = b;
                    write = (write + 1) & 0xFFF;
                }
                if (output.Length > MaxOutput) return null;
            }
        }
        return output.ToArray();
    }
}

internal enum RtfKind
{
    /// <summary>Genuine rich text.</summary>
    Rtf,
    /// <summary>HTML wrapped in RTF by Outlook/Exchange (\fromhtml1); the original HTML can be recovered.</summary>
    EncapsulatedHtml,
    /// <summary>Plain text wrapped in RTF (\fromtext).</summary>
    EncapsulatedText,
}

/// <summary>
/// A deliberately small RTF reader: recovers encapsulated HTML ([MS-OXRTFEX]) and otherwise extracts the visible
/// text. It is not a rich-text renderer; fonts, colours, tables and embedded objects of genuine RTF are lost.
/// </summary>
internal static class RtfText
{
    private static readonly HashSet<string> SkippedDestinations = new(StringComparer.Ordinal)
    {
        "fonttbl", "colortbl", "stylesheet", "info", "pict", "object", "header", "footer", "headerl", "headerr", "footerl", "footerr",
        "footnote", "themedata", "colorschememapping", "latentstyles", "datastore", "listtable", "listoverridetable", "revtbl", "rsidtbl",
        "generator", "xmlnstbl", "mmathPr", "filetbl", "bkmkstart", "bkmkend", "fldinst",
    };

    private struct State
    {
        public bool Skip;
        public bool HtmlTag;
        public bool HtmlRtf;
        public int UnicodeSkip;
    }

    public static (RtfKind Kind, string Text) Convert(byte[] rtf)
    {
        CodePages.EnsureRegistered();
        var kind = RtfKind.Rtf;
        var encoding = CodePages.Get(1252)!;
        var output = new StringBuilder(rtf.Length / 2);
        var pending = new List<byte>(); // bytes from \'hh and raw 8-bit text awaiting decoding in the document code page
        var stack = new Stack<State>();
        var state = new State { UnicodeSkip = 1 };
        var skipChars = 0;              // fallback characters to drop after \uN
        var groupStart = false;         // true right after '{' (to recognise \* destinations)
        var starred = false;

        bool Visible() => !state.Skip && (state.HtmlTag || !state.HtmlRtf);
        void Flush() { if (pending.Count > 0) { output.Append(encoding.GetString(pending.ToArray())); pending.Clear(); } }
        void EmitByte(byte b) { if (skipChars > 0) { skipChars--; return; } if (Visible()) pending.Add(b); }
        void EmitText(string s) { if (Visible()) { Flush(); output.Append(s); } }

        var i = 0;
        while (i < rtf.Length)
        {
            var c = rtf[i];
            switch (c)
            {
                case (byte)'{':
                    stack.Push(state);
                    groupStart = true; starred = false; skipChars = 0;
                    i++;
                    continue;
                case (byte)'}':
                    Flush();
                    if (stack.Count > 0) state = stack.Pop();
                    groupStart = false; skipChars = 0;
                    i++;
                    continue;
                case (byte)'\r' or (byte)'\n':
                    i++;
                    continue;
                case (byte)'\\':
                    break;
                default:
                    groupStart = false;
                    EmitByte(c);
                    i++;
                    continue;
            }

            // Control symbol or control word.
            i++;
            if (i >= rtf.Length) break;
            c = rtf[i];
            if (!IsLetter(c))
            {
                i++;
                switch (c)
                {
                    case (byte)'\'':
                        if (i + 1 < rtf.Length && HexValue(rtf[i]) is >= 0 and var hi && HexValue(rtf[i + 1]) is >= 0 and var lo) { EmitByte((byte)((hi << 4) | lo)); i += 2; }
                        break;
                    case (byte)'*': starred = groupStart; continue; // keep groupStart: the destination word follows
                    case (byte)'{' or (byte)'}' or (byte)'\\': EmitByte(c); break;
                    case (byte)'~': EmitText(" "); break;
                    case (byte)'_': EmitText("‑"); break;
                    case (byte)'\r' or (byte)'\n': EmitText("\r\n"); break; // "\<newline>" is \par
                    // \- (optional hyphen), \| , \: and unknown symbols produce nothing.
                }
                groupStart = false;
                continue;
            }

            var start = i;
            while (i < rtf.Length && IsLetter(rtf[i])) i++;
            var word = Encoding.ASCII.GetString(rtf, start, i - start);
            int? parameter = null;
            var numberStart = i;
            if (i < rtf.Length && (rtf[i] == (byte)'-' || IsDigit(rtf[i])))
            {
                i++;
                while (i < rtf.Length && IsDigit(rtf[i])) i++;
                if (int.TryParse(Encoding.ASCII.GetString(rtf, numberStart, i - numberStart), out var p)) parameter = p;
            }
            if (i < rtf.Length && rtf[i] == (byte)' ') i++; // the delimiting space belongs to the control word

            var firstInGroup = groupStart;
            groupStart = false;

            if (firstInGroup)
            {
                if (word == "htmltag" && starred) { Flush(); state.HtmlTag = true; continue; }
                if (starred || SkippedDestinations.Contains(word)) { Flush(); state.Skip = true; continue; }
            }

            switch (word)
            {
                case "fromhtml": kind = RtfKind.EncapsulatedHtml; break;
                case "fromtext": kind = RtfKind.EncapsulatedText; break;
                case "ansicpg": if (parameter is > 0 && CodePages.Get(parameter.Value) is { } e) { Flush(); encoding = e; } break;
                case "htmlrtf": Flush(); state.HtmlRtf = parameter != 0; break;
                case "uc": state.UnicodeSkip = Math.Max(0, parameter ?? 1); break;
                case "u":
                    if (parameter != null)
                    {
                        EmitText(((char)(ushort)(short)parameter.Value).ToString());
                        skipChars = state.UnicodeSkip;
                    }
                    break;
                case "bin":
                    if (parameter is > 0) i = Math.Min(rtf.Length, i + parameter.Value);
                    break;
                case "par" or "line" or "sect" or "page" or "row": EmitText("\r\n"); break;
                case "tab" or "cell": EmitText("\t"); break;
                case "lquote": EmitText("‘"); break;
                case "rquote": EmitText("’"); break;
                case "ldblquote": EmitText("“"); break;
                case "rdblquote": EmitText("”"); break;
                case "bullet": EmitText("•"); break;
                case "endash": EmitText("–"); break;
                case "emdash": EmitText("—"); break;
            }
        }
        Flush();
        return (kind, output.ToString());
    }

    private static bool IsLetter(byte b) => b is >= (byte)'a' and <= (byte)'z' or >= (byte)'A' and <= (byte)'Z';
    private static bool IsDigit(byte b) => b is >= (byte)'0' and <= (byte)'9';
    private static int HexValue(byte b) => b switch
    {
        >= (byte)'0' and <= (byte)'9' => b - '0',
        >= (byte)'a' and <= (byte)'f' => b - 'a' + 10,
        >= (byte)'A' and <= (byte)'F' => b - 'A' + 10,
        _ => -1,
    };
}

internal static class CodePages
{
    private static int _registered;

    public static void EnsureRegistered()
    {
        if (Interlocked.Exchange(ref _registered, 1) == 0) Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
    }

    public static Encoding? Get(int codePage)
    {
        EnsureRegistered();
        try { return Encoding.GetEncoding(codePage); }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException) { return null; }
    }
}
