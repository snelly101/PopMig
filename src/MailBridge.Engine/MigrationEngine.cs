using System.Diagnostics;
using System.Reflection;
using MailBridge.Core;
using MailBridge.Storage;

namespace MailBridge.Engine;

public sealed record CutoverReport(string Readiness, IReadOnlyList<string> Reasons, DateTimeOffset CheckpointAt, DateTimeOffset VerifiedAt, bool SourceStillActive, int LateArrivals, VerificationReport Verification);

/// <summary>
/// The single processing owner for one Windows user. Exposes deterministic step methods (used by the
/// background loops and by tests alike) plus the control surface for the UI and CLI.
/// </summary>
public sealed class MigrationEngine : IAsyncDisposable
{
    private readonly SemaphoreSlim _correlateGate = new(1, 1);
    private readonly SemaphoreSlim _wake = new(0, int.MaxValue);
    private readonly Dictionary<string, Task> _accountTasks = new();
    private CancellationTokenSource? _cts;
    private readonly List<Task> _loops = [];
    private Task? _fullReconcile;
    private Task? _lookElsewhere;

    public EngineContext Context { get; }
    public ScanService Scanner { get; }
    public CorrelationService Correlation { get; }
    public TargetIndex Index { get; }
    public Executor Executor { get; }
    public Verifier Verifier { get; }
    public StatusBuilder StatusBuilder { get; }
    public Store Store => Context.Store;
    public static string Version { get; } = typeof(MigrationEngine).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion.Split('+')[0] ?? "0.0.0";

    /// <summary>Called after anything observable changed (for health snapshots and UI refresh).</summary>
    public event Action? Changed;

    public MigrationEngine(Store store, ISourceConnectorFactory sources, IDestinationFactory destinations, string tempDir, TimeProvider? time = null, IEngineLog? log = null)
    {
        Context = new EngineContext(store, sources, destinations, tempDir, time, log);
        Scanner = new ScanService(Context);
        Correlation = new CorrelationService(Context);
        Index = new TargetIndex(Context);
        Executor = new Executor(Context, Index);
        Verifier = new Verifier(Context, Index, async (mb, ct) =>
        {
            var conn = destinations.Create(mb);
            try { await conn.ConnectAsync(ct); return conn; } catch { await conn.DisposeAsync(); throw; }
        });
        StatusBuilder = new StatusBuilder(Context);
        Context.Wake += Wake;
    }

    public EngineStatus Status() => StatusBuilder.Build(Version);
    public void Wake() { try { _wake.Release(); } catch (SemaphoreFullException) { } }

    // ---- start-up ------------------------------------------------------------------------------

    /// <summary>Everything that must happen before any work after a (possibly unclean) stop.</summary>
    public void Recover()
    {
        Context.CleanTemp();
        var uncertain = Executor.RecoverInFlight();
        Store.Db.Exec("UPDATE scan SET finished=?, error='interrupted' WHERE finished IS NULL", Context.Now);
        var integrity = Store.Db.IntegrityCheck();
        if (integrity != "ok")
            Store.RaiseIssue(IssueSeverity.Error, "database-integrity", "local", $"The local state database failed its integrity check: {integrity}", "Stop MailBridge and restore the database from a backup, or start a new migration state. Ownership cannot be rebuilt from content alone.");
        // A heartbeat that stopped long ago means changes may have happened unobserved: record the gap and force reconciliation.
        HeartbeatStep(afterRestart: true);
        if (uncertain > 0) Store.Activity(null, null, "recovery", "observed", detail: $"{uncertain} write(s) were interrupted; each will be inspected before any retry");
        Executor.RefreshPriorities();
        Context.RequestReplan();
    }

    /// <summary>
    /// Record that the engine is alive. A heartbeat that is suddenly old means nothing was watching in between
    /// (the process was not running, or the computer slept): the gap is recorded and every folder is listed
    /// again. Returns true when a gap was found. Runs on its own timer, so slow work elsewhere in the engine can
    /// neither delay it nor be mistaken for a gap.
    /// </summary>
    public bool HeartbeatStep(bool afterRestart = false)
    {
        var now = Context.Now;
        var gap = false;
        if (long.TryParse(Store.GetMeta("heartbeat"), out var hb))
        {
            var last = DateTimeOffset.FromUnixTimeMilliseconds(hb);
            if (now - last > TimeSpan.FromSeconds(Math.Max(180, Context.Settings.IncrementalPollSeconds * 3)))
            {
                // The sequence number marks the end of the gap: only a scan that starts after it closes the gap.
                Store.SetMeta("monitoringGap", $"{hb}|{now.ToUnixTimeMilliseconds()}|{Store.NextSeq()}");
                Store.Db.Exec("UPDATE source_folder SET hint=1");
                Store.Activity(null, null, "gap-detected", "observed", detail: afterRestart
                    ? $"not running between {last:u} and {now:u}; all folders will be reconciled"
                    : $"not monitoring between {last:u} and {now:u} (sleep or suspension); all folders will be reconciled");
                gap = true;
                Wake();
            }
        }
        Store.SetMeta("heartbeat", now.ToUnixTimeMilliseconds().ToString());
        CloseMonitoringGapIfReconciled();
        return gap;
    }

