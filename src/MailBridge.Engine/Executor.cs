using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using MailBridge.Core;
using MailBridge.Core.Mappings;
using MailBridge.Storage;

namespace MailBridge.Engine;

/// <summary>Facts written to the ledger before a destination write, sufficient to work out afterwards whether it happened.</summary>
public sealed record WriteJournal
{
    public string Path { get; init; } = "";
    public uint UidValidity { get; init; }
    /// <summary>First UID the write could possibly receive in the folder it adds to.</summary>
    public uint UidNext { get; init; }
    public string HeaderFp { get; init; } = "";
    public string? ContentFp { get; init; }
    public long Size { get; init; }
    public DateTimeOffset InternalDate { get; init; }
    public string? FromPath { get; init; }
    public uint FromUid { get; init; }
    public uint FromUidValidity { get; init; }
    /// <summary>Flag update only: the values written and which flags the update covers.</summary>
    public MailFlags? Flags { get; init; }
    public MailFlags? FlagMask { get; init; }
}

/// <summary>
/// Executes ledger operations against destination mailboxes. Every write is journalled first; an outcome
/// that is not positively known is reconciled by inspecting the destination before anything is retried.
/// </summary>
public sealed class Executor(EngineContext ctx, TargetIndex index)
{
    /// <summary>Exchange Online's documented default message size limit, used when the server advertises none and none is configured.</summary>
    public const long DefaultAppendLimitBytes = 35L * 1024 * 1024;
    /// <summary>Reason recorded on an operation that was put aside because the safety stop is engaged.</summary>
    public const string SafetyStopReason = "safety stop is engaged; nothing is written to Microsoft 365";
    /// <summary>Reason recorded on an operation that was put aside because everything was paused while it was being prepared.</summary>
    public const string PausedReason = "MailBridge is paused; nothing is written to Microsoft 365";
    /// <summary>Every this many picks the longest-waiting operation of a lower-priority mapping goes first, so a low priority is slower but never starved.</summary>
    public const int AgeingInterval = 8;

    private readonly ConcurrentDictionary<long, byte> _claimed = new();
    private readonly ConcurrentDictionary<string, ConcurrentBag<(IDestinationMailbox Conn, DestinationCapabilities Caps)>> _pool = new();
    private readonly ConcurrentDictionary<string, int> _liveStreak = new();
    private readonly ConcurrentDictionary<string, int> _picks = new();
    private readonly ConcurrentDictionary<string, string> _lastAccount = new();
    /// <summary>What has been said in this run about how each source account's messages are converted (account id to note).</summary>
    private readonly ConcurrentDictionary<string, string> _conversionSaid = new();
    private readonly Random _jitter = new();

    private Store Store => ctx.Store;
    private Database Db => ctx.Store.Db;

    /// <summary>Host hook: false while backfill must wait (outside working window, on battery, metered connection).</summary>
    public Func<bool> HistoricalAllowed { get; set; } = () => true;

    /// <summary>
    /// Largest message that is sent to a mailbox: the configured <c>maxMessageBytes</c> setting and the limit the
    /// server advertises (the lower of the two when both exist), otherwise Exchange Online's documented default.
    /// </summary>
    public static long AppendLimit(DestinationCapabilities caps, TargetMailbox mailbox)
    {
        long? configured = long.TryParse(mailbox.Setting("maxMessageBytes"), out var c) && c > 0 ? c : null;
        long? advertised = caps.AppendLimitBytes is > 0 ? caps.AppendLimitBytes : null;
        if (configured != null && advertised != null) return Math.Min(configured.Value, advertised.Value);
        return configured ?? advertised ?? DefaultAppendLimitBytes;
    }

    // ---- connection pool ---------------------------------------------------------------------

    private async Task<(IDestinationMailbox Conn, DestinationCapabilities Caps)> RentAsync(TargetMailbox mailbox, CancellationToken ct)
    {
        if (_pool.GetOrAdd(mailbox.Id, _ => []).TryTake(out var pooled)) return pooled;
        var conn = ctx.Destinations.Create(mailbox);
        try
        {
            var caps = await conn.ConnectAsync(ct);
            Store.SetTargetStatus(mailbox.Id, "connected", null, JsonSerializer.Serialize(caps, Store.Json));
            Store.ResolveIssues("auth-required", "dst:" + mailbox.Id);
            Store.ResolveIssues("target-unavailable", "dst:" + mailbox.Id);
            return (conn, caps);
        }
        catch { await conn.DisposeAsync(); throw; }
    }

    private void Return(string mailboxId, (IDestinationMailbox Conn, DestinationCapabilities Caps) c) => _pool.GetOrAdd(mailboxId, _ => []).Add(c);

    public async Task DropConnectionsAsync(string? mailboxId = null)
    {
        foreach (var key in _pool.Keys.Where(k => mailboxId == null || k == mailboxId).ToList())
            if (_pool.TryRemove(key, out var bag))
                foreach (var c in bag) { try { await c.Conn.DisposeAsync(); } catch { /* best effort */ } }
    }

    // ---- selection ---------------------------------------------------------------------------

    /// <summary>Crash recovery: anything that was mid-write when the process stopped has an unknown outcome.</summary>
    public int RecoverInFlight()
    {
        var n = Db.Exec("UPDATE operation SET state=?, updated=?, reason='process stopped during the write; outcome must be inspected' WHERE state=?", OperationState.Uncertain, Store.Now, OperationState.InFlight);
        Db.Exec("UPDATE attempt SET finished=?, outcome='interrupted' WHERE finished IS NULL", Store.Now);
        return n;
    }

    /// <summary>
    /// Bring the priority recorded on waiting operations in line with the mappings as they are now. Called after
    /// configuration changes, because the priority of a mapping, or the mapping a folder resolves to, may have changed.
    /// </summary>
    public int RefreshPriorities()
    {
        var groups = Db.Query("""
            SELECT DISTINCT o.set_id, i.folder_id, o.mapping_priority FROM operation o JOIN tracked_item i ON i.id=o.tracked_item_id
            WHERE o.state IN (0,4,5)
            """, r => (SetId: r.S(0), FolderId: r.L(1), Priority: r.I(2)));
        var changed = 0;
        foreach (var g in groups)
        {
            var folder = Store.Folder(g.FolderId);
            var priority = folder == null ? 0 : ctx.Mapping.Resolve(g.SetId, EngineContext.ToRef(folder))?.Mapping.Priority ?? 0;
            if (priority == g.Priority) continue;
            changed += Db.Exec("UPDATE operation SET mapping_priority=? WHERE set_id=? AND state IN (0,4,5) AND mapping_priority=? AND tracked_item_id IN (SELECT id FROM tracked_item WHERE folder_id=? AND set_id=?)",
                priority, g.SetId, g.Priority, g.FolderId, g.SetId);
        }
        return changed;
    }

    /// <summary>Source accounts that have a mapping into the mailbox, in a stable order. They take turns.</summary>
    private List<string> AccountsFeeding(string mailboxId) =>
        ctx.Mappings.Where(m => m.TargetMailboxId == mailboxId).Select(m => m.SourceAccountId).Distinct().Order(StringComparer.Ordinal).ToList();

    private static readonly int[] LiveLanes = [(int)Lane.Live, (int)Lane.Move, (int)Lane.Verification];
    private static readonly int[] HistoricalLanes = [(int)Lane.Historical];

    /// <summary>Order of work inside a group of lanes: lane, then the higher mapping priority, then the newest mail.</summary>
    private static int ByPriority(OperationRow a, OperationRow b)
    {
        var c = ((int)a.Lane).CompareTo((int)b.Lane);
        if (c == 0) c = b.MappingPriority.CompareTo(a.MappingPriority);
        if (c == 0) c = a.Priority.CompareTo(b.Priority);
        return c != 0 ? c : a.Id.CompareTo(b.Id);
    }

