namespace MailBridge.Reporting;

/// <summary>Options that shape a report. Subjects, message ids and message content are never included, whatever is set here.</summary>
public sealed record ReportOptions
{
    /// <summary>
    /// Pseudonymise identifying values. Mail addresses keep their domain and the local part becomes a stable
    /// token (<c>user-3F2A9C01@example.org</c>); folder path segments below the first become <c>Folder-3F2A9C01</c>;
    /// account labels, device and Windows user names become tokens. Customer and engineer names are kept.
    /// </summary>
    public bool Redact { get; init; }

    /// <summary>Include the per-folder evidence rows. Totals are always computed from every folder.</summary>
    public bool IncludeFolderDetail { get; init; } = true;

    /// <summary>Clock for the generated-at stamp. Defaults to the store's clock.</summary>
    public TimeProvider? Clock { get; init; }

    /// <summary>Zone for the local generated-at stamp. Defaults to the zone of this device.</summary>
    public TimeZoneInfo? LocalZone { get; init; }

    /// <summary>Upper bound for conflict and exception detail rows; counts are always complete.</summary>
    public int MaxDetailRows { get; init; } = 5000;

    /// <summary>Overrides for the device and Windows user names (used by tests and by a service running as another account).</summary>
    public string? DeviceName { get; init; }
    public string? WindowsUser { get; init; }
}

public enum ReadinessState { NotReady = 0, ReadyWithAcknowledgedExceptions = 1, Ready = 2 }

/// <summary>Everything a report states, in one immutable value. Writers only format; they never query.</summary>
public sealed record ReportModel
{
    public const int CurrentSchemaVersion = 1;
    public const string ProductName = "SnelsonServer MailBridge";
    public const string ProductSubtitle = "Microsoft 365 Email Migration";

    public int SchemaVersion { get; init; } = CurrentSchemaVersion;
    public string Product { get; init; } = ProductName;
    public string Subtitle { get; init; } = ProductSubtitle;
    public string Version { get; init; } = "";
    public DateTimeOffset GeneratedAtUtc { get; init; }
    /// <summary>Same instant as <see cref="GeneratedAtUtc"/>, carried with the device's explicit UTC offset.</summary>
    public DateTimeOffset GeneratedAtLocal { get; init; }
    public bool Redacted { get; init; }
    public bool FolderDetailIncluded { get; init; } = true;

    public string Customer { get; init; } = "";
    public string Engineer { get; init; } = "";
    public string Reference { get; init; } = "";
    public string DeviceName { get; init; } = "";
    public string WindowsUser { get; init; } = "";

    public ReadinessState Readiness { get; init; }
    /// <summary>"Ready", "Ready with acknowledged exceptions" or "Not ready".</summary>
    public string ReadinessText { get; init; } = "";
    /// <summary>Blocking reasons when not ready; the accepted exceptions when ready with exceptions.</summary>
    public IReadOnlyList<string> ReadinessReasons { get; init; } = [];
    public string EngineState { get; init; } = "";
    public string EngineStateText { get; init; } = "";

    public VerificationInfo Verification { get; init; } = new();
    public IReadOnlyList<AccountInfo> Sources { get; init; } = [];
    public IReadOnlyList<AccountInfo> Targets { get; init; } = [];
    public IReadOnlyList<SetInfo> Sets { get; init; } = [];
    public IReadOnlyList<FolderEvidence> Folders { get; init; } = [];
    public ReportTotals Totals { get; init; } = new();
    public ConflictSummary Conflicts { get; init; } = new();
    public IReadOnlyList<FailureGroup> Failures { get; init; } = [];
    public IReadOnlyList<AcceptedException> AcceptedExceptions { get; init; } = [];
    public IReadOnlyList<IssueGroup> OpenIssues { get; init; } = [];
    public IReadOnlyList<string> MethodNotes { get; init; } = [];
}