    /// <summary>
    /// The gap record is what status shows as "changes may have been missed". It is removed once every monitored
    /// folder has completed a listing that started after the gap ended. The activity log keeps the gap itself.
    /// </summary>
    public bool CloseMonitoringGapIfReconciled()
    {
        var gap = Store.GetMeta("monitoringGap")?.Split('|');
        if (gap == null) return false;
        var beganAt = long.TryParse(gap[0], out var from) ? DateTimeOffset.FromUnixTimeMilliseconds(from) : (DateTimeOffset?)null;
        var endedAt = gap.Length >= 2 && long.TryParse(gap[1], out var to) ? DateTimeOffset.FromUnixTimeMilliseconds(to) : Context.Now;
        var endSeq = gap.Length >= 3 && long.TryParse(gap[2], out var seq) ? seq : (long?)null;
        var enabled = Store.SourceAccounts().Where(a => a.Enabled).Select(a => a.Id).ToHashSet();
        var monitored = Store.Folders().Where(f => f.Present && enabled.Contains(f.AccountId)
            && Context.TargetsFor(f, includePaused: true).Any(t => t.Target.Mapping.Monitor && t.Target.Mapping.History != HistoryMode.HistoricalOnly));
        foreach (var f in monitored)
        {
            if (f.LastCompleteStarted == null) return false;
            if (endSeq != null ? f.StartSeq <= endSeq : f.LastCompleteStarted < endedAt) return false;
        }
        // Only the caller that removes this very record reports it: the heartbeat and the scheduler both look.
        if (Store.Db.Exec("DELETE FROM meta WHERE key='monitoringGap' AND value=?", string.Join('|', gap)) == 0) return false;
        Store.Activity(null, null, "gap-closed", "observed", detail: $"the gap in monitoring from {beganAt:u} to {endedAt:u} is closed: every monitored folder has been listed completely since it ended");
        return true;
    }

    // ---- deterministic steps -----------------------------------------------------------------------

    /// <summary>
    /// What scan, if any, a folder is due for now. An incomplete listing is not repeated on every pass: without a
    /// change notification it is retried at the reconciliation interval, with one no more often than the poll interval.
    /// </summary>
    private string? DueScan(FolderRow folder, bool force, DateTimeOffset now)
    {
        var targets = Context.TargetsFor(folder);
        if (targets.Count == 0) return null;
        if (force) return "delta";
        // A folder that could not be listed waits for its own next attempt, notified or not.
        if (Context.FolderBackingOff(folder.Id, now)) return null;
        var s = Context.Settings;
        var sinceAttempt = now - (folder.LastScanStarted ?? DateTimeOffset.MinValue);
        if (folder.IncompleteSince != null)
        {
            if (folder.Hint) return sinceAttempt >= TimeSpan.FromSeconds(s.IncrementalPollSeconds) ? "hint" : null;
            return sinceAttempt >= TimeSpan.FromSeconds(s.LightReconcileSeconds) ? "reconcile" : null;
        }
        if (folder.Hint) return "hint";
        var inventoried = targets.All(t => Store.Db.Scalar<long?>("SELECT inventoried_at FROM set_folder WHERE set_id=? AND folder_id=?", t.Set.Id, folder.Id) != null);
        if (folder.LastCompleteStarted == null || !inventoried) return "initial";
        // A mapping that does not monitor took its snapshot; it is only listed again on request.
        if (targets.All(t => t.Target.Mapping.History == HistoryMode.HistoricalOnly || !t.Target.Mapping.Monitor)) return null;
        // The reconciliation listing is due by the last listing that was really fetched: polls answered by an
        // unchanged change token do not postpone it.
        if (now - (folder.LastListed ?? folder.LastCompleteStarted.Value) >= TimeSpan.FromSeconds(s.LightReconcileSeconds)) return "reconcile";
        return sinceAttempt >= TimeSpan.FromSeconds(s.IncrementalPollSeconds) ? "poll" : null;
    }

