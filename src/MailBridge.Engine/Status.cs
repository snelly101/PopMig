using System.Text.Json;
using MailBridge.Core;
using MailBridge.Storage;

namespace MailBridge.Engine;

public sealed record AccountHealth(string Id, string Name, string Kind, string Address, bool Enabled, string State, DateTimeOffset? LastSuccess, string? LastError, int Folders, long Items);

public sealed record MappingProgress(string MappingId, string SetId, string SetName, string Source, string SourcePath, string Target, string TargetPath, string Scope, string Policy,
    bool Paused, long InScope, long Done, long Pending, long Failed, long Excluded, long Bytes);

public sealed record EngineStatus
{
    public string Version { get; init; } = "";
    public DateTimeOffset GeneratedAt { get; init; }
    /// <summary>paused, auth-required, offline, backfilling, reconciling, attention, monitoring, idle</summary>
    public string State { get; init; } = "idle";
    /// <summary>
    /// Mapped folders that have been asked for a rescan (a delta, a hint or a detected gap) and whose new listing
    /// has not finished: the request is still waiting, or the listing is being fetched right now.
    /// </summary>
    public int PendingRescans { get; init; }
    public string StateText { get; init; } = "";
    public bool Paused { get; init; }
    public bool SafetyStop { get; init; }
    public bool UpToDate { get; init; }
    public List<AccountHealth> Sources { get; init; } = [];
    public List<AccountHealth> Targets { get; init; } = [];
    public List<MappingProgress> Mappings { get; init; } = [];
    public int ActiveMappings { get; init; }
    public long ItemsTracked { get; init; }
    public long Copied { get; init; }
    public long Moved { get; init; }
    public long DuplicatesSkipped { get; init; }
    public long IntentionalCopies { get; init; }
    public long BytesCopied { get; init; }
    public long QueueLive { get; init; }
    public long QueueHistorical { get; init; }
    public long QueueMoves { get; init; }
    public long QueueRetry { get; init; }
    public long QueueUncertain { get; init; }
    public long QueueBlocked { get; init; }
    /// <summary>
    /// Historical items that are planned but not yet in the queue: the queue of their replication set for their
    /// destination mailbox is at its bound, or their mapping is paused. Nothing is dropped; they are queued as
    /// the queue drains, or when the mapping runs again.
    /// </summary>
    public long AwaitingQueueSpace { get; init; }
    /// <summary>In-scope source messages without a destination copy, whatever the reason (queued, waiting for room, waiting for a decision, about to be planned).</summary>
    public long WithoutDestinationCopy { get; init; }
    public long Failed { get; init; }
    public long AwaitingCorrelation { get; init; }
    public long Ambiguous { get; init; }
    public long OpenConflicts { get; init; }
    public long OpenErrors { get; init; }
    public long OpenWarnings { get; init; }
    public DateTimeOffset? OldestQueued { get; init; }
    public DateTimeOffset? LastSuccessfulScan { get; init; }
    public DateTimeOffset? OldestFolderScan { get; init; }
    public DateTimeOffset? LastVerification { get; init; }
    public bool? LastVerificationClean { get; init; }
    public double ItemsPerMinute { get; init; }
    public double BytesPerSecond { get; init; }
    public double? EtaMinutes { get; init; }
    public bool AuthRequired { get; init; }
    public string CutoverReadiness { get; init; } = "NotReady";
    public List<string> CutoverReasons { get; init; } = [];
    /// <summary>Gap in monitoring detected after sleep, shutdown or a crash (start of the unobserved period).</summary>
    public DateTimeOffset? MonitoringGapFrom { get; init; }
    public DateTimeOffset? MonitoringGapTo { get; init; }
}

public sealed class StatusBuilder(EngineContext ctx)
{
    private Store Store => ctx.Store;
    private Database Db => ctx.Store.Db;

