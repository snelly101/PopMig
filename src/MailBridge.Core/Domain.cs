namespace MailBridge.Core;

/// <summary>Message state flags that can be represented on both sides.</summary>
[Flags]
public enum MailFlags
{
    None = 0,
    Seen = 1,
    Flagged = 2,
    Answered = 4,
    Draft = 8,
    Forwarded = 16,
}

public enum SourceKind { Outlook, Imap, Pop3, Pst, Synthetic }

public enum SpecialFolder { None, Inbox, Sent, Drafts, Deleted, Junk, Archive, Outbox }

/// <summary>What happens to an existing destination copy when the source occurrence changes location.</summary>
public enum ReplicationPolicy
{
    /// <summary>Old destination copies stay where they are; new locations receive a fresh copy.</summary>
    CopyOnly = 0,
    /// <summary>Proven moves are followed. Deletions are never propagated. Default.</summary>
    MirrorMoves = 1,
    /// <summary>Mirror moves plus separately approved soft deletion of owned items.</summary>
    FullMirror = 2,
}

public enum HistoryMode
{
    /// <summary>Everything currently in scope, then (optionally) continuous monitoring. Default.</summary>
    FullHistory = 0,
    /// <summary>Capture a durable baseline, then copy only newly discovered occurrences.</summary>
    NewMailOnly = 1,
    /// <summary>A bounded snapshot; the mapping stops after verification.</summary>
    HistoricalOnly = 2,
    /// <summary>Only items whose received date falls inside the configured range.</summary>
    DateRange = 3,
}

public enum DuplicatePolicy
{
    /// <summary>Skip source items for which a verified matching destination message already exists. Default.</summary>
    SkipExisting = 0,
    /// <summary>Only skip when the decoded content and attachment fingerprints are identical.</summary>
    Strict = 1,
    /// <summary>Like SkipExisting, but matches without a Message-ID are held for engineer review.</summary>
    ReviewUncertain = 2,
    /// <summary>Upload every distinct source occurrence. Still retry-safe.</summary>
    CopyAll = 3,
}

/// <summary>Location state of a tracked source occurrence.</summary>
public enum ItemState
{
    /// <summary>Seen in its folder by the most recent complete scan.</summary>
    Present = 0,
    /// <summary>Missing from its folder after a complete scan; not yet resolved as move or departure.</summary>
    Vanished = 1,
    /// <summary>Resolved as having left the monitored scope (deleted, moved outside selection, purged).</summary>
    Departed = 2,
}

/// <summary>Why a tracked occurrence is intentionally not uploaded.</summary>
public enum Disposition
{
    None = 0,
    /// <summary>Existed when a New-mail-only baseline was captured.</summary>
    Baseline = 1,
    OutsideDateRange = 2,
    /// <summary>Mapping is historical-only and the snapshot was already taken.</summary>
    AfterSnapshot = 3,
    /// <summary>Held for engineer review.</summary>
    Held = 4,
    /// <summary>An engineer cancelled or dismissed the upload of this occurrence. It is left out on purpose and reported as an exception.</summary>
    Declined = 5,
}

/// <summary>How MailBridge came to believe that a tracked occurrence is no longer at its location.</summary>
public enum DepartureCause
{
    /// <summary>Not recorded (rows written before causes were tracked). Never sufficient for a deletion proposal.</summary>
    Unknown = 0,
    /// <summary>Absent from a complete listing of its folder, on a source where absence means something.</summary>
    AbsentFromCompleteListing = 1,
    /// <summary>No longer offered by a source whose listings say nothing about deletion (POP3).</summary>
    NotOfferedBySource = 2,
    /// <summary>The folder itself is no longer visible (deleted, hidden, permission lost). The item's fate is unknown.</summary>
    FolderLost = 3,
    /// <summary>
    /// After it had left the mapped folders, the message was found in a folder of its account that the
    /// replication set does not cover. It was moved out of the selection, not deleted.
    /// </summary>
    MovedOutsideSelection = 4,
}

