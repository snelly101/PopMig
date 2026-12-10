using System.Text.Json;
using MailBridge.Core;
using MailBridge.Core.Mappings;
using MailBridge.Storage;

namespace MailBridge.Engine;

public enum VerifyLevel { Quick, Standard, Deep }

/// <summary>Per source-folder evidence. Counts are occurrences, never bare message totals of a mailbox.</summary>
public sealed record FolderVerification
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
    public DateTimeOffset? LastCompleteScan { get; init; }
    public bool ScanCurrent { get; init; }
    /// <summary>Source occurrences currently present in the folder.</summary>
    public int SourcePresent { get; set; }
    /// <summary>Created by MailBridge and confirmed at the recorded destination identity.</summary>
    public int Migrated { get; set; }
    /// <summary>Already existed at the destination; matched, not created.</summary>
    public int MatchedExisting { get; set; }
    /// <summary>In scope, no destination copy, and no operation in progress.</summary>
    public int Missing { get; set; }
    public int Pending { get; set; }
    public int Failed { get; set; }
    /// <summary>Intentionally not migrated (baseline, outside date range, after snapshot, declined by an engineer).</summary>
    public int Excluded { get; set; }
    /// <summary>Has a destination copy that could not be checked in this run.</summary>
    public int Unverified { get; set; }
    /// <summary>Destination copy exists but in a different folder than the mapping now resolves to. A discrepancy: the result is not clean while there is one.</summary>
    public int StaleLocation { get; set; }
    /// <summary>Destination copy was moved, removed or replaced by someone else.</summary>
    public int DestinationChanged { get; set; }
    /// <summary>Owned destination copies whose source occurrence has left the scope (retained on purpose).</summary>
    public int ExtraOwned { get; set; }
    public int AwaitingDecision { get; set; }
    public int DeepChecked { get; set; }
    public int DeepMismatch { get; set; }
    public long Bytes { get; set; }
    public List<string> Discrepancies { get; init; } = [];
    public bool Clean => Missing == 0 && Pending == 0 && Failed == 0 && Unverified == 0 && StaleLocation == 0 && DestinationChanged == 0 && AwaitingDecision == 0 && DeepMismatch == 0 && ScanCurrent;
}

public sealed record VerificationReport(long RunId, VerifyLevel Level, DateTimeOffset Started, DateTimeOffset Finished, List<FolderVerification> Folders)
{
    public bool Clean => Folders.All(f => f.Clean);
}

/// <summary>
/// Verification compares tracked source occurrences with destination identities, per folder.
/// It never repairs anything by itself and never counts unrelated destination mail.
/// </summary>
public sealed class Verifier(EngineContext ctx, TargetIndex index, Func<TargetMailbox, CancellationToken, Task<IDestinationMailbox?>> connect)
{
    private Store Store => ctx.Store;
    private Database Db => ctx.Store.Db;

