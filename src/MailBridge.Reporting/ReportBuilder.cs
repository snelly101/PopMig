using System.Globalization;
using System.Text.Json;
using MailBridge.Core;
using MailBridge.Core.Mappings;
using MailBridge.Engine;
using MailBridge.Storage;

namespace MailBridge.Reporting;

/// <summary>
/// Builds the one <see cref="ReportModel"/> every writer formats. Reads the engine's DTOs and, for what they do
/// not carry (acknowledgement time and actor, conflict and failure groupings, mapping baselines), the state
/// database directly. It only reads: nothing is written, and nothing leaves this computer.
/// Subjects, message ids and message content are never read into the model.
/// </summary>
public static class ReportBuilder
{
    public static ReportModel Build(Store store, EngineStatus status, VerificationReport? verification, CutoverReport? cutover, ReportOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(status);
        options ??= new ReportOptions();
        var db = store.Db;
        var now = (options.Clock ?? store.Time).GetUtcNow().ToUniversalTime();
        var zone = options.LocalZone ?? TimeZoneInfo.Local;
        var job = store.Job;

        var redactor = new Redactor(options.Redact, (db.Scalar<long?>("SELECT MIN(applied_at) FROM schema_version") ?? 0).ToString(CultureInfo.InvariantCulture));
        var device = options.DeviceName ?? Environment.MachineName;
        var user = options.WindowsUser ?? Environment.UserName;

        var accounts = store.SourceAccounts();
        var mailboxes = store.TargetMailboxes();
        var sets = store.Sets();
        var mappings = store.Mappings();
        var folders = store.Folders();
        var engine = new MappingEngine(mappings, folders.Where(f => f.Present).Select(EngineContext.ToRef));

        RegisterLiterals(redactor, db, accounts, mailboxes, mappings, folders, device, user);

        // ---- verification evidence ---------------------------------------------------------------
        verification ??= cutover?.Verification;
        var loaded = false;
        if (verification == null)
        {
            verification = LoadLastVerification(db);
            loaded = verification != null;
        }
        var evidence = (verification?.Folders ?? []).Select(f => ToEvidence(f, redactor)).ToList();

        // ---- sets, mappings and coverage -----------------------------------------------------------
        var accountLabel = accounts.ToDictionary(a => a.Id, a => redactor.Address(a.Name));
        var mailboxLabel = mailboxes.ToDictionary(m => m.Id, m => redactor.Address(m.MailboxAddress));
        var progress = status.Mappings.GroupBy(m => m.MappingId).ToDictionary(g => g.Key, g => g.First());
        var present = folders.Where(f => f.Present).ToList();
        var setInfos = new List<SetInfo>();
        var monitoredFolders = new Dictionary<long, FolderRow>();
        var anyMonitoring = false;
        foreach (var set in sets)
        {
            var infos = new List<MappingInfo>();
            foreach (var m in mappings.Where(m => m.SetId == set.Id).OrderBy(m => m.Priority).ThenBy(m => m.Id, StringComparer.Ordinal))
            {
                var covered = present.Where(f => engine.Resolve(set.Id, EngineContext.ToRef(f))?.Mapping.Id == m.Id).ToList();
                var monitoring = m.Monitor && m.History != HistoryMode.HistoricalOnly;
                if (monitoring && set.Enabled)
                {
                    anyMonitoring = true;
                    foreach (var f in covered) monitoredFolders[f.Id] = f;
                }
                var scans = covered.Where(f => f.LastCompleteStarted != null).Select(f => f.LastCompleteStarted!.Value).ToList();
                progress.TryGetValue(m.Id, out var p);
                infos.Add(new MappingInfo
                {
                    Id = redactor.Id("Mapping", m.Id),
                    SourceAccount = accountLabel.GetValueOrDefault(m.SourceAccountId) ?? redactor.Address(m.SourceAccountId),
                    SourcePath = redactor.Path(engine.RootPath(m)),
                    TargetMailbox = mailboxLabel.GetValueOrDefault(m.TargetMailboxId) ?? redactor.Address(m.TargetMailboxId),
                    TargetPath = redactor.Path(m.TargetPath),
                    IncludeChildren = m.IncludeChildren, Flatten = m.Flatten,
                    History = m.History.ToString(), Monitoring = monitoring, Scope = MappingEngine.DescribeScope(m),
                    Duplicates = m.Duplicates.ToString(), Paused = m.Paused || set.Paused,
                    BaselineAtUtc = store.MappingBaseline(m.Id), SnapshotAtUtc = store.MappingSnapshot(m.Id),
                    FoldersCovered = covered.Count, FoldersNeverScanned = covered.Count - scans.Count,
                    OldestCompleteScanUtc = scans.Count == 0 ? null : scans.Min(), NewestCompleteScanUtc = scans.Count == 0 ? null : scans.Max(),
                    InScope = p?.InScope ?? 0, Done = p?.Done ?? 0, Pending = p?.Pending ?? 0, Failed = p?.Failed ?? 0, Excluded = p?.Excluded ?? 0, Bytes = p?.Bytes ?? 0,
                });
            }
            setInfos.Add(new SetInfo
            {
                Id = redactor.Text(set.Id), Name = redactor.Text(set.Name), Policy = set.Policy.ToString(), PolicyMeaning = PolicyMeaning(set.Policy),
                Enabled = set.Enabled, Paused = set.Paused, Revision = set.Revision,
                Switches = new SwitchInfo
                {
                    ItemMoves = set.Switches.ItemMoves, FolderRenames = set.Switches.FolderRenames, ReadState = set.Switches.ReadState,
                    Flags = set.Switches.Flags, Categories = set.Switches.Categories, DeletionHandling = set.Switches.DeletionHandling,
                },
                Mappings = infos,
            });
        }

        // ---- readiness -----------------------------------------------------------------------------
        var readinessName = cutover?.Readiness ?? status.CutoverReadiness;
        var readiness = readinessName switch
        {
            "Ready" => ReadinessState.Ready,
            "ReadyWithAcknowledgedExceptions" => ReadinessState.ReadyWithAcknowledgedExceptions,
            _ => ReadinessState.NotReady,   // anything unknown is never presented as ready
        };
        var reasons = (cutover?.Reasons ?? status.CutoverReasons).Select(r => redactor.Text(r)).ToList();
        if (readiness == ReadinessState.NotReady && reasons.Count == 0) reasons.Add("The engine did not report readiness.");

        // ---- verification statement ------------------------------------------------------------------
        var gapFrom = status.MonitoringGapFrom;
        var gapTo = status.MonitoringGapTo;
        var notRescanned = gapTo == null ? 0 : monitoredFolders.Values.Count(f => f.LastCompleteStarted == null || f.LastCompleteStarted < gapTo);
        var changedAfter = verification == null ? 0 : db.Scalar<long>("SELECT COUNT(*) FROM operation WHERE updated>?", verification.Finished);
        var stillActive = cutover?.SourceStillActive == true || anyMonitoring;
        var basis = cutover?.SourceStillActive == true
            ? $"The cutover check found {cutover.LateArrivals} late arrival(s) at the source while it ran."
            : anyMonitoring ? "At least one mapping is still monitoring its source, so new mail may still arrive there."
            : "No mapping monitors its source; every mapping is a bounded snapshot.";
        var unresolvedGap = notRescanned > 0 || changedAfter > 0 || verification == null;
        var statements = new List<string>();
        if (verification == null) statements.Add("No verification has been run. Nothing in this report is verified against Microsoft 365.");
        else
        {
            statements.Add($"Verified at {Stamp(verification.Finished)} ({verification.Level} level). The evidence describes that moment.");
            if (stillActive) statements.Add($"The source is still active. Mail that arrived or changed at the source after {Stamp(verification.Finished)} is not covered by this verification.");
            if (changedAfter > 0) statements.Add($"{changedAfter} operation(s) were recorded after the verification finished; verify again before relying on these figures.");
        }
        if (gapFrom != null && gapTo != null)
        {
            statements.Add($"Monitoring was not running between {Stamp(gapFrom.Value)} and {Stamp(gapTo.Value)} (sleep, shutdown or crash).");
            statements.Add(notRescanned > 0
                ? $"Unresolved gap: {notRescanned} monitored folder(s) have not been scanned completely since monitoring resumed, so changes made during the gap may be unknown."
                : "Every monitored folder has been scanned completely since monitoring resumed; changes made during the gap were picked up by those scans.");
        }
        else if (verification != null && !unresolvedGap) statements.Add("No monitoring gap is recorded and nothing changed after the verification.");

        var verificationInfo = new VerificationInfo
        {
            Level = verification?.Level.ToString() ?? "None",
            LevelMeaning = verification == null ? "No verification evidence is available." : LevelMeaning(verification.Level),
            RunId = verification?.RunId, StartedUtc = verification?.Started, FinishedUtc = verification?.Finished, Clean = verification?.Clean,
            LoadedFromStore = loaded,
            CutoverCheckpointUtc = cutover?.CheckpointAt, CutoverVerifiedUtc = cutover?.VerifiedAt, LateArrivals = cutover?.LateArrivals,
            SourceStillActive = stillActive, SourceActivityBasis = basis,
            MonitoringGapFromUtc = gapFrom, MonitoringGapToUtc = gapTo, FoldersNotRescannedSinceGap = notRescanned,
            OperationsChangedAfterVerification = changedAfter, UnresolvedGap = unresolvedGap, Statements = statements,
        };

        // ---- conflicts, failures, exceptions, issues ---------------------------------------------------
        var conflicts = BuildConflicts(db, redactor, options.MaxDetailRows);
        var failures = db.Query("""
            SELECT o.kind, IFNULL(o.error_class,''), COUNT(*),
                   SUM(CASE WHEN EXISTS (SELECT 1 FROM issue s WHERE s.operation_id=o.id AND s.acknowledged=1) THEN 1 ELSE 0 END)
            FROM operation o WHERE o.state=6 GROUP BY o.kind, IFNULL(o.error_class,'') ORDER BY o.kind, 2
            """, r => new FailureGroup(((OperationKind)r.I(0)).ToString(), r.S(1).Length == 0 ? "Unclassified" : r.S(1), r.L(2), r.L(3)));
        var accepted = BuildAccepted(db, redactor, options.MaxDetailRows);
        var openIssues = BuildOpenIssues(db, redactor);

        var totals = new ReportTotals
        {
            FoldersVerified = evidence.Count, FoldersClean = evidence.Count(e => e.Clean),
            SourcePresent = evidence.Sum(e => (long)e.SourcePresent), Migrated = evidence.Sum(e => (long)e.Migrated),
            MatchedExisting = evidence.Sum(e => (long)e.MatchedExisting), Missing = evidence.Sum(e => (long)e.Missing),
            Pending = evidence.Sum(e => (long)e.Pending), FailedItems = evidence.Sum(e => (long)e.Failed), Excluded = evidence.Sum(e => (long)e.Excluded),
            Unverified = evidence.Sum(e => (long)e.Unverified), StaleLocation = evidence.Sum(e => (long)e.StaleLocation),
            DestinationChanged = evidence.Sum(e => (long)e.DestinationChanged), ExtraOwnedRetained = evidence.Sum(e => (long)e.ExtraOwnedRetained),
            AwaitingDecision = evidence.Sum(e => (long)e.AwaitingDecision), DeepChecked = evidence.Sum(e => (long)e.DeepChecked),
            DeepMismatch = evidence.Sum(e => (long)e.DeepMismatch), VerifiedBytes = evidence.Sum(e => e.Bytes),
            ItemsTracked = status.ItemsTracked, CopiesCreated = status.Copied, BytesCopied = status.BytesCopied, MovesPerformed = status.Moved,
            IntentionalCopies = status.IntentionalCopies, DuplicatesSkipped = status.DuplicatesSkipped,
            FailedOperations = status.Failed, FailedOperationsAcknowledged = failures.Sum(f => f.Acknowledged),
            QueuedOperations = status.QueueLive + status.QueueHistorical + status.QueueMoves + status.QueueRetry,
            UncertainWrites = status.QueueUncertain, BlockedOperations = status.QueueBlocked, AwaitingCorrelation = status.AwaitingCorrelation,
            OpenErrors = status.OpenErrors, OpenWarnings = status.OpenWarnings,
        };

        return new ReportModel
        {
            Version = status.Version.Length > 0 ? status.Version : MigrationEngine.Version,
            GeneratedAtUtc = now, GeneratedAtLocal = TimeZoneInfo.ConvertTime(now, zone),
            Redacted = options.Redact, FolderDetailIncluded = options.IncludeFolderDetail,
            Customer = job.Customer, Engineer = job.Engineer, Reference = job.Reference,
            DeviceName = redactor.Device(device), WindowsUser = redactor.User(user),
            Readiness = readiness, ReadinessText = ReadinessText(readiness), ReadinessReasons = reasons,
            EngineState = status.State, EngineStateText = status.StateText,
            Verification = verificationInfo,
            Sources = status.Sources.Select(a => ToAccount("Source", a, redactor)).ToList(),
            Targets = status.Targets.Select(a => ToAccount("Target", a, redactor) with { WriteTest = WriteTest(store, a.Id, redactor) }).ToList(),
            Sets = setInfos,
            Folders = options.IncludeFolderDetail ? evidence : [],
            Totals = totals, Conflicts = conflicts, Failures = failures, AcceptedExceptions = accepted, OpenIssues = openIssues,
            MethodNotes = MethodNotes(options.Redact),
        };
    }

