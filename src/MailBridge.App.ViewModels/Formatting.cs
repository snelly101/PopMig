using System.Collections.ObjectModel;
using System.Globalization;
using MailBridge.Core;
using MailBridge.Engine;

namespace MailBridge.App.ViewModels;

/// <summary>Text for numbers, dates and enum values. Dates use the Windows regional format (dd/MM/yyyy in the UK).</summary>
public static class Format
{
    public const string None = "—";

    public static string Bytes(long? bytes)
    {
        if (bytes == null) return None;
        double b = bytes.Value;
        string[] units = ["bytes", "KB", "MB", "GB", "TB"];
        var i = 0;
        while (b >= 1024 && i < units.Length - 1) { b /= 1024; i++; }
        return i == 0 ? $"{b:0} {units[i]}" : $"{b.ToString(b >= 100 ? "0" : "0.0", CultureInfo.CurrentCulture)} {units[i]}";
    }

    public static string Rate(double bytesPerSecond) => bytesPerSecond <= 0 ? None : Bytes((long)bytesPerSecond) + "/s";

    public static string Count(long n) => n.ToString("N0", CultureInfo.CurrentCulture);

    /// <summary>"1 folder", "2 folders", "1,204 items". The plural is the singular plus "s" unless given.</summary>
    public static string Plural(long n, string singular, string? plural = null) => $"{Count(n)} {(n == 1 ? singular : plural ?? singular + "s")}";

    /// <summary>The right word only, for sentences that state the number elsewhere: "is"/"are", "folder"/"folders".</summary>
    public static string Word(long n, string singular, string plural) => n == 1 ? singular : plural;

    /// <summary>What the agent could not know cheaply is said so. It is never shown as zero.</summary>
    public const string NotKnown = "not known yet";

    public static string Known(long? n) => n == null ? NotKnown : Count(n.Value);

    public static string KnownBytes(long? bytes) => bytes == null ? NotKnown : Bytes(bytes);

    /// <summary>Outcome of one step of the write test: a null is "not tested", never "no".</summary>
    public static string Tested(bool? outcome) => outcome switch { true => "yes", false => "NO", null => "not tested" };

    public static string Date(DateTimeOffset? at) => at == null ? None : at.Value.ToLocalTime().ToString("g", CultureInfo.CurrentCulture);

    public static string DateSeconds(DateTimeOffset at) => at.ToLocalTime().ToString("G", CultureInfo.CurrentCulture);

    public static string Span(TimeSpan t)
    {
        if (t < TimeSpan.Zero) t = TimeSpan.Zero;
        if (t.TotalSeconds < 60) return $"{(int)t.TotalSeconds} s";
        if (t.TotalMinutes < 60) return $"{(int)t.TotalMinutes} min";
        if (t.TotalHours < 48) return $"{(int)t.TotalHours} h {t.Minutes} min";
        return $"{(int)t.TotalDays} days";
    }

    public static string Age(DateTimeOffset? at, DateTimeOffset now) => at == null ? None : Span(now - at.Value) + " ago";

    public static string Until(DateTimeOffset? at, DateTimeOffset now) => at == null ? None : at <= now ? "due now" : "in " + Span(at.Value - now);

    public static string Duration(long? ms) => ms == null ? None : ms < 1000 ? $"{ms} ms" : ms < 60_000 ? $"{ms / 1000.0:0.0} s" : Span(TimeSpan.FromMilliseconds(ms.Value));

    public static string Eta(double? minutes) => minutes == null ? None : Span(TimeSpan.FromMinutes(minutes.Value));

    public static string Policy(ReplicationPolicy p) => p switch
    {
        ReplicationPolicy.CopyOnly => "Copy Only",
        ReplicationPolicy.MirrorMoves => "Mirror Moves",
        ReplicationPolicy.FullMirror => "Full Mirror",
        _ => p.ToString(),
    };

    public static string Policy(string p) => Enum.TryParse<ReplicationPolicy>(p, out var v) ? Policy(v) : p;

    public static string History(HistoryMode h) => h switch
    {
        HistoryMode.FullHistory => "Full history",
        HistoryMode.NewMailOnly => "New mail only",
        HistoryMode.HistoricalOnly => "Historical only",
        HistoryMode.DateRange => "Date range",
        _ => h.ToString(),
    };

    public static string Duplicates(DuplicatePolicy d) => d switch
    {
        DuplicatePolicy.SkipExisting => "Skip existing",
        DuplicatePolicy.Strict => "Strict (identical content only)",
        DuplicatePolicy.ReviewUncertain => "Review uncertain matches",
        DuplicatePolicy.CopyAll => "Copy all",
        _ => d.ToString(),
    };

    public static string Kind(SourceKind k) => k switch
    {
        SourceKind.Outlook => "Classic Outlook",
        SourceKind.Imap => "IMAP",
        SourceKind.Pop3 => "POP3",
        SourceKind.Pst => "PST file",
        SourceKind.Synthetic => "Test source",
        _ => k.ToString(),
    };

    public static string Kind(string k) => Enum.TryParse<SourceKind>(k, out var v) ? Kind(v) : k;

    public static string AccountState(string state) => state switch
    {
        "connected" => "Connected",
        "auth-required" => "Sign-in required",
        "unavailable" => "Unavailable",
        "quota" => "Mailbox full (quota)",
        "disabled" => "Disabled",
        "unknown" or "" => "Not yet checked",
        _ => state,
    };

