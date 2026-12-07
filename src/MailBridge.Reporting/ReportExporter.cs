using System.Globalization;
using System.Text;

namespace MailBridge.Reporting;

[Flags]
public enum ReportFormats { None = 0, Pdf = 1, Csv = 2, Json = 4, All = Pdf | Csv | Json }

/// <summary>
/// Writes report files to a local directory. Nothing is sent anywhere: this class, and the whole reporting
/// module, makes no network call of any kind.
/// </summary>
public static class ReportExporter
{
    /// <summary>
    /// Write the chosen formats as <c>MailBridge-Report-&lt;reference-or-customer&gt;-&lt;yyyyMMdd-HHmmss&gt;.{pdf,csv,json}</c>
    /// (a redacted report carries <c>-redacted</c> before the extension, so it can never overwrite or be
    /// mistaken for the full one). The stamp is the report's local generated-at time. Each file is written under
    /// a temporary name, flushed to disk and then renamed, so a reader never sees a partial report.
    /// Returns the full paths in the order pdf, csv, json.
    /// </summary>
    public static IReadOnlyList<string> Export(ReportModel model, string directory, ReportFormats formats = ReportFormats.All)
    {
        ArgumentNullException.ThrowIfNull(model);
        ArgumentException.ThrowIfNullOrWhiteSpace(directory);
        directory = Path.GetFullPath(directory);
        Directory.CreateDirectory(directory);
        var stem = FileStem(model);
        var paths = new List<string>();
        if (formats.HasFlag(ReportFormats.Pdf)) paths.Add(WriteAtomically(Path.Combine(directory, stem + ".pdf"), s => PdfReportWriter.Write(model, s)));
        if (formats.HasFlag(ReportFormats.Csv)) paths.Add(WriteAtomically(Path.Combine(directory, stem + ".csv"), s => CsvReportWriter.Write(model, s)));
        if (formats.HasFlag(ReportFormats.Json)) paths.Add(WriteAtomically(Path.Combine(directory, stem + ".json"), s => JsonReportWriter.Write(model, s)));
        return paths;
    }

    public static string FileStem(ReportModel model)
    {
        var label = SanitiseFileName(model.Reference.Trim().Length > 0 ? model.Reference : model.Customer);
        var stamp = model.GeneratedAtLocal.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture);
        return $"MailBridge-Report-{label}-{stamp}" + (model.Redacted ? "-redacted" : "");
    }

    /// <summary>
    /// Reduce arbitrary text to a safe file-name part on Windows and elsewhere: letters, digits, '-' and '_'
    /// are kept (accented letters lose their accents), every other run of characters becomes one '-', the
    /// result is at most 48 characters, never empty and never a reserved device name.
    /// </summary>
    public static string SanitiseFileName(string? text)
    {
        var sb = new StringBuilder();
        var pendingDash = false;
        foreach (var c in (text ?? "").Normalize(NormalizationForm.FormKD))
        {
            if (CharUnicodeInfo.GetUnicodeCategory(c) is UnicodeCategory.NonSpacingMark) continue;
            if (c is >= 'a' and <= 'z' or >= 'A' and <= 'Z' or >= '0' and <= '9' or '_')
            {
                if (pendingDash && sb.Length > 0) sb.Append('-');
                pendingDash = false;
                sb.Append(c);
            }
            else pendingDash = true;
            if (sb.Length >= 48) break;
        }
        var name = sb.ToString().Trim('-', '_');
        if (name.Length == 0) return "Unnamed";
        var upper = name.ToUpperInvariant();
        if (upper is "CON" or "PRN" or "AUX" or "NUL" || (upper.Length == 4 && (upper.StartsWith("COM") || upper.StartsWith("LPT")) && char.IsDigit(upper[3])))
            name = "Ref-" + name;
        return name;
    }

    private static string WriteAtomically(string path, Action<Stream> write)
    {
        var temp = path + ".partial";
        try
        {
            using (var fs = new FileStream(temp, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                write(fs);
                fs.Flush(flushToDisk: true);
            }
            File.Move(temp, path, overwrite: true);
        }
        catch
        {
            try { File.Delete(temp); } catch (IOException) { } catch (UnauthorizedAccessException) { }
            throw;
        }
        return path;
    }
}