    public async Task<bool> AccountCycleAsync(SourceAccount account, bool forceAll, CancellationToken ct)
    {
        if (!account.Enabled || Store.GlobalPause) return false;
        var breaker = Context.SourceBreaker(account.Id);
        if (breaker.Blocks(Context.Now)) return false;
        var s = Context.Settings;
        var scope = "src:" + account.Id;
        var progressed = false;
        try
        {
            var now = Context.Now;
            // One folder that cannot be listed must not keep the others from being read. A failed listing is
            // noted, the cycle goes on, and the folder is reported and backs off by itself once it is clear
            // that the account answers. Whether it does is asked once (a folder discovery) when two folders in a
            // row fail, or when nothing else answered in the whole cycle: if it does not, the failure is the
            // account's, and is handled as one below.
            var answered = false;
            var askedAccount = false;
            var failedInARow = 0;
            var unreadable = new Dictionary<long, (FolderRow Folder, string Error)>();
            async Task NoteAsync(FolderRow scanned, ScanOutcome outcome)
            {
                if (outcome.Error == null)
                {
                    if (outcome.Ran) { answered = true; failedInARow = 0; unreadable.Remove(scanned.Id); }
                    return;
                }
                unreadable[scanned.Id] = (scanned, outcome.Error);
                if (++failedInARow < 2 || askedAccount) return;
                askedAccount = true;
                await Scanner.DiscoverAsync(account, ct);
                answered = true;
            }

            var discovered = long.TryParse(Store.GetMeta("discovered:" + account.Id), out var d) ? DateTimeOffset.FromUnixTimeMilliseconds(d) : (DateTimeOffset?)null;
            if (forceAll || discovered == null || Store.GetMeta("rediscover:" + account.Id) == "1" || now - discovered.Value >= TimeSpan.FromSeconds(s.FolderDiscoverySeconds))
            {
                await Scanner.DiscoverAsync(account, ct);
                answered = true;
            }

            // Each folder gets one turn per cycle: folders with a change notification first, then by staleness.
            // Before every turn the notifications are looked at again, so one that arrives while another folder is
            // being read is served next instead of after the whole inventory. Between two ordinary turns at most one
            // folder that already had its turn is read again, so notifications cannot starve the remaining folders.
            var waiting = Store.Folders(account.Id).Where(f => f.Present && f.Selectable && Context.TargetsFor(f).Count > 0)
                .OrderByDescending(f => f.Hint).ThenBy(f => f.LastScanStarted ?? DateTimeOffset.MinValue).Select(f => f.Id).ToList();
            var inScope = waiting.ToHashSet();               // folders no mapping covers are of no interest, notified or not
            var served = new HashSet<long>();
            var nothingDue = new Dictionary<long, bool>();   // looked at in this cycle and found to have nothing due; the value says whether it was notified then
            var extraTurn = false;
            List<long> Notified() => Store.Db.Query("SELECT id FROM source_folder WHERE account_id=? AND hint=1 AND present=1 AND selectable=1 ORDER BY IFNULL(last_scan_started,0), id", r => r.L(0), account.Id)
                .Where(inScope.Contains).ToList();
            // A notified folder is settled for this cycle when it was looked at and had nothing due, or when it could
            // not be listed: its request stands, but it is not tried again and again between the other folders' turns.
            bool Settled(long id) => unreadable.ContainsKey(id) || (nothingDue.TryGetValue(id, out var wasNotified) && wasNotified);

            while (true)
            {
                ct.ThrowIfCancellationRequested();
                var notified = Notified();
                var again = false;
                var pick = notified.FirstOrDefault(id => !served.Contains(id) && !Settled(id), -1);
                if (pick < 0)
                {
                    var ordinary = waiting.FirstOrDefault(id => !served.Contains(id) && !nothingDue.ContainsKey(id), -1);
                    if (ordinary < 0) break;   // every folder had its turn; later notifications start the next cycle
                    var repeat = extraTurn ? -1 : notified.FirstOrDefault(id => served.Contains(id) && !Settled(id), -1);
                    (pick, again) = repeat >= 0 ? (repeat, true) : (ordinary, false);
                }
                var folder = Store.Folder(pick);
                var kind = folder is { Present: true, Selectable: true } ? DueScan(folder, forceAll && !served.Contains(pick), Context.Now) : null;
                if (folder == null || kind == null) { nothingDue[pick] = folder?.Hint ?? true; continue; }
                extraTurn = again;
                served.Add(pick);

                // A long first inventory is read a page at a time. Between pages, folders that have been inventoried
                // before and now have a notification are served: reading what is new in them is quick. Folders that
                // still need their own first inventory wait for their turn.
                async Task ServeNotifiedAsync(CancellationToken token)
                {
                    foreach (var id in Notified())
                    {
                        if (id == pick || unreadable.ContainsKey(id)) continue;   // one that could not be listed in this cycle is not tried again in it
                        if (Store.Folder(id) is not { LastCompleteStarted: not null } f || DueScan(f, false, Context.Now) is not { } due) continue;
                        // Never wait here for a folder another pass is reading: that pass may be waiting for this one.
                        var o = await Scanner.ScanFolderIfFreeAsync(account, f, due, token);
                        // A notified folder that cannot be listed has had its turn too; its failure is the cycle's to judge.
                        if (o.Error != null) { served.Add(id); unreadable[f.Id] = (f, o.Error); continue; }
                        if (!o.Ran) continue;
                        answered = true;
                        served.Add(id);
                        progressed |= o.Added + o.Vanished > 0;
                        if (o.Added + o.Vanished > 0) Wake();
                    }
                }
                var outcome = kind == "poll"
                    ? await Scanner.PollFolderAsync(account, folder, ct, ServeNotifiedAsync)
                    : await Scanner.ScanFolderAsync(account, folder, kind, ct, ServeNotifiedAsync);
                progressed |= outcome.Added + outcome.Vanished > 0;
                await NoteAsync(folder, outcome);
            }
            if (unreadable.Count > 0)
            {
                if (!answered) await Scanner.DiscoverAsync(account, ct);   // nothing else answered: is the account there at all?
                foreach (var (unread, error) in unreadable.Values) Scanner.ReportUnreadable(account, unread, error);
            }
            breaker.Success();
            Store.SetSourceStatus(account.Id, "connected", null);
            Store.ResolveIssues("auth-required", scope);
            Store.ResolveIssues("source-unavailable", scope);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            var cls = ErrorClass.Classify(ex);
            breaker.Fail(cls, ex.Message, Context.Now, s, (ex as ThrottledException)?.RetryAfter);
            Context.Log.Write("warn", $"source account {account.Id} scan failed [{cls}]: {ex.GetType().Name}");
            if (cls == ErrorClass.Auth)
            {
                Store.SetSourceStatus(account.Id, "auth-required", ex.Message);
                Store.RaiseIssue(IssueSeverity.Error, "auth-required", scope, $"Sign-in is required for source account '{account.Name}': {ex.Message}", "Open the account and choose Reauthenticate. Other accounts keep working.");
            }
            else
            {
                Store.SetSourceStatus(account.Id, "unavailable", ex.Message);
                Store.RaiseIssue(IssueSeverity.Warning, "source-unavailable", scope, $"Source account '{account.Name}' could not be read: {ex.Message}",
                    "Its state is unknown, so nothing is inferred: no moves, no departures. Scanning resumes automatically when the source is reachable again.");
            }
            if (cls != ErrorClass.Auth && breaker.State == BreakerState.Closed) await Context.DropSourceAsync(account.Id);
        }
        return progressed;
    }

