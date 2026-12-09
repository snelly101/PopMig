using System.Globalization;
using System.Text;

// One source file, compiled into two assemblies so that there is exactly one implementation:
//   MailBridge.Reporting  as internal MailBridge.Reporting.CsvText (CsvReportWriter is the public face there)
//   MailBridge.Ipc        as public MailBridge.Ipc.CsvText, for the desktop application, which does not
//                         reference the reporting module
// MailBridge.Ipc.csproj links this file and defines MAILBRIDGE_CSV_PUBLIC.
#if MAILBRIDGE_CSV_PUBLIC
namespace MailBridge.Ipc;
#else
namespace MailBridge.Reporting;
#endif

/// <summary>
/// CSV text that data cannot turn into a spreadsheet formula. Rules (the same for every CSV MailBridge writes):
/// a text cell whose first character is a tab or carriage return, or whose first character after any white
/// space is = + - or @ (including the full-width forms some spreadsheets fold), is prefixed with a single
/// quote. Then RFC 4180: a cell is quoted when it contains a comma, a quote, CR or LF, or begins or ends with a
/// space; quotes are doubled. Lines end with CRLF.
/// </summary>
#if MAILBRIDGE_CSV_PUBLIC
public
#else
internal
#endif
static class CsvText
{
    /// <summary>One text cell: neutralised, then quoted as needed. Null is the empty cell.</summary>
    public static string Cell(string? value)
    {
        var v = value ?? "";
        if (NeedsNeutralising(v)) v = "'" + v;
        var quote = v.Length > 0 && (v[0] == ' ' || v[^1] == ' ');
        foreach (var c in v)
            if (c is ',' or '"' or '\r' or '\n') { quote = true; break; }
        return quote ? "\"" + v.Replace("\"", "\"\"") + "\"" : v;
    }

    /// <summary>A number the program itself produced. Never prefixed, so it stays numeric (including negatives).</summary>
    public static string Number(long value) => value.ToString(CultureInfo.InvariantCulture);

    public static bool NeedsNeutralising(string value)
    {
        if (value.Length == 0) return false;
        if (value[0] is '\t' or '\r') return true;
        foreach (var c in value)
        {
            if (char.IsWhiteSpace(c) || c == ' ' || c == '﻿') continue;
            return c is '=' or '+' or '-' or '@' or '＝' or '＋' or '－' or '＠';   // including full-width forms some spreadsheets fold
        }
        return false;   // white space only
    }

    /// <summary>One line of text cells, without the line end.</summary>
    public static string Line(params string?[] cells) => string.Join(",", cells.Select(Cell));

    /// <summary>Rows of text cells as one document with CRLF line ends (no byte order mark: the caller chooses the encoding).</summary>
    public static string Document(IEnumerable<IReadOnlyList<string?>> rows)
    {
        var sb = new StringBuilder();
        foreach (var row in rows)
        {
            for (var i = 0; i < row.Count; i++)
            {
                if (i > 0) sb.Append(',');
                sb.Append(Cell(row[i]));
            }
            sb.Append("\r\n");
        }
        return sb.ToString();
    }
}