    public async Task<VerificationReport> RunAsync(VerifyLevel level, string? setId, string? mappingId, int deepSampleLimit, CancellationToken ct)
    {
        var started = ctx.Now;
        var runId = Db.Insert("INSERT INTO verification_run(started,level) VALUES(?,?)", started, level.ToString());
        var results = new List<FolderVerification>();
        var accounts = Store.SourceAccounts().ToDictionary(a => a.Id);
        var mailboxes = Store.TargetMailboxes().ToDictionary(m => m.Id);
        var staleAfter = TimeSpan.FromSeconds(Math.Max(ctx.Settings.LightReconcileSeconds * 2, 600));
        var connections = new Dictionary<string, IDestinationMailbox?>();
        // UIDs present per destination folder, listed once per run.
        var uidCache = new Dictionary<string, HashSet<uint>?>(StringComparer.OrdinalIgnoreCase);

        try
        {
            foreach (var set in Store.Sets().Where(s => s.Enabled && (setId == null || s.Id == setId)))
            {
                foreach (var folder in Store.Folders())
                {
                    var target = folder.Present ? ctx.Mapping.Resolve(set.Id, EngineContext.ToRef(folder)) : null;
                    var tracked = Db.Scalar<long>("SELECT COUNT(*) FROM tracked_item WHERE set_id=? AND folder_id=?", set.Id, folder.Id);
                    if (target == null && tracked == 0) continue;
                    if (mappingId != null && target?.Mapping.Id != mappingId) continue;
                    ct.ThrowIfCancellationRequested();

                    var v = new FolderVerification
                    {
                        SetId = set.Id, SetName = set.Name, MappingId = target?.Mapping.Id,
                        SourceAccount = accounts.GetValueOrDefault(folder.AccountId)?.Name ?? folder.AccountId, SourcePath = folder.Path,
                        TargetMailbox = target == null ? "" : mailboxes.GetValueOrDefault(target.TargetMailboxId)?.MailboxAddress ?? target.TargetMailboxId,
                        TargetPath = target?.TargetPath ?? "(no longer mapped)", Policy = set.Policy.ToString(),
                        Scope = target == null ? "" : ctx.ScopeText(target.Mapping),
                        LastCompleteScan = folder.LastCompleteStarted,
                        ScanCurrent = target == null || (folder.LastCompleteStarted != null && (ctx.Now - folder.LastCompleteStarted.Value <= staleAfter || Snapshot(target.Mapping))),
                    };
                    if (!folder.Present) v.Discrepancies.Add("Source folder no longer exists; its tracked items are kept at the destination.");
                    else if (!v.ScanCurrent) v.Discrepancies.Add(folder.LastCompleteStarted == null ? "Source folder has never been scanned completely." : $"Last complete source scan was {folder.LastCompleteStarted:u}; newer changes are unknown.");

                    var items = Db.Query($"SELECT {Store.ItemCols} FROM tracked_item WHERE set_id=? AND folder_id=?", Store.MapItem, set.Id, folder.Id);
                    var deepLeft = deepSampleLimit;
                    var staleOnTheirWay = 0;   // stale copies with a move already queued or running
                    foreach (var item in items)
                    {
                        var b = Store.BindingForItem(item.Id);
                        if (item.State == ItemState.Departed)
                        {
                            if (b is { Ownership: Ownership.Created, State: BindingState.Active }) v.ExtraOwned++;
                            continue;
                        }
                        if (item.State == ItemState.Vanished) { v.AwaitingDecision++; continue; }
                        v.SourcePresent++;
                        if (!item.Classified) { v.AwaitingDecision++; continue; }
                        if (item.Disposition != Disposition.None) { v.Excluded++; continue; }
                        if (b == null)
                        {
                            var op = Db.QueryOne("SELECT state FROM operation WHERE tracked_item_id=? AND kind=? ORDER BY id DESC LIMIT 1", r => new[] { r.I(0) }, item.Id, OperationKind.Upload);
                            var state = op == null ? (OperationState?)null : (OperationState)op[0];
                            // Planned, or planned again and waiting for room in the queue: on its way, not missing.
                            if (state is OperationState.Planned or OperationState.InFlight or OperationState.Uncertain or OperationState.Retryable || WantsUpload(item.Id)) v.Pending++;
                            else if (state == OperationState.Blocked) v.AwaitingDecision++;
                            else if (state == OperationState.Failed) v.Failed++;
                            else v.Missing++;
                            continue;
                        }
                        if (b.Ownership == Ownership.UserModified || b.State == BindingState.Missing) { v.DestinationChanged++; continue; }

                        var confirmed = level == VerifyLevel.Quick;
                        if (level != VerifyLevel.Quick)
                        {
                            var uids = await UidsAsync(b.MailboxId, b.Path);
                            if (uids == null) { v.Unverified++; continue; }
                            if (!uids.Contains(b.Uid))
                            {
                                // The folder was listed once, earlier in this run, and the ledger was read just now:
                                // a copy MailBridge uploaded or moved in between is not in that list. Nothing is
                                // concluded from it. The message is looked up on the server, under the lock a write
                                // to its folder would hold, against the binding as it is then.
                                var (found, current) = await LookUpAsync(set, item, b);
                                if (found == Lookup.Changed) { v.DestinationChanged++; continue; }   // recorded; not repaired, not re-created
                                if (found == Lookup.AwaitingDecision) { v.AwaitingDecision++; continue; }
                                if (found != Lookup.Present) { v.Unverified++; continue; }
                                b = current!;
                            }
                            confirmed = true;
                            if (level == VerifyLevel.Deep && deepLeft != 0)
                            {
                                if (deepLeft > 0) deepLeft--;
                                var diff = await DeepCompareAsync(folder, item, b, ct);
                                if (diff == null) v.Unverified++;
                                else
                                {
                                    v.DeepChecked++;
                                    if (diff.Count > 0)
                                    {
                                        v.DeepMismatch++;
                                        if (v.Discrepancies.Count < 50) v.Discrepancies.Add($"Item {item.Id}: {string.Join(" ", diff)}");
                                        Store.RaiseIssue(IssueSeverity.Warning, "deep-mismatch", "item", $"Deep verification found differences between source and destination: {string.Join(" ", diff)}", "Open both messages and compare. Transport normalisation of headers is expected; missing parts are not.", item.Id);
                                    }
                                    else Db.Exec("UPDATE binding SET verification=?, verified_at=? WHERE id=?", VerificationLevel.Deep, Store.Now, b.Id);
                                }
                            }
                            else if (b.Verification < VerificationLevel.Standard)
                                Db.Exec("UPDATE binding SET verification=?, verified_at=? WHERE id=?", VerificationLevel.Standard, Store.Now, b.Id);
                        }
                        if (!confirmed) { v.Unverified++; continue; }
                        if (b.Ownership == Ownership.Created) v.Migrated++; else v.MatchedExisting++;
                        v.Bytes += b.Size ?? item.Size;
                        if (target != null && (b.MailboxId != target.TargetMailboxId || !PathUtil.Equal(b.Path, target.TargetPath)))
                        {
                            v.StaleLocation++;
                            if (Db.Scalar<long>("SELECT COUNT(*) FROM operation WHERE tracked_item_id=? AND kind=? AND state IN (0,1,2,4)", item.Id, OperationKind.Move) > 0) staleOnTheirWay++;
                        }
                    }
                    if (v.Missing > 0) v.Discrepancies.Add($"{v.Missing} in-scope message(s) have no destination copy and nothing queued.");
                    var staleScope = $"{set.Id}:{folder.Id}";
                    if (v.StaleLocation > 0)
                        v.Discrepancies.Add($"{v.StaleLocation} destination copy/copies are in a folder other than the one currently mapped (mapping edited, or move pending/blocked).");
                    // The notice is for copies that will stay where they are unless someone acts. Copies whose move
                    // is queued or running are on their way: unclean at this moment, but nothing to acknowledge.
                    var staleToStay = v.StaleLocation - staleOnTheirWay;
                    if (staleToStay > 0)
                        Store.RaiseIssue(IssueSeverity.Warning, "stale-location", staleScope,
                            $"{staleToStay} migrated message(s) from '{v.SourcePath}' are in a destination folder other than '{v.TargetPath}', the folder now mapped, and no move is under way for them. The mapping was edited after they were copied, a move was blocked, cancelled or rejected, or the copy is one MailBridge may not move.",
                            "MailBridge does not reorganise existing copies because a mapping changed. Release a blocked move with Retry once its cause is fixed, or move the messages yourself; acknowledge this notice if the copies are to stay where they are.");
                    else Store.ResolveIssues("stale-location", staleScope);
                    if (v.DestinationChanged > 0) v.Discrepancies.Add($"{v.DestinationChanged} destination copy/copies were moved or removed in Microsoft 365 by someone else.");
                    results.Add(v);
                    Db.Exec("INSERT INTO verification_result(run_id,set_id,mapping_id,source_account,source_path,mailbox_id,target_path,json) VALUES(?,?,?,?,?,?,?,?)",
                        runId, set.Id, v.MappingId, v.SourceAccount, v.SourcePath, target?.TargetMailboxId, v.TargetPath, JsonSerializer.Serialize(v, Store.Json));
                }
            }
        }
        finally
        {
            foreach (var c in connections.Values) if (c != null) { try { await c.DisposeAsync(); } catch { /* best effort */ } }
        }

        var report = new VerificationReport(runId, level, started, ctx.Now, results);
        Db.Exec("UPDATE verification_run SET finished=?, summary=? WHERE id=?", report.Finished,
            JsonSerializer.Serialize(new { clean = report.Clean, folders = results.Count, migrated = results.Sum(r => r.Migrated), missing = results.Sum(r => r.Missing) }, Store.Json), runId);
        // A verification of one set or mapping must not replace the record of the last verification of everything.
        var hard = results.Any(r => r.Missing > 0 || r.DeepMismatch > 0 || r.Unverified > 0 || !r.ScanCurrent);
        Store.SetMeta(setId == null && mappingId == null ? "lastVerification" : "lastScopedVerification",
            JsonSerializer.Serialize(new LastVerification(runId, level.ToString(), report.Finished, report.Clean, setId == null && mappingId == null, hard), Store.Json));
        Store.Activity(null, null, "verify", report.Clean ? "clean" : "discrepancies", (long)(report.Finished - started).TotalMilliseconds, detail: $"{level}: {results.Count} folder(s)");
        return report;

        static bool Snapshot(Mapping m) => m.History == HistoryMode.HistoricalOnly || !m.Monitor;

        async Task<IDestinationMailbox?> ConnAsync(string mailboxId)
        {
            if (connections.TryGetValue(mailboxId, out var c)) return c;
            IDestinationMailbox? conn = null;
            if (mailboxes.TryGetValue(mailboxId, out var mb) && !ctx.TargetBreaker(mailboxId).Blocks(ctx.Now))
            {
                try { conn = await connect(mb, ct); }
                catch (Exception ex) when (ex is not OperationCanceledException) { ctx.TargetBreaker(mailboxId).Fail(ErrorClass.Classify(ex), ex.Message, ctx.Now, ctx.Settings); }
            }
            return connections[mailboxId] = conn;
        }

        async Task<HashSet<uint>?> UidsAsync(string mailboxId, string path)
        {
            var key = mailboxId + "|" + path;
            if (uidCache.TryGetValue(key, out var cached)) return cached;
            HashSet<uint>? uids = null;
            var conn = await ConnAsync(mailboxId);
            if (conn != null)
            {
                try
                {
                    var l = ctx.LockFor($"dst:{mailboxId}|{path}".ToLowerInvariant());
                    await l.WaitAsync(ct);
                    try
                    {
                        var indexed = await index.SyncAsync(conn, mailboxId, path, create: false, ct);
                        uids = indexed == null ? [] : (await conn.ListUidsAsync(path, ct)).ToHashSet();
                    }
                    finally { l.Release(); }
                }
                catch (Exception ex) when (ex is not OperationCanceledException) { ctx.Log.Write("warn", $"verification could not list '{path}': {ex.GetType().Name}"); }
            }
            return uidCache[key] = uids;
        }

        // A copy that is not in the folder's list. The list may simply be older than the copy, so the answer comes
        // from the server, read while no write to the folder can be under way, and from the binding as it is then.
        async Task<(Lookup Found, BindingRow? Current)> LookUpAsync(ReplicationSet set, ItemRow item, BindingRow binding)
        {
            for (var attempt = 0; attempt < 4; attempt++)
            {
                var conn = await ConnAsync(binding.MailboxId);
                if (conn == null) return (Lookup.Unknown, null);
                var l = ctx.LockFor($"dst:{binding.MailboxId}|{binding.Path}".ToLowerInvariant());
                await l.WaitAsync(ct);
                try
                {
                    var now = Store.BindingForItem(item.Id);
                    if (now == null) return (Lookup.Unknown, null);                         // detached meanwhile; the next run sees what replaced it
                    if (!SameIdentity(now, binding)) { binding = now; continue; }           // MailBridge moved it during the run: look where it is now
                    if (now.Ownership == Ownership.UserModified || now.State == BindingState.Missing) return (Lookup.Changed, now);
                    // A write to this copy whose outcome is not settled: where the copy is, is exactly what is being worked out.
                    if (Db.Scalar<long>("SELECT COUNT(*) FROM operation WHERE tracked_item_id=? AND kind IN (?,?) AND state IN (?,?)",
                            item.Id, OperationKind.Move, OperationKind.SoftDelete, OperationState.InFlight, OperationState.Uncertain) > 0) return (Lookup.Unknown, now);
                    if (Db.Scalar<long>("SELECT COUNT(*) FROM conflict WHERE tracked_item_id=? AND kind=? AND status=?", item.Id, ConflictKind.UncertainWrite, ConflictStatus.Open) > 0)
                        return (Lookup.AwaitingDecision, now);

                    var folder = await index.SyncAsync(conn, binding.MailboxId, binding.Path, create: false, ct);
                    now = Store.BindingForItem(item.Id);                                    // an identifier reset found by the sync re-locates or downgrades it
                    if (now == null) return (Lookup.Unknown, null);
                    if (!SameIdentity(now, binding)) { binding = now; continue; }
                    var message = folder == null || folder.UidValidity != now.UidValidity ? null : await conn.FetchOneAsync(now.Path, now.Uid, ct);
                    if (message != null && (now.HeaderFp == null || message.HeaderFingerprint == now.HeaderFp))
                    {
                        if (uidCache.TryGetValue(now.MailboxId + "|" + now.Path, out var listed)) listed?.Add(now.Uid);
                        return (Lookup.Present, now);
                    }
                    // Not where we put it, by the server's own answer. Record; do not repair, do not re-create.
                    return (MarkDestinationChanged(set, item, now) ? Lookup.Changed : Lookup.Unknown, now);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    ctx.Log.Write("warn", $"verification could not look up a message in '{binding.Path}': {ex.GetType().Name}");
                    return (Lookup.Unknown, null);
                }
                finally { l.Release(); }
            }
            return (Lookup.Unknown, null);   // it kept moving: nothing is concluded in this run

            static bool SameIdentity(BindingRow a, BindingRow b) =>
                a.Id == b.Id && a.MailboxId == b.MailboxId && PathUtil.Equal(a.Path, b.Path) && a.UidValidity == b.UidValidity && a.Uid == b.Uid;
        }

        async Task<IReadOnlyList<string>?> DeepCompareAsync(FolderRow folder, ItemRow item, BindingRow b, CancellationToken token)
        {
            try
            {
                var account = accounts.GetValueOrDefault(folder.AccountId);
                var conn = await ConnAsync(b.MailboxId);
                if (account == null || conn == null) return null;
                using var src = await ctx.Source(account).FetchMimeAsync(folder.ProviderId, item.ItemId, token);
                await using var dst = await conn.FetchMimeAsync(b.Path, b.Uid, token);
                if (src == null || dst == null) return null;
                Stream s = src.Mime;
                await using var spool = s.CanSeek ? null : ctx.CreateTempFile();
                if (spool != null) { await s.CopyToAsync(spool, token); s = spool; }
                Stream d = dst;
                await using var spool2 = d.CanSeek ? null : ctx.CreateTempFile();
                if (spool2 != null) { await d.CopyToAsync(spool2, token); d = spool2; }
                return Fingerprints.Content(s).Diff(Fingerprints.Content(d));
            }
            catch (Exception ex) when (ex is not OperationCanceledException) { ctx.Log.Write("warn", $"deep verification of item {item.Id} failed: {ex.GetType().Name}"); return null; }
        }
    }