    public static string ReadinessText(ReadinessState state) => state switch
    {
        ReadinessState.Ready => "Ready",
        ReadinessState.ReadyWithAcknowledgedExceptions => "Ready with acknowledged exceptions",
        _ => "Not ready",
    };

    public static string LevelMeaning(VerifyLevel level) => level switch
    {
        VerifyLevel.Quick => "Quick: a check of MailBridge's own ledger only. Microsoft 365 was not contacted, so it proves nothing about the present state of the destination and is not sufficient for cutover.",
        VerifyLevel.Standard => "Standard: every recorded destination copy was looked up by its server identity (folder and UID) in Microsoft 365 and found where MailBridge recorded it.",
        VerifyLevel.Deep => "Deep: as Standard, and for each deep-checked item the decoded body and attachment fingerprints of the source and the destination message were compared.",
        _ => level.ToString(),
    };

    public static string PolicyMeaning(ReplicationPolicy policy) => policy switch
    {
        ReplicationPolicy.CopyOnly => "Copy only: destination copies stay where they were put; a new source location receives a fresh copy.",
        ReplicationPolicy.MirrorMoves => "Mirror moves: proven moves at the source are followed at the destination; deletions are never propagated.",
        ReplicationPolicy.FullMirror => "Full mirror: mirror moves, plus separately approved removal of owned copies to the recoverable Deleted Items folder.",
        _ => policy.ToString(),
    };

