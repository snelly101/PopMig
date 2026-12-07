using MailBridge.Core;
using MailBridge.Core.Correlation;
using MailBridge.Core.Mappings;
using MailBridge.Storage;

namespace MailBridge.Engine;

public sealed record CorrelationSummary(int New, int Copies, int Moves, int Ambiguous, int Deferred, int Departed)
{
    public bool Progress => New + Copies + Moves + Departed > 0;
}

/// <summary>
/// Applies the correlator to the database: classifies new observations across a whole replication set,
/// continues the lineage of moved messages, resolves disappearances and plans destination operations.
/// </summary>
public sealed class CorrelationService(EngineContext ctx)
{
    private Store Store => ctx.Store;
    private Database Db => ctx.Store.Db;

    public CorrelationSummary Run()
    {
        int n = 0, c = 0, m = 0, a = 0, d = 0, dep = 0;
        foreach (var set in Store.Sets().Where(s => s.Enabled && !s.Paused))
        {
            var s = RunSet(set);
            n += s.New; c += s.Copies; m += s.Moves; a += s.Ambiguous; d += s.Deferred; dep += s.Departed;
        }
        return new CorrelationSummary(n, c, m, a, d, dep);
    }

    public CorrelationSummary RunSet(ReplicationSet set)
    {
        int news = 0, copies = 0, moves = 0, ambiguous = 0, deferred = 0;
        var folders = Store.Folders().ToDictionary(f => f.Id);
        var mapping = ctx.Mapping;

        // Fast path: additions whose correlation key is unique in the whole set are plainly new mail.
        var unique = Db.Query($"""
            SELECT {Store.ItemCols} FROM tracked_item WHERE set_id=? AND classified=0 AND state=0
              AND corr_key IN (SELECT corr_key FROM tracked_item WHERE set_id=? GROUP BY corr_key HAVING COUNT(*)=1)
            """, Store.MapItem, set.Id, set.Id);
        foreach (var page in unique.Chunk(2000))
            Db.Tx(() =>
            {
                foreach (var item in page)
                {
                    Classify(item, "New", "No other occurrence of this message is known.");
                    PlanUpload(set, item, folders, mapping);
                    news++;
                }
            });

        // Everything else: decide per correlation group, with the complete set in view.
        var keys = Db.Query("SELECT DISTINCT corr_key FROM tracked_item WHERE set_id=? AND classified=0 AND state=0", r => r.S(0), set.Id);
        var movePlans = new List<(ItemRow Item, BindingRow Binding, ResolvedTarget Target)>();
        foreach (var key in keys)
        {
            var group = Db.Query($"SELECT {Store.ItemCols} FROM tracked_item WHERE set_id=? AND corr_key=?", Store.MapItem, set.Id, key);
            var candidates = group.Where(i => !i.Classified && i.State == ItemState.Present).ToList();
            if (candidates.Count == 0) continue;
            var newestCandidate = candidates.Max(i => i.ObservedSeq);
            var bindings = group.Select(i => (i.Id, B: Store.BindingForItem(i.Id))).ToDictionary(x => x.Id, x => x.B);

            var corr = group.Select(i =>
            {
                folders.TryGetValue(i.FolderId, out var f);
                var target = f == null ? null : mapping.Resolve(set.Id, EngineContext.ToRef(f));
                var b = bindings[i.Id];
                var fresh = false;
                if (i.Classified && i.State == ItemState.Present && f is { Present: true })
                {
                    // Same folder: the listing that revealed the candidate also listed this peer.
                    // Other folder: only a complete scan that began after the candidate was observed counts.
                    var sameFolder = candidates.All(cand => cand.FolderId == i.FolderId);
                    fresh = sameFolder ? f.FinishSeq >= newestCandidate : f.StartSeq > newestCandidate;
                }
                return new CorrItem
                {
                    Id = i.Id, FolderId = i.FolderId, State = i.State, Classified = i.Classified,
                    TargetKey = target == null ? null : $"{target.TargetMailboxId}|{target.TargetPath.ToLowerInvariant()}",
                    // A message the user has since moved at the destination still continues its lineage, so it is never re-created.
                    OwnedBinding = b is { Ownership: Ownership.Created or Ownership.UserModified } && b.State != BindingState.SoftDeleted,
                    ContentFingerprint = i.ContentFp,
                    FreshlyConfirmed = fresh,
                };
            }).ToList();

            var result = Correlator.Decide(corr, candidates.All(i => i.CorrStrong));
            foreach (var folderId in result.FoldersNeedingScan) Db.Exec("UPDATE source_folder SET hint=1 WHERE id=?", folderId);
            foreach (var id in result.NeedContentFingerprint) ctx.ContentRequests.TryAdd(id, 0);

            Db.Tx(() =>
            {
                foreach (var id in result.Superseded)
                {
                    Db.Exec("UPDATE tracked_item SET state=?, departed_at=?, reason='moved on before it was uploaded' WHERE id=? AND state=?", ItemState.Departed, Store.Now, id, ItemState.Vanished);
                    CancelPending(id, "source moved on before upload");
                }
                // A candidate that supersedes a never-uploaded occurrence inherits why that one was not uploaded
                // (baseline or post-snapshot): moving old mail between mapped folders does not turn it into new mail.
                var inherited = new Queue<Disposition>(result.Superseded.Select(id => group.First(g => g.Id == id).Disposition));
                foreach (var o in result.Outcomes)
                {
                    var item = candidates.First(i => i.Id == o.CandidateId);
                    if (o.Decision is Decision.New or Decision.Copy && inherited.Count > 0)
                    {
                        var d = inherited.Dequeue();
                        if (d is Disposition.Baseline or Disposition.AfterSnapshot && item.Disposition == Disposition.None)
                        {
                            Db.Exec("UPDATE tracked_item SET disposition=? WHERE id=?", d, item.Id);
                            item = item with { Disposition = d };
                        }
                    }
                    switch (o.Decision)
                    {
                        case Decision.New:
                        case Decision.Copy:
                            Classify(item, o.Decision.ToString(), o.Reason);
                            CloseAmbiguity(item.Id, "resolved by later observation");
                            PlanUpload(set, item, folders, mapping);
                            if (o.Decision == Decision.New) news++; else copies++;
                            break;
                        case Decision.Move:
                            var plan = ApplyMove(set, item, group.First(i => i.Id == o.MovedFromId), o.Reason, folders, mapping);
                            if (plan != null) movePlans.Add(plan.Value);
                            CloseAmbiguity(item.Id, "resolved by later observation");
                            moves++;
                            break;
                        case Decision.Ambiguous:
                            Db.Exec("UPDATE tracked_item SET decision='Ambiguous', reason=? WHERE id=?", o.Reason, item.Id);
                            Store.AddConflict(ConflictKind.AmbiguousMove, set.Id, item.Id, null, null,
                                $"A message appeared in '{folders.GetValueOrDefault(item.FolderId)?.Path}' and several identical messages disappeared elsewhere. {o.Reason}",
                                new { candidates = group.Where(g => g.State != ItemState.Present).Select(g => new { g.Id, folder = folders.GetValueOrDefault(g.FolderId)?.Path, g.State }) });
                            ambiguous++;
                            break;
                        case Decision.Deferred:
                            Db.Exec("UPDATE tracked_item SET decision='Deferred', reason=? WHERE id=?", o.Reason, item.Id);
                            deferred++;
                            break;
                    }
                }
            });
        }

        PlanMoves(set, movePlans);
        var departed = ResolveVanished(set);
        return new CorrelationSummary(news, copies, moves, ambiguous, deferred, departed);
    }

