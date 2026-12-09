using MailBridge.Core;
using MailBridge.Core.Mappings;
using MailBridge.Engine;
using MailBridge.Storage;

namespace MailBridge.Ipc;

/// <summary>Method names of the agent API. Arguments and results are the records below.</summary>
public static class Api
{
    public const string Hello = "hello";
    public const string Status = "status";
    /// <summary>The monitoring gap and the pending rescans in detail (<see cref="MonitoringView"/>).</summary>
    public const string StatusMonitoring = "status.monitoring";
    public const string SourcesList = "sources.list", SourcesSave = "sources.save", SourcesDelete = "sources.delete", SourcesTest = "sources.test",
        SourcesFolders = "sources.folders", SourcesDiscover = "sources.discover";
    /// <summary>Records a completed Microsoft sign-in for an IMAP or POP3 source that uses OAuth (<see cref="SourceSignedInArgs"/>).</summary>
    public const string SourcesSignedIn = "sources.signedIn";
    public const string MailboxesList = "mailboxes.list", MailboxesSave = "mailboxes.save", MailboxesDelete = "mailboxes.delete", MailboxesTest = "mailboxes.test",
        MailboxesFolders = "mailboxes.folders", MailboxesSignedIn = "mailboxes.signedIn";
    /// <summary>Engineer-approved test of the writes a migration needs, in a dedicated test folder (<see cref="ProbeArgs"/>).</summary>
    public const string MailboxesProbe = "mailboxes.probe";
    public const string SetsList = "sets.list", SetsValidate = "sets.validate", SetsSave = "sets.save", SetsDelete = "sets.delete";
    /// <summary>Volume estimate and destination facts for a set that need not be saved yet (<see cref="PreflightResult"/>).</summary>
    public const string SetsPreflight = "sets.preflight";
    public const string QueueList = "queue.list", QueueRetry = "queue.retry", QueueCancel = "queue.cancel";
    public const string ActivityList = "activity.list";
    public const string IssuesList = "issues.list", IssuesAcknowledge = "issues.acknowledge";
    public const string ConflictsList = "conflicts.list", ConflictsResolve = "conflicts.resolve";
    public const string ApprovalsList = "approvals.list", ApprovalsDecide = "approvals.decide";
    public const string Pause = "control.pause", Resume = "control.resume", Delta = "control.delta", SafetyStop = "control.safetyStop";
    public const string Verify = "verify.run", Cutover = "cutover.check", ReportExport = "report.export";
    public const string SettingsGet = "settings.get", SettingsSet = "settings.set", JobGet = "job.get", JobSet = "job.set";
    /// <summary>The Entra application (client) id this user's agent signs in with (<see cref="SignInConfig"/>).</summary>
    public const string SignInGet = "signin.get", SignInSet = "signin.set";
    public const string DiagnosticsExport = "diagnostics.export", ConfigExport = "config.export";
    /// <summary>What confirmed local state removal would delete, with the warning to show first (<see cref="LocalStatePreview"/>).</summary>
    public const string LocalStatePreview = "localState.preview";
    /// <summary>Deletes this user's migration state and stops MailBridge. Needs <see cref="LocalState.ConfirmationText"/> exactly.</summary>
    public const string LocalStateRemove = "localState.remove";
    public const string Shutdown = "agent.shutdown";
}

public sealed record HelloResult(int Protocol, string Version, string User, int ProcessId, DateTimeOffset Started, string DataDirectory);

public sealed record IdArgs(string Id);
public sealed record ScopeArgs(string? SetId = null, string? MappingId = null);

/// <summary>
/// MappedFolders: present folders of the account that at least one mapping covers. TrackedItems and BytesTracked:
/// the source occurrences MailBridge follows in those folders and their total size in bytes (an occurrence mapped
/// by two replication sets counts once per set). BytesCopied: bytes of the destination copies MailBridge created
/// for them. All four come from the local ledger; nothing is read from the source to produce them.
/// </summary>
public sealed record SourceView(SourceAccount Account, string State, DateTimeOffset? LastSuccess, string? LastError, bool HasSecret, IReadOnlyList<string> Warnings, int MappingCount,
    int MappedFolders = 0, long TrackedItems = 0, long BytesTracked = 0, long BytesCopied = 0);
/// <summary>Secret is write-only: it is stored protected for the current Windows user and never returned.</summary>
public sealed record SaveSourceArgs(SourceAccount Account, string? Secret = null);
/// <summary>
/// The outcome of a completed interactive sign-in for a source whose setting <c>auth</c> is <c>microsoft-oauth</c>.
/// The first sign-in binds the account to this tenant and identity. A later one for a different tenant or
/// identity is refused unless AllowIdentityChange is true, and is then audited. No token crosses the channel.
/// </summary>
public sealed record SourceSignedInArgs(string Id, string TenantId, string Username, string? HomeAccountId = null, bool AllowIdentityChange = false);
public sealed record FolderView(string FolderId, string Path, SpecialFolder Special, bool Selectable, long? Items, string? Note);
public sealed record FoldersArgs(string Id, bool Refresh = false);
public sealed record DiscoverArgs(SourceKind Kind);
/// <summary>A store or account found on this computer that could be added as a source (e.g. an Outlook data file).</summary>
public sealed record DiscoveredSource(SourceKind Kind, string Name, string Address, string Detail, Dictionary<string, string> Settings, IReadOnlyList<string> Warnings);