    private static IReadOnlyList<string> MethodNotes(bool redacted)
    {
        var notes = new List<string>
        {
            LevelMeaning(VerifyLevel.Quick),
            LevelMeaning(VerifyLevel.Standard),
            LevelMeaning(VerifyLevel.Deep),
            "Counts are per tracked occurrence: one message present in two source folders is two occurrences, and each is accounted for separately. They are not mailbox message totals.",
            "Only mail MailBridge tracks is counted. Unrelated mail that already was, or later arrived, in the destination mailbox is excluded from every figure and is never touched.",
            "Migrated means MailBridge created the destination copy. Matched existing means an identical message was already there and was not uploaded again (a duplicate skip).",
            "Missing, pending, failed, unverified and destination-changed items are not migrated. An accepted exception records that a named person accepted a shortfall; it is never counted as success.",
            "MailBridge never deletes. The source is only read. In Microsoft 365 nothing is permanently deleted; under the Full mirror policy a separately approved removal moves an owned copy to the recoverable Deleted Items folder.",
            "A move is only followed when it is proven; anything ambiguous is raised as a conflict for a person to decide.",
            "This report contains no subjects, message identifiers or message content. It was produced locally and has not been transmitted anywhere by MailBridge.",
        };
        if (redacted)
            notes.Add("This is a redacted report. Mail addresses keep their domain and the local part is replaced by a stable token; folder names below the first level, account labels, the device name and the Windows user name are replaced by stable tokens. Tokens are consistent between reports from the same migration database.");
        return notes;
    }