    private OperationRow? Pick(string mailboxId)
    {
        var s = ctx.Settings;
        var now = ctx.Now;
        // Operations of paused or disabled sets are left out in the query itself, so they can never crowd out
        // another set's work in the same mailbox.
        var inactive = Store.Sets().Where(x => x.Paused || !x.Enabled).Select(x => (object?)x.Id).ToList();
        var activeSets = inactive.Count == 0 ? "" : $" AND set_id NOT IN ({string.Join(",", inactive.Select(_ => "?"))})";

        // Whatever account the operations belong to, ordered by the database. Used where few rows qualify.
        List<OperationRow> Ready(string where, string order, params object?[] extra) =>
            Db.Query($"SELECT {Store.OpCols} FROM operation WHERE mailbox_id=? AND next_attempt<=?{activeSets} AND {where} ORDER BY {order} LIMIT 40", Store.MapOp,
                [mailboxId, now, .. inactive, .. extra]);

        OperationRow? Take(string where, string order, params object?[] extra) => Ready(where, order, extra).FirstOrDefault(r => _claimed.TryAdd(r.Id, 0));

        // The ready operations of one source account in the given lanes. For every lane and ready state the first
        // rows are read from the index in the order they are wanted, so the cost of picking the next operation does
        // not grow with the length of the queue.
        List<OperationRow> ReadyOf(string account, int[] lanes, string and = "", object? andValue = null, string order = "mapping_priority DESC, priority, id")
        {
            var parts = new List<string>();
            var args = new List<object?>();
            foreach (var lane in lanes)
                foreach (var state in new[] { (int)OperationState.Planned, (int)OperationState.Retryable })
                {
                    parts.Add($"SELECT * FROM (SELECT {Store.OpCols} FROM operation WHERE mailbox_id=? AND state={state} AND lane={lane} AND account_id=? AND next_attempt<=?{activeSets}{and} ORDER BY {order} LIMIT 40)");
                    args.Add(mailboxId); args.Add(account); args.Add(now); args.AddRange(inactive);
                    if (and.Length > 0) args.Add(andValue);
                }
            return Db.Query(string.Join(" UNION ALL ", parts), Store.MapOp, [.. args]);
        }

        // 1. Uncertain writes are reconciled before anything else touches the mailbox. Reconciliation only reads
        //    the mailbox, so it also runs while the safety stop is engaged.
        var op = Take("state=2", "id");
        if (op != null) return op;
        if (s.SafetyStop) return null;

        // Within a group of lanes: the mapping with the highest priority first; source accounts that share the
        // mailbox take turns, so one account's backlog cannot hold up another's; newest mail first within that.
        OperationRow? TakeFair(int[] lanes)
        {
            var inLanes = $"state IN (0,4) AND lane IN ({string.Join(",", lanes)})";
            // Most of the time one of the two groups of lanes is empty: one cheap look saves asking every account.
            if (Db.Scalar<long?>($"SELECT 1 FROM operation WHERE mailbox_id=? AND {inLanes} LIMIT 1", mailboxId) == null) return null;
            var accounts = AccountsFeeding(mailboxId);
            var turnKey = mailboxId + "|" + lanes[0];
            var start = _lastAccount.TryGetValue(turnKey, out var last) ? accounts.IndexOf(last) : -1;
            OperationRow? best = null;
            for (var i = 1; i <= accounts.Count; i++)
            {
                var account = accounts[(start + i + accounts.Count) % accounts.Count];
                OperationRow? top = null;
                foreach (var r in ReadyOf(account, lanes))
                    if (!_claimed.ContainsKey(r.Id) && (top == null || ByPriority(r, top) < 0)) top = r;
                // Strictly better only: among equals, the account whose turn comes first keeps the operation.
                if (top != null && (best == null || top.Lane < best.Lane || (top.Lane == best.Lane && top.MappingPriority > best.MappingPriority))) best = top;
            }
            // Operations whose account has no mapping into this mailbox any more.
            best ??= Ready(inLanes, "lane, mapping_priority DESC, priority, id").FirstOrDefault(r => !_claimed.ContainsKey(r.Id));
            if (best == null) return null;

            // Ageing: every so often the longest-waiting operation of a lower-priority mapping goes first.
            if (_picks.AddOrUpdate(turnKey, 1, (_, n) => n + 1) % AgeingInterval == 0)
            {
                OperationRow? waiting = null;
                foreach (var account in accounts)
                    foreach (var r in ReadyOf(account, lanes, " AND mapping_priority<?", best.MappingPriority, "id"))
                        if (!_claimed.ContainsKey(r.Id) && (waiting == null || r.Id < waiting.Id)) waiting = r;
                if (waiting != null && _claimed.TryAdd(waiting.Id, 0)) return waiting;
            }
            if (!_claimed.TryAdd(best.Id, 0)) return Take(inLanes, "lane, mapping_priority DESC, priority, id");   // another worker took it first
            if (best.AccountId != null) _lastAccount[turnKey] = best.AccountId;
            return best;
        }

        var historicalOk = HistoricalAllowed();
        var streak = _liveStreak.GetOrAdd(mailboxId, 0);
        // 2. Recent mail and moves first, but after a burst one historical operation always gets its turn.
        if (historicalOk && streak >= s.LiveBurst)
        {
            op = TakeFair(HistoricalLanes);
            if (op != null) { _liveStreak[mailboxId] = 0; return op; }
        }
        op = TakeFair(LiveLanes);
        if (op != null) { _liveStreak[mailboxId] = streak + 1; return op; }
        if (historicalOk)
        {
            op = TakeFair(HistoricalLanes);
            if (op != null) { _liveStreak[mailboxId] = 0; return op; }
        }
        return null;
    }

    /// <summary>Run one ready operation for a mailbox. Returns false when nothing was ready.</summary>
    public async Task<bool> ExecuteNextAsync(TargetMailbox mailbox, CancellationToken ct)
    {
        if (Store.GlobalPause || !mailbox.Enabled) return false;
        if (ctx.TargetBreaker(mailbox.Id).Blocks(ctx.Now)) return false;
        var op = Pick(mailbox.Id);
        if (op == null) return false;
        try { await ExecuteAsync(op, mailbox, ct); }
        finally { _claimed.TryRemove(op.Id, out _); }
        return true;
    }

    private sealed class SourceSideException(Exception inner) : Exception(inner.Message, inner);
    private sealed class Deferred(string reason, TimeSpan delay) : Exception(reason) { public TimeSpan Delay { get; } = delay; }

    private Deferred SafetyStopDeferral() => new(SafetyStopReason, TimeSpan.FromSeconds(60));

    /// <summary>
    /// The safety stop and the global pause, looked at again immediately before every write to the destination:
    /// after the operation was picked, after anything was read from either side and after it waited for a lock,
    /// either may have been engaged. The operation is then put aside without failing and without using its retry
    /// budget. The last look is taken in the transaction that journals the write, so nothing lies between it
    /// and the write but the write itself.
    /// </summary>
    private void ThrowIfWritesHalted()
    {
        if (ctx.Settings.SafetyStop) throw SafetyStopDeferral();
        if (Store.GlobalPause) throw new Deferred(PausedReason, TimeSpan.FromSeconds(60));
    }

    private async Task ExecuteAsync(OperationRow op, TargetMailbox mailbox, CancellationToken ct)
    {
        var sw = Stopwatch.StartNew();
        (IDestinationMailbox Conn, DestinationCapabilities Caps)? rented = null;
        var healthy = true;
        try
        {
            rented = await RentAsync(mailbox, ct);
            var (conn, caps) = rented.Value;
            if (op.State == OperationState.Uncertain) await ReconcileAsync(op, mailbox, conn, ct);
            else
            {
                // The stop or the pause may have been engaged between picking the operation and reaching this point.
                ThrowIfWritesHalted();
                switch (op.Kind)
                {
                    case OperationKind.Upload: await UploadAsync(op, mailbox, conn, caps, sw, ct); break;
                    case OperationKind.Move: await MoveAsync(op, mailbox, conn, caps, softDelete: false, sw, ct); break;
                    case OperationKind.SoftDelete: await MoveAsync(op, mailbox, conn, caps, softDelete: true, sw, ct); break;
                    case OperationKind.SyncFlags: await SyncFlagsAsync(op, mailbox, conn, ct); break;
                }
            }
            ctx.TargetBreaker(mailbox.Id).Success();
        }
        catch (OperationCanceledException)
        {
            // Shutdown mid-operation is treated exactly like a crash: the ledger keeps whatever state was journalled.
            healthy = false;
            throw;
        }
        catch (Deferred d)
        {
            // Waiting is not failing: no attempt is counted, and an operation someone finished meanwhile stays finished.
            Store.DeferOp(op.Id, d.Message, ctx.Now + d.Delay);
        }
        catch (SourceSideException ex) when (ex.InnerException is ItemNotReadyException notReady)
        {
            // Waiting for the mail client to download the body is not an error and must not exhaust the retry budget.
            Store.SetOpState(op.Id, OperationState.Retryable, "waiting for the full message to be downloaded at the source", nextAttempt: ctx.Now + TimeSpan.FromMinutes(5));
            Store.RaiseIssue(IssueSeverity.Warning, "body-not-downloaded", "item:" + op.ItemId, notReady.Message,
                "Open the message in the mail program, or set the account to download full items, so that the complete message is available. MailBridge tries again every few minutes.", op.ItemId, op.Id);
        }
        catch (Exception ex)
        {
            var sourceSide = ex is SourceSideException;
            var cause = sourceSide ? ex.InnerException! : ex;
            healthy = sourceSide;
            HandleFailure(op, mailbox, cause, sourceSide);
        }
        finally
        {
            if (rented != null)
            {
                if (healthy) Return(mailbox.Id, rented.Value);
                else { try { await rented.Value.Conn.DisposeAsync(); } catch { /* best effort */ } }
            }
        }
    }