public sealed record VerificationInfo
{
    /// <summary>"None", "Quick", "Standard" or "Deep".</summary>
    public string Level { get; init; } = "None";
    public string LevelMeaning { get; init; } = "";
    public long? RunId { get; init; }
    public DateTimeOffset? StartedUtc { get; init; }
    public DateTimeOffset? FinishedUtc { get; init; }
    public bool? Clean { get; init; }
    /// <summary>True when the evidence was read back from the stored run because none was passed in.</summary>
    public bool LoadedFromStore { get; init; }
    public DateTimeOffset? CutoverCheckpointUtc { get; init; }
    public DateTimeOffset? CutoverVerifiedUtc { get; init; }
    public int? LateArrivals { get; init; }
    public bool SourceStillActive { get; init; }
    public string SourceActivityBasis { get; init; } = "";
    public DateTimeOffset? MonitoringGapFromUtc { get; init; }
    public DateTimeOffset? MonitoringGapToUtc { get; init; }
    /// <summary>Mapped, monitored folders with no complete scan since the gap ended.</summary>
    public int FoldersNotRescannedSinceGap { get; init; }
    public long OperationsChangedAfterVerification { get; init; }
    public bool UnresolvedGap { get; init; }
    /// <summary>Plain statements about what the verification does and does not cover.</summary>
    public IReadOnlyList<string> Statements { get; init; } = [];
}

public sealed record AccountInfo
{
    /// <summary>"Source" or "Target".</summary>
    public string Role { get; init; } = "";
    public string Name { get; init; } = "";
    public string Kind { get; init; } = "";
    public string Address { get; init; } = "";
    public bool Enabled { get; init; }
    public string State { get; init; } = "";
    public DateTimeOffset? LastSuccessUtc { get; init; }
    public string? LastError { get; init; }
    public int Folders { get; init; }
    public long Items { get; init; }
    /// <summary>Targets only: the last engineer-approved write test of the mailbox in one line, or null when none was run.</summary>
    public string? WriteTest { get; init; }
}

public sealed record SwitchInfo
{
    public bool ItemMoves { get; init; }
    public bool FolderRenames { get; init; }
    public bool ReadState { get; init; }
    public bool Flags { get; init; }
    public bool Categories { get; init; }
    public bool DeletionHandling { get; init; }
}

public sealed record SetInfo
{
    public string Id { get; init; } = "";
    public string Name { get; init; } = "";
    public string Policy { get; init; } = "";
    public string PolicyMeaning { get; init; } = "";
    public bool Enabled { get; init; }
    public bool Paused { get; init; }
    public int Revision { get; init; }
    public SwitchInfo Switches { get; init; } = new();
    public IReadOnlyList<MappingInfo> Mappings { get; init; } = [];
}

public sealed record MappingInfo
{
    public string Id { get; init; } = "";
    public string SourceAccount { get; init; } = "";
    public string SourcePath { get; init; } = "";
    public string TargetMailbox { get; init; } = "";
    public string TargetPath { get; init; } = "";
    public bool IncludeChildren { get; init; }
    public bool Flatten { get; init; }
    /// <summary>History mode: FullHistory, NewMailOnly, HistoricalOnly or DateRange.</summary>
    public string History { get; init; } = "";
    public bool Monitoring { get; init; }
    public string Scope { get; init; } = "";
    public string Duplicates { get; init; } = "";
    public bool Paused { get; init; }
    public DateTimeOffset? BaselineAtUtc { get; init; }
    public DateTimeOffset? SnapshotAtUtc { get; init; }
    public int FoldersCovered { get; init; }
    public int FoldersNeverScanned { get; init; }
    public DateTimeOffset? OldestCompleteScanUtc { get; init; }
    public DateTimeOffset? NewestCompleteScanUtc { get; init; }
    public long InScope { get; init; }
    public long Done { get; init; }
    public long Pending { get; init; }
    public long Failed { get; init; }
    public long Excluded { get; init; }
    public long Bytes { get; init; }
}

/// <summary>Evidence for one source folder in one replication set. Counts are tracked occurrences.</summary>
public sealed record FolderEvidence
{
    public string SetId { get; init; } = "";
    public string SetName { get; init; } = "";
    public string? MappingId { get; init; }
    public string SourceAccount { get; init; } = "";
    public string SourcePath { get; init; } = "";
    public string TargetMailbox { get; init; } = "";
    public string TargetPath { get; init; } = "";
    public string Policy { get; init; } = "";
    public string Scope { get; init; } = "";
    public int SourcePresent { get; init; }
    public int Migrated { get; init; }
    public int MatchedExisting { get; init; }
    public int Missing { get; init; }
    public int Pending { get; init; }
    public int Failed { get; init; }
    public int Excluded { get; init; }
    public int Unverified { get; init; }
    public int StaleLocation { get; init; }
    public int DestinationChanged { get; init; }
    public int ExtraOwnedRetained { get; init; }
    public int AwaitingDecision { get; init; }
    public int DeepChecked { get; init; }
    public int DeepMismatch { get; init; }
    public long Bytes { get; init; }
    public DateTimeOffset? LastCompleteScanUtc { get; init; }
    public bool ScanCurrent { get; init; }
    public bool Clean { get; init; }
    public IReadOnlyList<string> Discrepancies { get; init; } = [];
}