    private void Classify(ItemRow item, string decision, string reason) =>
        Db.Exec("UPDATE tracked_item SET classified=1, decision=?, reason=? WHERE id=?", decision, reason, item.Id);

    private void CloseAmbiguity(long itemId, string why) =>
        Db.Exec("UPDATE conflict SET status=?, resolved=?, resolution='auto', reason=? WHERE tracked_item_id=? AND kind=? AND status=0", ConflictStatus.Resolved, Store.Now, why, itemId, ConflictKind.AmbiguousMove);

    private void CancelPending(long itemId, string why) =>
        Db.Exec("UPDATE operation SET state=?, updated=?, reason=? WHERE tracked_item_id=? AND state IN (0,4)", OperationState.Cancelled, Store.Now, why, itemId);

    private void PlanUpload(ReplicationSet set, ItemRow item, Dictionary<long, FolderRow> folders, MappingEngine mapping, Lane? lane = null)
    {
        if (item.Disposition != Disposition.None) return;
        if (!folders.TryGetValue(item.FolderId, out var f)) return;
        var target = mapping.Resolve(set.Id, EngineContext.ToRef(f));
        if (target == null) return;
        Store.Enqueue(OperationKind.Upload, item, target.TargetMailboxId, lane ?? item.Lane, set.Revision, null, target.TargetPath, "upload to mapped folder");
    }