    /// <summary>One complete correlation pass, including the look through the whole inventory for items to plan again.</summary>
    public Task<CorrelationSummary> CorrelateAsync(CancellationToken ct) => CorrelateAsync(ct, sweep: true);

    private async Task<CorrelationSummary> CorrelateAsync(CancellationToken ct, bool sweep)
    {
        await _correlateGate.WaitAsync(ct);
        try
        {
            if (sweep) Context.TakeReplanRequest();
            var summary = Correlation.Run(sweep);
            // Full Mirror only, and only ever a proposal: nothing is deleted without an approved batch.
            if (!Store.GlobalPause) Correlation.ProposeSoftDeletes();
            return summary;
        }
        finally { _correlateGate.Release(); }
    }

    /// <summary>
    /// Full Mirror only: before a deletion can be proposed, the message is looked for in the folders outside the
    /// selection, because a message moved out of the selection is not a deletion. This reads the source, so it
    /// runs outside the correlation pass; the next pass proposes what is left. Returns the number of departed
    /// messages a conclusion was recorded for.
    /// </summary>
    public async Task<int> LookForDeparturesElsewhereAsync(CancellationToken ct)
    {
        if (Store.GlobalPause) return 0;
        var recorded = 0;
        foreach (var (set, departed) in Correlation.DeparturesToLookForElsewhere())
            recorded += await Scanner.LookElsewhereAsync(set, departed, ct);
        return recorded;
    }

    /// <summary>True when a folder with a rescan request could be scanned right now (its account is reachable and no back-off applies).</summary>
    private bool RequestedScanIsDue()
    {
        var now = Context.Now;
        foreach (var account in Store.SourceAccounts().Where(a => a.Enabled && !Context.SourceBreaker(a.Id).Blocks(now)))
            if (Store.Folders(account.Id).Any(f => f.Present && f.Selectable && f.Hint && DueScan(f, false, now) != null)) return true;
        return false;
    }