    private static string Stamp(DateTimeOffset d) => d.ToUniversalTime().ToString("yyyy-MM-dd HH:mm:ss 'UTC'", CultureInfo.InvariantCulture);

    private static void RegisterLiterals(Redactor r, Database db, List<SourceAccount> accounts, List<TargetMailbox> mailboxes, List<Mapping> mappings, List<FolderRow> folders, string device, string user)
    {
        if (!r.Enabled) return;
        foreach (var a in accounts)
        {
            foreach (var v in new[] { a.Name, a.Address, a.Id }) r.AddLiteral(v, r.Address(v));
        }
        foreach (var m in mailboxes)
        {
            foreach (var v in new[] { m.Name, m.MailboxAddress, m.SignedInIdentity, m.Id }) r.AddLiteral(v, r.Address(v));
        }
        r.AddLiteral(device, r.Device(device));
        r.AddLiteral(user, r.User(user));
        var paths = folders.Select(f => f.Path)
            .Concat(mappings.SelectMany(m => new[] { m.SourcePath, m.TargetPath }))
            .Concat(db.Query("SELECT path FROM target_folder", row => row.S(0)))
            .Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        var segments = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var p in paths)
        {
            var parts = p.Split('/');
            if (parts.Length < 2) continue;
            r.AddLiteral(p, r.Path(p));
            foreach (var s in parts.Skip(1)) segments.Add(s);
        }
        foreach (var s in segments) r.AddLiteral(s, r.Token("Folder", s));
        foreach (var m in mappings) r.AddLiteral(m.Id, r.Id("Mapping", m.Id));
    }

    private static VerificationReport? LoadLastVerification(Database db)
    {
        var run = db.QueryOne("SELECT id, started, finished, level FROM verification_run WHERE finished IS NOT NULL ORDER BY id DESC LIMIT 1",
            r => new { Id = r.L(0), Started = r.D(1)!.Value, Finished = r.D(2)!.Value, Level = r.S(3) });
        if (run == null || !Enum.TryParse<VerifyLevel>(run.Level, out var level)) return null;
        var rows = db.Query("SELECT json FROM verification_result WHERE run_id=? ORDER BY rowid", r => JsonSerializer.Deserialize<FolderVerification>(r.S(0), Store.Json)!, run.Id);
        return new VerificationReport(run.Id, level, run.Started, run.Finished, rows);
    }

    private static FolderEvidence ToEvidence(FolderVerification f, Redactor r) => new()
    {
        SetId = r.Text(f.SetId), SetName = r.Text(f.SetName), MappingId = f.MappingId == null ? null : r.Id("Mapping", f.MappingId),
        SourceAccount = r.Address(f.SourceAccount), SourcePath = r.Path(f.SourcePath),
        TargetMailbox = r.Address(f.TargetMailbox), TargetPath = r.Path(f.TargetPath),
        Policy = f.Policy, Scope = f.Scope,
        SourcePresent = f.SourcePresent, Migrated = f.Migrated, MatchedExisting = f.MatchedExisting, Missing = f.Missing, Pending = f.Pending, Failed = f.Failed,
        Excluded = f.Excluded, Unverified = f.Unverified, StaleLocation = f.StaleLocation, DestinationChanged = f.DestinationChanged,
        ExtraOwnedRetained = f.ExtraOwned, AwaitingDecision = f.AwaitingDecision, DeepChecked = f.DeepChecked, DeepMismatch = f.DeepMismatch,
        Bytes = f.Bytes, LastCompleteScanUtc = f.LastCompleteScan, ScanCurrent = f.ScanCurrent, Clean = f.Clean,
        Discrepancies = f.Discrepancies.Select(d => r.Text(d)).ToList(),
    };

    private static AccountInfo ToAccount(string role, AccountHealth a, Redactor r) => new()
    {
        Role = role, Name = r.Address(a.Name), Kind = a.Kind, Address = r.Address(a.Address), Enabled = a.Enabled, State = a.State,
        LastSuccessUtc = a.LastSuccess, LastError = a.LastError == null ? null : r.Text(a.LastError), Folders = a.Folders, Items = a.Items,
    };

    /// <summary>The last consented write test of a destination mailbox as one line, or null when none was run.</summary>
    private static string? WriteTest(Store store, string mailboxId, Redactor r)
    {
        if (WriteProbeRecord.Read(store, mailboxId) is not { } record) return null;
        var shown = record with { Result = record.Result with { TestFolderPath = r.Path(record.Result.TestFolderPath) } };
        return (shown.Passed ? "Passed " : "Not passed ") + shown.Summary();
    }

    private static ConflictSummary BuildConflicts(Database db, Redactor r, int max)
    {
        var counts = db.Query("SELECT kind, status, COUNT(*) FROM conflict GROUP BY kind, status", row => (Kind: (ConflictKind)row.I(0), Status: (ConflictStatus)row.I(1), N: row.L(2)));
        long Of(ConflictStatus s, ConflictKind? k = null) => counts.Where(c => c.Status == s && (k == null || c.Kind == k)).Sum(c => c.N);
        var byKind = counts.Select(c => c.Kind).Distinct().OrderBy(k => k)
            .Select(k => new KindCount(k.ToString(), Of(ConflictStatus.Open, k), Of(ConflictStatus.Resolved, k), Of(ConflictStatus.Acknowledged, k))).ToList();
        var items = db.Query("""
            SELECT c.id, c.kind, c.status, c.set_id, c.created, c.resolved, c.summary, c.resolution, c.reason, f.path, i.subject, i.message_id
            FROM conflict c LEFT JOIN tracked_item i ON i.id=c.tracked_item_id LEFT JOIN source_folder f ON f.id=i.folder_id
            WHERE c.status IN (0,2) ORDER BY c.id LIMIT ?
            """, row => new ConflictInfo
            {
                Id = row.L(0), Kind = ((ConflictKind)row.I(1)).ToString(), Status = ((ConflictStatus)row.I(2)).ToString(), Set = r.Text(row.SN(3)),
                CreatedUtc = row.D(4)!.Value, ClosedUtc = row.D(5), Summary = r.Text(row.S(6), row.SN(10), row.SN(11)),
                Resolution = row.SN(7) == null ? null : r.Text(row.SN(7), row.SN(10), row.SN(11)),
                Reason = row.SN(8) == null ? null : r.Text(row.SN(8), row.SN(10), row.SN(11)),
                SourceFolder = row.SN(9) == null ? null : r.Path(row.S(9)),
            }, max + 1);
        var truncated = items.Count > max;
        return new ConflictSummary
        {
            Open = Of(ConflictStatus.Open), Resolved = Of(ConflictStatus.Resolved), Acknowledged = Of(ConflictStatus.Acknowledged),
            ByKind = byKind, Items = truncated ? items.Take(max).ToList() : items, ItemsTruncated = truncated,
        };
    }

    private static List<AcceptedException> BuildAccepted(Database db, Redactor r, int max)
    {
        string? Actor(string action, long id)
        {
            var actor = db.Scalar<string>("SELECT actor FROM audit WHERE action=? AND (detail=? OR detail LIKE ?) ORDER BY id DESC LIMIT 1", action, $"id={id}", $"id={id} %");
            return actor == null ? null : r.User(actor);
        }

        var list = db.Query("""
            SELECT s.id, s.at, s.last_at, s.severity, s.code, s.message, s.occurrences, s.ack_reason, s.ack_at, f.path, i.subject, i.message_id,
                   CASE WHEN o.state=6 THEN 1 ELSE 0 END
            FROM issue s LEFT JOIN tracked_item i ON i.id=s.tracked_item_id LEFT JOIN source_folder f ON f.id=i.folder_id LEFT JOIN operation o ON o.id=s.operation_id
            WHERE s.acknowledged=1 AND s.resolved=0 ORDER BY s.id LIMIT ?
            """, row => new AcceptedException
            {
                Type = "Issue", Id = row.L(0), FirstSeenUtc = row.D(1)!.Value, LastSeenUtc = row.D(2)!.Value, Severity = ((IssueSeverity)row.I(3)).ToString(),
                Code = row.S(4), Message = r.Text(row.S(5), row.SN(10), row.SN(11)), Occurrences = row.I(6),
                Reason = r.Text(row.SN(7), row.SN(10), row.SN(11)), AcknowledgedAtUtc = row.D(8),
                SourceFolder = row.SN(9) == null ? null : r.Path(row.S(9)), FailedItem = row.B(12),
            }, max);
        list = list.Select(e => e with { AcknowledgedBy = Actor("issue.acknowledge", e.Id) }).ToList();

        var conflicts = db.Query("""
            SELECT c.id, c.kind, c.created, c.resolved, c.summary, c.reason, f.path, i.subject, i.message_id
            FROM conflict c LEFT JOIN tracked_item i ON i.id=c.tracked_item_id LEFT JOIN source_folder f ON f.id=i.folder_id
            WHERE c.status=2 ORDER BY c.id LIMIT ?
            """, row => new AcceptedException
            {
                Type = "Conflict", Id = row.L(0), Code = ((ConflictKind)row.I(1)).ToString(), Severity = "Conflict",
                FirstSeenUtc = row.D(2)!.Value, LastSeenUtc = row.D(3) ?? row.D(2)!.Value, AcknowledgedAtUtc = row.D(3),
                Message = r.Text(row.S(4), row.SN(7), row.SN(8)), Reason = r.Text(row.SN(5), row.SN(7), row.SN(8)),
                SourceFolder = row.SN(6) == null ? null : r.Path(row.S(6)), Occurrences = 1,
            }, max);
        list.AddRange(conflicts.Select(e => e with { AcknowledgedBy = Actor("conflict.acknowledged", e.Id) }));
        return list;
    }

    private static List<IssueGroup> BuildOpenIssues(Database db, Redactor r)
    {
        var groups = db.Query("""
            SELECT code, severity, COUNT(*), SUM(occurrences), MIN(at), MAX(last_at) FROM issue
            WHERE resolved=0 AND acknowledged=0 AND severity>=1 GROUP BY code, severity ORDER BY severity DESC, code
            """, row => new IssueGroup
            {
                Code = row.S(0), Severity = ((IssueSeverity)row.I(1)).ToString(), Count = row.L(2), Occurrences = row.L(3),
                FirstSeenUtc = row.D(4)!.Value, LastSeenUtc = row.D(5)!.Value,
            });
        return groups.Select(g =>
        {
            var example = db.QueryOne("""
                SELECT s.message, s.remediation, i.subject, i.message_id FROM issue s LEFT JOIN tracked_item i ON i.id=s.tracked_item_id
                WHERE s.code=? AND s.severity=? AND s.resolved=0 AND s.acknowledged=0 ORDER BY s.last_at DESC, s.id DESC LIMIT 1
                """, row => new[] { row.SN(0), row.SN(1), row.SN(2), row.SN(3) }, g.Code, Enum.Parse<IssueSeverity>(g.Severity));
            return example == null ? g : g with
            {
                ExampleMessage = r.Text(example[0], example[2], example[3]),
                Remediation = example[1] == null ? null : r.Text(example[1], example[2], example[3]),
            };
        }).ToList();
    }
}