public sealed record ReportTotals
{
    // Sums of the per-folder verification evidence.
    public int FoldersVerified { get; init; }
    public int FoldersClean { get; init; }
    public long SourcePresent { get; init; }
    public long Migrated { get; init; }
    public long MatchedExisting { get; init; }
    public long Missing { get; init; }
    public long Pending { get; init; }
    public long FailedItems { get; init; }
    public long Excluded { get; init; }
    public long Unverified { get; init; }
    public long StaleLocation { get; init; }
    public long DestinationChanged { get; init; }
    public long ExtraOwnedRetained { get; init; }
    public long AwaitingDecision { get; init; }
    public long DeepChecked { get; init; }
    public long DeepMismatch { get; init; }
    public long VerifiedBytes { get; init; }

    // Ledger totals (whole state database).
    public long ItemsTracked { get; init; }
    public long CopiesCreated { get; init; }
    public long BytesCopied { get; init; }
    public long MovesPerformed { get; init; }
    public long IntentionalCopies { get; init; }
    public long DuplicatesSkipped { get; init; }
    public long FailedOperations { get; init; }
    public long FailedOperationsAcknowledged { get; init; }
    public long QueuedOperations { get; init; }
    public long UncertainWrites { get; init; }
    public long BlockedOperations { get; init; }
    public long AwaitingCorrelation { get; init; }
    public long OpenErrors { get; init; }
    public long OpenWarnings { get; init; }
}

public sealed record KindCount(string Kind, long Open, long Resolved, long Acknowledged);

public sealed record ConflictSummary
{
    public long Open { get; init; }
    public long Resolved { get; init; }
    public long Acknowledged { get; init; }
    public IReadOnlyList<KindCount> ByKind { get; init; } = [];
    /// <summary>Open and acknowledged conflicts (resolved ones are only counted).</summary>
    public IReadOnlyList<ConflictInfo> Items { get; init; } = [];
    public bool ItemsTruncated { get; init; }
}

public sealed record ConflictInfo
{
    public long Id { get; init; }
    public string Kind { get; init; } = "";
    /// <summary>"Open" or "Acknowledged".</summary>
    public string Status { get; init; } = "";
    public string Set { get; init; } = "";
    public string? SourceFolder { get; init; }
    public DateTimeOffset CreatedUtc { get; init; }
    public DateTimeOffset? ClosedUtc { get; init; }
    public string Summary { get; init; } = "";
    public string? Resolution { get; init; }
    public string? Reason { get; init; }
}

/// <summary>Failed operations grouped by kind and error class.</summary>
public sealed record FailureGroup(string Operation, string ErrorClass, long Count, long Acknowledged);

/// <summary>Something a person explicitly accepted. It is an exception, never a success.</summary>
public sealed record AcceptedException
{
    /// <summary>"Issue" or "Conflict".</summary>
    public string Type { get; init; } = "";
    public long Id { get; init; }
    /// <summary>Issue cause code, or conflict kind.</summary>
    public string Code { get; init; } = "";
    public string Severity { get; init; } = "";
    public string? SourceFolder { get; init; }
    public string Message { get; init; } = "";
    /// <summary>The engineer's stated reason.</summary>
    public string Reason { get; init; } = "";
    public DateTimeOffset? AcknowledgedAtUtc { get; init; }
    public string? AcknowledgedBy { get; init; }
    public DateTimeOffset FirstSeenUtc { get; init; }
    public DateTimeOffset LastSeenUtc { get; init; }
    public int Occurrences { get; init; }
    /// <summary>True when the exception covers an item that failed to migrate.</summary>
    public bool FailedItem { get; init; }
    /// <summary>Always "Accepted exception - not migrated/not resolved"; present so no consumer mistakes it for success.</summary>
    public string Outcome { get; init; } = AcceptedOutcome;

    public const string AcceptedOutcome = "Accepted exception (not a success)";
}

/// <summary>Open, unacknowledged errors and warnings sharing one cause code.</summary>
public sealed record IssueGroup
{
    public string Code { get; init; } = "";
    public string Severity { get; init; } = "";
    public long Count { get; init; }
    public long Occurrences { get; init; }
    public DateTimeOffset FirstSeenUtc { get; init; }
    public DateTimeOffset LastSeenUtc { get; init; }
    public string ExampleMessage { get; init; } = "";
    public string? Remediation { get; init; }
}
