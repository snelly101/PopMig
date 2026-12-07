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
    private DateTimeOffset _lastDailyReconcile;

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
        var integrity = Store.Db.IntegrityCheck();
        if (integrity != "ok")
            Store.RaiseIssue(IssueSeverity.Error, "database-integrity", "local", $"The local state database failed its integrity check: {integrity}", "Stop MailBridge and restore the database from a backup, or start a new migration state. Ownership cannot be rebuilt from content alone.");
        // A heartbeat that stopped long ago means changes may have happened unobserved: record the gap and force reconciliation.
        var now = Context.Now;
        if (long.TryParse(Store.GetMeta("heartbeat"), out var hb))
        {
            var last = DateTimeOffset.FromUnixTimeMilliseconds(hb);
            if (now - last > TimeSpan.FromSeconds(Math.Max(180, Context.Settings.IncrementalPollSeconds * 3)))
            {
                Store.SetMeta("monitoringGap", $"{hb}|{now.ToUnixTimeMilliseconds()}");
                Store.Db.Exec("UPDATE source_folder SET hint=1");
                Store.Activity(null, null, "gap-detected", "observed", detail: $"not running between {last:u} and {now:u}; all folders will be reconciled");
            }
        }
        if (uncertain > 0) Store.Activity(null, null, "recovery", "observed", detail: $"{uncertain} write(s) were interrupted; each will be inspected before any retry");
        Store.SetMeta("heartbeat", now.ToUnixTimeMilliseconds().ToString());
    }

    // ---- deterministic steps -----------------------------------------------------------------------

    public async Task<bool> AccountCycleAsync(SourceAccount account, bool forceAll, CancellationToken ct)
    {
        if (!account.Enabled || Store.GlobalPause) return false;
        var breaker = Context.SourceBreaker(account.Id);
        if (breaker.Blocks(Context.Now)) return false;
        var s = Context.Settings;
        var now = Context.Now;
        var scope = "src:" + account.Id;
        var progressed = false;
        try
        {
            var discovered = long.TryParse(Store.GetMeta("discovered:" + account.Id), out var d) ? DateTimeOffset.FromUnixTimeMilliseconds(d) : (DateTimeOffset?)null;
            if (forceAll || discovered == null || Store.GetMeta("rediscover:" + account.Id) == "1" || now - discovered.Value >= TimeSpan.FromSeconds(s.FolderDiscoverySeconds))
                await Scanner.DiscoverAsync(account, ct);

            // Hinted folders first (push notifications, correlation requests), then by staleness.
            var folders = Store.Folders(account.Id).Where(f => f.Present && f.Selectable).OrderByDescending(f => f.Hint).ThenBy(f => f.LastScanStarted ?? DateTimeOffset.MinValue).ToList();
            foreach (var folder in folders)
            {
                ct.ThrowIfCancellationRequested();
                var targets = Context.TargetsFor(folder);
                if (targets.Count == 0) continue;
                var snapshotOnly = targets.All(t => t.Target.Mapping.History == HistoryMode.HistoricalOnly || !t.Target.Mapping.Monitor);
                var inventoried = targets.All(t => Store.Db.Scalar<long?>("SELECT inventoried_at FROM set_folder WHERE set_id=? AND folder_id=?", t.Set.Id, folder.Id) != null);
                ScanOutcome outcome;
                if (folder.Hint || forceAll || folder.LastCompleteStarted == null || !inventoried)
                {
                    if (snapshotOnly && inventoried && !folder.Hint && !forceAll) continue;
                    outcome = await Scanner.ScanFolderAsync(account, folder, folder.Hint ? "hint" : forceAll ? "delta" : "initial", ct);
                }
                else if (snapshotOnly) continue;
                else if (now - folder.LastCompleteStarted.Value >= TimeSpan.FromSeconds(s.LightReconcileSeconds))
                    outcome = await Scanner.ScanFolderAsync(account, folder, "reconcile", ct);
                else if (now - (folder.LastScanStarted ?? DateTimeOffset.MinValue) >= TimeSpan.FromSeconds(s.IncrementalPollSeconds))
                    outcome = await Scanner.PollFolderAsync(account, folder, ct);
                else continue;
                progressed |= outcome.Added + outcome.Vanished > 0;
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

    public async Task<CorrelationSummary> CorrelateAsync(CancellationToken ct)
    {
        await _correlateGate.WaitAsync(ct);
        try
        {
            var summary = Correlation.Run();
            // Full Mirror only, and only ever a proposal: nothing is deleted without an approved batch.
            if (!Store.GlobalPause) Correlation.ProposeSoftDeletes();
            return summary;
        }
        finally { _correlateGate.Release(); }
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
            progressed |= await Executor.FulfilContentRequestsAsync(ct) > 0;
            var hinted = Store.Db.Scalar<long>("SELECT COUNT(*) FROM source_folder WHERE hint=1 AND present=1") > 0;
            foreach (var mailbox in Store.TargetMailboxes())
                while (await Executor.ExecuteNextAsync(mailbox, ct)) progressed = true;
            Changed?.Invoke();
            if (!progressed && !hinted) break;
            if (!progressed && hinted && round > 3)
            {
                // Hints that cannot be satisfied (account unavailable) must not spin forever.
                var reachable = Store.SourceAccounts().Any(a => a.Enabled && !Context.SourceBreaker(a.Id).Blocks(Context.Now)
                    && Store.Db.Scalar<long>("SELECT COUNT(*) FROM source_folder WHERE hint=1 AND present=1 AND account_id=?", a.Id) > 0);
                if (!reachable) break;
            }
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
        }
        else if (setId != null)
        {
            var s = Store.Set(setId) ?? throw new ArgumentException($"Unknown replication set '{setId}'.");
            Store.Save(s with { Paused = paused });
        }
        else Store.GlobalPause = paused;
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

    public int Retry(string actor, IReadOnlyCollection<long>? operationIds = null)
    {
        var now = Store.Now;
        int n;
        if (operationIds == null)
            n = Store.Db.Exec("UPDATE operation SET state=?, attempts=0, next_attempt=0, updated=?, reason='retry requested' WHERE state IN (4,6)", OperationState.Retryable, now);
        else
        {
            n = 0;
            foreach (var id in operationIds)
                n += Store.Db.Exec("UPDATE operation SET state=?, attempts=0, next_attempt=0, updated=?, reason='retry requested' WHERE id=? AND state IN (4,6)", OperationState.Retryable, now, id);
        }
        Store.Audit(actor, "retry", $"operations={n}");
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

    public void ConfigurationChanged() { Context.InvalidateMapping(); Wake(); Changed?.Invoke(); }

    public void SetSafetyStop(bool on, string actor)
    {
        Store.Settings = Store.Settings with { SafetyStop = on };
        Store.Audit(actor, on ? "safety-stop.engage" : "safety-stop.release", null);
        Wake();
        Changed?.Invoke();
    }

    public Task<VerificationReport> VerifyAsync(VerifyLevel level, CancellationToken ct, string? setId = null, string? mappingId = null, int deepSampleLimit = -1) =>
        Verifier.RunAsync(level, setId, mappingId, deepSampleLimit, ct);

    /// <summary>
    /// Cutover check: final source checkpoint, drain, verify, then look once more for late arrivals.
    /// Changes nothing outside the mailbox copies; stopping monitoring remains an explicit engineer decision.
    /// </summary>
    public async Task<CutoverReport> CutoverCheckAsync(VerifyLevel level, CancellationToken ct)
    {
        var checkpoint = Context.Now;
        await RunUntilIdleAsync(forceScan: true, ct);
        var verification = await VerifyAsync(level, ct);
        // Recheck: did anything arrive while we were draining and verifying?
        var before = Store.Db.Scalar<long>("SELECT IFNULL(MAX(id),0) FROM tracked_item");
        await RunUntilIdleAsync(forceScan: true, ct);
        var late = (int)Store.Db.Scalar<long>("SELECT COUNT(*) FROM tracked_item WHERE id>?", before);
        if (late > 0) verification = await VerifyAsync(level, ct);
        var status = Status();
        Store.Audit("engine", "cutover-check", $"{status.CutoverReadiness}; late arrivals={late}");
        return new CutoverReport(status.CutoverReadiness, status.CutoverReasons, checkpoint, verification.Finished, late > 0, late, verification);
    }

    // ---- background operation --------------------------------------------------------------------------

    public void Start()
    {
        if (_cts != null) return;
        Recover();
        _cts = new CancellationTokenSource();
        var ct = _cts.Token;
        _loops.Add(Task.Run(() => SchedulerLoopAsync(ct), ct));
        _loops.Add(Task.Run(() => ExecutorSupervisorAsync(ct), ct));
    }

    private async Task SchedulerLoopAsync(CancellationToken ct)
    {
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
                var summary = await CorrelateAsync(ct);
                await Executor.FulfilContentRequestsAsync(ct);
                var now = Context.Now;
                // The process can stay alive across sleep or hibernation: a heartbeat that is suddenly old is a gap too.
                if (long.TryParse(Store.GetMeta("heartbeat"), out var hb))
                {
                    var last = DateTimeOffset.FromUnixTimeMilliseconds(hb);
                    if (now - last > TimeSpan.FromSeconds(Math.Max(180, Context.Settings.IncrementalPollSeconds * 3)))
                    {
                        Store.SetMeta("monitoringGap", $"{hb}|{now.ToUnixTimeMilliseconds()}");
                        Store.Db.Exec("UPDATE source_folder SET hint=1");
                        Store.Activity(null, null, "gap-detected", "observed", detail: $"not monitoring between {last:u} and {now:u} (sleep or suspension); all folders will be reconciled");
                    }
                }
                Store.SetMeta("heartbeat", now.ToUnixTimeMilliseconds().ToString());
                if (now - _lastDailyReconcile >= TimeSpan.FromSeconds(Context.Settings.FullReconcileSeconds))
                {
                    var first = _lastDailyReconcile == default;
                    _lastDailyReconcile = now;
                    if (!first && !Store.GlobalPause)
                    {
                        // Daily full reconciliation: list every folder again, audit owned destination copies, propose approved-only deletions.
                        Store.Db.Exec("UPDATE source_folder SET hint=1 WHERE present=1");
                        await VerifyAsync(VerifyLevel.Standard, ct);
                    }
                    Store.PruneActivity(Context.Settings.ActivityRetentionDays);
                    Store.Db.Checkpoint();
                }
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
        try { await Task.WhenAll(_loops.Concat(_accountTasks.Values)).WaitAsync(TimeSpan.FromSeconds(20)); } catch { /* cancelled or timed out */ }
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