    /// <summary>
    /// Run scans, correlation and execution to a fixed point. With <paramref name="forceScan"/> every mapped
    /// folder is listed again first (this is the on-demand Final delta).
    /// </summary>
    public async Task RunUntilIdleAsync(bool forceScan, CancellationToken ct, int maxRounds = 50)
    {
        Context.InvalidateMapping();
        for (var round = 0; round < maxRounds; round++)
        {
            var progressed = false;
            foreach (var account in Store.SourceAccounts())
                progressed |= await AccountCycleAsync(account, forceScan && round == 0, ct);
            var summary = await CorrelateAsync(ct);
            progressed |= summary.Progress;
            progressed |= await LookForDeparturesElsewhereAsync(ct) > 0;
            progressed |= await Executor.FulfilContentRequestsAsync(ct) > 0;
            foreach (var mailbox in Store.TargetMailboxes())
                while (await Executor.ExecuteNextAsync(mailbox, ct)) progressed = true;
            CloseMonitoringGapIfReconciled();
            Changed?.Invoke();
            // Nothing moved in this round. Another round is only worth it when a requested rescan can run now:
            // correlation asked for a folder to be confirmed, or an upload found its source message gone.
            if (!progressed && !RequestedScanIsDue()) break;
        }
    }

    // ---- control surface -----------------------------------------------------------------------------

    public void Pause(string actor, string? setId = null, string? mappingId = null) => SetPaused(true, actor, setId, mappingId);
    public void Resume(string actor, string? setId = null, string? mappingId = null) => SetPaused(false, actor, setId, mappingId);

    private void SetPaused(bool paused, string actor, string? setId, string? mappingId)
    {
        if (mappingId != null)
        {
            var m = Store.Mapping(mappingId) ?? throw new ArgumentException($"Unknown mapping '{mappingId}'.");
            Store.Db.Exec("UPDATE mapping SET json=? WHERE id=?", System.Text.Json.JsonSerializer.Serialize(m with { Paused = paused }, Store.Json), m.Id);
            if (!paused) Store.Db.Exec("UPDATE operation SET next_attempt=0 WHERE set_id=? AND state=4 AND reason='mapping is paused'", m.SetId);
        }
        else if (setId != null)
        {
            var s = Store.Set(setId) ?? throw new ArgumentException($"Unknown replication set '{setId}'.");
            Store.Save(s with { Paused = paused });
        }
        else
        {
            Store.GlobalPause = paused;
            // Operations that were caught by the pause on their way to a write run straight away again.
            if (!paused) Store.Db.Exec("UPDATE operation SET next_attempt=0 WHERE state=4 AND reason=?", Executor.PausedReason);
        }
        Store.Audit(actor, paused ? "pause" : "resume", mappingId ?? setId ?? "all");
        Context.InvalidateMapping();
        Wake();
        Changed?.Invoke();
    }

    /// <summary>Request a final delta: every folder in scope is hinted for an immediate complete scan.</summary>
    public int RequestDelta(string actor, string? setId = null, string? mappingId = null)
    {
        var n = 0;
        foreach (var f in Store.Folders().Where(f => f.Present))
        {
            var hit = Context.TargetsFor(f, includePaused: true).Any(t => (setId == null || t.Set.Id == setId) && (mappingId == null || t.Target.Mapping.Id == mappingId));
            if (!hit) continue;
            Store.Db.Exec("UPDATE source_folder SET hint=1 WHERE id=?", f.Id);
            n++;
        }
        foreach (var a in Store.SourceAccounts()) Store.SetMeta("rediscover:" + a.Id, "1");
        Store.Audit(actor, "delta", $"{mappingId ?? setId ?? "all"}: {n} folder(s)");
        Wake();
        return n;
    }

