using System.Text.Json.Serialization;

namespace MailBridge.Core;

/// <summary>A configured source. Secrets are never stored here; they live in <see cref="ISecretStore"/>.</summary>
public sealed record SourceAccount
{
    public required string Id { get; init; }
    public required string Name { get; init; }
    public required SourceKind Kind { get; init; }
    /// <summary>Mail address the account represents, when known.</summary>
    public string Address { get; init; } = "";
    /// <summary>Non-secret connector settings (host, port, security, user, profile, storeId, path…).</summary>
    public Dictionary<string, string> Settings { get; init; } = new(StringComparer.OrdinalIgnoreCase);
    public bool Enabled { get; init; } = true;

    public string Setting(string key, string fallback = "") => Settings.TryGetValue(key, out var v) ? v : fallback;

    /// <summary>
    /// Identity used to detect the same underlying store configured twice (aliases, a PST attached in
    /// Outlook and also added as a file, the same IMAP login added twice).
    /// </summary>
    [JsonIgnore]
    public string StoreIdentity => Kind switch
    {
        SourceKind.Imap or SourceKind.Pop3 => $"net:{Setting("host").ToLowerInvariant()}:{Setting("user").ToLowerInvariant()}",
        SourceKind.Outlook => Setting("storeFile") is { Length: > 0 } f ? $"file:{NormaliseFile(f)}" : $"outlook:{Setting("storeId")}",
        SourceKind.Pst => $"file:{NormaliseFile(Setting("path"))}",
        _ => $"id:{Id}",
    };

    private static string NormaliseFile(string path) => path.Replace('/', '\\').TrimEnd('\\').ToLowerInvariant();
}

public enum TargetAuthMode { Delegated = 0, Certificate = 1 }

/// <summary>One Exchange Online mailbox reached with one signed-in identity in one tenant.</summary>
public sealed record TargetMailbox
{
    public required string Id { get; init; }
    public required string Name { get; init; }
    /// <summary>Expected Entra tenant id (GUID). Sign-in to any other tenant is rejected.</summary>
    public string TenantId { get; init; } = "";
    /// <summary>UPN of the identity that signs in (the user, or a delegate for a shared mailbox).</summary>
    public string SignedInIdentity { get; init; } = "";
    /// <summary>Primary SMTP address of the mailbox that receives mail. Never implied from the sign-in.</summary>
    public required string MailboxAddress { get; init; }
    public TargetAuthMode AuthMode { get; init; }
    public Dictionary<string, string> Settings { get; init; } = new(StringComparer.OrdinalIgnoreCase);
    public bool Enabled { get; init; } = true;

    [JsonIgnore] public bool IsSharedMailbox => !string.Equals(SignedInIdentity, MailboxAddress, StringComparison.OrdinalIgnoreCase) && SignedInIdentity.Length > 0;
    public string Setting(string key, string fallback = "") => Settings.TryGetValue(key, out var v) ? v : fallback;
}

public sealed record ChangeSwitches
{
    public bool ItemMoves { get; init; } = true;
    public bool FolderRenames { get; init; }
    public bool ReadState { get; init; }
    public bool Flags { get; init; }
    /// <summary>
    /// Kept so that saved configurations stay readable. The engine does not act on it: IMAP, the only
    /// transport to Exchange Online that preserves original messages, has no representation for Outlook
    /// categories, so they cannot be written. Validation says so when the switch is on.
    /// </summary>
    public bool Categories { get; init; }
    public bool DeletionHandling { get; init; }
}

/// <summary>
/// A replication set is one independent target branch: within it every source folder resolves to at most one
/// destination folder, so a move between two of its folders is recognisable. Fan-out is modelled as several sets.
/// </summary>
public sealed record ReplicationSet
{
    public required string Id { get; init; }
    public required string Name { get; init; }
    public ReplicationPolicy Policy { get; init; } = ReplicationPolicy.MirrorMoves;
    public ChangeSwitches Switches { get; init; } = new();
    public bool Enabled { get; init; } = true;
    public bool Paused { get; init; }
    /// <summary>Incremented on every mapping edit. Queued operations carry the revision they were planned under.</summary>
    public int Revision { get; init; } = 1;
    public int SettlementSeconds { get; init; } = 120;
    /// <summary>More moves than this within <see cref="BulkChangeWindowSeconds"/> require engineer approval.</summary>
    public int BulkChangeThreshold { get; init; } = 500;
    /// <summary>
    /// Sliding window over which detected moves are added up for the bulk-change threshold. A rule or a mass
    /// filing action is seen folder by folder, over several scans; the window makes those count as one change.
    /// </summary>
    public int BulkChangeWindowSeconds { get; init; } = 900;
    public int SoftDeleteGraceHours { get; init; } = 72;
}