    private void HandleFailure(OperationRow op, TargetMailbox mailbox, Exception ex, bool sourceSide)
    {
        var cls = ErrorClass.Classify(ex);
        var s = ctx.Settings;
        var current = Store.Operation(op.Id)!;
        var item = Store.Item(op.ItemId);
        var folder = item == null ? null : Store.Folder(item.FolderId);
        var scope = sourceSide ? "src:" + (folder?.AccountId ?? "?") : "dst:" + mailbox.Id;
        var who = sourceSide ? $"source account '{Store.SourceAccount(folder?.AccountId ?? "")?.Name}'" : $"Microsoft 365 mailbox {mailbox.MailboxAddress}";
        var breaker = sourceSide ? ctx.SourceBreaker(folder?.AccountId ?? "?") : ctx.TargetBreaker(mailbox.Id);
        // The breaker is about the health of an account. One message that cannot be migrated, a capability the
        // server lacks and a full local disk say nothing about that, and must not stop the account's other work.
        if (ErrorClass.IsAccountFault(cls)) breaker.Fail(cls, ex.Message, ctx.Now, s, (ex as ThrottledException)?.RetryAfter);
        ctx.Log.Write("warn", $"operation {op.Id} ({op.Kind}) failed [{cls}] on {scope}: {ex.GetType().Name}");

        // A write that had begun and did not end with a definite server refusal has an unknown outcome.
        var definite = cls is ErrorClass.Quota or ErrorClass.Item or ErrorClass.Throttled or ErrorClass.MoveUnsupported or ErrorClass.Auth;
        if (current.State == OperationState.InFlight && !definite && !sourceSide)
        {
            Store.SetOpState(op.Id, OperationState.Uncertain, "the write may or may not have completed; the destination will be inspected before any retry", cls, ex.Message, ctx.Now.AddSeconds(5));
            return;
        }

        // The inspection of an uncertain write failed (the mailbox could not be reached, sign-in expired). The
        // outcome of the write is exactly as unknown as before, so the operation stays uncertain and is inspected
        // again later. It is never turned into a plain retry, nor into a failure that Retry would send again.
        if (current.State == OperationState.Uncertain)
        {
            if (cls == ErrorClass.Auth && !sourceSide)
            {
                Store.RaiseIssue(IssueSeverity.Error, "auth-required", scope, $"Sign-in is required for {who}: {ex.Message}", "Open the account and choose Reauthenticate. Other accounts keep working.");
                Store.SetTargetStatus(mailbox.Id, "auth-required", ex.Message);
            }
            else if (cls == ErrorClass.Unavailable && !sourceSide)
            {
                Store.RaiseIssue(IssueSeverity.Warning, "target-unavailable", scope, $"{who} is currently unavailable: {ex.Message}", "Work for this account pauses and resumes by itself. Nothing is inferred while it is unreachable.");
                Store.SetTargetStatus(mailbox.Id, "unavailable", ex.Message);
            }
            var again = (ex as ThrottledException)?.RetryAfter ?? TimeSpan.FromSeconds(Math.Clamp(s.BackoffBaseSeconds * 2, 5, Math.Max(5, s.BackoffMaxSeconds)));
            Store.SetOpState(op.Id, OperationState.Uncertain, "the destination could not be inspected; the outcome of the write is still unknown and will be inspected again", cls, ex.Message, ctx.Now + again);
            return;
        }

        switch (cls)
        {
            case ErrorClass.Auth:
                Store.RaiseIssue(IssueSeverity.Error, "auth-required", scope, $"Sign-in is required for {who}: {ex.Message}", "Open the account and choose Reauthenticate. Other accounts keep working.");
                if (!sourceSide) Store.SetTargetStatus(mailbox.Id, "auth-required", ex.Message);
                Store.SetOpState(op.Id, OperationState.Retryable, "waiting for sign-in", cls, ex.Message, ctx.Now.AddSeconds(30));
                return;
            case ErrorClass.Quota:
                Store.RaiseIssue(IssueSeverity.Error, "quota", scope, $"The mailbox {mailbox.MailboxAddress} is full or over quota: {ex.Message}", "Free space or raise the quota in Exchange Online. Uploads to this mailbox resume automatically.");
                Store.SetTargetStatus(mailbox.Id, "quota", ex.Message);
                Store.SetOpState(op.Id, OperationState.Retryable, "mailbox over quota", cls, ex.Message, ctx.Now.AddMinutes(30));
                return;
            case ErrorClass.Item:
                Store.RaiseIssue(IssueSeverity.Error, "item-rejected", scope, ex.Message, "This message cannot be migrated as it is. Review it at the source; acknowledge the exception if it is acceptable.", op.ItemId, op.Id);
                Store.SetOpState(op.Id, OperationState.Failed, "message cannot be uploaded", cls, ex.Message);
                return;
            case ErrorClass.MoveUnsupported:
                Store.RaiseIssue(IssueSeverity.Error, "move-unsupported", scope, "The destination server does not offer UID MOVE. MailBridge never falls back to copy-and-delete.",
                    "Moves stay queued for review. The migrated copy remains in its previous folder. If the server offers MOVE later, use Retry to release them.");
                Store.SetOpState(op.Id, OperationState.Blocked, "server-side MOVE unavailable", cls, ex.Message);
                return;
            case ErrorClass.Disk:
                Store.RaiseIssue(IssueSeverity.Error, "disk", "local", "The local disk is full or nearly full.", "Free disk space on this computer. Work resumes automatically.");
                Store.SetOpState(op.Id, OperationState.Retryable, "local disk full", cls, ex.Message, ctx.Now.AddMinutes(5));
                return;
            case ErrorClass.Unavailable:
                Store.RaiseIssue(IssueSeverity.Warning, sourceSide ? "source-unavailable" : "target-unavailable", scope, $"{who} is currently unavailable: {ex.Message}", "Work for this account pauses and resumes by itself. Nothing is inferred while it is unreachable.");
                if (!sourceSide) Store.SetTargetStatus(mailbox.Id, "unavailable", ex.Message);
                Store.SetOpState(op.Id, OperationState.Retryable, "provider unavailable", cls, ex.Message, ctx.Now.AddSeconds(30));
                return;
        }

        // Throttled, permission and transient errors: bounded, jittered exponential backoff.
        var attempts = current.Attempts + (current.State == OperationState.InFlight ? 0 : 1);
        if (current.State != OperationState.InFlight) Db.Exec("UPDATE operation SET attempts=attempts+1 WHERE id=?", op.Id);
        if (attempts >= s.MaxAttempts)
        {
            Store.RaiseIssue(IssueSeverity.Error, "retries-exhausted", scope, $"An operation failed {attempts} times: {ex.Message}", "Check the account's connection, then use Retry.", op.ItemId, op.Id);
            Store.SetOpState(op.Id, OperationState.Failed, "retry budget exhausted", cls, ex.Message);
            return;
        }
        var delay = Math.Min(s.BackoffMaxSeconds, s.BackoffBaseSeconds * Math.Pow(2, Math.Max(0, attempts - 1)));
        double factor;
        lock (_jitter) factor = 0.5 + _jitter.NextDouble();
        var wait = (ex as ThrottledException)?.RetryAfter ?? TimeSpan.FromSeconds(delay * factor);
        Store.SetOpState(op.Id, OperationState.Retryable, cls == ErrorClass.Throttled ? "server asked to slow down" : "temporary failure; will retry", cls, ex.Message, ctx.Now + wait);
    }

    private void Cancel(OperationRow op, string reason) => Store.SetOpState(op.Id, OperationState.Cancelled, reason);

    private async Task<IDisposable> LockAsync(CancellationToken ct, params string[] keys)
    {
        var ordered = keys.Select(k => k.ToLowerInvariant()).Distinct().Order(StringComparer.Ordinal).Select(ctx.LockFor).ToList();
        var taken = new List<SemaphoreSlim>();
        try { foreach (var l in ordered) { await l.WaitAsync(ct); taken.Add(l); } }
        catch { foreach (var l in taken) l.Release(); throw; }
        return new Releaser(taken);
    }

    private sealed class Releaser(List<SemaphoreSlim> locks) : IDisposable
    {
        public void Dispose() { foreach (var l in locks) l.Release(); }
    }

    private static string FolderIssueScope(TargetMailbox mailbox, string path) => $"dst:{mailbox.Id}:{path}";

    private void BlockForMissingFolder(OperationRow op, TargetMailbox mailbox, string path)
    {
        Store.RaiseIssue(IssueSeverity.Error, "target-folder-missing", FolderIssueScope(mailbox, path), $"Destination folder '{path}' does not exist and automatic creation is switched off for this mapping.",
            "Create the folder in Microsoft 365, or enable automatic creation in the mapping. Then use Retry (saving the mapping does it too): the waiting operations are released.");
        Store.SetOpState(op.Id, OperationState.Blocked, "destination folder missing", ErrorClass.FolderMissing);
    }

    /// <summary>Fingerprint of the decoded content of a message read from either side.</summary>
    private async Task<string> ContentHashAsync(Stream mime, CancellationToken ct)
    {
        if (mime.CanSeek) return Fingerprints.Content(mime).Hash;
        await using var spool = ctx.CreateTempFile();
        await mime.CopyToAsync(spool, ct);
        return Fingerprints.Content(spool).Hash;
    }