    private bool WantsUpload(long itemId) => Db.Scalar<long>("SELECT upload_wanted FROM tracked_item WHERE id=?", itemId) != 0;

    /// <summary>What looking a copy up on the server, under its folder's lock, established.</summary>
    private enum Lookup
    {
        /// <summary>The message is at the identity the binding records now.</summary>
        Present,
        /// <summary>The server no longer has it there, or has something else there: someone changed the destination.</summary>
        Changed,
        /// <summary>A write to the copy was frozen for review; its place is the engineer's question.</summary>
        AwaitingDecision,
        /// <summary>Nothing could be established in this run (unreachable, a write still unsettled, the copy kept moving).</summary>
        Unknown,
    }

    /// <summary>
    /// Record that a copy is no longer where MailBridge put it. Only for the binding exactly as the caller read
    /// it: one that has moved on since is left alone. Returns false when nothing was recorded.
    /// </summary>
    private bool MarkDestinationChanged(ReplicationSet set, ItemRow item, BindingRow b)
    {
        return Db.Tx(() =>
        {
            if (Db.Exec("UPDATE binding SET state=?, ownership=CASE WHEN ownership=? THEN ? ELSE ownership END WHERE id=? AND tracked_item_id=? AND mailbox_id=? AND path=? AND uidvalidity=? AND uid=?",
                    BindingState.Missing, Ownership.Created, Ownership.UserModified, b.Id, item.Id, b.MailboxId, b.Path, (long)b.UidValidity, (long)b.Uid) == 0) return false;
            Store.AddEvidence(b.Id, "destination-changed", $"verification: UID {b.Uid} is no longer in '{b.Path}' (looked up on the server)");
            Store.AddConflict(ConflictKind.DestinationChanged, set.Id, item.Id, b.Id, null,
                $"A migrated message is no longer in '{b.Path}' in Microsoft 365. It was moved or deleted there by someone else. MailBridge keeps that change and will not re-create or move it.",
                new { lastKnownDestination = b.Path, uid = b.Uid });
            return true;
        });
    }

