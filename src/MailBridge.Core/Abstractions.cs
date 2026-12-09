namespace MailBridge.Core;

/// <summary>
/// Read-only access to one source account. Implementations must never send, delete, move,
/// mark as read, change flags or otherwise alter source mail.
/// </summary>
public interface ISourceConnector : IAsyncDisposable
{
    SourceKind Kind { get; }
    SourceCapabilities Capabilities { get; }

    Task<ConnectionTestResult> TestAsync(CancellationToken ct);

    Task<IReadOnlyList<SourceFolderInfo>> ListFoldersAsync(CancellationToken ct);

    /// <summary>Cheap listing of identifiers (and flags) of every item in the folder.</summary>
    Task<FolderListing> ListItemsAsync(string folderId, CancellationToken ct);

    /// <summary>Metadata for specific items. Items that no longer exist are simply omitted.</summary>
    Task<IReadOnlyList<SourceItemMeta>> FetchMetadataAsync(string folderId, IReadOnlyCollection<string> itemIds, CancellationToken ct);

    /// <summary>Fetch the message as MIME without marking it read. Returns null if it is no longer at that location.</summary>
    Task<FetchedMessage?> FetchMimeAsync(string folderId, string itemId, CancellationToken ct);

    /// <summary>
    /// Raised with a folder id (or null for "something changed, rediscover") when the provider
    /// pushes a change notification. Hints are never proof; they only prioritise a scan.
    /// </summary>
    event Action<string?>? ChangeHint;

    /// <summary>Begin delivering hints for the given folders. Must be called before the initial inventory.</summary>
    Task SubscribeAsync(IReadOnlyCollection<string> folderIds, CancellationToken ct);
}

/// <summary>
/// A source whose item identifiers are only meaningful within one epoch of a folder (IMAP UIDs within a
/// UIDVALIDITY). The caller says which epoch its identifier belongs to; if the folder has moved on, nothing
/// is returned, because the same identifier may now name a different message.
/// </summary>
public interface IEpochAwareSource
{
    Task<FetchedMessage?> FetchMimeAsync(string folderId, string itemId, string? expectedEpoch, CancellationToken ct);
}

/// <summary>
/// Optional capability of a destination: an engineer-approved test of the writes a migration needs, in a
/// dedicated test folder. Nothing outside that folder is touched and nothing is deleted permanently.
/// </summary>
public interface IDestinationProbe
{
    Task<DestinationProbeResult> ProbeWritesAsync(string testFolderPath, CancellationToken ct);
}

/// <summary>What the write test found. A null value means "not tested" (for example because an earlier step failed).</summary>
public sealed record DestinationProbeResult
{
    public bool? FolderCreated { get; init; }
    public bool? Appended { get; init; }
    /// <summary>The server returned the new message's identity (UIDPLUS APPENDUID).</summary>
    public bool? AppendIdentityReturned { get; init; }
    public bool? FlagsPreserved { get; init; }
    public bool? InternalDatePreserved { get; init; }
    public bool? BytesIdentical { get; init; }
    public bool? FlagsChangeable { get; init; }
    public bool? ServerSideMove { get; init; }
    public long? AppendLimitBytes { get; init; }
    public string? Quota { get; init; }
    public string TestFolderPath { get; init; } = "";
    /// <summary>Plain-language notes: what failed and why, and what was left behind in the test folder.</summary>
    public List<string> Notes { get; init; } = [];
}

/// <summary>Write access to exactly one destination mailbox.</summary>
public interface IDestinationMailbox : IAsyncDisposable
{
    Task<DestinationCapabilities> ConnectAsync(CancellationToken ct);

    Task<IReadOnlyList<DestFolderInfo>> ListFoldersAsync(CancellationToken ct);

    /// <summary>Returns null when the folder does not exist.</summary>
    Task<DestFolderState?> GetFolderAsync(string path, CancellationToken ct);

    Task<DestFolderState> EnsureFolderAsync(string path, CancellationToken ct);

    /// <summary>APPEND with explicit internal date. Uid is null when the server does not return APPENDUID.</summary>
    Task<AppendResult> AppendAsync(string path, Stream mime, MailFlags flags, DateTimeOffset internalDate, CancellationToken ct);

    /// <summary>Server-side UID MOVE. Throws <see cref="MoveNotSupportedException"/> when unavailable; never falls back to copy/delete.</summary>
    Task<MoveResult> MoveAsync(string fromPath, uint uid, string toPath, CancellationToken ct);