    public EngineStatus Build(string version)
    {
        var now = ctx.Now;
        var settings = ctx.Settings;
        var sets = Store.Sets();
        var setById = sets.ToDictionary(s => s.Id);
        var accounts = Store.SourceAccounts();
        var mailboxes = Store.TargetMailboxes();
        var folders = Store.Folders();

        var sources = accounts.Select(a =>
        {
            var st = Store.SourceStatus(a.Id);
            var breaker = ctx.SourceBreaker(a.Id);
            var state = !a.Enabled ? "disabled" : breaker.State == BreakerState.AuthRequired ? "auth-required" : st.State;
            return new AccountHealth(a.Id, a.Name, a.Kind.ToString(), a.Address, a.Enabled, state, st.LastSuccess, st.LastError,
                folders.Count(f => f.AccountId == a.Id && f.Present),
                Db.Scalar<long>("SELECT IFNULL(SUM(item_count),0) FROM source_folder WHERE account_id=? AND present=1", a.Id));
        }).ToList();
        var targets = mailboxes.Select(m =>
        {
            var st = Store.TargetStatus(m.Id);
            var breaker = ctx.TargetBreaker(m.Id);
            var state = !m.Enabled ? "disabled" : breaker.State == BreakerState.AuthRequired ? "auth-required" : breaker.State == BreakerState.Quota ? "quota" : st.State;
            return new AccountHealth(m.Id, m.Name, m.AuthMode.ToString(), m.MailboxAddress, m.Enabled, state, st.LastSuccess, st.LastError,
                (int)Db.Scalar<long>("SELECT COUNT(*) FROM target_folder WHERE mailbox_id=?", m.Id),
                Db.Scalar<long>("SELECT COUNT(*) FROM binding WHERE mailbox_id=? AND state=0", m.Id));
        }).ToList();

        var mappings = new List<MappingProgress>();
        long declined = 0, afterSnapshot = 0;   // left out on purpose, counted in the same pass over the inventory
        var accName = accounts.ToDictionary(a => a.Id, a => a.Name);
        var mbName = mailboxes.ToDictionary(m => m.Id, m => m.MailboxAddress);
        foreach (var m in Store.Mappings())
        {
            if (!setById.TryGetValue(m.SetId, out var set)) continue;
            var covered = folders.Where(f => f.Present && ctx.Mapping.Resolve(set.Id, EngineContext.ToRef(f))?.Mapping.Id == m.Id).Select(f => f.Id).ToList();
            long inScope = 0, done = 0, pending = 0, failed = 0, excluded = 0, bytes = 0;
            foreach (var chunk in covered.Chunk(200))
            {
                var ids = string.Join(",", chunk);
                var row = Db.QueryOne($"""
                    SELECT
                      SUM(CASE WHEN i.state=0 AND i.disposition=0 THEN 1 ELSE 0 END),
                      SUM(CASE WHEN i.state=0 AND i.disposition=0 AND b.id IS NOT NULL THEN 1 ELSE 0 END),
                      SUM(CASE WHEN i.state=0 AND i.disposition<>0 THEN 1 ELSE 0 END),
                      SUM(CASE WHEN i.state=0 AND i.disposition={(int)Disposition.Declined} THEN 1 ELSE 0 END),
                      SUM(CASE WHEN i.state=0 AND i.disposition={(int)Disposition.AfterSnapshot} THEN 1 ELSE 0 END),
                      SUM(CASE WHEN i.state=0 AND i.disposition=0 AND b.id IS NOT NULL THEN IFNULL(b.size,i.size) ELSE 0 END)
                    FROM tracked_item i LEFT JOIN binding b ON b.tracked_item_id=i.id WHERE i.set_id=? AND i.folder_id IN ({ids})
                    """, r => new[] { r.LN(0) ?? 0, r.LN(1) ?? 0, r.LN(2) ?? 0, r.LN(5) ?? 0, r.LN(3) ?? 0, r.LN(4) ?? 0 }, set.Id)!;
                inScope += row[0]; done += row[1]; excluded += row[2]; bytes += row[3];
                declined += row[4]; afterSnapshot += row[5];
                failed += Db.Scalar<long>($"SELECT COUNT(*) FROM operation o JOIN tracked_item i ON i.id=o.tracked_item_id WHERE o.set_id=? AND o.state=6 AND i.folder_id IN ({ids}) AND NOT EXISTS (SELECT 1 FROM binding b WHERE b.tracked_item_id=i.id)", set.Id);
            }
            pending = Math.Max(0, inScope - done - failed);
            mappings.Add(new MappingProgress(m.Id, set.Id, set.Name, accName.GetValueOrDefault(m.SourceAccountId, m.SourceAccountId), ctx.Mapping.RootPath(m),
                mbName.GetValueOrDefault(m.TargetMailboxId, m.TargetMailboxId), m.TargetPath, ctx.ScopeText(m), set.Policy.ToString(),
                m.Paused || set.Paused, inScope, done, pending, failed, excluded, bytes));
        }

        long Count(string where, params object?[] args) => Db.Scalar<long>("SELECT COUNT(*) FROM operation WHERE " + where, args);
        var qLive = Count("state=0 AND lane IN (0,3)");
        var qHist = Count("state=0 AND lane=2");
        var qMoves = Count("state=0 AND lane=1");
        var qRetry = Count("state=4");
        var qUncertain = Count("state IN (1,2)");
        var qBlocked = Count("state=5");
        var failedOps = Count("state=6");
        var awaiting = Db.Scalar<long>("SELECT COUNT(*) FROM tracked_item WHERE (classified=0 AND state=0) OR state=1");
        var ambiguous = Db.Scalar<long>("SELECT COUNT(*) FROM tracked_item WHERE classified=0 AND state=0 AND decision='Ambiguous'");
        var conflicts = Db.Scalar<long>("SELECT COUNT(*) FROM conflict WHERE status=0");
        var errors = Db.Scalar<long>("SELECT COUNT(*) FROM issue WHERE resolved=0 AND acknowledged=0 AND severity=2");
        var warnings = Db.Scalar<long>("SELECT COUNT(*) FROM issue WHERE resolved=0 AND acknowledged=0 AND severity=1");

        var waitingForRoom = Db.Scalar<long>("SELECT COUNT(*) FROM tracked_item WHERE upload_wanted=1 AND state=0");
        // Moves that are owed and have no operation yet (the next pass queues them). Those with an operation are
        // counted where that operation is: queued, uncertain, blocked or failed.
        var pendingMoves = Db.Scalar<long>("""
            SELECT COUNT(*) FROM tracked_item i WHERE i.move_pending<>0 AND i.state=0
              AND NOT EXISTS (SELECT 1 FROM operation o WHERE o.tracked_item_id=i.id AND o.kind=1 AND o.state IN (0,1,2,4,5,6))
            """);
        var withoutCopy = mappings.Sum(m => m.Pending);

        var mappedFolders = folders.Where(f => f.Present && ctx.TargetsFor(f).Count > 0).ToList();
        var monitored = mappedFolders.Where(f => ctx.TargetsFor(f).Any(t => t.Target.Mapping.Monitor && t.Target.Mapping.History != HistoryMode.HistoricalOnly)).ToList();
        var neverScanned = mappedFolders.Any(f => f.LastCompleteStarted == null);
        var oldest = monitored.Count == 0 ? (DateTimeOffset?)null : monitored.Min(f => f.LastCompleteStarted ?? DateTimeOffset.MinValue);
        var newest = mappedFolders.Count == 0 ? null : mappedFolders.Max(f => f.LastCompleteStarted);
        var fresh = !neverScanned && (oldest == null || now - oldest.Value <= TimeSpan.FromSeconds(Math.Max(settings.LightReconcileSeconds * 2, settings.IncrementalPollSeconds * 5)));

        var since = now.AddMinutes(-10).ToUnixTimeMilliseconds();
        var recent = Db.QueryOne("SELECT COUNT(*), IFNULL(SUM(size),0), MIN(at) FROM activity WHERE action='upload' AND outcome='done' AND at>=?", r => new[] { r.L(0), r.L(1), r.LN(2) ?? 0 }, since)!;
        var windowSeconds = recent[0] == 0 ? 600 : Math.Max(30, (now.ToUnixTimeMilliseconds() - recent[2]) / 1000.0);
        var perMinute = recent[0] / windowSeconds * 60;
        var queued = qLive + qHist + qMoves + qRetry;
        var backlog = queued + waitingForRoom;

        var lastVerify = Store.GetMeta("lastVerification") is { } lv ? JsonSerializer.Deserialize<LastVerification>(lv, Store.Json) : null;
        var authRequired = sources.Concat(targets).Any(a => a.State == "auth-required");
        var offline = sources.Concat(targets).Where(a => a.Enabled).Any(a => a.State == "unavailable");
        var paused = Store.GlobalPause;
        // An in-scope message without a destination copy is unresolved whatever the queue says: "Up to date" is
        // only ever shown when there is none.
        var unresolved = queued + qUncertain + qBlocked + awaiting + conflicts + waitingForRoom + pendingMoves + withoutCopy;
        var upToDate = !paused && !authRequired && !offline && fresh && unresolved == 0 && failedOps == 0 && mappedFolders.Count > 0;

        string state, text;
        if (paused) (state, text) = ("paused", mappedFolders.Count == 0 ? "Paused — no active mappings" : "Paused — monitoring is not running");
        else if (mappedFolders.Count == 0) (state, text) = ("idle", "No active mappings");
        else if (authRequired) (state, text) = ("auth-required", "Waiting for sign-in");
        else if (offline) (state, text) = ("offline", "An account is unavailable — unaffected accounts continue");
        else if (qHist > 0 || neverScanned || waitingForRoom > 0) (state, text) = ("backfilling", "Backfilling history — new mail has priority");
        else if (queued + qUncertain + awaiting + pendingMoves > 0 || !fresh) (state, text) = ("reconciling", "Reconciling changes");
        else if (qBlocked + conflicts + failedOps > 0) (state, text) = ("attention", "Waiting for engineer review");
        else if (withoutCopy > 0) (state, text) = ("reconciling", "Reconciling changes");
        else (state, text) = ("monitoring", "Up to date — Monitoring");

        var (readiness, reasons) = CutoverReadiness(sources, targets, mappedFolders, queued, qUncertain, qBlocked, failedOps, awaiting + pendingMoves, lastVerify, fresh, waitingForRoom, withoutCopy, declined, afterSnapshot);
        var gap = Store.GetMeta("monitoringGap")?.Split('|');

        return new EngineStatus
        {
            Version = version, GeneratedAt = now, State = state, StateText = text, PendingRescans = mappedFolders.Count(f => f.Hint || ctx.ScansInProgress.ContainsKey(f.Id)), Paused = paused, SafetyStop = settings.SafetyStop, UpToDate = upToDate,
            Sources = sources, Targets = targets, Mappings = mappings, ActiveMappings = mappings.Count(m => !m.Paused),
            ItemsTracked = Db.Scalar<long>("SELECT COUNT(*) FROM tracked_item WHERE state=0"),
            Copied = Db.Scalar<long>("SELECT COUNT(*) FROM binding WHERE ownership IN (0,3)"),
            Moved = Count("kind=1 AND state=3"),
            DuplicatesSkipped = Db.Scalar<long>("SELECT COUNT(*) FROM binding WHERE ownership=1"),
            IntentionalCopies = Db.Scalar<long>("SELECT COUNT(*) FROM tracked_item WHERE decision='Copy'"),
            BytesCopied = Db.Scalar<long>("SELECT IFNULL(SUM(size),0) FROM binding WHERE ownership IN (0,3)"),
            QueueLive = qLive, QueueHistorical = qHist, QueueMoves = qMoves, QueueRetry = qRetry, QueueUncertain = qUncertain, QueueBlocked = qBlocked,
            AwaitingQueueSpace = waitingForRoom, WithoutDestinationCopy = withoutCopy,
            Failed = failedOps, AwaitingCorrelation = awaiting, Ambiguous = ambiguous, OpenConflicts = conflicts, OpenErrors = errors, OpenWarnings = warnings,
            OldestQueued = Database.Date(Db.Scalar<long?>("SELECT MIN(created) FROM operation WHERE state IN (0,1,2,4)")),
            LastSuccessfulScan = newest, OldestFolderScan = oldest == DateTimeOffset.MinValue ? null : oldest,
            LastVerification = lastVerify?.Finished, LastVerificationClean = lastVerify?.Clean,
            ItemsPerMinute = Math.Round(perMinute, 1), BytesPerSecond = Math.Round(recent[1] / windowSeconds, 0),
            EtaMinutes = perMinute > 0 && backlog > 0 ? Math.Round(backlog / perMinute, 0) : null,
            AuthRequired = authRequired, CutoverReadiness = readiness, CutoverReasons = reasons,
            MonitoringGapFrom = gap is { Length: >= 2 } && long.TryParse(gap[0], out var g0) ? DateTimeOffset.FromUnixTimeMilliseconds(g0) : null,
            MonitoringGapTo = gap is { Length: >= 2 } && long.TryParse(gap[1], out var g1) ? DateTimeOffset.FromUnixTimeMilliseconds(g1) : null,
        };
    }