/// <summary>
/// What looking for a departed message in the folders outside the selection established. Recorded before a
/// deletion can be proposed; a message that was found there is recorded as <see cref="DepartureCause.MovedOutsideSelection"/> instead.
/// </summary>
public enum SeenElsewhere
{
    /// <summary>Not looked for yet.</summary>
    NotLookedFor = 0,
    /// <summary>Every other folder of the set's source accounts was read completely and the message is in none of them.</summary>
    InNoOtherFolder = 1,
    /// <summary>Not every other folder could be read: whether the message still exists outside the selection is not known.</summary>
    NotKnown = 2,
}

public enum Ownership
{
    /// <summary>MailBridge created this destination message and holds a verified identity for it.</summary>
    Created = 0,
    /// <summary>The message existed before; it was only matched. Never moved, updated or deleted.</summary>
    MatchedExisting = 1,
    /// <summary>Identity could not be proven. Treated like MatchedExisting for every destructive decision.</summary>
    Unknown = 2,
    /// <summary>MailBridge created it but the user has since moved, edited or removed it.</summary>
    UserModified = 3,
}

public enum BindingState
{
    Active = 0,
    /// <summary>Kept at its location on purpose (copy-only policy, cross-mailbox move, source departed).</summary>
    Retained = 1,
    /// <summary>Moved to the recoverable Deleted Items folder under Full Mirror.</summary>
    SoftDeleted = 2,
    /// <summary>The destination message can no longer be found where it was recorded.</summary>
    Missing = 3,
}

public enum VerificationLevel
{
    None = 0,
    /// <summary>Server returned APPENDUID/COPYUID.</summary>
    ServerReturnedUid = 1,
    /// <summary>Identity recovered by inspecting the destination after the write.</summary>
    Reconciled = 2,
    /// <summary>Destination index contains a message with matching header fingerprint at the recorded UID.</summary>
    Standard = 3,
    /// <summary>Decoded body and attachment fingerprints compared.</summary>
    Deep = 4,
}

public enum OperationKind { Upload = 0, Move = 1, SoftDelete = 2, SyncFlags = 3 }

/// <summary>Durable operation ledger states.</summary>
public enum OperationState
{
    Planned = 0,
    InFlight = 1,
    /// <summary>A write may or may not have taken effect. Must be reconciled by inspection before any retry.</summary>
    Uncertain = 2,
    Verified = 3,
    Retryable = 4,
    /// <summary>Needs a human decision or an external fix (approval, permissions, unsupported MOVE).</summary>
    Blocked = 5,
    Failed = 6,
    Cancelled = 7,
}

public enum Lane { Live = 0, Move = 1, Historical = 2, Verification = 3 }

public enum ConflictKind
{
    AmbiguousMove = 0,
    UncertainMatch = 1,
    DestinationChanged = 2,
    CrossMailboxMove = 3,
    UncertainWrite = 4,
    BulkChangeApproval = 5,
    SoftDeleteApproval = 6,
    FolderRestructure = 7,
}

public enum ConflictStatus { Open = 0, Resolved = 1, Acknowledged = 2 }

public enum IssueSeverity { Info = 0, Warning = 1, Error = 2 }

/// <summary>Classification the correlator assigns to a newly observed occurrence.</summary>
public enum Decision { New, Copy, Move, Ambiguous, Deferred }

public sealed record SourceFolderInfo
{
    /// <summary>Provider identity. Stable across renames when <see cref="SourceCapabilities.StableFolderIds"/> is set.</summary>
    public required string FolderId { get; init; }
    /// <summary>Canonical path using '/' as separator.</summary>
    public required string Path { get; init; }
    public SpecialFolder Special { get; init; }
    public bool Selectable { get; init; } = true;
    public long? ItemCountHint { get; init; }
    /// <summary>Human-readable hint, e.g. "POP3 delivery folder for sales@old.example".</summary>
    public string? Note { get; init; }
}