    /// <summary>Header metadata of all messages with UID ≥ <paramref name="minUid"/>.</summary>
    Task<IReadOnlyList<DestItemMeta>> FetchIndexAsync(string path, uint minUid, CancellationToken ct);

    Task<IReadOnlyList<uint>> ListUidsAsync(string path, CancellationToken ct);

    Task<Stream?> FetchMimeAsync(string path, uint uid, CancellationToken ct);

    /// <summary>Metadata of one message, or null when that UID is not (or no longer) in the folder.</summary>
    Task<DestItemMeta?> FetchOneAsync(string path, uint uid, CancellationToken ct);

    /// <summary>Set the flags selected by <paramref name="mask"/> to the values in <paramref name="flags"/>; other flags are untouched.</summary>
    Task SetFlagsAsync(string path, uint uid, MailFlags flags, MailFlags mask, CancellationToken ct);

    /// <summary>Path of the recoverable Deleted Items folder, if one can be identified.</summary>
    Task<string?> GetDeletedItemsPathAsync(CancellationToken ct);
}

public interface ISourceConnectorFactory
{
    ISourceConnector Create(SourceAccount account);
}

public interface IDestinationFactory
{
    IDestinationMailbox Create(TargetMailbox mailbox);
}

/// <summary>Protects secrets at rest for the current Windows user (DPAPI) and holds nothing in plain text.</summary>
public interface ISecretStore
{
    void Set(string key, string secret);
    string? Get(string key);
    void Remove(string key);
}

public class MoveNotSupportedException() : Exception("The destination server does not support UID MOVE.");

/// <summary>Authentication must be repaired interactively before this account can continue.</summary>
public class AuthenticationRequiredException(string message, Exception? inner = null) : Exception(message, inner);

/// <summary>The provider is temporarily unreachable (offline, Outlook closed, store disconnected).</summary>
public class ProviderUnavailableException(string message, Exception? inner = null) : Exception(message, inner);

/// <summary>The server asked us to slow down.</summary>
public class ThrottledException(string message, TimeSpan? retryAfter = null) : Exception(message)
{
    public TimeSpan? RetryAfter { get; } = retryAfter;
}

/// <summary>
/// The item exists but its content is not available yet (headers-only download, cached-mode item still
/// synchronising). Not a failure: the upload waits and is tried again without using up its retry budget.
/// </summary>
public class ItemNotReadyException(string message, Exception? inner = null) : Exception(message, inner);

public class QuotaExceededException(string message) : Exception(message);

/// <summary>This message can never be uploaded as it is (too large, malformed beyond repair).</summary>
public class PermanentItemException(string message) : Exception(message);

public static class ErrorClass
{
    public const string Auth = "auth";
    public const string Unavailable = "unavailable";
    public const string Throttled = "throttled";
    public const string Quota = "quota";
    public const string Item = "item";
    public const string Permission = "permission";
    public const string Disk = "disk";
    public const string MoveUnsupported = "move-unsupported";
    public const string Transient = "transient";
    /// <summary>The destination folder does not exist and the mapping does not allow creating it.</summary>
    public const string FolderMissing = "folder-missing";
    /// <summary>The recoverable Deleted Items folder could not be identified.</summary>
    public const string TrashMissing = "trash-missing";

    /// <summary>
    /// Causes of a blocked operation that someone can remove outside MailBridge (create the folder, enable
    /// automatic creation, a server that now offers MOVE). Operations blocked for one of these are released by
    /// Retry and by saving the mapping; operations waiting for a decision are not.
    /// </summary>
    public static readonly IReadOnlyList<string> Fixable = [FolderMissing, MoveUnsupported, TrashMissing];

    /// <summary>Refusals that concern one message or one capability, not the health of the account.</summary>
    public static bool IsAccountFault(string errorClass) => errorClass is not (Item or MoveUnsupported or Disk or FolderMissing or TrashMissing);

    public static string Classify(Exception ex) => ex switch
    {
        AuthenticationRequiredException => Auth,
        ProviderUnavailableException => Unavailable,
        ThrottledException => Throttled,
        QuotaExceededException => Quota,
        PermanentItemException => Item,
        MoveNotSupportedException => MoveUnsupported,
        UnauthorizedAccessException => Permission,
        IOException io when IsDiskFull(io) => Disk,
        _ => Transient,
    };

    private static bool IsDiskFull(IOException ex) =>
        (ex.HResult & 0xFFFF) is 0x70 or 0x27 || ex.Message.Contains("No space left", StringComparison.OrdinalIgnoreCase);
}