    /// <summary>
    /// Try again. Failed and waiting operations are queued afresh. Operations that were blocked by something
    /// outside MailBridge (a missing destination folder, a server without MOVE) are released to check whether
    /// the cause has been fixed; operations waiting for an approval or a review decision are not touched. When
    /// specific operations are named, an upload an engineer had cancelled is requested again.
    /// </summary>
    public int Retry(string actor, IReadOnlyCollection<long>? operationIds = null)
    {
        var now = Store.Now;
        var (n, released) = Store.Db.Tx(() =>
        {
            // A failed operation that a newer operation of the same kind for the same item has taken over from
            // (queued from a verification review, planned again by a scan) is not brought back: there is one
            // operation of a kind per item, and the newer one carries the work. It is closed as superseded.
            const string superseded = """
                UPDATE operation SET state=?, updated=?, reason='superseded by a newer operation for the same item'
                WHERE state=6 AND EXISTS (SELECT 1 FROM operation n WHERE n.tracked_item_id=operation.tracked_item_id AND n.kind=operation.kind AND n.id>operation.id AND n.state<>7)
                """;
            int count;
            if (operationIds == null)
            {
                Store.Db.Exec(superseded, OperationState.Cancelled, now);
                count = Store.Db.Exec("UPDATE operation SET state=?, attempts=0, next_attempt=0, updated=?, reason='retry requested' WHERE state IN (4,6)", OperationState.Retryable, now);
            }
            else
            {
                count = 0;
                foreach (var id in operationIds)
                {
                    Store.Db.Exec(superseded + " AND id=?", OperationState.Cancelled, now, id);
                    count += Store.Db.Exec("UPDATE operation SET state=?, attempts=0, next_attempt=0, updated=?, reason='retry requested' WHERE id=? AND state IN (4,6)", OperationState.Retryable, now, id);
                    var op = Store.Operation(id);
                    if (op is not { Kind: OperationKind.Upload, State: OperationState.Cancelled } || !Store.IsEngineerDecision(op.Reason)) continue;
                    // The engineer changed their mind about an upload they had cancelled: it is wanted again.
                    if (Store.Db.Exec("UPDATE tracked_item SET disposition=?, upload_wanted=1, reason='upload requested again by an engineer' WHERE id=? AND disposition=?", Disposition.None, op.ItemId, Disposition.Declined) == 0) continue;
                    Store.Db.Exec("UPDATE operation SET reason=? WHERE id=?", op.Reason + "; requested again later", id);
                    count++;
                }
            }
            var freed = Store.ReleaseFixableBlocks(operationIds: operationIds, reason: "retry requested; checking whether the cause has been fixed");
            return (count + freed, freed);
        });
        // What the server can do is read when a connection is made. Released operations must see it as it is now
        // (a server that offers MOVE at last), not as an idle pooled connection remembers it.
        if (released > 0) _ = Executor.DropConnectionsAsync();
        Store.Audit(actor, "retry", $"operations={n}");
        Context.RequestReplan();
        Wake();
        return n;
    }

    /// <summary>After the engineer signed in again or fixed a connection: close breakers and try straight away.</summary>
    public async Task AccountChangedAsync(string accountOrMailboxId)
    {
        Context.SourceBreaker(accountOrMailboxId).Reset();
        Context.TargetBreaker(accountOrMailboxId).Reset();
        await Context.DropSourceAsync(accountOrMailboxId);
        await Executor.DropConnectionsAsync(accountOrMailboxId);
        Store.Db.Exec("UPDATE operation SET next_attempt=0 WHERE mailbox_id=? AND state=4", accountOrMailboxId);
        Context.InvalidateMapping();
        Wake();
    }

    /// <summary>Configuration was saved: drop cached mappings, re-order waiting work by the priorities as they are now, and look again.</summary>
    public void ConfigurationChanged()
    {
        Context.InvalidateMapping();
        Executor.RefreshPriorities();
        Wake();
        Changed?.Invoke();
    }

    /// <summary>
    /// Save the engine settings as they were edited. The safety stop is not something an editor changes by
    /// saving: it keeps the value it has at the moment of the save, whatever the edited copy says (the copy may
    /// have been read before the stop was engaged). Only <see cref="SetSafetyStop"/> changes it. Returns the
    /// settings as stored.
    /// </summary>
    public EngineSettings SaveSettings(EngineSettings edited, string actor)
    {
        var stored = Store.Db.Tx(() =>
        {
            var kept = edited with { SafetyStop = Store.Settings.SafetyStop };
            Store.Settings = kept;
            Store.Audit(actor, "settings.change", null);
            return kept;
        });
        ConfigurationChanged();
        return stored;
    }

    /// <summary>
    /// True while nothing may be written to Microsoft 365: the safety stop is engaged or everything is paused.
    /// Anything that writes outside the operation queue asks this first.
    /// </summary>
    public bool WritesHalted(out string why)
    {
        why = Context.Settings.SafetyStop ? "The safety stop is engaged" : Store.GlobalPause ? "MailBridge is paused" : "";
        return why.Length > 0;
    }

    /// <summary>
    /// The safety stop halts every write to Microsoft 365: uploads, folder creation, moves, soft deletions and
    /// flag changes. Operations wait without failing and without using their retry budget; scanning and
    /// correlation continue, so status stays current. Releasing it lets the waiting work run straight away.
    /// </summary>
    public void SetSafetyStop(bool on, string actor)
    {
        // Read and written as one unit: a settings save that happens at the same moment loses nothing and changes nothing here.
        Store.Db.Tx(() =>
        {
            Store.Settings = Store.Settings with { SafetyStop = on };
            if (!on) Store.Db.Exec("UPDATE operation SET next_attempt=0 WHERE state=4 AND reason=?", Executor.SafetyStopReason);
            Store.Audit(actor, on ? "safety-stop.engage" : "safety-stop.release", null);
        });
        Wake();
        Changed?.Invoke();
    }

    public Task<VerificationReport> VerifyAsync(VerifyLevel level, CancellationToken ct, string? setId = null, string? mappingId = null, int deepSampleLimit = -1) =>
        Verifier.RunAsync(level, setId, mappingId, deepSampleLimit, ct);