    /// <summary>
    /// The candidate is the new location of an existing lineage. The older row keeps its identity and binding and
    /// takes over the candidate's location; the candidate row disappears. Returns a same-mailbox move to plan, if any.
    /// </summary>
    private (ItemRow Item, BindingRow Binding, ResolvedTarget Target)? ApplyMove(ReplicationSet set, ItemRow candidate, ItemRow origin, string reason,
        Dictionary<long, FolderRow> folders, MappingEngine mapping)
    {
        var fromPath = folders.GetValueOrDefault(origin.FolderId)?.Path ?? "?";
        var toFolder = folders[candidate.FolderId];
        Db.Exec("UPDATE observation SET tracked_item_id=?, detail='merged into moved lineage' WHERE tracked_item_id=?", origin.Id, candidate.Id);
        Db.Exec("DELETE FROM tracked_item WHERE id=?", candidate.Id);
        Db.Exec("""
            UPDATE tracked_item SET folder_id=?, item_id=?, state=?, vanished_at=NULL, departed_at=NULL, flags=?, classified=1, decision='Move', reason=?, last_gen=?
            WHERE id=?
            """, candidate.FolderId, candidate.ItemId, ItemState.Present, candidate.Flags, $"{reason} From '{fromPath}'.", candidate.LastGen, origin.Id);
        Db.Exec("INSERT INTO observation(at,gen,set_id,folder_id,item_id,kind,tracked_item_id,detail) VALUES(?,?,?,?,?,'moved',?,?)",
            Store.Now, candidate.LastGen, set.Id, candidate.FolderId, candidate.ItemId, origin.Id, $"from '{fromPath}' to '{toFolder.Path}'");
        Store.Activity(Store.SourceAccount(toFolder.AccountId)?.Name, toFolder.Path, "move-detected", "observed", detail: $"from '{fromPath}'");

        var moved = Store.Item(origin.Id)!;
        var binding = Store.BindingForItem(origin.Id);
        var target = mapping.Resolve(set.Id, EngineContext.ToRef(toFolder));
        if (binding == null || target == null) return null;

        if (binding.Ownership == Ownership.UserModified || binding.State == BindingState.Missing)
        {
            // The user reorganised the destination independently. Do not move, do not re-create; show both paths.
            Store.AddConflict(ConflictKind.DestinationChanged, set.Id, moved.Id, binding.Id, null,
                $"The source message moved from '{fromPath}' to '{toFolder.Path}', but its destination copy was already moved or removed by someone in Microsoft 365. Nothing was changed.",
                new { sourceFrom = fromPath, sourceTo = toFolder.Path, lastKnownDestination = binding.Path, expectedDestination = target.TargetPath });
            return null;
        }

        var mirror = set.Policy != ReplicationPolicy.CopyOnly && set.Switches.ItemMoves;
        if (!mirror)
        {
            Detach(binding, $"copy-only policy: source moved from '{fromPath}' to '{toFolder.Path}'");
            PlanUpload(set, moved, folders, mapping, Lane.Live);
            return null;
        }
        if (binding.MailboxId != target.TargetMailboxId)
        {
            // There is no atomic move between mailboxes. Copy to the new mailbox, keep the old item, tell the engineer.
            Detach(binding, $"cross-mailbox move: source moved from '{fromPath}' to '{toFolder.Path}'");
            PlanUpload(set, moved, folders, mapping, Lane.Live);
            Store.AddConflict(ConflictKind.CrossMailboxMove, set.Id, moved.Id, binding.Id, null,
                $"A message moved to a folder that maps to a different mailbox. A copy is being created in '{target.TargetPath}'; the earlier copy in '{binding.Path}' of the other mailbox was kept. Remove it manually if it is no longer wanted.",
                new { retainedMailbox = binding.MailboxId, retainedPath = binding.Path, newMailbox = target.TargetMailboxId, newPath = target.TargetPath });
            return null;
        }
        if (PathUtil.Equal(binding.Path, target.TargetPath))
        {
            Store.AddEvidence(binding.Id, "provenance", $"source moved from '{fromPath}' to '{toFolder.Path}'; both map to the same destination folder, no transfer needed");
            return null;
        }
        return (moved, binding, target);
    }

    private void Detach(BindingRow binding, string note)
    {
        Db.Exec("UPDATE binding SET tracked_item_id=NULL, state=?, note=? WHERE id=?", BindingState.Retained, note, binding.Id);
        Store.AddEvidence(binding.Id, "retained", note);
    }