/// <summary>
/// MappedFolders: distinct destination folders the mappings to this mailbox resolve to. TrackedItems and
/// BytesTracked: source occurrences destined for this mailbox and their total size in bytes. BytesCopied: bytes
/// of the copies MailBridge created in it. WriteProbe: the last consented write test, or null when none was run.
/// </summary>
public sealed record MailboxView(TargetMailbox Mailbox, string State, DateTimeOffset? LastSuccess, string? LastError, string? Capabilities, int MappingCount,
    int MappedFolders = 0, long TrackedItems = 0, long BytesTracked = 0, long BytesCopied = 0, MailboxProbeView? WriteProbe = null);
/// <summary>
/// Arguments of mailboxes.save. For an existing mailbox the signed-in identity, the tenant and the sign-in mode
/// can only change when AllowIdentityChange is true; the change is audited. A bare <see cref="TargetMailbox"/> is
/// still accepted as the argument and means AllowIdentityChange = false.
/// </summary>
public sealed record SaveMailboxArgs(TargetMailbox Mailbox, bool AllowIdentityChange = false);
/// <summary>
/// Consent must be true: the test creates the folder TestFolderPath in the mailbox when it is absent and may leave
/// a small test message in it. The folder must not be INBOX or a folder that mappings write to.
/// </summary>
public sealed record ProbeArgs(string Id, string TestFolderPath = ProbeArgs.DefaultTestFolder, bool Consent = false)
{
    public const string DefaultTestFolder = "MailBridge Test";
}
public sealed record MailboxProbeView(DateTimeOffset At, DestinationProbeResult Result);
public sealed record DestFolderView(string Path, SpecialFolder Special, bool Selectable);

public sealed record SetView(ReplicationSet Set, IReadOnlyList<Mapping> Mappings);
public sealed record ValidateArgs(ReplicationSet Set, IReadOnlyList<Mapping> Mappings);
public sealed record ValidateResult(IReadOnlyList<MappingFinding> Findings, IReadOnlyList<PreviewRow> Preview, bool CanSave);
public sealed record SaveSetArgs(ReplicationSet Set, IReadOnlyList<Mapping> Mappings, string Reason, bool AcknowledgeWarnings = false);

/// <summary>
/// What is known, without reading any mail, about one mapping of a proposed set. A null value means "not known
/// cheaply", never zero. Items: the source's own message count of every covered folder. Bytes, HeadersOnly
/// (items whose body is not available yet) and Oversized come from MailBridge's ledger and are only given when
/// every covered folder has been listed completely before. Oversized also needs a known size limit of the
/// mailbox (MessageSizeLimitBytes: advertised by the server or set on the mailbox). Note says what is missing.
/// </summary>
public sealed record MappingEstimate(string MappingId, string SourceAccountId, string SourcePath, string TargetMailboxId, int Folders,
    long? Items, long? Bytes, long? HeadersOnly, long? Oversized, long? MessageSizeLimitBytes, string? Note);
/// <summary>What is already known about a destination mailbox. Nothing is connected to in order to produce it.</summary>
public sealed record MailboxFacts(string MailboxId, string Address, string State, DateTimeOffset? LastSuccess, string? LastError,
    DestinationCapabilities? Capabilities, MailboxProbeView? WriteProbe);
public sealed record PreflightResult(IReadOnlyList<MappingEstimate> Mappings, IReadOnlyList<MailboxFacts> Mailboxes);

/// <summary>
/// GapFrom/GapTo: the last period in which MailBridge was not observing the sources. GapResolved: every mapped,
/// monitored folder has been listed completely since the gap ended (false while any has not, and when no gap is
/// recorded). FoldersNotRescannedSinceGap: how many have not. PendingRescans: mapped folders asked for a rescan
/// and not listed again yet; the first 200 are in Folders. LastHeartbeat: when the engine last recorded that it
/// was running.
/// </summary>
public sealed record MonitoringView(DateTimeOffset? GapFrom, DateTimeOffset? GapTo, bool GapResolved, int FoldersNotRescannedSinceGap,
    int PendingRescans, IReadOnlyList<PendingRescanView> Folders, DateTimeOffset? LastHeartbeat);
public sealed record PendingRescanView(string SourceAccountId, string SourceAccount, string Path, DateTimeOffset? LastCompleteScan, string? LastError);

