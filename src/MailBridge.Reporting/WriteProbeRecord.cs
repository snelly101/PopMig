using System.Text.Json;
using MailBridge.Core;
using MailBridge.Storage;

namespace MailBridge.Reporting;

/// <summary>
/// The last engineer-approved write test of a destination mailbox. It is kept beside the mailbox's capabilities
/// in the state database (meta key <c>write-probe:&lt;mailbox id&gt;</c>), separately from the capability record
/// that every new connection rewrites, so status and reports can show it for as long as the mailbox exists.
/// </summary>
public sealed record WriteProbeRecord(DateTimeOffset At, DestinationProbeResult Result)
{
    public static string Key(string mailboxId) => "write-probe:" + mailboxId;

    public static WriteProbeRecord? Read(Store store, string mailboxId)
    {
        try { return store.GetMeta(Key(mailboxId)) is { } json ? JsonSerializer.Deserialize<WriteProbeRecord>(json, Store.Json) : null; }
        catch (JsonException) { return null; }
    }

    public void Save(Store store, string mailboxId) => store.SetMeta(Key(mailboxId), JsonSerializer.Serialize(this, Store.Json));

    public static void Delete(Store store, string mailboxId) => store.Db.Exec("DELETE FROM meta WHERE key=?", Key(mailboxId));

    /// <summary>True when every step that was tested succeeded and at least the append was tested.</summary>
    public bool Passed => Result.Appended == true && Steps().All(s => s.Outcome != false);

    private IEnumerable<(string Name, bool? Outcome)> Steps()
    {
        yield return ("create folder", Result.FolderCreated);
        yield return ("append", Result.Appended);
        yield return ("identity of the new message returned", Result.AppendIdentityReturned);
        yield return ("flags kept", Result.FlagsPreserved);
        yield return ("date kept", Result.InternalDatePreserved);
        yield return ("content identical", Result.BytesIdentical);
        yield return ("flags changeable", Result.FlagsChangeable);
        yield return ("server-side move", Result.ServerSideMove);
    }

    /// <summary>One line for reports and status texts, for example "2026-03-02 09:00 UTC in 'MailBridge Test': create folder yes; append yes; …".</summary>
    public string Summary()
    {
        static string Word(bool? b) => b switch { true => "yes", false => "NO", null => "not tested" };
        var steps = string.Join("; ", Steps().Select(s => $"{s.Name} {Word(s.Outcome)}"));
        return $"{At.ToUniversalTime():yyyy-MM-dd HH:mm} UTC in '{Result.TestFolderPath}': {steps}";
    }
}