    /// <summary>
    /// Cutover check: final source checkpoint, drain, verify, then look once more for late arrivals.
    /// Changes nothing outside the mailbox copies; stopping monitoring remains an explicit engineer decision.
    /// Late arrivals are mail first seen during the check, plus mail that arrived in a folder whose mapping does
    /// not monitor after that mapping's snapshot: such mail is in the source and not in Microsoft 365.
    /// </summary>
    public async Task<CutoverReport> CutoverCheckAsync(VerifyLevel level, CancellationToken ct)
    {
        var checkpoint = Context.Now;
        await RunUntilIdleAsync(forceScan: true, ct);
        var verification = await VerifyAsync(level, ct);
        // Recheck: did anything arrive while we were draining and verifying?
        var before = Store.Db.Scalar<long>("SELECT IFNULL(MAX(id),0) FROM tracked_item");
        await RunUntilIdleAsync(forceScan: true, ct);
        var duringCheck = (int)Store.Db.Scalar<long>("SELECT COUNT(*) FROM tracked_item WHERE id>?", before);
        if (duringCheck > 0) verification = await VerifyAsync(level, ct);
        var afterSnapshot = (int)StatusBuilder.ArrivedAfterSnapshot();
        var late = duringCheck + afterSnapshot;
        var status = Status();
        Store.Audit("engine", "cutover-check", $"{status.CutoverReadiness}; late arrivals={late} (during the check {duringCheck}, after a snapshot {afterSnapshot})");
        return new CutoverReport(status.CutoverReadiness, status.CutoverReasons, checkpoint, verification.Finished, late > 0, late, verification);
    }

    // ---- background operation --------------------------------------------------------------------------

    public void Start()
    {
        if (_cts != null) return;
        Recover();
        Store.PruneActivity(Context.Settings.ActivityRetentionDays);
        _cts = new CancellationTokenSource();
        var ct = _cts.Token;
        _loops.Add(Task.Run(() => SchedulerLoopAsync(ct), ct));
        _loops.Add(Task.Run(() => ExecutorSupervisorAsync(ct), ct));
        _loops.Add(Task.Run(() => HeartbeatLoopAsync(ct), ct));
    }

