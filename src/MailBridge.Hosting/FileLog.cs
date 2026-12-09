using System.Text.RegularExpressions;
using MailBridge.Engine;

namespace MailBridge.Hosting;

/// <summary>
/// Local diagnostic log, one file per day, pruned after two weeks. Every line passes through a scrubber
/// that removes anything shaped like a credential, so a mistake elsewhere still cannot leak a token.
/// </summary>
public sealed partial class FileLog(string directory, TimeProvider? time = null) : IEngineLog
{
    private readonly Lock _gate = new();
    private readonly TimeProvider _time = time ?? TimeProvider.System;
    private DateOnly _prunedOn;

    [GeneratedRegex(@"(?i)\b(bearer|basic)\s+[A-Za-z0-9\-._~+/=]{8,}")] private static partial Regex AuthHeader();
    [GeneratedRegex(@"\beyJ[A-Za-z0-9_\-]{10,}\.[A-Za-z0-9_\-]{10,}(\.[A-Za-z0-9_\-]*)?")] private static partial Regex Jwt();
    [GeneratedRegex(@"(?i)\b(password|passwd|pwd|secret|token|refresh_token|access_token|client_secret|authorization)\b([""']?\s*[=:]\s*)(""[^""]*""|'[^']*'|\S+)")] private static partial Regex KeyValue();
    [GeneratedRegex(@"\b[A-Za-z0-9+/]{120,}={0,2}")] private static partial Regex LongBase64();

    public static string Scrub(string text)
    {
        text = AuthHeader().Replace(text, "$1 [removed]");
        text = Jwt().Replace(text, "[token removed]");
        text = KeyValue().Replace(text, "$1$2[removed]");
        text = LongBase64().Replace(text, "[data removed]");
        return text.Replace('\r', ' ').Replace('\n', ' ');
    }

    private bool _closed;

    /// <summary>After this returns nothing more is written (used when the logs are being removed with the local state).</summary>
    public void Close() { lock (_gate) _closed = true; }

    public void Write(string level, string message)
    {
        try
        {
            var now = _time.GetLocalNow();
            var line = $"{now:yyyy-MM-dd HH:mm:ss.fff zzz} {level.ToUpperInvariant(),-5} {Scrub(message)}{Environment.NewLine}";
            lock (_gate)
            {
                if (_closed) return;
                Directory.CreateDirectory(directory);
                File.AppendAllText(Path.Combine(directory, $"mailbridge-{now:yyyyMMdd}.log"), line);
                var today = DateOnly.FromDateTime(now.DateTime);
                if (today != _prunedOn)
                {
                    _prunedOn = today;
                    foreach (var f in Directory.GetFiles(directory, "mailbridge-*.log"))
                        if (File.GetLastWriteTimeUtc(f) < now.UtcDateTime.AddDays(-14)) File.Delete(f);
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* logging must never stop the migration */ }
    }
}