    /// <summary>Read a message from its source, as one of the fetches the account's concurrency setting allows.</summary>
    private async Task<FetchedMessage?> FetchFromSourceAsync(SourceAccount account, FolderRow folder, ItemRow item, CancellationToken ct)
    {
        using var slot = await ctx.EnterSourceFetchAsync(account.Id, ct);
        var source = ctx.Source(account);
        return source is IEpochAwareSource epochAware
            ? await epochAware.FetchMimeAsync(folder.ProviderId, item.ItemId, folder.Epoch, ct)
            : await source.FetchMimeAsync(folder.ProviderId, item.ItemId, ct);
    }

    // ---- upload ------------------------------------------------------------------------------

    private async Task UploadAsync(OperationRow op, TargetMailbox mailbox, IDestinationMailbox conn, DestinationCapabilities caps, Stopwatch sw, CancellationToken ct)
    {
        // Re-read everything immediately before writing: the plan may be stale.
        var item = Store.Item(op.ItemId);
        var set = Store.Set(op.SetId);
        if (item == null || set == null) { Cancel(op, "lineage or replication set no longer exists"); return; }
        if (item.State == ItemState.Departed) { Cancel(op, "source occurrence has left the monitored scope"); return; }
        if (item.State != ItemState.Present || !item.Classified)
            // Missing from one listing, or still being correlated: no reason to give the upload up. It waits. If the
            // message really moved on, correlation cancels this operation and plans the upload to the new location.
            throw new Deferred("source occurrence is not at a confirmed location at the moment; waiting", TimeSpan.FromSeconds(Math.Max(5, set.SettlementSeconds / 4)));
        if (item.Disposition != Disposition.None) { Cancel(op, $"not in scope ({item.Disposition})"); return; }
        var folder = Store.Folder(item.FolderId);
        var target = folder == null ? null : ctx.Mapping.Resolve(set.Id, EngineContext.ToRef(folder));
        if (folder == null || target == null) { Cancel(op, "source folder is no longer mapped (mapping changed)"); return; }
        if (target.TargetMailboxId != mailbox.Id)
        {
            Db.Tx(() =>
            {
                Cancel(op, "mapping now points at a different mailbox; re-planned");
                Store.Enqueue(OperationKind.Upload, item, target.TargetMailboxId, op.Lane, set.Revision, null, target.TargetPath, "re-planned after mapping change", mappingPriority: target.Mapping.Priority);
            });
            return;
        }
        if (target.Mapping.Paused) throw new Deferred("mapping is paused", TimeSpan.FromSeconds(60));
        if (Store.BindingForItem(item.Id) != null) { Store.SetOpState(op.Id, OperationState.Verified, "already has a destination copy"); return; }
        var account = Store.SourceAccount(folder.AccountId);
        if (account == null) { Cancel(op, "source account was removed"); return; }
        if (ctx.SourceBreaker(account.Id).Blocks(ctx.Now)) throw new Deferred("source account unavailable", TimeSpan.FromSeconds(30));
        if (ctx.FreeDiskBytes() < ctx.Settings.MinFreeDiskBytes) throw new IOException("No space left on device for temporary message files.");
        var path = target.TargetPath;
        if (op.ToPath != path || op.Revision != set.Revision || op.MappingPriority != target.Mapping.Priority)
            Db.Exec("UPDATE operation SET to_path=?, revision=?, mapping_priority=? WHERE id=?", path, set.Revision, target.Mapping.Priority, op.Id);

        // A folder that is missing and may not be created is found out before the message is read from the source.
        if (!target.Mapping.AutoCreateFolders && await conn.GetFolderAsync(path, ct) == null) { BlockForMissingFolder(op, mailbox, path); return; }

        // Phase 1 — read from the source. Nothing has been written anywhere yet, so any failure is safe to retry.
        FetchedMessage? fetched;
        var readStarted = sw.ElapsedMilliseconds;
        try
        {
            fetched = await FetchFromSourceAsync(account, folder, item, ct);
            ctx.SourceBreaker(account.Id).Success();
        }
        catch (Exception ex) when (ex is not OperationCanceledException) { throw new SourceSideException(ex); }
        var readMs = sw.ElapsedMilliseconds - readStarted;

        if (fetched == null)
        {
            // Moved or removed between scan and upload. Ask for a rescan; correlation will find its latest location.
            Db.Exec("UPDATE source_folder SET hint=1 WHERE id=?", folder.Id);
            throw new Deferred("source message is no longer where it was seen; rescanning", TimeSpan.FromSeconds(Math.Max(5, set.SettlementSeconds / 4)));
        }

        using (fetched)
        {
            var mime = fetched.Mime;
            if (!mime.CanSeek)
            {
                var spool = ctx.CreateTempFile();
                await mime.CopyToAsync(spool, ct);
                mime.Dispose();
                mime = spool;
            }
            await using var mimeOwner = mime;
            var size = mime.Length;
            var limit = AppendLimit(caps, mailbox);
            if (size > limit) throw new PermanentItemException($"Message is {size / 1048576.0:F1} MB, larger than the {limit / 1048576.0:F0} MB the destination accepts.");

            string headerFp; string? contentFp = null; string? messageId; DateTimeOffset? headerDate;
            var carriesTnef = false;
            mime.Position = 0;
            try
            {
                var content = Fingerprints.Content(mime);
                headerFp = content.HeaderFingerprint; contentFp = content.Hash;
                carriesTnef = content.Parts.Any(p => p.Kind is "application/ms-tnef" or "application/vnd.ms-tnef");
                mime.Position = 0;
                (_, messageId, headerDate, _) = Fingerprints.HeaderFromStream(mime);
                // Original bytes must be the message that was listed under this identifier. If its headers differ,
                // ask the source what the identifier names now; only upload when that is still the listed message.
                if (fetched.OriginalBytes && !string.IsNullOrEmpty(item.HeaderFp) && item.HeaderFp != headerFp && !await StillTheListedMessageAsync(account, folder, item, ct))
                {
                    Db.Exec("UPDATE source_folder SET hint=1 WHERE id=?", folder.Id);
                    throw new Deferred("the source identifier no longer names the message that was listed; rescanning", TimeSpan.FromSeconds(Math.Max(5, set.SettlementSeconds / 4)));
                }
            }
            catch (Exception ex) when (ex is FormatException or InvalidOperationException or ArgumentException)
            {
                mime.Position = 0;
                (headerFp, messageId, headerDate, _) = Fingerprints.HeaderFromStream(mime);
                Store.RaiseIssue(IssueSeverity.Warning, "fidelity-malformed", "item", "A malformed message was uploaded byte-for-byte; its content could not be parsed for deep verification.", null, item.Id, op.Id);
            }
            mime.Position = 0;
            // Everything noticed about this message is one warning on this message. (There is one open warning per
            // message and cause, so notes raised one by one would replace each other.)
            if (fetched.FidelityNotes.Count > 0)
                Store.RaiseIssue(IssueSeverity.Warning, "fidelity", "item", string.Join(" ", fetched.FidelityNotes), "Compare this message at source and destination if the difference matters.", item.Id, op.Id);
            // How every message of the account is converted is said once for the account, not on each message.
            if (fetched.ConversionNote is { Length: > 0 } conversion && (!_conversionSaid.TryGetValue(account.Id, out var said) || said != conversion))
            {
                _conversionSaid[account.Id] = conversion;
                Store.RaiseIssue(IssueSeverity.Warning, "fidelity-conversion", "src:" + account.Id, $"{account.Name}: {conversion}",
                    "This is how mail is read through Outlook on this computer; nothing needs to be done for the copy to continue. Compare a few messages at source and destination. " +
                    "Where the original bytes matter and the mail is still on its server, migrate that account from the server (IMAP or POP3) instead of through Outlook.");
            }

            var internalDate = item.Received ?? item.HeaderDate ?? headerDate;
            if (internalDate == null)
            {
                internalDate = ctx.Now;
                Store.RaiseIssue(IssueSeverity.Warning, "fidelity-no-date", "item", "A message has neither a received time nor a Date header. Its arrival time in Microsoft 365 is the time of migration.", null, item.Id, op.Id);
            }

            // Phase 2 — destination. One writer per destination folder, so reconciliation windows cannot overlap, and
            // then one of the writes the tenant allows at a time. In that order: a place among the tenant's writes
            // is only ever held by work that is ready to write.
            var waitStarted = sw.ElapsedMilliseconds;
            using var folderLock = await LockAsync(ct, $"dst:{mailbox.Id}|{path}");
            using var tenantSlot = await ctx.EnterTenantWriteAsync(mailbox, ct);
            var writeStarted = sw.ElapsedMilliseconds;
            var waitMs = writeStarted - waitStarted;
            ThrowIfWritesHalted();   // engaged while the message was being read or the lock was waited for; creating the folder is a write too
            var indexed = await index.SyncAsync(conn, mailbox.Id, path, target.Mapping.AutoCreateFolders, ct);
            if (indexed == null) { BlockForMissingFolder(op, mailbox, path); return; }
            if (op.ErrorClass == ErrorClass.FolderMissing) Store.ResolveIssues("target-folder-missing", FolderIssueScope(mailbox, path));   // it waited for this folder, and here it is

            // An engineer who reviewed a possible match and chose 'copy' has decided: upload without matching again.
            var forcedCopy = Db.Scalar<long>("SELECT COUNT(*) FROM conflict WHERE operation_id=? AND kind=? AND resolution='copy'", op.Id, ConflictKind.UncertainMatch) > 0;
            if (target.Mapping.Duplicates != DuplicatePolicy.CopyAll && !forcedCopy)
            {
                var matches = index.Unclaimed(mailbox.Id, path, indexed.RowId, indexed.UidValidity, headerFp, 0);
                if (matches.Count > 0)
                {
                    var hasMessageId = !string.IsNullOrEmpty(messageId);
                    if (target.Mapping.Duplicates == DuplicatePolicy.ReviewUncertain && !hasMessageId)
                    {
                        Store.AddConflict(ConflictKind.UncertainMatch, set.Id, item.Id, null, op.Id,
                            $"A message without a Message-ID in '{folder.Path}' looks like one already in '{path}'. Decide whether to skip it or upload a copy.", new { path, candidateUids = matches });
                        Store.SetOpState(op.Id, OperationState.Blocked, "possible existing match held for review");
                        return;
                    }
                    uint? chosen = null;
                    var level = VerificationLevel.Standard;
                    if (target.Mapping.Duplicates == DuplicatePolicy.Strict || !hasMessageId)
                    {
                        // Strict asks for it. Without a Message-ID it is not optional: date, participants and subject
                        // identify nothing on their own, so only a message with identical decoded content is the same mail.
                        if (contentFp != null)
                            foreach (var uid in matches)
                            {
                                await using var existing = await conn.FetchMimeAsync(path, uid, ct);
                                if (existing == null) continue;
                                if (await ContentHashAsync(existing, ct) == contentFp) { chosen = uid; level = VerificationLevel.Deep; break; }
                            }
                    }
                    else chosen = matches[0];
                    if (chosen != null)
                    {
                        Db.Tx(() =>
                        {
                            var b = Db.Insert("INSERT INTO binding(tracked_item_id,set_id,mapping_id,mailbox_id,path,uidvalidity,uid,ownership,state,verification,header_fp,content_fp,size,created_at,verified_at) VALUES(?,?,?,?,?,?,?,?,?,?,?,?,?,?,?)",
                                item.Id, set.Id, target.Mapping.Id, mailbox.Id, path, (long)indexed.UidValidity, (long)chosen.Value, Ownership.MatchedExisting, BindingState.Active, level, headerFp, contentFp, size, Store.Now, Store.Now);
                            Store.AddEvidence(b, "matched-existing", $"destination already held a matching message at UID {chosen} ({level}); it was not created by MailBridge and will never be moved or changed");
                            Db.Exec("UPDATE tracked_item SET content_fp=?, header_fp=IFNULL(header_fp,?) WHERE id=?", contentFp, headerFp, item.Id);
                            Store.SetOpState(op.Id, OperationState.Verified, "matched an existing destination message; skipped");
                        });
                        Store.Activity(account.Name, folder.Path, "duplicate-skip", "matched", sw.ElapsedMilliseconds, size, item.Subject, $"→ {mailbox.MailboxAddress}/{path}");
                        return;
                    }
                }
            }

            // The journal is written, and the operation becomes in flight, in one transaction with a last look at
            // the ledger: an operation that was cancelled, or a source occurrence that correlation has meanwhile
            // superseded, never reaches the server.
            var journal = new WriteJournal { Path = path, UidValidity = indexed.UidValidity, UidNext = indexed.NextUid, HeaderFp = headerFp, ContentFp = contentFp, Size = size, InternalDate = internalDate.Value };
            long attempt = 0;
            var begun = Db.Tx(() =>
            {
                ThrowIfWritesHalted();   // engaged while the destination was being read
                var current = Store.Item(item.Id);
                if (Store.Operation(op.Id) is not { State: OperationState.Planned or OperationState.Retryable }) return false;
                if (current is not { State: ItemState.Present, Classified: true, Disposition: Disposition.None } || current.FolderId != item.FolderId || current.ItemId != item.ItemId) return false;
                if (Store.BindingForItem(item.Id) != null) return false;
                attempt = Store.BeginAttempt(op.Id, JsonSerializer.Serialize(journal, Store.Json));
                return true;
            });
            if (!begun) throw new Deferred("the source occurrence changed while its upload was being prepared; checking again", TimeSpan.FromSeconds(5));

            ctx.Bandwidth.BytesPerSecond = ctx.Settings.BandwidthBytesPerSecond;
            var flags = item.Flags & (MailFlags.Seen | MailFlags.Flagged | MailFlags.Answered | MailFlags.Draft);
            AppendResult result;
            try { result = await conn.AppendAsync(path, new MeteredStream(mime, ctx.Bandwidth), flags, internalDate.Value, ct); }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                Store.EndAttempt(attempt, "error", ex.GetType().Name);
                throw;
            }

            void RecordUploaded()
            {
                if (carriesTnef && fetched.OriginalBytes)
                    Store.RaiseIssue(IssueSeverity.Warning, "fidelity-tnef", "item",
                        "A message was uploaded unchanged. It contains a winmail.dat attachment (TNEF): Outlook-specific formatting, and anything Outlook packed with it, is inside that attachment and may not be shown by other mail programs.",
                        "Nothing was lost in the upload. Open the message in Outlook if the formatting or the packed attachments are needed.", item.Id, op.Id);
                // Where the time of this upload went, so that a slow copy can be traced to its cause from the activity list.
                var writeMs = sw.ElapsedMilliseconds - writeStarted;
                Store.Activity(account.Name, folder.Path, "upload", "done", sw.ElapsedMilliseconds, size, item.Subject,
                    string.Create(CultureInfo.InvariantCulture, $"→ {mailbox.MailboxAddress}/{path} (reading the source {readMs / 1000.0:0.0} s, waiting for its turn {waitMs / 1000.0:0.0} s, writing to Microsoft 365 {writeMs / 1000.0:0.0} s)"));
            }

            if (result.Uid is { } newUid && result.UidValidity == indexed.UidValidity)
            {
                // Everything the acknowledged upload leaves behind is recorded in one transaction.
                Db.Tx(() =>
                {
                    CommitUpload(op, item, set, target.Mapping.Id, mailbox, journal, indexed.RowId, newUid, Ownership.Created, VerificationLevel.ServerReturnedUid, "created", $"server returned APPENDUID {result.UidValidity} {newUid}");
                    Store.EndAttempt(attempt, "ok", null);
                    // The UID is the one that was next when the folder was read: the index is complete up to it.
                    if (newUid == journal.UidNext) index.Advance(indexed.RowId, newUid);
                    RecordUploaded();
                });
            }
            else
            {
                // No UIDPLUS: the server accepted the message but did not say where. Identify it before claiming it.
                Store.EndAttempt(attempt, "ok-no-uid", null);
                if (await ReconcileUploadAsync(op, item, set, mailbox, conn, journal, appendAcknowledged: true, ct)) RecordUploaded();
            }
        }
    }

    private void CommitUpload(OperationRow op, ItemRow item, ReplicationSet set, string? mappingId, TargetMailbox mailbox, WriteJournal j, long folderRowId, uint uid,
        Ownership ownership, VerificationLevel level, string evidenceKind, string evidence)
    {
        Db.Tx(() =>
        {
            var b = Db.Insert("INSERT INTO binding(tracked_item_id,set_id,mapping_id,mailbox_id,path,uidvalidity,uid,ownership,state,verification,header_fp,content_fp,size,created_at,verified_at) VALUES(?,?,?,?,?,?,?,?,?,?,?,?,?,?,?)",
                item.Id, set.Id, mappingId, mailbox.Id, j.Path, (long)j.UidValidity, (long)uid, ownership, BindingState.Active, level, j.HeaderFp, j.ContentFp, j.Size, Store.Now, Store.Now);
            Store.AddEvidence(b, evidenceKind, evidence);
            Store.ResolveIssues("body-not-downloaded", "item:" + item.Id);
            Db.Exec("UPDATE tracked_item SET content_fp=?, header_fp=IFNULL(header_fp,?), upload_wanted=0 WHERE id=?", j.ContentFp, j.HeaderFp, item.Id);
            if (ownership == Ownership.Created) index.Put(folderRowId, uid, j.HeaderFp, item.MessageId, j.Size, j.InternalDate);
            Db.Exec("UPDATE operation SET binding_id=? WHERE id=?", b, op.Id);
            Store.SetOpState(op.Id, OperationState.Verified, ownership == Ownership.Created ? "uploaded" : "a matching message is in the folder but cannot be proven to be this upload; recorded as not owned");
        });
    }

    // ---- reconciliation of uncertain writes ----------------------------------------------------

    private async Task ReconcileAsync(OperationRow op, TargetMailbox mailbox, IDestinationMailbox conn, CancellationToken ct)
    {
        var j = op.Journal == null ? null : JsonSerializer.Deserialize<WriteJournal>(op.Journal, Store.Json);
        var item = Store.Item(op.ItemId);
        var set = Store.Set(op.SetId);
        if (j == null || item == null || set == null) { Store.SetOpState(op.Id, OperationState.Blocked, "uncertain write without a usable journal; needs review"); return; }
        if (op.Kind == OperationKind.Upload)
        {
            using var l = await LockAsync(ct, $"dst:{mailbox.Id}|{j.Path}");
            await ReconcileUploadAsync(op, item, set, mailbox, conn, j, appendAcknowledged: false, ct);
        }
        else if (op.Kind is OperationKind.Move or OperationKind.SoftDelete)
        {
            using var l = await LockAsync(ct, $"dst:{mailbox.Id}|{j.Path}", $"dst:{mailbox.Id}|{j.FromPath}");
            await ReconcileMoveAsync(op, item, mailbox, conn, j, moveAcknowledged: false, ct);
        }
        // A flag update sets values; sending it twice changes nothing. It goes back to the queue and passes every
        // identity check again before anything is written.
        else Store.SetOpState(op.Id, OperationState.Retryable, "flag update has an unknown outcome; it is checked and sent again", nextAttempt: ctx.Now);
    }

    /// <summary>
    /// Work out what an APPEND did. Ownership is claimed only on proof. After an APPEND the server acknowledged
    /// (without returning a UID), one new unclaimed message with the journalled headers is that proof. After an
    /// APPEND whose outcome is unknown it is not: the same mail may have been delivered to the mailbox by someone
    /// else. Then the candidate must also have exactly the size and internal date that were sent, and the same
    /// decoded content. A candidate that matches on less is recorded as not owned, and is never moved or deleted.
    /// </summary>
    /// <returns>True when the message was found and a destination copy is now recorded for the source occurrence.</returns>
    private async Task<bool> ReconcileUploadAsync(OperationRow op, ItemRow item, ReplicationSet set, TargetMailbox mailbox, IDestinationMailbox conn, WriteJournal j, bool appendAcknowledged, CancellationToken ct)
    {
        // What the write did is read from the folder itself, not concluded from the server's counters.
        var indexed = await index.SyncAsync(conn, mailbox.Id, j.Path, create: false, ct, inspect: true);
        if (indexed == null) { Retry("destination folder does not exist; nothing was written"); return false; }
        var mappingId = Store.Folder(item.FolderId) is { } f ? ctx.Mapping.Resolve(set.Id, EngineContext.ToRef(f))?.Mapping.Id : null;

        if (indexed.UidValidity != j.UidValidity)
        {
            Block("destination identifiers changed during the write", new { j.Path });
            return false;
        }
        var candidates = index.UnclaimedDetails(mailbox.Id, j.Path, indexed.RowId, indexed.UidValidity, j.HeaderFp, j.UidNext);
        var uids = candidates.Select(c => c.Uid).ToList();

        if (appendAcknowledged && candidates.Count == 1)
        {
            CommitUpload(op, item, set, mappingId, mailbox, j, indexed.RowId, uids[0], Ownership.Created, VerificationLevel.Reconciled, "created",
                $"the server accepted the APPEND without returning a UID; exactly one new unclaimed message with matching headers was found at UID {uids[0]} (UIDs ≥ {j.UidNext} inspected)");
            return true;
        }

        var proven = new List<uint>();
        var sameMail = new List<uint>();      // same headers, not provably this write
        var lookalikes = new List<uint>();    // same headers, no Message-ID, different content: a different message
        foreach (var c in candidates)
        {
            var sizeAndDate = c.Size == j.Size && c.InternalDate is { } d && d.ToUnixTimeSeconds() == j.InternalDate.ToUnixTimeSeconds();
            bool? sameContent = null;
            if (j.ContentFp != null)
            {
                await using var stored = await conn.FetchMimeAsync(j.Path, c.Uid, ct);
                sameContent = stored != null && await ContentHashAsync(stored, ct) == j.ContentFp;
            }
            if (sizeAndDate && sameContent != false) proven.Add(c.Uid);
            else if (sameContent == false && string.IsNullOrEmpty(item.MessageId)) lookalikes.Add(c.Uid);
            else sameMail.Add(c.Uid);
        }

        if (proven.Count == 1)
        {
            CommitUpload(op, item, set, mappingId, mailbox, j, indexed.RowId, proven[0], Ownership.Created, VerificationLevel.Reconciled, "created",
                $"outcome of APPEND was not reported; exactly one new unclaimed message with the journalled headers, size, internal date{(j.ContentFp != null ? " and content" : "")} was found at UID {proven[0]} (UIDs ≥ {j.UidNext} inspected)");
            return true;
        }
        if (proven.Count > 1) { Block($"{proven.Count} new messages match what was sent in every respect; cannot tell which one this upload created", new { j.Path, candidateUids = proven }); return false; }
        if (appendAcknowledged && candidates.Count > 1) { Block($"the server accepted the upload, but {candidates.Count} new messages have its headers and none can be told apart as the one it created", new { j.Path, candidateUids = uids }); return false; }

        if (sameMail.Count > 0)
        {
            // The mail is in the folder, but nothing proves that this upload put it there (the same message may have
            // been delivered to the mailbox directly). It counts as a copy that exists, never as one MailBridge owns.
            var uid = sameMail[0];
            CommitUpload(op, item, set, mappingId, mailbox, j, indexed.RowId, uid, Ownership.Unknown, VerificationLevel.None, "unconfirmed",
                $"outcome of APPEND was not reported; a new message with the journalled headers is at UID {uid}, but its size or internal date differ from what was sent, so it cannot be proven to be this upload. Recorded as not owned: it will never be moved or deleted.");
            Store.RaiseIssue(IssueSeverity.Warning, "upload-unconfirmed", "item",
                $"An upload to '{j.Path}' ended without an answer from the server. A message with the same headers is in the folder, but it cannot be proven that MailBridge put it there, so MailBridge treats it as mail it does not own.",
                "Nothing needs doing for the mail itself. MailBridge will not move or delete this copy; if the source message is filed elsewhere later, the copy stays where it is.", item.Id, op.Id);
            return true;
        }

        // No usable header match. Was anything else added that could be our message in altered form?
        var lo = j.InternalDate.AddSeconds(-2).ToUnixTimeMilliseconds();
        var hi = j.InternalDate.AddSeconds(2).ToUnixTimeMilliseconds();
        var slack = j.Size / 10 + 2048;
        var suspicious = Db.Query("""
            SELECT t.uid FROM target_index t WHERE t.folder_id=? AND t.uid>=? AND t.internal_date BETWEEN ? AND ? AND ABS(t.size-?)<=?
              AND NOT EXISTS (SELECT 1 FROM binding b WHERE b.mailbox_id=? AND b.path=? AND b.uidvalidity=? AND b.uid=t.uid AND b.state IN (0,1,2))
            """, r => (uint)r.L(0), indexed.RowId, (long)j.UidNext, lo, hi, j.Size, slack, mailbox.Id, j.Path, (long)indexed.UidValidity);
        suspicious = suspicious.Union(lookalikes).ToList();
        if (appendAcknowledged || suspicious.Count > 0)
            Block(appendAcknowledged
                ? "the server accepted the upload but the message could not be identified in the folder"
                : lookalikes.Count > 0
                    ? "a new message with the same date, participants and subject but different content appeared; it is not the message that was sent"
                    : "a new message of similar size and date appeared but its headers do not match", new { j.Path, suspiciousUids = suspicious });
        else
            Retry("destination inspected: the message is not there, so the upload did not happen");
        return false;

        void Retry(string why) => Store.SetOpState(op.Id, OperationState.Retryable, why, nextAttempt: ctx.Now);
        void Block(string why, object detail)
        {
            Store.AddConflict(ConflictKind.UncertainWrite, set.Id, item.Id, null, op.Id, $"Upload to '{j.Path}' has an uncertain outcome: {why}. It will not be retried automatically, to avoid a duplicate.", detail);
            Store.SetOpState(op.Id, OperationState.Blocked, why);
        }
    }

    /// <summary>
    /// True when the source still reports, for this identifier, the header fingerprint recorded when the item was
    /// listed. Used only after the fetched bytes disagreed with that record: it tells a reused identifier (a
    /// different message) from a harmless difference in how headers were read.
    /// </summary>
    private async Task<bool> StillTheListedMessageAsync(SourceAccount account, FolderRow folder, ItemRow item, CancellationToken ct)
    {
        try
        {
            var now = await ctx.Source(account).FetchMetadataAsync(folder.ProviderId, [item.ItemId], ct);
            return now.Count == 1 && now[0].HeaderFingerprint == item.HeaderFp;
        }
        catch (Exception ex) when (ex is not OperationCanceledException) { throw new SourceSideException(ex); }
    }

    // ---- move / soft delete --------------------------------------------------------------------

    /// <summary>
    /// Proof, read from the mailbox immediately before a write to an existing message, that the binding still
    /// names the message MailBridge created: the folder's identifiers are unchanged and the message at the UID has
    /// the recorded fingerprint. Returns null (after recording what was found) when that cannot be shown.
    /// </summary>
    private async Task<(BindingRow Binding, DestItemMeta Current)?> ProveOwnedAsync(OperationRow op, ItemRow item, ReplicationSet set, BindingRow binding, TargetMailbox mailbox,
        IDestinationMailbox conn, string intent, CancellationToken ct)
    {
        var folder = await index.SyncAsync(conn, mailbox.Id, binding.Path, create: false, ct);
        var fresh = Store.Binding(binding.Id);   // a UIDVALIDITY reset during the sync may have downgraded it
        if (fresh == null || fresh.Ownership != Ownership.Created || fresh.State != BindingState.Active || (folder != null && folder.UidValidity != fresh.UidValidity))
        {
            Cancel(op, "destination identifiers were reset; ownership can no longer be proven");
            return null;
        }
        var current = folder == null ? null : await conn.FetchOneAsync(fresh.Path, fresh.Uid, ct);
        if (current == null || (fresh.HeaderFp != null && current.HeaderFingerprint != fresh.HeaderFp))
        {
            // Someone moved, deleted or replaced it in Microsoft 365. Their change wins; nothing is re-created.
            Db.Tx(() =>
            {
                Db.Exec("UPDATE binding SET ownership=?, state=? WHERE id=?", Ownership.UserModified, BindingState.Missing, fresh.Id);
                Store.AddEvidence(fresh.Id, "destination-changed", $"expected UID {fresh.Uid} in '{fresh.Path}' but it is gone or different");
                Store.AddConflict(ConflictKind.DestinationChanged, set.Id, item.Id, fresh.Id, null,
                    $"The migrated copy in '{fresh.Path}' was moved or removed in Microsoft 365 before MailBridge could {intent}. Nothing was changed.",
                    new { lastKnownDestination = fresh.Path, intent });
                Cancel(op, "destination copy was changed by someone else; left as it is");
            });
            return null;
        }
        return (fresh, current);
    }

    private async Task MoveAsync(OperationRow op, TargetMailbox mailbox, IDestinationMailbox conn, DestinationCapabilities caps, bool softDelete, Stopwatch sw, CancellationToken ct)
    {
        var item = Store.Item(op.ItemId);
        var set = Store.Set(op.SetId);
        var binding = Store.BindingForItem(op.ItemId);
        if (item == null || set == null || binding == null) { Cancel(op, "nothing to move: no destination copy is recorded"); return; }
        if (binding.Ownership != Ownership.Created || binding.State != BindingState.Active) { Cancel(op, $"destination copy is not owned by MailBridge ({binding.Ownership}); left untouched"); return; }
        if (binding.MailboxId != mailbox.Id) { Cancel(op, "destination copy is in another mailbox"); return; }

        string toPath;
        var autoCreate = true;
        if (softDelete)
        {
            if (set.Policy != ReplicationPolicy.FullMirror || !set.Switches.DeletionHandling) { Cancel(op, "deletion handling is not enabled for this replication set"); return; }
            if (item.State != ItemState.Departed) { Cancel(op, "source message is present again; deletion withdrawn"); return; }
            if (item.DepartureCause != DepartureCause.AbsentFromCompleteListing) { Cancel(op, "the source message was not seen to be gone by a complete listing; deletion withdrawn"); return; }
            // Second guard, independent of how the operation came to exist: a deletion is never carried out for a message
            // that was not looked for outside the selection at all. It is withdrawn and assessed again. (Where the look was
            // made but could not read every folder, the batch said so and the engineer approved it knowing that.)
            if (Db.Scalar<long>("SELECT elsewhere FROM tracked_item WHERE id=?", item.Id) == (long)SeenElsewhere.NotLookedFor) { Cancel(op, Store.WithdrawnForReassessment); return; }
            var origin = Store.Folder(item.FolderId);
            var originTarget = origin == null ? null : ctx.Mapping.Resolve(set.Id, EngineContext.ToRef(origin));
            if (originTarget?.Mapping.Paused == true) throw new Deferred("mapping is paused", TimeSpan.FromSeconds(60));
            var trash = await conn.GetDeletedItemsPathAsync(ct);
            if (trash == null) { Store.SetOpState(op.Id, OperationState.Blocked, "Deleted Items folder could not be identified", ErrorClass.TrashMissing); return; }
            toPath = trash;
        }
        else
        {
            if (item.State == ItemState.Departed) { Cancel(op, "source occurrence has left the monitored scope; destination retained"); return; }
            if (item.State != ItemState.Present || !item.Classified)
                throw new Deferred("source occurrence is not at a confirmed location at the moment; waiting", TimeSpan.FromSeconds(Math.Max(5, set.SettlementSeconds / 4)));
            if (set.Policy == ReplicationPolicy.CopyOnly || !set.Switches.ItemMoves) { Cancel(op, "policy no longer mirrors moves"); return; }
            var folder = Store.Folder(item.FolderId);
            var target = folder == null ? null : ctx.Mapping.Resolve(set.Id, EngineContext.ToRef(folder));
            if (target == null) { Cancel(op, "new source location is not mapped; destination retained"); return; }
            if (target.TargetMailboxId != mailbox.Id) { Cancel(op, "new location maps to another mailbox; destination retained"); return; }
            if (target.Mapping.Paused) throw new Deferred("mapping is paused", TimeSpan.FromSeconds(60));
            toPath = target.TargetPath;
            autoCreate = target.Mapping.AutoCreateFolders;
        }
        if (PathUtil.Equal(binding.Path, toPath)) { Store.SetOpState(op.Id, OperationState.Verified, "already in the final folder"); return; }
        if (!caps.Move) throw new MoveNotSupportedException();
        Db.Exec("UPDATE operation SET from_path=?, to_path=? WHERE id=?", binding.Path, toPath, op.Id);

        using var locks = await LockAsync(ct, $"dst:{mailbox.Id}|{binding.Path}", $"dst:{mailbox.Id}|{toPath}");
        using var tenantSlot = await ctx.EnterTenantWriteAsync(mailbox, ct);
        ThrowIfWritesHalted();
        var proof = await ProveOwnedAsync(op, item, set, binding, mailbox, conn, softDelete ? "move it to Deleted Items" : $"follow the source to '{toPath}'", ct);
        if (proof == null) return;
        binding = proof.Value.Binding;
        var current = proof.Value.Current;
        ThrowIfWritesHalted();   // engaged while ownership was being proven; creating the folder the copy moves to is a write too
        var to = await index.SyncAsync(conn, mailbox.Id, toPath, autoCreate, ct);
        if (to == null) { BlockForMissingFolder(op, mailbox, toPath); return; }
        if (op.ErrorClass == ErrorClass.FolderMissing) Store.ResolveIssues("target-folder-missing", FolderIssueScope(mailbox, toPath));

        // Size and internal date as the server reports them now: a move keeps both, so they identify the message
        // in its new folder when the server does not return its new UID.
        var journal = new WriteJournal
        {
            Path = toPath, UidValidity = to.UidValidity, UidNext = to.NextUid, HeaderFp = binding.HeaderFp ?? current.HeaderFingerprint, Size = current.Size,
            InternalDate = current.InternalDate ?? default, FromPath = binding.Path, FromUid = binding.Uid, FromUidValidity = binding.UidValidity,
        };
        long attempt = 0;
        var begun = Db.Tx(() =>
        {
            ThrowIfWritesHalted();
            if (Store.Operation(op.Id) is not { State: OperationState.Planned or OperationState.Retryable }) return false;
            if (Store.Binding(binding.Id) is not { Ownership: Ownership.Created, State: BindingState.Active } b || b.Uid != binding.Uid || !PathUtil.Equal(b.Path, binding.Path)) return false;
            attempt = Store.BeginAttempt(op.Id, JsonSerializer.Serialize(journal, Store.Json));
            return true;
        });
        if (!begun) throw new Deferred("the operation or its destination copy changed while the move was being prepared; checking again", TimeSpan.FromSeconds(5));

        MoveResult result;
        try { result = await conn.MoveAsync(binding.Path, binding.Uid, toPath, ct); }
        catch (Exception ex) when (ex is not OperationCanceledException) { Store.EndAttempt(attempt, "error", ex.GetType().Name); throw; }
        Store.EndAttempt(attempt, "ok", null);

        // Never assume: confirm the new identity and that the old location is empty before recording success.
        await ReconcileMoveAsync(op, item, mailbox, conn, journal, moveAcknowledged: true, ct, result.DestUid is { } u && result.DestUidValidity == to.UidValidity ? u : null);
        var done = Store.Operation(op.Id);
        if (done?.State != OperationState.Verified) return;
        if (op.ErrorClass == ErrorClass.MoveUnsupported) Store.ResolveIssues("move-unsupported", "dst:" + mailbox.Id);   // it waited for MOVE, and the server has it now
        Store.Activity(null, journal.FromPath, softDelete ? "soft-delete" : "move", "done", sw.ElapsedMilliseconds, journal.Size, item.Subject, $"{mailbox.MailboxAddress}: '{journal.FromPath}' → '{toPath}'");
    }

    private async Task ReconcileMoveAsync(OperationRow op, ItemRow item, TargetMailbox mailbox, IDestinationMailbox conn, WriteJournal j, bool moveAcknowledged, CancellationToken ct, uint? reportedUid = null)
    {
        var binding = Store.BindingForItem(item.Id);
        if (binding == null || j.FromPath == null) { Store.SetOpState(op.Id, OperationState.Blocked, "binding disappeared during a move; needs review"); return; }
        var old = await conn.FetchOneAsync(j.FromPath, j.FromUid, ct);
        var oldStillThere = old != null && old.HeaderFingerprint == j.HeaderFp;
        // Where the message arrived is read from the folder itself, not concluded from the server's counters.
        var to = await index.SyncAsync(conn, mailbox.Id, j.Path, create: false, ct, inspect: true);
        var from = await index.SyncAsync(conn, mailbox.Id, j.FromPath, create: false, ct);
        var candidates = to == null || to.UidValidity != j.UidValidity ? [] : index.UnclaimedDetails(mailbox.Id, j.Path, to.RowId, to.UidValidity, j.HeaderFp, j.UidNext);
        var matches = candidates.Select(c => c.Uid).ToList();
        // The UID the server returned is proof. Without it, a move keeps size and internal date, so only a message
        // that has both, as they were read before the move, can be the one that was moved.
        var exact = candidates.Where(c => c.Size == j.Size && (j.InternalDate == default || (c.InternalDate is { } d && d.ToUnixTimeSeconds() == j.InternalDate.ToUnixTimeSeconds()))).Select(c => c.Uid).ToList();
        uint? newUid = reportedUid != null && matches.Contains(reportedUid.Value) ? reportedUid : exact.Count == 1 ? exact[0] : null;

        if (!oldStillThere && newUid != null)
        {
            var softDelete = op.Kind == OperationKind.SoftDelete;
            Db.Tx(() =>
            {
                Db.Exec("UPDATE binding SET path=?, uidvalidity=?, uid=?, state=?, verification=?, verified_at=? WHERE id=?",
                    j.Path, (long)j.UidValidity, (long)newUid.Value, softDelete ? BindingState.SoftDeleted : BindingState.Active,
                    reportedUid != null ? VerificationLevel.ServerReturnedUid : VerificationLevel.Reconciled, Store.Now, binding.Id);
                Store.AddEvidence(binding.Id, softDelete ? "soft-deleted" : "moved",
                    $"'{j.FromPath}' UID {j.FromUid} → '{j.Path}' UID {newUid} ({(reportedUid != null ? "COPYUID returned" : "identified by inspection")}); old location verified empty");
                if (from != null) index.Remove(from.RowId, j.FromUid);
                Store.SetOpState(op.Id, OperationState.Verified, softDelete ? "moved to Deleted Items" : "moved");
            });
            return;
        }
        if (oldStillThere && matches.Count == 0 && !moveAcknowledged)
        {
            Store.SetOpState(op.Id, OperationState.Retryable, "destination inspected: the message is still in its old folder, so the move did not happen", nextAttempt: ctx.Now);
            return;
        }
        Store.AddConflict(ConflictKind.UncertainWrite, item.SetId, item.Id, binding.Id, op.Id,
            $"Move from '{j.FromPath}' to '{j.Path}' has an uncertain outcome (old copy {(oldStillThere ? "still present" : "gone")}, {matches.Count} candidate(s) in the new folder). Frozen for review; nothing will be retried or deleted automatically.",
            new { j.FromPath, j.FromUid, toPath = j.Path, oldStillThere, candidateUids = matches });
        Store.SetOpState(op.Id, OperationState.Blocked, "move outcome uncertain; frozen for review");
    }

    // ---- flags -----------------------------------------------------------------------------------

    /// <summary>The flags a replication set copies to owned destination copies when they change at the source: none unless its switches say so.</summary>
    public static MailFlags MirroredFlags(ReplicationSet set) => (set.Switches.ReadState ? MailFlags.Seen : 0) | (set.Switches.Flags ? MailFlags.Flagged : 0);

    /// <summary>
    /// Copy read and flagged state to the destination copy. It is a write to an existing message, so it passes
    /// the same checks as a move: owned, identifiers unchanged, fingerprint re-read under the folder lock,
    /// journalled first. Categories are never written: IMAP has no representation for them.
    /// </summary>
    private async Task SyncFlagsAsync(OperationRow op, TargetMailbox mailbox, IDestinationMailbox conn, CancellationToken ct)
    {
        var item = Store.Item(op.ItemId);
        var set = Store.Set(op.SetId);
        var binding = Store.BindingForItem(op.ItemId);
        if (item == null || set == null || binding is not { Ownership: Ownership.Created, State: BindingState.Active }) { Cancel(op, "no owned destination copy"); return; }
        if (binding.MailboxId != mailbox.Id) { Cancel(op, "destination copy is in another mailbox"); return; }
        var mask = MirroredFlags(set);
        if (mask == 0) { Cancel(op, "metadata synchronisation is switched off"); return; }
        // A paused mapping writes nothing, flag updates included; the update waits like an upload or a move would.
        var origin = Store.Folder(item.FolderId);
        var originTarget = origin == null ? null : ctx.Mapping.Resolve(set.Id, EngineContext.ToRef(origin));
        if (originTarget?.Mapping.Paused == true) throw new Deferred("mapping is paused", TimeSpan.FromSeconds(60));

        using var folderLock = await LockAsync(ct, $"dst:{mailbox.Id}|{binding.Path}");
        using var tenantSlot = await ctx.EnterTenantWriteAsync(mailbox, ct);
        ThrowIfWritesHalted();
        var proof = await ProveOwnedAsync(op, item, set, binding, mailbox, conn, "update its read or flagged state", ct);
        if (proof == null) return;
        binding = proof.Value.Binding;
        var wanted = item.Flags & mask;
        if ((proof.Value.Current.Flags & mask) == wanted) { Store.SetOpState(op.Id, OperationState.Verified, "flags already as at the source"); return; }

        var journal = new WriteJournal
        {
            Path = binding.Path, UidValidity = binding.UidValidity, HeaderFp = binding.HeaderFp ?? proof.Value.Current.HeaderFingerprint, Size = proof.Value.Current.Size,
            FromPath = binding.Path, FromUid = binding.Uid, FromUidValidity = binding.UidValidity, Flags = wanted, FlagMask = mask,
        };
        long attempt = 0;
        var begun = Db.Tx(() =>
        {
            ThrowIfWritesHalted();   // engaged while ownership was being proven
            if (Store.Operation(op.Id) is not { State: OperationState.Planned or OperationState.Retryable }) return false;
            attempt = Store.BeginAttempt(op.Id, JsonSerializer.Serialize(journal, Store.Json));
            return true;
        });
        if (!begun) return;
        try { await conn.SetFlagsAsync(binding.Path, binding.Uid, item.Flags, mask, ct); }
        catch (Exception ex) when (ex is not OperationCanceledException) { Store.EndAttempt(attempt, "error", ex.GetType().Name); throw; }
        Store.EndAttempt(attempt, "ok", null);
        Store.SetOpState(op.Id, OperationState.Verified, "flags updated");
    }

    // ---- content fingerprints requested by the correlator ---------------------------------------------

    /// <summary>Fetch and fingerprint candidates whose identifiers are too weak to decide a move on.</summary>
    public async Task<int> FulfilContentRequestsAsync(CancellationToken ct)
    {
        var done = 0;
        foreach (var id in ctx.ContentRequests.Keys.ToList())
        {
            ctx.ContentRequests.TryRemove(id, out _);
            var item = Store.Item(id);
            if (item == null || item.ContentFp != null || item.State != ItemState.Present) continue;
            var folder = Store.Folder(item.FolderId);
            var account = folder == null ? null : Store.SourceAccount(folder.AccountId);
            if (folder == null || account == null || ctx.SourceBreaker(account.Id).Blocks(ctx.Now)) continue;
            try
            {
                using var fetched = await FetchFromSourceAsync(account, folder, item, ct);
                if (fetched == null) { Db.Exec("UPDATE source_folder SET hint=1 WHERE id=?", folder.Id); continue; }
                var fp = await ContentHashAsync(fetched.Mime, ct);
                Db.Exec("UPDATE tracked_item SET content_fp=? WHERE id=?", fp, id);
                done++;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                var cls = ErrorClass.Classify(ex);
                if (ErrorClass.IsAccountFault(cls)) ctx.SourceBreaker(account.Id).Fail(cls, ex.Message, ctx.Now, ctx.Settings);
            }
        }
        return done;
    }
}