    private async Task HeartbeatLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(15000, ct);
                HeartbeatStep();
            }
            catch (OperationCanceledException) { break; }
            catch (Exception ex) { Context.Log.Write("error", $"heartbeat error: {ex.GetType().Name}: {ex.Message}"); }
        }
    }

    /// <summary>
    /// Daily full reconciliation: every folder is listed again and migrated copies are checked. Whether it is due
    /// is decided from a time kept in the database, so restarting the agent, or a laptop that is switched off
    /// every night, does not postpone it for ever. The verification runs as its own task, which is returned;
    /// scanning and the heartbeat carry on beside it. Returns null when nothing was started.
    /// </summary>
    public Task? StartDueFullReconcile(CancellationToken ct)
    {
        var now = Context.Now;
        if (!long.TryParse(Store.GetMeta("lastFullReconcile"), out var ms))
        {
            // First run: the initial inventory is the full reconciliation.
            Store.SetMeta("lastFullReconcile", now.ToUnixTimeMilliseconds().ToString());
            return null;
        }
        if (now - DateTimeOffset.FromUnixTimeMilliseconds(ms) < TimeSpan.FromSeconds(Context.Settings.FullReconcileSeconds)) return null;
        if (Store.GlobalPause || _fullReconcile is { IsCompleted: false }) return null;   // stays due
        Store.SetMeta("lastFullReconcile", now.ToUnixTimeMilliseconds().ToString());
        Store.Db.Exec("UPDATE source_folder SET hint=1 WHERE present=1");
        Store.Activity(null, null, "full-reconcile", "started", detail: "every folder is listed again and migrated copies are checked");
        Store.PruneActivity(Context.Settings.ActivityRetentionDays);
        Store.Db.Checkpoint();
        Wake();
        return _fullReconcile = Task.Run(async () =>
        {
            try { await VerifyAsync(VerifyLevel.Standard, ct); }
            catch (OperationCanceledException) { }
            catch (Exception ex) { Context.Log.Write("error", $"daily verification failed: {ex.GetType().Name}: {ex.Message}"); }
        }, CancellationToken.None);
    }

    /// <summary>
    /// The look outside the selection reads whole folders at the source and may take long. It runs beside the
    /// scheduler, never inside it: scanning, correlation and uploads of mapped folders carry on meanwhile.
    /// </summary>
    private void StartLookElsewhereIfDue(CancellationToken ct)
    {
        if (_lookElsewhere is { IsCompleted: false } || Store.GlobalPause) return;
        if (Correlation.DeparturesToLookForElsewhere().Count == 0) return;
        _lookElsewhere = Task.Run(async () =>
        {
            try { if (await LookForDeparturesElsewhereAsync(ct) > 0) Wake(); }   // the next pass proposes what is left
            catch (OperationCanceledException) { }
            catch (Exception ex) { Context.Log.Write("error", $"look outside the selection failed: {ex.GetType().Name}: {ex.Message}"); }
        }, CancellationToken.None);
    }

    private async Task SchedulerLoopAsync(CancellationToken ct)
    {
        var sinceSweep = Stopwatch.StartNew();
        while (!ct.IsCancellationRequested)
        {
            try
            {
                foreach (var account in Store.SourceAccounts())
                {
                    if (_accountTasks.TryGetValue(account.Id, out var running) && !running.IsCompleted) continue;
                    _accountTasks[account.Id] = Task.Run(async () =>
                    {
                        try { await AccountCycleAsync(account, false, ct); }
                        catch (OperationCanceledException) { }
                        catch (Exception ex) { Context.Log.Write("error", $"account cycle crashed: {ex.GetType().Name}: {ex.Message}"); }
                    }, ct);
                }
                await Task.WhenAny(Task.WhenAll(_accountTasks.Values), Task.Delay(2000, ct));
                // The look through the whole inventory runs when something may have left an item without a plan
                // (a cancellation, a configuration change, a restart) and otherwise once per poll interval.
                var sweep = Context.TakeReplanRequest() || sinceSweep.Elapsed >= TimeSpan.FromSeconds(Math.Max(15, Context.Settings.IncrementalPollSeconds));
                if (sweep) sinceSweep.Restart();
                var summary = await CorrelateAsync(ct, sweep);
                StartLookElsewhereIfDue(ct);
                await Executor.FulfilContentRequestsAsync(ct);
                CloseMonitoringGapIfReconciled();
                _ = StartDueFullReconcile(ct);
                Changed?.Invoke();
                await _wake.WaitAsync(summary.Progress ? 100 : 1000, ct);
            }
            catch (OperationCanceledException) { break; }
            catch (Exception ex)
            {
                Context.Log.Write("error", $"scheduler loop error: {ex.GetType().Name}: {ex.Message}");
                try { await Task.Delay(5000, ct); } catch (OperationCanceledException) { break; }
            }
        }
    }

    private async Task ExecutorSupervisorAsync(CancellationToken ct)
    {
        var workers = new Dictionary<string, List<Task>>();
        while (!ct.IsCancellationRequested)
        {
            try
            {
                var per = Math.Clamp(Context.Settings.PerMailboxConcurrency, 1, 8);
                foreach (var mailbox in Store.TargetMailboxes())
                {
                    var list = workers.TryGetValue(mailbox.Id, out var l) ? l : workers[mailbox.Id] = [];
                    list.RemoveAll(t => t.IsCompleted);
                    while (list.Count < per) list.Add(Task.Run(() => WorkerAsync(mailbox.Id, ct), ct));
                }
                await Task.Delay(5000, ct);
            }
            catch (OperationCanceledException) { break; }
        }
        try { await Task.WhenAll(workers.Values.SelectMany(w => w)); } catch { /* workers log their own failures */ }
    }

    private async Task WorkerAsync(string mailboxId, CancellationToken ct)
    {
        var idle = 0;
        while (!ct.IsCancellationRequested)
        {
            try
            {
                var mailbox = Store.TargetMailbox(mailboxId);
                if (mailbox == null) return;
                if (await Executor.ExecuteNextAsync(mailbox, ct)) { idle = 0; if (Random.Shared.Next(20) == 0) Changed?.Invoke(); continue; }
                idle = Math.Min(idle + 1, 8);
                await Task.Delay(250 * idle, ct);
            }
            catch (OperationCanceledException) { return; }
            catch (Exception ex)
            {
                Context.Log.Write("error", $"worker error: {ex.GetType().Name}: {ex.Message}");
                try { await Task.Delay(5000, ct); } catch (OperationCanceledException) { return; }
            }
        }
    }

    public async Task StopAsync()
    {
        if (_cts == null) return;
        _cts.Cancel();
        var running = _loops.Concat(_accountTasks.Values).ToList();
        if (_fullReconcile != null) running.Add(_fullReconcile);
        if (_lookElsewhere != null) running.Add(_lookElsewhere);
        try { await Task.WhenAll(running).WaitAsync(TimeSpan.FromSeconds(20)); } catch { /* cancelled or timed out */ }
        _loops.Clear();
        _accountTasks.Clear();
        _cts.Dispose();
        _cts = null;
        Store.SetMeta("heartbeat", Context.Now.ToUnixTimeMilliseconds().ToString());
    }

    public async ValueTask DisposeAsync()
    {
        await StopAsync();
        await Executor.DropConnectionsAsync();
        await Context.DisposeAsync();
    }
}