    /// <summary>
    /// Ready: nothing unresolved and a clean, complete verification newer than the last change.
    /// Ready with acknowledged exceptions: the only leftovers are issues/conflicts a person explicitly accepted.
    /// Anything uncertain, unscanned or unverified is Not ready.
    /// </summary>
    /// <summary>
    /// Present source messages that arrived in a folder after the snapshot of a mapping that does not monitor
    /// (historical only, or monitoring switched off). They are left out by configuration: in the source, not in
    /// Microsoft 365.
    /// </summary>
    public long ArrivedAfterSnapshot() =>
        Db.Scalar<long>("SELECT COUNT(*) FROM tracked_item i WHERE i.state=0 AND i.disposition=? AND EXISTS (SELECT 1 FROM replication_set s WHERE s.id=i.set_id)", Disposition.AfterSnapshot);

    private (string, List<string>) CutoverReadiness(List<AccountHealth> sources, List<AccountHealth> targets, List<FolderRow> mapped,
        long queued, long uncertain, long blocked, long failed, long awaiting, LastVerification? lastVerify, bool fresh, long waitingForRoom, long withoutCopy, long declined, long afterSnapshot)
    {
        var reasons = new List<string>();
        var exceptions = new List<string>();
        if (mapped.Count == 0) reasons.Add("No folders are mapped.");
        foreach (var a in sources.Concat(targets).Where(a => a.Enabled && a.State is "auth-required" or "unavailable" or "quota"))
            reasons.Add($"Account '{a.Name}' is {a.State}.");
        var unscanned = mapped.Count(f => f.LastCompleteStarted == null);
        if (unscanned > 0) reasons.Add($"{unscanned} mapped folder(s) have never been scanned completely.");
        if (!fresh) reasons.Add("Source scans are not current; there may be changes MailBridge has not seen.");
        if (awaiting > 0) reasons.Add($"{awaiting} source change(s) are still being correlated.");
        if (queued > 0) reasons.Add($"{queued} operation(s) are still queued.");
        if (waitingForRoom > 0) reasons.Add($"{waitingForRoom} historical message(s) are waiting for room in the upload queue.");
        if (withoutCopy > 0) reasons.Add($"{withoutCopy} in-scope message(s) do not have a copy in Microsoft 365 yet.");
        var gapOpen = Store.GetMeta("monitoringGap") != null;
        if (gapOpen) reasons.Add("Monitoring was interrupted and not every folder has been listed again since; changes made in between may not have been seen yet.");
        if (uncertain > 0) reasons.Add($"{uncertain} write(s) have an uncertain outcome.");
        if (blocked > 0) reasons.Add($"{blocked} operation(s) are waiting for an engineer decision.");

        var openConflicts = Db.Scalar<long>("SELECT COUNT(*) FROM conflict WHERE status=0");
        var ackConflicts = Db.Scalar<long>("SELECT COUNT(*) FROM conflict WHERE status=2");
        if (openConflicts > 0) reasons.Add($"{openConflicts} conflict(s) are open.");
        if (ackConflicts > 0) exceptions.Add($"{ackConflicts} acknowledged conflict(s).");

        var failedUnacked = Db.Scalar<long>("SELECT COUNT(*) FROM operation o WHERE o.state=6 AND NOT EXISTS (SELECT 1 FROM issue s WHERE s.operation_id=o.id AND s.acknowledged=1)");
        if (failedUnacked > 0) reasons.Add($"{failedUnacked} failed operation(s) have not been retried or acknowledged.");
        if (failed - failedUnacked > 0) exceptions.Add($"{failed - failedUnacked} failed item(s) acknowledged as exceptions.");

        var openErrors = Db.Scalar<long>("SELECT COUNT(*) FROM issue WHERE resolved=0 AND acknowledged=0 AND severity=2 AND operation_id IS NULL");
        if (openErrors > 0) reasons.Add($"{openErrors} error(s) are neither resolved nor acknowledged.");
        var ackIssues = Db.Scalar<long>("SELECT COUNT(*) FROM issue WHERE resolved=0 AND acknowledged=1 AND operation_id IS NULL");
        if (ackIssues > 0) exceptions.Add($"{ackIssues} acknowledged warning(s)/error(s).");

        // Copies that are not in the folder the mapping names are a discrepancy an engineer has to look at; the
        // verification raises one notice per folder, and only an acknowledged notice lets the result through.
        var staleOpen = Db.Scalar<long>("SELECT COUNT(*) FROM issue WHERE code='stale-location' AND resolved=0 AND acknowledged=0");
        if (staleOpen > 0) reasons.Add($"{staleOpen} folder(s) have migrated copies in a destination folder other than the one now mapped; review them and acknowledge, or let the moves complete.");

        // Left out on purpose is not the same as migrated: both are named whenever the result is otherwise ready.
        if (declined > 0) exceptions.Add($"{declined} message(s) were left out by an engineer's decision (upload cancelled or dismissed).");
        if (afterSnapshot > 0) exceptions.Add($"{afterSnapshot} message(s) arrived after the snapshot of a mapping that does not monitor; they are in the source and were not migrated.");

        if (lastVerify == null || !lastVerify.AllScopes) reasons.Add("No verification of all mappings has been run.");
        else
        {
            var lastChange = Database.Date(Db.Scalar<long?>("SELECT MAX(updated) FROM operation"));
            if (lastChange > lastVerify.Finished) reasons.Add("Mail was copied or moved after the last verification; verify again.");
            if (lastVerify.Hard) reasons.Add("The last verification found mail that is missing, unverified or different in the destination.");
            else if (!lastVerify.Clean && reasons.Count == 0 && exceptions.Count == 0) reasons.Add("The last verification reported discrepancies.");
            if (lastVerify.Level == nameof(VerifyLevel.Quick)) reasons.Add("Only a quick ledger check was run; run a standard or deep verification.");
        }

        if (reasons.Count > 0) return ("NotReady", reasons);
        return exceptions.Count > 0 ? ("ReadyWithAcknowledgedExceptions", exceptions) : ("Ready", []);
    }
}