    private void PlanMoves(ReplicationSet set, List<(ItemRow Item, BindingRow Binding, ResolvedTarget Target)> plans)
    {
        if (plans.Count == 0) return;
        Db.Tx(() =>
        {
            long? approval = null;
            if (plans.Count > set.BulkChangeThreshold)
            {
                var summary = $"{plans.Count} moves were detected at once in replication set '{set.Name}', more than the bulk-change threshold of {set.BulkChangeThreshold}. Review and approve before the destination is reorganised.";
                approval = Db.Insert("INSERT INTO approval(kind,set_id,created,summary,items) VALUES('bulk-move',?,?,?,?)", set.Id, Store.Now, summary, plans.Count);
                Store.AddConflict(ConflictKind.BulkChangeApproval, set.Id, null, null, approval, summary, new { approvalId = approval, moves = plans.Count });
            }
            foreach (var (item, binding, target) in plans)
            {
                var id = Store.Enqueue(OperationKind.Move, item, target.TargetMailboxId, Lane.Move, set.Revision, binding.Path, target.TargetPath,
                    approval == null ? "follow proven source move" : "bulk move awaiting approval", binding.Id,
                    approval == null ? OperationState.Planned : OperationState.Blocked, approval);
                // A move was already queued (A→B) and the message moved again (→C): keep one operation, point it at the latest location.
                if (id == null) Db.Exec("UPDATE operation SET to_path=?, updated=? WHERE tracked_item_id=? AND kind=? AND state IN (0,4,5)", target.TargetPath, Store.Now, item.Id, OperationKind.Move);
            }
        });
    }

    /// <summary>
    /// Vanished items that stayed unmatched for the settlement window have left the monitored scope
    /// (deleted, moved outside the selection, purged). Their destination copies are retained.
    /// </summary>
    private int ResolveVanished(ReplicationSet set)
    {
        var cutoff = ctx.Now.AddSeconds(-set.SettlementSeconds);
        var rows = Db.Query($"""
            SELECT {Store.ItemCols} FROM tracked_item v WHERE set_id=? AND state=1 AND vanished_at<=?
              AND NOT EXISTS (SELECT 1 FROM tracked_item c WHERE c.set_id=v.set_id AND c.corr_key=v.corr_key AND c.classified=0 AND c.state=0)
            """, Store.MapItem, set.Id, cutoff);
        if (rows.Count == 0) return 0;
        Db.Tx(() =>
        {
            foreach (var v in rows)
            {
                Db.Exec("UPDATE tracked_item SET state=?, departed_at=?, reason=IFNULL(reason,'') || ' Left the monitored scope; destination copy retained.' WHERE id=?", ItemState.Departed, Store.Now, v.Id);
                CancelPending(v.Id, "source left the monitored scope before upload");
                var b = Store.BindingForItem(v.Id);
                if (b != null) Store.AddEvidence(b.Id, "source-departed", "source occurrence no longer in any monitored folder; destination retained");
            }
        });
        return rows.Count;
    }

    /// <summary>
    /// Full Mirror only: propose (never perform) soft deletion for owned copies whose source departed, once the
    /// grace period has passed and every folder of the source account has been completely scanned since.
    /// </summary>
    public int ProposeSoftDeletes()
    {
        var total = 0;
        foreach (var set in Store.Sets().Where(s => s.Enabled && !s.Paused && s.Policy == ReplicationPolicy.FullMirror && s.Switches.DeletionHandling))
        {
            var cutoff = ctx.Now.AddHours(-set.SoftDeleteGraceHours);
            var rows = Db.Query($"""
                SELECT {string.Join(",", Store.ItemCols.Split(',').Select(c => "i." + c))} FROM tracked_item i
                JOIN binding b ON b.tracked_item_id=i.id AND b.ownership=? AND b.state=?
                JOIN source_folder f ON f.id=i.folder_id
                WHERE i.set_id=? AND i.state=2 AND i.departed_at<=?
                  AND NOT EXISTS (SELECT 1 FROM operation o WHERE o.tracked_item_id=i.id AND o.kind=?)
                  AND NOT EXISTS (SELECT 1 FROM source_folder g WHERE g.account_id=f.account_id AND g.present=1 AND (g.last_complete_started IS NULL OR g.last_complete_started < i.departed_at)
                                  AND EXISTS (SELECT 1 FROM set_folder sf WHERE sf.folder_id=g.id AND sf.set_id=i.set_id))
                """, Store.MapItem, Ownership.Created, BindingState.Active, set.Id, cutoff, OperationKind.SoftDelete);
            if (rows.Count == 0) continue;
            Db.Tx(() =>
            {
                var summary = $"{rows.Count} migrated message(s) in replication set '{set.Name}' no longer exist in any monitored source folder and the {set.SoftDeleteGraceHours}-hour grace period has passed. Approve to move their Microsoft 365 copies to Deleted Items (recoverable). Nothing is purged.";
                var approval = Db.Insert("INSERT INTO approval(kind,set_id,created,summary,items) VALUES('soft-delete',?,?,?,?)", set.Id, Store.Now, summary, rows.Count);
                foreach (var item in rows)
                {
                    var b = Store.BindingForItem(item.Id)!;
                    Store.Enqueue(OperationKind.SoftDelete, item, b.MailboxId, Lane.Move, set.Revision, b.Path, null, "source deleted; awaiting approval", b.Id, OperationState.Blocked, approval);
                }
                Store.AddConflict(ConflictKind.SoftDeleteApproval, set.Id, null, null, approval, summary, new { approvalId = approval, items = rows.Count });
            });
            total += rows.Count;
        }
        return total;
    }