public sealed record Mapping
{
    public required string Id { get; init; }
    public required string SetId { get; init; }
    public required string SourceAccountId { get; init; }
    /// <summary>Provider folder id (stable where the provider supports it).</summary>
    public required string SourceFolderId { get; init; }
    /// <summary>Path at the time the mapping was made; used for display and as a fallback when ids are not stable.</summary>
    public required string SourcePath { get; init; }
    public bool IncludeChildren { get; init; }
    /// <summary>New subfolders discovered later are included automatically when IncludeChildren is set.</summary>
    public bool DiscoverNewChildren { get; init; } = true;
    /// <summary>
    /// When <see cref="DiscoverNewChildren"/> is off: the provider ids of the subfolders that existed when the
    /// mapping was last saved. Only these are included; subfolders created later are left out.
    /// </summary>
    public List<string> KnownChildFolderIds { get; init; } = [];
    public List<string> ExcludedFolderIds { get; init; } = [];
    public required string TargetMailboxId { get; init; }
    public required string TargetPath { get; init; }
    /// <summary>Place items of all child folders directly in TargetPath.</summary>
    public bool Flatten { get; init; }
    public bool AutoCreateFolders { get; init; } = true;
    public HistoryMode History { get; init; } = HistoryMode.FullHistory;
    /// <summary>Inclusive local dates for DateRange.</summary>
    public DateOnly? RangeFrom { get; init; }
    public DateOnly? RangeTo { get; init; }
    /// <summary>IANA or Windows time zone id used to interpret the range. Empty = local zone of the device.</summary>
    public string TimeZoneId { get; init; } = "";
    /// <summary>Continue monitoring after the initial pass.</summary>
    public bool Monitor { get; init; } = true;
    public DuplicatePolicy Duplicates { get; init; } = DuplicatePolicy.SkipExisting;
    /// <summary>
    /// Higher values go first: within a work lane the operations of a higher-priority mapping are taken before
    /// those of a lower one. Lower priorities still receive a share of the work, so they are never starved.
    /// </summary>
    public int Priority { get; init; }
    public bool Paused { get; init; }
}

/// <summary>Customer / engagement details printed on reports.</summary>
public sealed record JobDetails
{
    public string Customer { get; init; } = "";
    public string Engineer { get; init; } = "";
    public string Reference { get; init; } = "";
    public string Notes { get; init; } = "";
}

public sealed record EngineSettings
{
    public int IncrementalPollSeconds { get; init; } = 60;
    public int FolderDiscoverySeconds { get; init; } = 300;
    public int LightReconcileSeconds { get; init; } = 900;
    public int FullReconcileSeconds { get; init; } = 86400;
    public int MaxAttempts { get; init; } = 8;
    public int BackoffBaseSeconds { get; init; } = 15;
    public int BackoffMaxSeconds { get; init; } = 1800;
    /// <summary>Parallel write connections per destination mailbox.</summary>
    public int PerMailboxConcurrency { get; init; } = 2;
    /// <summary>Parallel message fetches per source account (1 to 8).</summary>
    public int PerSourceConcurrency { get; init; } = 2;
    /// <summary>Parallel destination writes across all mailboxes of one Microsoft 365 tenant (1 to 16).</summary>
    public int PerTenantConcurrency { get; init; } = 4;
    /// <summary>
    /// Upper bound on planned uploads waiting per replication set and destination mailbox. When it is reached,
    /// historical items stay in the inventory (nothing is dropped) and are planned as the queue drains. New mail
    /// is never held back by it. Only uploads that can run are counted: those of a paused mapping are left out,
    /// and no further history is queued for a paused mapping, so work that waits never takes the place of work
    /// that can run. The name is kept for saved settings; the bound is no longer shared by a whole set.
    /// </summary>
    public int MaxQueuedUploadsPerSet { get; init; } = 20000;
    /// <summary>0 = unlimited.</summary>
    public long BandwidthBytesPerSecond { get; init; }
    /// <summary>After this many consecutive live/move operations one historical operation is taken, so backfill is never starved.</summary>
    public int LiveBurst { get; init; } = 4;
    public int CircuitBreakerFailures { get; init; } = 5;
    public int CircuitBreakerCooldownSeconds { get; init; } = 120;
    public long MinFreeDiskBytes { get; init; } = 512L * 1024 * 1024;
    public bool LogSubjects { get; init; }
    public int ActivityRetentionDays { get; init; } = 30;
    public bool PauseOnBattery { get; init; }
    public bool PauseOnMetered { get; init; }
    /// <summary>"HH:mm-HH:mm" window in which historical backfill may run; empty = always.</summary>
    public string BackfillHours { get; init; } = "";
    public bool StartAtSignIn { get; init; } = true;
    public bool Notifications { get; init; }
    public string Theme { get; init; } = "System";
    public bool SafetyStop { get; init; }
    public bool HealthSnapshotEnabled { get; init; } = true;
}
