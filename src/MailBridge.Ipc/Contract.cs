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
    public const string SourcesList = "sources.list", SourcesSave = "sources.save", SourcesDelete = "sources.delete", SourcesTest = "sources.test",
        SourcesFolders = "sources.folders", SourcesDiscover = "sources.discover";
    public const string MailboxesList = "mailboxes.list", MailboxesSave = "mailboxes.save", MailboxesDelete = "mailboxes.delete", MailboxesTest = "mailboxes.test",
        MailboxesFolders = "mailboxes.folders", MailboxesSignedIn = "mailboxes.signedIn";
    public const string SetsList = "sets.list", SetsValidate = "sets.validate", SetsSave = "sets.save", SetsDelete = "sets.delete";
    public const string QueueList = "queue.list", QueueRetry = "queue.retry", QueueCancel = "queue.cancel";
    public const string ActivityList = "activity.list";
    public const string IssuesList = "issues.list", IssuesAcknowledge = "issues.acknowledge";
    public const string ConflictsList = "conflicts.list", ConflictsResolve = "conflicts.resolve";
    public const string ApprovalsList = "approvals.list", ApprovalsDecide = "approvals.decide";
    public const string Pause = "control.pause", Resume = "control.resume", Delta = "control.delta", SafetyStop = "control.safetyStop";
    public const string Verify = "verify.run", Cutover = "cutover.check", ReportExport = "report.export";
    public const string SettingsGet = "settings.get", SettingsSet = "settings.set", JobGet = "job.get", JobSet = "job.set";
    public const string DiagnosticsExport = "diagnostics.export", ConfigExport = "config.export";
    public const string Shutdown = "agent.shutdown";
}

public sealed record HelloResult(int Protocol, string Version, string User, int ProcessId, DateTimeOffset Started, string DataDirectory);

public sealed record IdArgs(string Id);
public sealed record ScopeArgs(string? SetId = null, string? MappingId = null);

public sealed record SourceView(SourceAccount Account, string State, DateTimeOffset? LastSuccess, string? LastError, bool HasSecret, IReadOnlyList<string> Warnings, int MappingCount);
/// <summary>Secret is write-only: it is stored protected for the current Windows user and never returned.</summary>
public sealed record SaveSourceArgs(SourceAccount Account, string? Secret = null);
public sealed record FolderView(string FolderId, string Path, SpecialFolder Special, bool Selectable, long? Items, string? Note);
public sealed record FoldersArgs(string Id, bool Refresh = false);
public sealed record DiscoverArgs(SourceKind Kind);
/// <summary>A store or account found on this computer that could be added as a source (e.g. an Outlook data file).</summary>
public sealed record DiscoveredSource(SourceKind Kind, string Name, string Address, string Detail, Dictionary<string, string> Settings, IReadOnlyList<string> Warnings);

public sealed record MailboxView(TargetMailbox Mailbox, string State, DateTimeOffset? LastSuccess, string? LastError, string? Capabilities, int MappingCount);
public sealed record DestFolderView(string Path, SpecialFolder Special, bool Selectable);

public sealed record SetView(ReplicationSet Set, IReadOnlyList<Mapping> Mappings);
public sealed record ValidateArgs(ReplicationSet Set, IReadOnlyList<Mapping> Mappings);
public sealed record ValidateResult(IReadOnlyList<MappingFinding> Findings, IReadOnlyList<PreviewRow> Preview, bool CanSave);
public sealed record SaveSetArgs(ReplicationSet Set, IReadOnlyList<Mapping> Mappings, string Reason, bool AcknowledgeWarnings = false);

/// <summary>State: an OperationState name or "active" (not finished). Kind: an OperationKind name. Lane: a Lane name (Live, Move, Historical, Verification).</summary>
public sealed record QueueArgs(string? State = null, string? SetId = null, string? Kind = null, int Limit = 200, int Offset = 0, string? Lane = null);
public sealed record OperationView(long Id, string Kind, string State, string Lane, string SetId, string Source, string SourceFolder, string Mailbox, string? FromPath, string? ToPath,
    long? Size, int Attempts, DateTimeOffset Created, DateTimeOffset Updated, DateTimeOffset? NextAttempt, string? Reason, string? ErrorClass, string? Error, string? Subject, long? ApprovalId);
public sealed record QueuePage(IReadOnlyList<OperationView> Items, long Total);
public sealed record IdsArgs(IReadOnlyList<long>? Ids);
public sealed record CountResult(int Count);

public sealed record ActivityArgs(int Limit = 300, DateTimeOffset? Since = null, string? Account = null, string? Action = null, string? Outcome = null);
public sealed record ListArgs(bool OpenOnly = true, int Limit = 500);
public sealed record AcknowledgeArgs(long Id, string Reason);
/// <summary>Resolution: "copy" (treat a held occurrence as an independent copy) or "dismiss" (keep both copies, close the conflict).</summary>
public sealed record ResolveArgs(long Id, string Resolution, string Reason);
public sealed record ApprovalView(long Id, string Kind, string SetId, string SetName, DateTimeOffset Created, string Status, string? Summary, int Items, DateTimeOffset? Decided, string? DecidedBy);
public sealed record DecideArgs(long Id, bool Approve, string Reason);

public sealed record SafetyArgs(bool On);
public sealed record VerifyArgs(VerifyLevel Level = VerifyLevel.Standard, string? SetId = null, string? MappingId = null, bool QueueMissing = false);
public sealed record CutoverArgs(VerifyLevel Level = VerifyLevel.Standard);
/// <summary>Format: pdf, csv or json. Kind: summary (uses the last stored verification), verification (verifies first) or cutover (runs the cutover check first). Every report includes exceptions and the audit trail.</summary>
public sealed record ReportArgs(string Format, string Path, string Kind = "summary", bool Redact = true);
public sealed record PathArgs(string Path);
public sealed record PathResult(string Path);