/// <summary>State: an OperationState name or "active" (not finished). Kind: an OperationKind name. Lane: a Lane name (Live, Move, Historical, Verification).</summary>
public sealed record QueueArgs(string? State = null, string? SetId = null, string? Kind = null, int Limit = 200, int Offset = 0, string? Lane = null);
public sealed record OperationView(long Id, string Kind, string State, string Lane, string SetId, string Source, string SourceFolder, string Mailbox, string? FromPath, string? ToPath,
    long? Size, int Attempts, DateTimeOffset Created, DateTimeOffset Updated, DateTimeOffset? NextAttempt, string? Reason, string? ErrorClass, string? Error, string? Subject, long? ApprovalId);
public sealed record QueuePage(IReadOnlyList<OperationView> Items, long Total);
public sealed record IdsArgs(IReadOnlyList<long>? Ids);
public sealed record CountResult(int Count);

/// <summary>
/// Folder: a source or destination folder path. A row matches when it concerns that folder or one beneath it, or
/// when its detail (which names the destination) mentions the path. Matching ignores letter case.
/// </summary>
public sealed record ActivityArgs(int Limit = 300, DateTimeOffset? Since = null, string? Account = null, string? Action = null, string? Outcome = null, string? Folder = null);
public sealed record ListArgs(bool OpenOnly = true, int Limit = 500);
public sealed record AcknowledgeArgs(long Id, string Reason);
/// <summary>Resolution: "copy" (treat a held occurrence as an independent copy) or "dismiss" (keep both copies, close the conflict).</summary>
public sealed record ResolveArgs(long Id, string Resolution, string Reason);
public sealed record ApprovalView(long Id, string Kind, string SetId, string SetName, DateTimeOffset Created, string Status, string? Summary, int Items, DateTimeOffset? Decided, string? DecidedBy);
public sealed record DecideArgs(long Id, bool Approve, string Reason);

public sealed record SafetyArgs(bool On);
public sealed record VerifyArgs(VerifyLevel Level = VerifyLevel.Standard, string? SetId = null, string? MappingId = null, bool QueueMissing = false);
public sealed record CutoverArgs(VerifyLevel Level = VerifyLevel.Standard);
/// <summary>
/// Format: pdf, csv, json or all (empty also means all). Path: the folder to write into (empty = the user's
/// reports folder). Kind: summary (uses the last stored verification), verification (verifies first) or cutover
/// (runs the cutover check first). Every report includes exceptions and the audit trail.
/// </summary>
public sealed record ReportArgs(string Format, string Path, string Kind = "summary", bool Redact = true);
public sealed record PathArgs(string Path);
public sealed record PathResult(string Path);

/// <summary>
/// EntraClientId: this user's own override, stored in the state database ("" = none). MachineClientId: the value
/// installed for all users of the computer. EffectiveClientId: what the agent uses (the override when set). A
/// mailbox or source account may carry its own <c>clientId</c> setting, which wins for that account.
/// </summary>
public sealed record SignInConfig(string EntraClientId, string MachineClientId, string EffectiveClientId, bool UseBroker);
/// <summary>EntraClientId: a GUID, or "" to go back to the machine-wide value. Not a secret.</summary>
public sealed record SignInConfigArgs(string EntraClientId);

/// <summary>Confirmed local state removal for the current Windows user. It never touches mailbox content.</summary>
public static class LocalState
{
    /// <summary>Must be given exactly (case-sensitive) to <see cref="Api.LocalStateRemove"/> and to <c>MailBridge.exe --remove-local-state --confirm</c>.</summary>
    public const string ConfirmationText = "DELETE MIGRATION STATE";

    public const string Warning =
        "This deletes MailBridge's migration state for this Windows user: the record of which messages were copied and of which messages in Microsoft 365 MailBridge created and owns, " +
        "the stored source passwords, the cached Microsoft sign-ins, temporary files and logs. Future ownership and duplicate detection are lost: a later migration of the same " +
        "mailboxes starts from nothing, can no longer move or tidy the copies made so far, and has to recognise them by comparison, with a higher risk of duplicates. " +
        "No mailbox content is touched: nothing is deleted from Outlook, PST files, the source mail server or Microsoft 365. This cannot be undone.";
}
public sealed record LocalStateItem(string What, string Path, long Bytes, int Files);
/// <summary>Items: what would be deleted. Kept: what is deliberately left in place (for example exported reports).</summary>
public sealed record LocalStatePreview(string Warning, string ConfirmationText, string DataDirectory, IReadOnlyList<LocalStateItem> Items, IReadOnlyList<string> Kept);
public sealed record RemoveLocalStateArgs(string Confirmation);
/// <summary>Removed: what was deleted. Remaining: what could not be deleted, with the reason.</summary>
public sealed record LocalStateRemoved(IReadOnlyList<string> Removed, IReadOnlyList<string> Remaining, string Note);
