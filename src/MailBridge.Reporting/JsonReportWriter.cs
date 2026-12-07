using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace MailBridge.Reporting;

/// <summary>
/// Machine-readable report. Property names are camelCase and stable; <c>schemaVersion</c> is raised whenever a
/// property is removed or changes meaning (additions do not raise it). Enumerations are written as names,
/// timestamps as ISO 8601 with offset, sizes as bytes. UTF-8 without BOM, indented, LF line ends.
/// </summary>
public static class JsonReportWriter
{
    public static readonly JsonSerializerOptions Options = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DictionaryKeyPolicy = JsonNamingPolicy.CamelCase,
        Converters = { new JsonStringEnumConverter() },
        DefaultIgnoreCondition = JsonIgnoreCondition.Never,
        WriteIndented = true,
        NewLine = "\n",
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,   // a local file, not HTML: keep names readable
    };

    public static string ToJson(ReportModel model) => JsonSerializer.Serialize(model, Options) + "\n";

    public static void Write(ReportModel model, Stream output)
    {
        var bytes = new UTF8Encoding(false).GetBytes(ToJson(model));
        output.Write(bytes, 0, bytes.Length);
    }

    /// <summary>Read a report back. Rejects a schema version this build does not understand.</summary>
    public static ReportModel Read(string json)
    {
        var model = JsonSerializer.Deserialize<ReportModel>(json, Options) ?? throw new FormatException("The report is empty.");
        if (model.SchemaVersion != ReportModel.CurrentSchemaVersion)
            throw new FormatException($"Report schema version {model.SchemaVersion} is not supported by this build (expected {ReportModel.CurrentSchemaVersion}).");
        return model;
    }
}
