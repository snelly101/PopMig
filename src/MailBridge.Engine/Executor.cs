using System.Collections.Concurrent;
using System.Diagnostics;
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
}

/// <summary>
/// Executes ledger operations against destination mailboxes. Every write is journalled first; an outcome
/// that is not positively known is reconciled by inspecting the destination before anything is retried.
/// </summary>
public sealed class Executor(EngineContext ctx, TargetIndex index)
{
    private readonly ConcurrentDictionary<long, byte> _claimed = new();
    private readonly ConcurrentDictionary<string, ConcurrentBag<(IDestinationMailbox Conn, DestinationCapabilities Caps)>> _pool = new();
    private readonly ConcurrentDictionary<string, int> _liveStreak = new();
    private readonly Random _jitter = new();

    private Store Store => ctx.Store;
    private Database Db => ctx.Store.Db;

    /// <summary>Host hook: false while backfill must wait (outside working window, on battery, metered connection).</summary>
    public Func<bool> HistoricalAllowed { get; set; } = () => true;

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

    private OperationRow? Pick(string mailboxId)
    {
        var s = ctx.Settings;
        var now = ctx.Now;
        var paused = Store.Sets().Where(x => x.Paused || !x.Enabled).Select(x => x.Id).ToHashSet();
        OperationRow? Take(string where, string order)
        {
            var rows = Db.Query($"SELECT {Store.OpCols} FROM operation WHERE mailbox_id=? AND next_attempt<=? AND {where} ORDER BY {order} LIMIT 40", Store.MapOp, mailboxId, now);
            foreach (var r in rows)
                if (!paused.Contains(r.SetId) && _claimed.TryAdd(r.Id, 0)) return r;
            return null;
        }

        // 1. Uncertain writes are reconciled before anything else touches the mailbox.
        var op = Take("state=2", "id");
        if (op != null) return op;

        var historicalOk = HistoricalAllowed();
        var streak = _liveStreak.GetOrAdd(mailboxId, 0);
        const string ready = "state IN (0,4)";
        // 2. Recent mail and moves first, but after a burst one historical operation always gets its turn.
        if (historicalOk && streak >= s.LiveBurst)
        {
            op = Take($"{ready} AND lane=2", "priority, id");
            if (op != null) { _liveStreak[mailboxId] = 0; return op; }
        }
        op = Take($"{ready} AND lane IN (0,1,3)", "lane, priority, id");
        if (op != null) { _liveStreak[mailboxId] = streak + 1; return op; }
        if (historicalOk)
        {
            op = Take($"{ready} AND lane=2", "priority, id");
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
            else switch (op.Kind)
            {
                case OperationKind.Upload: await UploadAsync(op, mailbox, conn, caps, sw, ct); break;
                case OperationKind.Move: await MoveAsync(op, mailbox, conn, caps, softDelete: false, sw, ct); break;
                case OperationKind.SoftDelete: await MoveAsync(op, mailbox, conn, caps, softDelete: true, sw, ct); break;
                case OperationKind.SyncFlags: await SyncFlagsAsync(op, conn, ct); break;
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
            Store.SetOpState(op.Id, op.State == OperationState.Uncertain ? OperationState.Uncertain : OperationState.Retryable, d.Message, nextAttempt: ctx.Now + d.Delay);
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
        // A full local disk is this computer's problem, not the account's: it must not open the account's breaker.
        if (cls != ErrorClass.Disk) breaker.Fail(cls, ex.Message, ctx.Now, s, (ex as ThrottledException)?.RetryAfter);
        ctx.Log.Write("warn", $"operation {op.Id} ({op.Kind}) failed [{cls}] on {scope}: {ex.GetType().Name}");

        // A write that had begun and did not end with a definite server refusal has an unknown outcome.
        var definite = cls is ErrorClass.Quota or ErrorClass.Item or ErrorClass.Throttled or ErrorClass.MoveUnsupported or ErrorClass.Auth;
        if (current.State == OperationState.InFlight && !definite && !sourceSide)
        {
            Store.SetOpState(op.Id, OperationState.Uncertain, "the write may or may not have completed; the destination will be inspected before any retry", cls, ex.Message, ctx.Now.AddSeconds(5));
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
                Store.RaiseIssue(IssueSeverity.Error, "move-unsupported", scope, "The destination server does not offer UID MOVE. MailBridge never falls back to copy-and-delete.", "Moves stay queued for review. The migrated copy remains in its previous folder.");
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

    // ---- upload ------------------------------------------------------------------------------

    private async Task UploadAsync(OperationRow op, TargetMailbox mailbox, IDestinationMailbox conn, DestinationCapabilities caps, Stopwatch sw, CancellationToken ct)
    {
        // Re-read everything immediately before writing: the plan may be stale.
        var item = Store.Item(op.ItemId);
        var set = Store.Set(op.SetId);
        if (item == null || set == null) { Cancel(op, "lineage or replication set no longer exists"); return; }
        if (item.State != ItemState.Present || !item.Classified) { Cancel(op, "source occurrence is no longer at a known location"); return; }
        if (item.Disposition != Disposition.None) { Cancel(op, $"not in scope ({item.Disposition})"); return; }
        var folder = Store.Folder(item.FolderId);
        var target = folder == null ? null : ctx.Mapping.Resolve(set.Id, EngineContext.ToRef(folder));
        if (folder == null || target == null) { Cancel(op, "source folder is no longer mapped (mapping changed)"); return; }
        if (target.TargetMailboxId != mailbox.Id)
        {
            Db.Tx(() => { Cancel(op, "mapping now points at a different mailbox; re-planned"); Store.Enqueue(OperationKind.Upload, item, target.TargetMailboxId, op.Lane, set.Revision, null, target.TargetPath, "re-planned after mapping change"); });
            return;
        }
        if (target.Mapping.Paused) throw new Deferred("mapping is paused", TimeSpan.FromSeconds(60));
        if (Store.BindingForItem(item.Id) != null) { Store.SetOpState(op.Id, OperationState.Verified, "already has a destination copy"); return; }
        var account = Store.SourceAccount(folder.AccountId);
        if (account == null) { Cancel(op, "source account was removed"); return; }
        if (ctx.SourceBreaker(account.Id).Blocks(ctx.Now)) throw new Deferred("source account unavailable", TimeSpan.FromSeconds(30));
        if (ctx.FreeDiskBytes() < ctx.Settings.MinFreeDiskBytes) throw new IOException("No space left on device for temporary message files.");
        var path = target.TargetPath;
        Db.Exec("UPDATE operation SET to_path=?, revision=? WHERE id=?", path, set.Revision, op.Id);

        // Phase 1 — read from the source. Nothing has been written anywhere yet, so any failure is safe to retry.
        FetchedMessage? fetched;
        var gate = ctx.LockFor("srcfetch:" + account.Id);
        try
        {
            await gate.WaitAsync(ct);
            try
            {
                var source = ctx.Source(account);
                fetched = source is IEpochAwareSource epochAware
                    ? await epochAware.FetchMimeAsync(folder.ProviderId, item.ItemId, folder.Epoch, ct)
                    : await source.FetchMimeAsync(folder.ProviderId, item.ItemId, ct);
            }
            finally { gate.Release(); }
            ctx.SourceBreaker(account.Id).Success();
        }
        catch (Exception ex) when (ex is not OperationCanceledException) { throw new SourceSideException(ex); }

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
            var limit = caps.AppendLimitBytes ?? (long.TryParse(mailbox.Setting("maxMessageBytes"), out var configured) ? configured : 150L * 1024 * 1024);
            if (size > limit) throw new PermanentItemException($"Message is {size / 1048576.0:F1} MB, larger than the {limit / 1048576.0:F0} MB the destination accepts.");

            string headerFp; string? contentFp = null; string? messageId; DateTimeOffset? headerDate;
            mime.Position = 0;
            try
            {
                var content = Fingerprints.Content(mime);
                headerFp = content.HeaderFingerprint; contentFp = content.Hash;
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
            foreach (var note in fetched.FidelityNotes)
                Store.RaiseIssue(IssueSeverity.Warning, "fidelity", "item", note, "Compare this message at source and destination if the difference matters.", item.Id, op.Id);

            var internalDate = item.Received ?? item.HeaderDate ?? headerDate;
            if (internalDate == null)
            {
                internalDate = ctx.Now;
                Store.RaiseIssue(IssueSeverity.Warning, "fidelity-no-date", "item", "A message has neither a received time nor a Date header. Its arrival time in Microsoft 365 is the time of migration.", null, item.Id, op.Id);
            }

            // Phase 2 — destination. One writer per destination folder so reconciliation windows cannot overlap.
            using var folderLock = await LockAsync(ct, $"dst:{mailbox.Id}|{path}");
            var indexed = await index.SyncAsync(conn, mailbox.Id, path, target.Mapping.AutoCreateFolders, ct);
            if (indexed == null)
            {
                Store.RaiseIssue(IssueSeverity.Error, "target-folder-missing", $"dst:{mailbox.Id}:{path}", $"Destination folder '{path}' does not exist and automatic creation is switched off for this mapping.", "Create the folder in Microsoft 365 or enable automatic creation.");
                Store.SetOpState(op.Id, OperationState.Blocked, "destination folder missing");
                return;
            }

            // An engineer who reviewed a possible match and chose 'copy' has decided: upload without matching again.
            var forcedCopy = Db.Scalar<long>("SELECT COUNT(*) FROM conflict WHERE operation_id=? AND kind=? AND resolution='copy'", op.Id, ConflictKind.UncertainMatch) > 0;
            if (target.Mapping.Duplicates != DuplicatePolicy.CopyAll && !forcedCopy)
            {
                var matches = index.Unclaimed(mailbox.Id, path, indexed.RowId, indexed.UidValidity, headerFp, 0);
                if (matches.Count > 0)
                {
                    uint? chosen = matches[0];
                    var level = VerificationLevel.Standard;
                    if (target.Mapping.Duplicates == DuplicatePolicy.Strict)
                    {
                        chosen = null;
                        foreach (var uid in matches)
                        {
                            await using var existing = await conn.FetchMimeAsync(path, uid, ct);
                            if (existing == null) continue;
                            if (Fingerprints.Content(existing).Hash == contentFp) { chosen = uid; level = VerificationLevel.Deep; break; }
                        }
                    }
                    else if (target.Mapping.Duplicates == DuplicatePolicy.ReviewUncertain && string.IsNullOrEmpty(messageId))
                    {
                        Store.AddConflict(ConflictKind.UncertainMatch, set.Id, item.Id, null, op.Id,
                            $"A message without a Message-ID in '{folder.Path}' looks like one already in '{path}'. Decide whether to skip it or upload a copy.", new { path, candidateUids = matches });
                        Store.SetOpState(op.Id, OperationState.Blocked, "possible existing match held for review");
                        return;
                    }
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

            var journal = new WriteJournal { Path = path, UidValidity = indexed.UidValidity, UidNext = indexed.NextUid, HeaderFp = headerFp, ContentFp = contentFp, Size = size, InternalDate = internalDate.Value };
            var attempt = Store.BeginAttempt(op.Id, JsonSerializer.Serialize(journal, Store.Json));
            ctx.Bandwidth.BytesPerSecond = ctx.Settings.BandwidthBytesPerSecond;
            var flags = item.Flags & (MailFlags.Seen | MailFlags.Flagged | MailFlags.Answered | MailFlags.Draft);
            AppendResult result;
            try { result = await conn.AppendAsync(path, new MeteredStream(mime, ctx.Bandwidth), flags, internalDate.Value, ct); }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                Store.EndAttempt(attempt, "error", ex.GetType().Name);
                throw;
            }

            if (result.Uid is { } newUid && result.UidValidity == indexed.UidValidity)
            {
                CommitUpload(op, item, set, target.Mapping.Id, mailbox, journal, indexed.RowId, newUid, VerificationLevel.ServerReturnedUid, $"server returned APPENDUID {result.UidValidity} {newUid}");
                Store.EndAttempt(attempt, "ok", null);
            }
            else
            {
                // No UIDPLUS: the server accepted the message but did not say where. Identify it before claiming it.
                Store.EndAttempt(attempt, "ok-no-uid", null);
                await ReconcileUploadAsync(op, item, set, mailbox, conn, journal, appendAcknowledged: true, ct);
            }
            Store.Activity(account.Name, folder.Path, "upload", "done", sw.ElapsedMilliseconds, size, item.Subject, $"→ {mailbox.MailboxAddress}/{path}");
        }
    }

    private void CommitUpload(OperationRow op, ItemRow item, ReplicationSet set, string? mappingId, TargetMailbox mailbox, WriteJournal j, long folderRowId, uint uid, VerificationLevel level, string evidence)
    {
        Db.Tx(() =>
        {
            var b = Db.Insert("INSERT INTO binding(tracked_item_id,set_id,mapping_id,mailbox_id,path,uidvalidity,uid,ownership,state,verification,header_fp,content_fp,size,created_at,verified_at) VALUES(?,?,?,?,?,?,?,?,?,?,?,?,?,?,?)",
                item.Id, set.Id, mappingId, mailbox.Id, j.Path, (long)j.UidValidity, (long)uid, Ownership.Created, BindingState.Active, level, j.HeaderFp, j.ContentFp, j.Size, Store.Now, Store.Now);
            Store.AddEvidence(b, "created", evidence);
            Store.ResolveIssues("body-not-downloaded", "item:" + item.Id);
            Db.Exec("UPDATE tracked_item SET content_fp=?, header_fp=IFNULL(header_fp,?) WHERE id=?", j.ContentFp, j.HeaderFp, item.Id);
            index.Put(folderRowId, uid, j.HeaderFp, item.MessageId, j.Size, j.InternalDate);
            Db.Exec("UPDATE operation SET binding_id=? WHERE id=?", b, op.Id);
            Store.SetOpState(op.Id, OperationState.Verified, "uploaded");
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
        else Store.SetOpState(op.Id, OperationState.Retryable, "flag update is idempotent; retrying", nextAttempt: ctx.Now);
    }

    private async Task ReconcileUploadAsync(OperationRow op, ItemRow item, ReplicationSet set, TargetMailbox mailbox, IDestinationMailbox conn, WriteJournal j, bool appendAcknowledged, CancellationToken ct)
    {
        var indexed = await index.SyncAsync(conn, mailbox.Id, j.Path, create: false, ct);
        if (indexed == null) { Retry("destination folder does not exist; nothing was written"); return; }
        var mappingId = Store.Folder(item.FolderId) is { } f ? ctx.Mapping.Resolve(set.Id, EngineContext.ToRef(f))?.Mapping.Id : null;

        if (indexed.UidValidity != j.UidValidity)
        {
            Block("destination identifiers changed during the write", new { j.Path });
            return;
        }
        var matches = index.Unclaimed(mailbox.Id, j.Path, indexed.RowId, indexed.UidValidity, j.HeaderFp, j.UidNext);
        if (matches.Count == 1)
        {
            CommitUpload(op, item, set, mappingId, mailbox, j, indexed.RowId, matches[0], VerificationLevel.Reconciled,
                $"outcome of APPEND was not reported; exactly one new unclaimed message with matching headers was found at UID {matches[0]} (UIDs ≥ {j.UidNext} inspected)");
            return;
        }
        if (matches.Count > 1) { Block($"{matches.Count} new matching messages appeared; cannot tell which one this upload created", new { j.Path, candidateUids = matches }); return; }

        // No header match. Was anything else added that could be our message in altered form?
        var lo = j.InternalDate.AddSeconds(-2).ToUnixTimeMilliseconds();
        var hi = j.InternalDate.AddSeconds(2).ToUnixTimeMilliseconds();
        var slack = j.Size / 10 + 2048;
        var suspicious = Db.Query("""
            SELECT t.uid FROM target_index t WHERE t.folder_id=? AND t.uid>=? AND t.internal_date BETWEEN ? AND ? AND ABS(t.size-?)<=?
              AND NOT EXISTS (SELECT 1 FROM binding b WHERE b.mailbox_id=? AND b.path=? AND b.uidvalidity=? AND b.uid=t.uid AND b.state IN (0,1,2))
            """, r => (uint)r.L(0), indexed.RowId, (long)j.UidNext, lo, hi, j.Size, slack, mailbox.Id, j.Path, (long)indexed.UidValidity);
        if (appendAcknowledged || suspicious.Count > 0)
            Block(appendAcknowledged
                ? "the server accepted the upload but the message could not be identified in the folder"
                : "a new message of similar size and date appeared but its headers do not match", new { j.Path, suspiciousUids = suspicious });
        else
            Retry("destination inspected: the message is not there, so the upload did not happen");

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

    private async Task MoveAsync(OperationRow op, TargetMailbox mailbox, IDestinationMailbox conn, DestinationCapabilities caps, bool softDelete, Stopwatch sw, CancellationToken ct)
    {
        var item = Store.Item(op.ItemId);
        var set = Store.Set(op.SetId);
        var binding = Store.BindingForItem(op.ItemId);
        if (item == null || set == null || binding == null) { Cancel(op, "nothing to move: no destination copy is recorded"); return; }
        if (ctx.Settings.SafetyStop) throw new Deferred("safety stop is engaged; no moves or deletions are performed", TimeSpan.FromSeconds(60));
        if (binding.Ownership != Ownership.Created || binding.State != BindingState.Active) { Cancel(op, $"destination copy is not owned by MailBridge ({binding.Ownership}); left untouched"); return; }
        if (binding.MailboxId != mailbox.Id) { Cancel(op, "destination copy is in another mailbox"); return; }

        string toPath;
        var autoCreate = true;
        if (softDelete)
        {
            if (set.Policy != ReplicationPolicy.FullMirror || !set.Switches.DeletionHandling) { Cancel(op, "deletion handling is not enabled for this replication set"); return; }
            if (item.State != ItemState.Departed) { Cancel(op, "source message is present again; deletion withdrawn"); return; }
            var origin = Store.Folder(item.FolderId);
            var originTarget = origin == null ? null : ctx.Mapping.Resolve(set.Id, EngineContext.ToRef(origin));
            if (originTarget?.Mapping.Paused == true) throw new Deferred("mapping is paused", TimeSpan.FromSeconds(60));
            var trash = await conn.GetDeletedItemsPathAsync(ct);
            if (trash == null) { Store.SetOpState(op.Id, OperationState.Blocked, "Deleted Items folder could not be identified"); return; }
            toPath = trash;
        }
        else
        {
            if (item.State != ItemState.Present || !item.Classified) { Cancel(op, "source occurrence is no longer at a known location; destination retained"); return; }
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
        var from = await index.SyncAsync(conn, mailbox.Id, binding.Path, create: false, ct);
        binding = Store.Binding(binding.Id)!;   // a UIDVALIDITY reset during sync may have downgraded it
        if (binding.Ownership != Ownership.Created || binding.State != BindingState.Active) { Cancel(op, "destination identifiers were reset; ownership can no longer be proven"); return; }
        var current = from == null ? null : await conn.FetchOneAsync(binding.Path, binding.Uid, ct);
        if (current == null || (binding.HeaderFp != null && current.HeaderFingerprint != binding.HeaderFp))
        {
            // Someone moved, deleted or replaced it in Microsoft 365. Their change wins; nothing is re-created.
            Db.Tx(() =>
            {
                Db.Exec("UPDATE binding SET ownership=?, state=? WHERE id=?", Ownership.UserModified, BindingState.Missing, binding.Id);
                Store.AddEvidence(binding.Id, "destination-changed", $"expected UID {binding.Uid} in '{binding.Path}' but it is gone or different");
                Store.AddConflict(ConflictKind.DestinationChanged, set.Id, item.Id, binding.Id, null,
                    $"The migrated copy in '{binding.Path}' was moved or removed in Microsoft 365 before MailBridge could follow the source to '{toPath}'. Nothing was changed.",
                    new { lastKnownDestination = binding.Path, expectedDestination = toPath });
                Cancel(op, "destination copy was changed by someone else; left as it is");
            });
            return;
        }
        var to = await index.SyncAsync(conn, mailbox.Id, toPath, autoCreate, ct);
        if (to == null) { Store.SetOpState(op.Id, OperationState.Blocked, "destination folder missing and automatic creation is off"); return; }

        var journal = new WriteJournal
        {
            Path = toPath, UidValidity = to.UidValidity, UidNext = to.NextUid, HeaderFp = binding.HeaderFp ?? current.HeaderFingerprint, Size = binding.Size ?? current.Size,
            FromPath = binding.Path, FromUid = binding.Uid, FromUidValidity = binding.UidValidity,
        };
        var attempt = Store.BeginAttempt(op.Id, JsonSerializer.Serialize(journal, Store.Json));
        MoveResult result;
        try { result = await conn.MoveAsync(binding.Path, binding.Uid, toPath, ct); }
        catch (Exception ex) when (ex is not OperationCanceledException) { Store.EndAttempt(attempt, "error", ex.GetType().Name); throw; }
        Store.EndAttempt(attempt, "ok", null);

        // Never assume: confirm the new identity and that the old location is empty before recording success.
        await ReconcileMoveAsync(op, item, mailbox, conn, journal, moveAcknowledged: true, ct, result.DestUid is { } u && result.DestUidValidity == to.UidValidity ? u : null);
        var done = Store.Operation(op.Id);
        if (done?.State == OperationState.Verified)
            Store.Activity(null, journal.FromPath, softDelete ? "soft-delete" : "move", "done", sw.ElapsedMilliseconds, journal.Size, item.Subject, $"{mailbox.MailboxAddress}: '{journal.FromPath}' → '{toPath}'");
    }

    private async Task ReconcileMoveAsync(OperationRow op, ItemRow item, TargetMailbox mailbox, IDestinationMailbox conn, WriteJournal j, bool moveAcknowledged, CancellationToken ct, uint? reportedUid = null)
    {
        var binding = Store.BindingForItem(item.Id);
        if (binding == null || j.FromPath == null) { Store.SetOpState(op.Id, OperationState.Blocked, "binding disappeared during a move; needs review"); return; }
        var old = await conn.FetchOneAsync(j.FromPath, j.FromUid, ct);
        var oldStillThere = old != null && old.HeaderFingerprint == j.HeaderFp;
        var to = await index.SyncAsync(conn, mailbox.Id, j.Path, create: false, ct);
        var from = await index.SyncAsync(conn, mailbox.Id, j.FromPath, create: false, ct);
        var matches = to == null || to.UidValidity != j.UidValidity ? [] : index.Unclaimed(mailbox.Id, j.Path, to.RowId, to.UidValidity, j.HeaderFp, j.UidNext);
        uint? newUid = reportedUid != null && matches.Contains(reportedUid.Value) ? reportedUid : matches.Count == 1 ? matches[0] : null;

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

    private async Task SyncFlagsAsync(OperationRow op, IDestinationMailbox conn, CancellationToken ct)
    {
        var item = Store.Item(op.ItemId);
        var set = Store.Set(op.SetId);
        var binding = Store.BindingForItem(op.ItemId);
        if (item == null || set == null || binding is not { Ownership: Ownership.Created, State: BindingState.Active }) { Cancel(op, "no owned destination copy"); return; }
        var mask = (set.Switches.ReadState ? MailFlags.Seen : 0) | (set.Switches.Flags ? MailFlags.Flagged : 0);
        if (mask == 0) { Cancel(op, "metadata synchronisation is switched off"); return; }
        await conn.SetFlagsAsync(binding.Path, binding.Uid, item.Flags, mask, ct);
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
                using var fetched = await ctx.Source(account).FetchMimeAsync(folder.ProviderId, item.ItemId, ct);
                if (fetched == null) { Db.Exec("UPDATE source_folder SET hint=1 WHERE id=?", folder.Id); continue; }
                Stream s = fetched.Mime;
                await using var spool = s.CanSeek ? null : ctx.CreateTempFile();
                if (spool != null) { await s.CopyToAsync(spool, ct); s = spool; }
                var fp = Fingerprints.Content(s).Hash;
                Db.Exec("UPDATE tracked_item SET content_fp=? WHERE id=?", fp, id);
                done++;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                ctx.SourceBreaker(account.Id).Fail(ErrorClass.Classify(ex), ex.Message, ctx.Now, ctx.Settings);
            }
        }
        return done;
    }
}