    /// <summary>Engineer-reviewed repair: queue uploads for in-scope items that verification confirmed missing.</summary>
    public int QueueMissing(string actor)
    {
        var folders = Store.Folders().ToDictionary(f => f.Id);
        var n = 0;
        Db.Tx(() =>
        {
            foreach (var set in Store.Sets().Where(s => s.Enabled))
            {
                var items = Db.Query($"""
                    SELECT {Store.ItemCols} FROM tracked_item i WHERE set_id=? AND state=0 AND classified=1 AND disposition=0
                      AND NOT EXISTS (SELECT 1 FROM binding b WHERE b.tracked_item_id=i.id)
                      AND NOT EXISTS (SELECT 1 FROM operation o WHERE o.tracked_item_id=i.id AND o.kind=0 AND o.state IN (0,1,2,4,5))
                    """, Store.MapItem, set.Id);
                foreach (var item in items)
                {
                    if (!folders.TryGetValue(item.FolderId, out var f)) continue;
                    var target = ctx.Mapping.Resolve(set.Id, EngineContext.ToRef(f));
                    if (target == null) continue;
                    if (Store.Enqueue(OperationKind.Upload, item, target.TargetMailboxId, Lane.Verification, set.Revision, null, target.TargetPath, "queued from verification review", mappingPriority: target.Mapping.Priority) != null) n++;
                }
            }
            Store.Audit(actor, "verify.queue-missing", $"operations={n}");
        });
        return n;
    }
}

/// <param name="Hard">Mail is missing, unverified, differs in content, or a folder could not be listed: never excusable by acknowledged exceptions.</param>
public sealed record LastVerification(long RunId, string Level, DateTimeOffset Finished, bool Clean, bool AllScopes, bool Hard = false);