/// <summary>Metadata for one physical occurrence of a message in one source folder. Never contains body content.</summary>
public sealed record SourceItemMeta
{
    /// <summary>Provider identifier, unique within folder and epoch (IMAP UID, MAPI EntryID, POP3 UIDL).</summary>
    public required string ItemId { get; init; }
    /// <summary>
    /// Composite, provider-computed key that is equal for the same message in different folders of the
    /// same provider (search key / Message-ID / dates / participants / size combined).
    /// </summary>
    public required string CorrelationKey { get; init; }
    /// <summary>True when the key includes a strong identifier (Message-ID or provider search key).</summary>
    public bool CorrelationStrong { get; init; }
    /// <summary>Canonical header fingerprint (see <see cref="Fingerprints"/>) when real headers were available.</summary>
    public string? HeaderFingerprint { get; init; }
    public string? MessageId { get; init; }
    public long Size { get; init; }
    public DateTimeOffset? ReceivedDate { get; init; }
    public DateTimeOffset? HeaderDate { get; init; }
    public MailFlags Flags { get; init; }
    /// <summary>False when only headers are cached locally (partially synchronised IMAP in Outlook).</summary>
    public bool BodyAvailable { get; init; } = true;
    /// <summary>Kept in memory only unless the engineer opted in to subject logging.</summary>
    public string? Subject { get; init; }
}

public sealed record FolderListing
{
    /// <summary>Identifier epoch (IMAP UIDVALIDITY). A change invalidates every ItemId of the folder.</summary>
    public required string Epoch { get; init; }
    /// <summary>ItemId → flags for everything currently in the folder.</summary>
    public required IReadOnlyDictionary<string, MailFlags> Items { get; init; }
    /// <summary>False if the provider could not guarantee the listing is the whole folder. Absence then proves nothing.</summary>
    public bool Complete { get; init; } = true;
    public string? IncompleteReason { get; init; }
}

public sealed record SourceCapabilities
{
    public bool StableFolderIds { get; init; }
    public bool PushHints { get; init; }
    /// <summary>False for POP3: an item no longer listed says nothing about deletion or filing.</summary>
    public bool DisappearanceIsMeaningful { get; init; } = true;
    public bool HasFolders { get; init; } = true;
    public bool HasSentFolder { get; init; } = true;
    public IReadOnlyList<string> Warnings { get; init; } = [];
}

public sealed record FetchedMessage : IDisposable
{
    /// <summary>Seekable stream of RFC 5322 bytes. Backed by a protected temporary file for large messages.</summary>
    public required Stream Mime { get; init; }
    /// <summary>Fidelity exceptions noticed while producing the MIME (TNEF, protected content, fallback converter…).</summary>
    public IReadOnlyList<string> FidelityNotes { get; init; } = [];
    /// <summary>
    /// How the MIME was produced, when that is the same for every message of the source and worth telling the
    /// engineer (for example: rebuilt from Outlook properties because Outlook's converter cannot be used on this
    /// computer). It describes the source, not this message: it is reported once for the account, never as a
    /// warning on each message. Null when there is nothing to say.
    /// </summary>
    public string? ConversionNote { get; init; }
    /// <summary>True when bytes are the provider's original RFC 5322 data rather than a conversion.</summary>
    public bool OriginalBytes { get; init; } = true;
    public void Dispose() => Mime.Dispose();
}

public sealed record ConnectionTestResult(bool Ok, string Message, IReadOnlyList<string> Warnings);

public sealed record DestinationCapabilities
{
    public bool UidPlus { get; init; }
    public bool Move { get; init; }
    public bool SpecialUse { get; init; }
    public bool Idle { get; init; }
    public long? QuotaLimitBytes { get; init; }
    public long? QuotaUsedBytes { get; init; }
    public long? AppendLimitBytes { get; init; }
    public string ServerDescription { get; init; } = "";
    /// <summary>The mailbox the server says we are bound to, when it can be determined.</summary>
    public string? AuthenticatedMailbox { get; init; }
}

public sealed record DestFolderInfo(string Path, SpecialFolder Special, bool Selectable);

public sealed record DestFolderState(string Path, uint UidValidity, uint UidNext, int Count, bool CreatedNow);

public sealed record DestItemMeta
{
    public required uint Uid { get; init; }
    public required string HeaderFingerprint { get; init; }
    public string? MessageId { get; init; }
    public long Size { get; init; }
    public DateTimeOffset? InternalDate { get; init; }
    public MailFlags Flags { get; init; }
}

public sealed record AppendResult(uint UidValidity, uint? Uid);

public sealed record MoveResult(uint DestUidValidity, uint? DestUid);