    public static string Switches(ChangeSwitches s)
    {
        var on = new List<string>();
        if (s.ItemMoves) on.Add("item moves");
        if (s.FolderRenames) on.Add("folder renames");
        if (s.ReadState) on.Add("read state");
        if (s.Flags) on.Add("flags");
        if (s.DeletionHandling) on.Add("deletion handling");
        return on.Count == 0 ? "none" : string.Join(", ", on);
    }

    public static string Readiness(string readiness) => readiness switch
    {
        "Ready" => "Ready for cutover",
        "ReadyWithAcknowledgedExceptions" => "Ready with acknowledged exceptions",
        _ => "Not ready",
    };

    /// <summary>The folder a report was written to (the agent returns a file for one format, a folder for several).</summary>
    public static string FolderOf(string path) => Path.HasExtension(path) ? Path.GetDirectoryName(path) ?? path : path;

    public static string Signature(object value) => System.Text.Json.JsonSerializer.Serialize(value, value.GetType(), MailBridge.Ipc.IpcProtocol.Json);

    public static string Severity(IssueSeverity s) => s switch { IssueSeverity.Error => "Error", IssueSeverity.Warning => "Warning", _ => "Information" };
}

public enum StatusCategory { Disconnected, Idle, Healthy, Backfilling, Reconciling, Paused, SafetyStop, Offline, OutlookUnavailable, WaitingForUser, Attention }

/// <summary>Turns the engine status into the one headline the dashboard, title bar and notification area show.</summary>
public sealed record StatusSummary(StatusCategory Category, string Headline, string Detail, string? GapText)
{
    public const string UpToDateText = "Up to date — Monitoring";
    /// <summary>What the safety stop does, as the engine implements it: every write waits, reading goes on.</summary>
    public const string SafetyStopDetail =
        "The safety stop is on. It halts every write to Microsoft 365: no copy, move, folder creation, flag change or soft delete is carried out until it is switched off in Settings. " +
        "Scanning continues: the sources are still read, so MailBridge knows what to do when the stop is released. Writes whose outcome was uncertain are still checked against the mailbox, which only reads.";
    public const string UnavailableExplanation =
        "MailBridge runs only while this computer is switched on, awake and you are signed in to Windows. " +
        "A sleeping, switched-off or signed-out computer cannot monitor mail; MailBridge catches up automatically when it returns.";

    public static StatusSummary From(EngineStatus? s, AgentConnection connection, string? connectionError)
    {
        if (s == null || connection != AgentConnection.Connected)
            return new(StatusCategory.Disconnected,
                connection == AgentConnection.Connecting ? "Connecting to MailBridge…" : "MailBridge is not running",
                connectionError ?? "Waiting for the background agent.", null);

        var gap = s.MonitoringGapFrom is { } from && s.MonitoringGapTo is { } to
            ? $"Monitoring was not running from {Format.Date(from)} to {Format.Date(to)} (computer asleep, switched off or signed out). MailBridge has been catching up since it returned."
            : null;

        // "Up to date — Monitoring" is shown only when the engine itself says so.
        var headline = s.UpToDate ? UpToDateText : s.StateText.StartsWith("Up to date", StringComparison.OrdinalIgnoreCase) || s.StateText.Length == 0 ? "Reconciling changes" : s.StateText;
        var outlookDown = s.Sources.Any(a => a.Enabled && a.Kind == nameof(SourceKind.Outlook) && a.State == "unavailable");
        var (category, detail) = s.State switch
        {
            _ when s.SafetyStop => (StatusCategory.SafetyStop, SafetyStopDetail),
            "paused" => (StatusCategory.Paused, "Nothing is copied or moved while paused. Choose Resume to continue; MailBridge then catches up."),
            "auth-required" => (StatusCategory.WaitingForUser, "An account needs you to sign in again. Open the account pages and choose Reauthenticate or re-enter the password."),
            "offline" when outlookDown => (StatusCategory.OutlookUnavailable, "Classic Outlook is not available (closed profile, add-in prompt or Outlook not installed). Other accounts continue; Outlook sources resume when it is back."),
            "offline" => (StatusCategory.Offline, "A mail server or the network is unreachable. Unaffected accounts continue and MailBridge retries automatically."),
            "backfilling" => (StatusCategory.Backfilling, "Existing mail is being imported. New mail is always handled first."),
            "reconciling" => (StatusCategory.Reconciling, "Recent changes are being checked and applied."),
            "attention" => (StatusCategory.WaitingForUser, "An engineer decision is needed: approvals, conflicts or failed items are waiting."),
            "monitoring" when s.UpToDate => (StatusCategory.Healthy, "Every mapped folder has been scanned recently and nothing is waiting."),
            "idle" => (StatusCategory.Idle, "Map folders to start migrating."),
            _ => (StatusCategory.Reconciling, "Recent changes are being checked and applied."),
        };
        if (s.SafetyStop) headline = "Safety stop — every write to Microsoft 365 is halted";
        return new(category, headline, detail, gap);
    }
}

public static class CollectionSync
{
    /// <summary>Updates a bound list in place so a once-a-second refresh does not disturb selection or scrolling.</summary>
    public static void Sync<T>(this ObservableCollection<T> target, IReadOnlyList<T> source, Func<T, string>? signature = null)
    {
        bool Same(T a, T b) => signature == null ? EqualityComparer<T>.Default.Equals(a, b) : signature(a) == signature(b);
        if (target.Count != source.Count)
        {
            target.Clear();
            foreach (var s in source) target.Add(s);
            return;
        }
        for (var i = 0; i < source.Count; i++)
            if (!Same(target[i], source[i])) target[i] = source[i];
    }
}