    /// <summary>Engineer decision on a batch (bulk move, folder restructure, soft delete).</summary>
    public int DecideApproval(long approvalId, bool approve, string actor, string reason)
    {
        return Db.Tx(() =>
        {
            var status = Db.Scalar<string>("SELECT status FROM approval WHERE id=?", approvalId);
            if (status != "pending") return 0;
            Db.Exec("UPDATE approval SET status=?, decided=?, decided_by=? WHERE id=?", approve ? "approved" : "rejected", Store.Now, actor, approvalId);
            var n = approve
                ? Db.Exec("UPDATE operation SET state=?, updated=?, reason='approved by engineer' WHERE approval_id=? AND state=?", OperationState.Planned, Store.Now, approvalId, OperationState.Blocked)
                : Db.Exec("UPDATE operation SET state=?, updated=?, reason='rejected by engineer' WHERE approval_id=? AND state=?", OperationState.Cancelled, Store.Now, approvalId, OperationState.Blocked);
            Db.Exec("UPDATE conflict SET status=?, resolved=?, resolution=?, reason=? WHERE operation_id=? AND kind IN (?,?,?) AND status=0",
                ConflictStatus.Resolved, Store.Now, approve ? "approved" : "rejected", reason, approvalId, ConflictKind.BulkChangeApproval, ConflictKind.SoftDeleteApproval, ConflictKind.FolderRestructure);
            Store.Audit(actor, approve ? "approval.approve" : "approval.reject", $"id={approvalId} operations={n} reason={reason}");
            return n;
        });
    }

    /// <summary>Engineer resolution of an ambiguous move: treat the held occurrence as an independent copy.</summary>
    public void ResolveAmbiguousAsCopy(long conflictId, string actor, string reason)
    {
        var conflict = Store.Conflict(conflictId);
        if (conflict?.ItemId == null || conflict.Status != ConflictStatus.Open) return;
        if (conflict.Kind != ConflictKind.AmbiguousMove) return;
        var item = Store.Item(conflict.ItemId.Value);
        if (item == null) return;
        var set = Store.Set(item.SetId);
        if (set == null) return;
        Db.Tx(() =>
        {
            Classify(item, "Copy", "Engineer decision: treat as an independent copy.");
            PlanUpload(set, item, Store.Folders().ToDictionary(f => f.Id), ctx.Mapping);
            Store.CloseConflict(conflictId, ConflictStatus.Resolved, "copy", reason, actor);
        });
    }

    /// <summary>
    /// Engineer decision on an operation frozen for review (possible existing match, or a write with an unknown
    /// outcome). <paramref name="proceed"/> releases the operation: a held upload is sent as a new copy.
    /// Otherwise the operation is cancelled and the destination is left exactly as it is. A frozen move can
    /// only be cancelled: it is never re-sent on a guess.
    /// </summary>
    public bool ResolveHeldOperation(long conflictId, bool proceed, string actor, string reason)
    {
        var conflict = Store.Conflict(conflictId);
        if (conflict?.OperationId == null || conflict.Status != ConflictStatus.Open) return false;
        if (conflict.Kind is not (ConflictKind.UncertainMatch or ConflictKind.UncertainWrite)) return false;
        var op = Store.Operation(conflict.OperationId.Value);
        if (proceed && op != null && op.Kind != OperationKind.Upload)
            throw new InvalidOperationException("A move with an uncertain outcome cannot be sent again. Check the destination, then dismiss the conflict; a later verification reports the true state.");
        Db.Tx(() =>
        {
            Store.CloseConflict(conflictId, proceed ? ConflictStatus.Resolved : ConflictStatus.Acknowledged, proceed ? "copy" : "kept", reason, actor);
            if (op == null || op.State != OperationState.Blocked) return;
            if (proceed) Store.SetOpState(op.Id, OperationState.Planned, "released by engineer: upload as a new copy");
            else Store.SetOpState(op.Id, OperationState.Cancelled, "engineer decision: destination left as it is");
        });
        return true;
    }
}
