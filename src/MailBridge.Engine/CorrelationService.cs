using MailBridge.Core;
using MailBridge.Core.Correlation;
using MailBridge.Core.Mappings;
using MailBridge.Storage;

namespace MailBridge.Engine;

/// <param name="Planned">Operations queued in this pass from durable state: pending moves, uploads that waited for queue space, items planned again.</param>
public sealed record CorrelationSummary(int New, int Copies, int Moves, int Ambiguous, int Deferred, int Departed, int Planned = 0)
{
    public bool Progress => New + Copies + Moves + Departed + Planned > 0;
}

/// <summary>
/// Applies the correlator to the database: classifies new observations across a whole replication set,
/// continues the lineage of moved messages, resolves disappearances and plans destination operations.
/// What still has to be done is derived from the database on every pass, never from what an earlier pass
/// remembered: a crash between a decision and its operation loses nothing.
/// </summary>
public sealed class CorrelationService(EngineContext ctx)
{
    private Store Store => ctx.Store;
    private Database Db => ctx.Store.Db;

    /// <summary>State of one pass over one replication set.</summary>
    private sealed class Pass(Store store, ReplicationSet set, long room)
    {
        private readonly Dictionary<long, FolderRow?> _folders = new();
        public ReplicationSet Set { get; } = set;
        /// <summary>Free places in the set's upload queue for historical work. Live mail never consults it.</summary>
        public long Room = room;
        public int News, Copies, Moves, Ambiguous, Deferred, Planned;
        /// <summary>Folder rows are read when first needed, so a folder discovered while the pass runs is simply found.</summary>
        public FolderRow? Folder(long id) => _folders.TryGetValue(id, out var f) ? f : _folders[id] = store.Folder(id);
    }

    private sealed record OpBrief(long Id, OperationState State, string? Reason);

    private Pass NewPass(ReplicationSet set)
    {
        var queued = Db.Scalar<long>("SELECT COUNT(*) FROM operation WHERE set_id=? AND kind=? AND state IN (0,4)", set.Id, OperationKind.Upload);
        return new Pass(Store, set, Math.Max(1, ctx.Settings.MaxQueuedUploadsPerSet) - queued);
    }

    /// <param name="sweep">
    /// Also look through the whole inventory for in-scope items that have neither a destination copy nor an
    /// operation, and plan them again. Cheap steps run on every pass; this one reads every tracked item.
    /// </param>
    public CorrelationSummary Run(bool sweep = true)
    {
        int n = 0, c = 0, m = 0, a = 0, d = 0, dep = 0, p = 0;
        foreach (var set in Store.Sets().Where(s => s.Enabled && !s.Paused))
        {
            var s = RunSet(set, sweep);
            n += s.New; c += s.Copies; m += s.Moves; a += s.Ambiguous; d += s.Deferred; dep += s.Departed; p += s.Planned;
        }
        return new CorrelationSummary(n, c, m, a, d, dep, p);
    }

    public CorrelationSummary RunSet(ReplicationSet set, bool sweep = true)
    {
        var pass = NewPass(set);

        // Fast path: additions whose correlation key is unique in the whole set are plainly new mail.
        // Live mail first, then history newest first: when the queue is full, the newest history gets the places.
        var unique = Db.Query($"""
            SELECT {Store.ItemColsOf("i")} FROM tracked_item i WHERE i.set_id=? AND i.classified=0 AND i.state=0
              AND NOT EXISTS (SELECT 1 FROM tracked_item o WHERE o.set_id=i.set_id AND o.corr_key=i.corr_key AND o.id<>i.id)
            """, Store.MapItem, set.Id);
        unique = unique.OrderBy(i => i.Lane == Lane.Historical).ThenByDescending(i => i.Received ?? i.ObservedAt).ToList();
        foreach (var page in unique.Chunk(2000))
            Db.Tx(() =>
            {
                foreach (var item in page)
                {
                    Classify(item, "New", "No other occurrence of this message is known.");
                    PlanUpload(pass, item);
                    pass.News++;
                }
            });

        // Everything else: decide per correlation group, with the complete set in view. Reading the group and
        // acting on the decision happen in one transaction, so no upload can begin in between.
        var keys = Db.Query("SELECT DISTINCT corr_key FROM tracked_item WHERE set_id=? AND classified=0 AND state=0", r => r.S(0), set.Id);
        foreach (var key in keys) Db.Tx(() => DecideGroup(pass, key));

        PlanPendingMoves(pass);
        DeclineCancelledUploads(set);
        if (sweep) Sweep(pass);
        DrainWanted(pass);
        var departed = ResolveVanished(set);
        CloseCompletedSnapshots(set);
        return new CorrelationSummary(pass.News, pass.Copies, pass.Moves, pass.Ambiguous, pass.Deferred, departed, pass.Planned);
    }

    private void DecideGroup(Pass pass, string key)
    {
        var set = pass.Set;
        var group = Db.Query($"SELECT {Store.ItemCols} FROM tracked_item WHERE set_id=? AND corr_key=?", Store.MapItem, set.Id, key);
        var candidates = group.Where(i => !i.Classified && i.State == ItemState.Present).ToList();
        if (candidates.Count == 0) return;
        var newestCandidate = candidates.Max(i => i.ObservedSeq);
        var mapping = ctx.Mapping;

        var corr = group.Select(i =>
        {
            var f = pass.Folder(i.FolderId);
            var target = f == null ? null : mapping.Resolve(set.Id, EngineContext.ToRef(f));
            var b = Store.BindingForItem(i.Id);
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
                // In flight, uncertain, or frozen for review: a destination copy may or may not exist.
                UploadUnsettled = b == null && i.Classified
                    && Db.Scalar<long>("SELECT COUNT(*) FROM operation WHERE tracked_item_id=? AND kind=? AND state IN (1,2,5)", i.Id, OperationKind.Upload) > 0,
            };
        }).ToList();

        var result = Correlator.Decide(corr, candidates.All(i => i.CorrStrong));
        foreach (var folderId in result.FoldersNeedingScan) Db.Exec("UPDATE source_folder SET hint=1 WHERE id=?", folderId);
        foreach (var id in result.NeedContentFingerprint) ctx.ContentRequests.TryAdd(id, 0);

        foreach (var id in result.Superseded)
        {
            Db.Exec("UPDATE tracked_item SET state=?, departed_at=?, upload_wanted=0, reason='moved on before it was uploaded' WHERE id=? AND state=?", ItemState.Departed, Store.Now, id, ItemState.Vanished);
            CancelPending(id, "source moved on before upload");
        }
        // A candidate that supersedes a never-uploaded occurrence inherits why that one was not uploaded (baseline,
        // post-snapshot, declined by an engineer): moving old mail between mapped folders does not turn it into new mail.
        var inherited = new Queue<Disposition>(result.Superseded.Select(id => group.First(g => g.Id == id).Disposition));
        foreach (var o in result.Outcomes)
        {
            var item = candidates.First(i => i.Id == o.CandidateId);
            if (o.Decision is Decision.New or Decision.Copy && inherited.Count > 0)
            {
                var d = inherited.Dequeue();
                if (d is Disposition.Baseline or Disposition.AfterSnapshot or Disposition.Declined && item.Disposition == Disposition.None)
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
                    PlanUpload(pass, item);
                    if (o.Decision == Decision.New) pass.News++; else pass.Copies++;
                    break;
                case Decision.Move:
                    ApplyMove(pass, item, group.First(i => i.Id == o.MovedFromId), o.Reason);
                    CloseAmbiguity(item.Id, "resolved by later observation");
                    pass.Moves++;
                    break;
                case Decision.Ambiguous:
                    Db.Exec("UPDATE tracked_item SET decision='Ambiguous', reason=? WHERE id=?", o.Reason, item.Id);
                    Store.AddConflict(ConflictKind.AmbiguousMove, set.Id, item.Id, null, null,
                        $"A message appeared in '{pass.Folder(item.FolderId)?.Path}' and several identical messages disappeared elsewhere. {o.Reason}",
                        new { candidates = group.Where(g => g.State != ItemState.Present).Select(g => new { g.Id, folder = pass.Folder(g.FolderId)?.Path, g.State }) });
                    pass.Ambiguous++;
                    break;
                case Decision.Deferred:
                    Db.Exec("UPDATE tracked_item SET decision='Deferred', reason=? WHERE id=?", o.Reason, item.Id);
                    pass.Deferred++;
                    break;
            }
        }
    }

    private void Classify(ItemRow item, string decision, string reason) =>
        Db.Exec("UPDATE tracked_item SET classified=1, decision=?, reason=? WHERE id=?", decision, reason, item.Id);

    private void CloseAmbiguity(long itemId, string why) =>
        Db.Exec("UPDATE conflict SET status=?, resolved=?, resolution='auto', reason=? WHERE tracked_item_id=? AND kind=? AND status=0", ConflictStatus.Resolved, Store.Now, why, itemId, ConflictKind.AmbiguousMove);

    private void CancelPending(long itemId, string why) =>
        Db.Exec("UPDATE operation SET state=?, updated=?, reason=? WHERE tracked_item_id=? AND state IN (0,4)", OperationState.Cancelled, Store.Now, why, itemId);

    /// <summary>
    /// Queue the upload of a classified occurrence to the folder its location resolves to now. Historical work
    /// respects the bound on the set's queue: when it is full the occurrence is marked as wanting an upload and
    /// is queued as the queue drains. Returns true when an operation was queued.
    /// </summary>
    private bool PlanUpload(Pass pass, ItemRow item, Lane? lane = null, string reason = "upload to mapped folder")
    {
        if (item.Disposition != Disposition.None) return false;
        var f = pass.Folder(item.FolderId);
        var target = f == null ? null : ctx.Mapping.Resolve(pass.Set.Id, EngineContext.ToRef(f));
        if (target == null) return false;
        var into = lane ?? item.Lane;
        if (into == Lane.Historical && pass.Room <= 0)
        {
            Db.Exec("UPDATE tracked_item SET upload_wanted=1 WHERE id=?", item.Id);
            return false;
        }
        var id = Store.Enqueue(OperationKind.Upload, item, target.TargetMailboxId, into, pass.Set.Revision, null, target.TargetPath, reason, mappingPriority: target.Mapping.Priority);
        if (id != null && into == Lane.Historical) pass.Room--;
        return id != null;
    }

    /// <summary>
    /// The candidate is the new location of an existing lineage. The older row keeps its identity and binding and
    /// takes over the candidate's location; the candidate row disappears. When the destination copy has to follow,
    /// that is recorded on the lineage in the same transaction; the move operation itself is derived from it.
    /// </summary>
    private void ApplyMove(Pass pass, ItemRow candidate, ItemRow origin, string reason)
    {
        var set = pass.Set;
        var fromPath = pass.Folder(origin.FolderId)?.Path ?? "?";
        var toFolder = pass.Folder(candidate.FolderId);
        var toPath = toFolder?.Path ?? "?";
        Db.Exec("UPDATE observation SET tracked_item_id=?, detail='merged into moved lineage' WHERE tracked_item_id=?", origin.Id, candidate.Id);
        Db.Exec("DELETE FROM tracked_item WHERE id=?", candidate.Id);
        Db.Exec("""
            UPDATE tracked_item SET folder_id=?, item_id=?, state=?, vanished_at=NULL, departed_at=NULL, departure_cause=0, flags=?, classified=1, decision='Move', reason=?, last_gen=?
            WHERE id=?
            """, candidate.FolderId, candidate.ItemId, ItemState.Present, candidate.Flags, $"{reason} From '{fromPath}'.", candidate.LastGen, origin.Id);
        Db.Exec("INSERT INTO observation(at,gen,set_id,folder_id,item_id,kind,tracked_item_id,detail) VALUES(?,?,?,?,?,'moved',?,?)",
            Store.Now, candidate.LastGen, set.Id, candidate.FolderId, candidate.ItemId, origin.Id, $"from '{fromPath}' to '{toPath}'");
        Store.Activity(toFolder == null ? null : Store.SourceAccount(toFolder.AccountId)?.Name, toPath, "move-detected", "observed", detail: $"from '{fromPath}'");

        var moved = Store.Item(origin.Id)!;
        var binding = Store.BindingForItem(origin.Id);
        var target = toFolder == null ? null : ctx.Mapping.Resolve(set.Id, EngineContext.ToRef(toFolder));
        if (binding == null || target == null) return;

        if (binding.Ownership == Ownership.UserModified || binding.State == BindingState.Missing)
        {
            // The user reorganised the destination independently. Do not move, do not re-create; show both paths.
            Store.AddConflict(ConflictKind.DestinationChanged, set.Id, moved.Id, binding.Id, null,
                $"The source message moved from '{fromPath}' to '{toPath}', but its destination copy was already moved or removed by someone in Microsoft 365. Nothing was changed.",
                new { sourceFrom = fromPath, sourceTo = toPath, lastKnownDestination = binding.Path, expectedDestination = target.TargetPath });
            return;
        }
        if (PathUtil.Equal(binding.Path, target.TargetPath) && binding.MailboxId == target.TargetMailboxId)
        {
            Store.AddEvidence(binding.Id, "provenance", $"source moved from '{fromPath}' to '{toPath}'; both map to the same destination folder, no transfer needed");
            return;
        }
        // The lowest operation id that can belong to this move: anything older was planned for an earlier one.
        var marker = (Db.Scalar<long?>("SELECT MAX(id) FROM operation") ?? 0) + 1;
        Db.Exec("UPDATE tracked_item SET move_pending=? WHERE id=?", marker, moved.Id);
        Store.AddEvidence(binding.Id, "source-moved", $"source moved from '{fromPath}' to '{toPath}'; the destination copy in '{binding.Path}' is to follow to '{target.TargetPath}'");
    }

    private void Detach(BindingRow binding, string note)
    {
        Db.Exec("UPDATE binding SET tracked_item_id=NULL, state=?, note=? WHERE id=?", BindingState.Retained, note, binding.Id);
        Store.AddEvidence(binding.Id, "retained", note);
    }

    /// <summary>
    /// Every lineage with a proven source move whose destination copy is not yet in the folder its location now
    /// resolves to gets a move operation, unless one is already live. Derived from the database on every pass: a
    /// move recognised before a crash, or a second move made while the first was still being written, is not lost.
    /// </summary>
    private void PlanPendingMoves(Pass pass)
    {
        var set = pass.Set;
        var pending = Db.Query($"SELECT {Store.ItemCols} FROM tracked_item WHERE set_id=? AND move_pending<>0", Store.MapItem, set.Id);
        if (pending.Count == 0) return;
        Db.Tx(() =>
        {
            var needed = new List<(ItemRow Item, BindingRow Binding, ResolvedTarget Target)>();
            foreach (var item in pending)
            {
                if (item.State == ItemState.Vanished) continue;   // gone again: correlation decides where it went first
                var binding = Store.BindingForItem(item.Id);
                if (item.State == ItemState.Departed || binding == null) { Settle(item, binding, null); continue; }
                if (binding.Ownership != Ownership.Created || binding.State != BindingState.Active)
                {
                    Settle(item, binding, $"the copy in '{binding.Path}' is not, or no longer, provably MailBridge's own ({binding.Ownership}); it stays where it is");
                    continue;
                }
                var f = pass.Folder(item.FolderId);
                var target = f == null ? null : ctx.Mapping.Resolve(set.Id, EngineContext.ToRef(f));
                if (target == null) { Settle(item, binding, "the source message's new folder is no longer mapped; the destination copy stays where it is"); continue; }
                if (binding.MailboxId == target.TargetMailboxId && PathUtil.Equal(binding.Path, target.TargetPath)) { Settle(item, binding, null); continue; }

                var sourcePath = f!.Path;
                if (set.Policy == ReplicationPolicy.CopyOnly || !set.Switches.ItemMoves)
                {
                    Detach(binding, $"copy-only policy: source moved to '{sourcePath}'");
                    PlanUpload(pass, item, Lane.Live);
                    Settle(item, null, null);
                    continue;
                }
                if (binding.MailboxId != target.TargetMailboxId)
                {
                    // There is no atomic move between mailboxes. Copy to the new mailbox, keep the old item, tell the engineer.
                    Detach(binding, $"cross-mailbox move: source moved to '{sourcePath}'");
                    PlanUpload(pass, item, Lane.Live);
                    Store.AddConflict(ConflictKind.CrossMailboxMove, set.Id, item.Id, binding.Id, null,
                        $"A message moved to a folder that maps to a different mailbox. A copy is being created in '{target.TargetPath}'; the earlier copy in '{binding.Path}' of the other mailbox was kept. Remove it manually if it is no longer wanted.",
                        new { retainedMailbox = binding.MailboxId, retainedPath = binding.Path, newMailbox = target.TargetMailboxId, newPath = target.TargetPath });
                    Settle(item, null, null);
                    continue;
                }

                var live = Db.QueryOne("SELECT id,state,reason FROM operation WHERE tracked_item_id=? AND kind=? AND state IN (0,1,2,4,5)", r => new OpBrief(r.L(0), r.E<OperationState>(1), r.SN(2)), item.Id, OperationKind.Move);
                if (live != null)
                {
                    // A move is already queued and the message moved again: one operation, pointed at the latest folder.
                    // One that is being written or inspected is left alone; the next pass plans the rest of the way.
                    if (live.State is OperationState.Planned or OperationState.Retryable or OperationState.Blocked)
                        Db.Exec("UPDATE operation SET to_path=?, updated=? WHERE id=? AND IFNULL(to_path,'')<>?", target.TargetPath, Store.Now, live.Id, target.TargetPath);
                    continue;
                }
                var last = Db.QueryOne("SELECT id,state,reason FROM operation WHERE tracked_item_id=? AND kind=? AND id>=? ORDER BY id DESC LIMIT 1", r => new OpBrief(r.L(0), r.E<OperationState>(1), r.SN(2)), item.Id, OperationKind.Move, item.MovePending);
                if (last?.State == OperationState.Cancelled)
                {
                    // Cancelled by a person, rejected with its batch, or found impossible when it ran: not planned again.
                    Settle(item, binding, $"the move to '{target.TargetPath}' was cancelled ({last.Reason}); the copy stays in '{binding.Path}'");
                    continue;
                }
                if (last?.State == OperationState.Failed) continue;   // waits for Retry
                needed.Add((item, binding, target));
            }
            if (needed.Count > 0) pass.Planned += QueueMoves(set, needed);
        });

        void Settle(ItemRow item, BindingRow? binding, string? note)
        {
            Db.Exec("UPDATE tracked_item SET move_pending=0 WHERE id=?", item.Id);
            if (binding != null && note != null) Store.AddEvidence(binding.Id, "move-not-mirrored", note);
        }
    }

    /// <summary>
    /// Queue moves, holding them for approval when the set has seen more moves than its threshold within its
    /// bulk-change window. A rule or a mass filing action is seen folder by folder over several passes, so the
    /// count runs over the window, and moves of the same change that have not run yet are held with the new ones.
    /// </summary>
    private int QueueMoves(ReplicationSet set, List<(ItemRow Item, BindingRow Binding, ResolvedTarget Target)> moves)
    {
        var now = ctx.Now;
        var windowStart = now.AddSeconds(-Math.Max(0, set.BulkChangeWindowSeconds)).ToUnixTimeMilliseconds();
        // A decision on an earlier batch closes that change: counting starts again after it.
        var lastDecision = Db.Scalar<long?>("SELECT MAX(decided) FROM approval WHERE kind='bulk-move' AND set_id=? AND status<>'pending'", set.Id);
        // Counted: moves that ran or wait on their own, and moves already held for a batch that is still pending.
        const string counted = "set_id=? AND kind=? AND (approval_id IS NULL OR approval_id IN (SELECT id FROM approval WHERE kind='bulk-move' AND status='pending'))";
        var recent = lastDecision != null && lastDecision.Value >= windowStart
            ? Db.Scalar<long>($"SELECT COUNT(*) FROM operation WHERE {counted} AND created>?", set.Id, OperationKind.Move, lastDecision.Value)
            : Db.Scalar<long>($"SELECT COUNT(*) FROM operation WHERE {counted} AND created>=?", set.Id, OperationKind.Move, windowStart);

        long? approval = null;
        if (recent + moves.Count > set.BulkChangeThreshold)
        {
            approval = Db.Scalar<long?>("SELECT MAX(id) FROM approval WHERE kind='bulk-move' AND set_id=? AND status='pending'", set.Id)
                ?? Db.Insert("INSERT INTO approval(kind,set_id,created,summary,items) VALUES('bulk-move',?,?,'',0)", set.Id, Store.Now);
            Db.Exec("UPDATE operation SET state=?, approval_id=?, updated=?, reason='bulk move awaiting approval', error_class=NULL, error=NULL WHERE set_id=? AND kind=? AND approval_id IS NULL AND state IN (0,4) AND created>=?",
                OperationState.Blocked, approval, Store.Now, set.Id, OperationKind.Move, windowStart);
        }
        var queued = 0;
        foreach (var (item, binding, target) in moves)
            if (Store.Enqueue(OperationKind.Move, item, target.TargetMailboxId, Lane.Move, set.Revision, binding.Path, target.TargetPath,
                    approval == null ? "follow proven source move" : "bulk move awaiting approval", binding.Id,
                    approval == null ? OperationState.Planned : OperationState.Blocked, approval, target.Mapping.Priority) != null) queued++;
        if (approval != null)
        {
            var held = Db.Scalar<long>("SELECT COUNT(*) FROM operation WHERE approval_id=? AND state=?", approval, OperationState.Blocked);
            var minutes = Math.Max(1, set.BulkChangeWindowSeconds / 60);
            var summary = $"{recent + moves.Count} moves were detected within {minutes} minute(s) in replication set '{set.Name}', more than the bulk-change threshold of {set.BulkChangeThreshold}. {held} of them are waiting. Review and approve before the destination is reorganised.";
            Db.Exec("UPDATE approval SET summary=?, items=? WHERE id=?", summary, held, approval);
            var conflict = Store.AddConflict(ConflictKind.BulkChangeApproval, set.Id, null, null, approval, summary, new { approvalId = approval, moves = held });
            Db.Exec("UPDATE conflict SET summary=? WHERE id=?", summary, conflict);
        }
        return queued;
    }

    /// <summary>
    /// An item that is in scope, present and classified, with no destination copy and no operation, must not stay
    /// that way: its upload was cancelled when it flapped out of a listing, its folder was unmapped and mapped
    /// again, or planning it was interrupted. It is marked as wanting an upload again. The one exception is an
    /// upload a person cancelled or dismissed: that occurrence is recorded as declined and left out on purpose.
    /// </summary>
    private void Sweep(Pass pass)
    {
        var set = pass.Set;
        var strays = Db.Query($"""
            SELECT {Store.ItemColsOf("i")} FROM tracked_item i WHERE i.set_id=? AND i.state=0 AND i.classified=1 AND i.disposition=0 AND i.upload_wanted=0
              AND NOT EXISTS (SELECT 1 FROM binding b WHERE b.tracked_item_id=i.id)
              AND NOT EXISTS (SELECT 1 FROM operation o WHERE o.tracked_item_id=i.id AND o.kind=0 AND o.state IN (0,1,2,4,5,6))
            """, Store.MapItem, set.Id);
        if (strays.Count == 0) return;
        var accounts = Store.SourceAccounts().Select(a => a.Id).ToHashSet();
        Db.Tx(() =>
        {
            foreach (var item in strays)
            {
                var f = pass.Folder(item.FolderId);
                // Not in scope: the folder is gone or unmapped, or its account was removed (an upload could only be cancelled again).
                if (f is not { Present: true } || !accounts.Contains(f.AccountId) || ctx.Mapping.Resolve(set.Id, EngineContext.ToRef(f)) == null) continue;
                var last = Db.QueryOne("SELECT id,state,reason FROM operation WHERE tracked_item_id=? AND kind=? ORDER BY id DESC LIMIT 1", r => new OpBrief(r.L(0), r.E<OperationState>(1), r.SN(2)), item.Id, OperationKind.Upload);
                if (last?.State == OperationState.Cancelled && Store.IsEngineerDecision(last.Reason)) Decline(item.Id, last.Reason!);
                else Db.Exec("UPDATE tracked_item SET upload_wanted=1 WHERE id=?", item.Id);
            }
        });
    }

    /// <summary>
    /// An upload a person cancelled through the control channel: its source occurrence is recorded as declined on
    /// the next pass, unless an upload for it was queued again afterwards.
    /// </summary>
    private void DeclineCancelledUploads(ReplicationSet set)
    {
        // The reasons are written into the statement, as they are in the index made for exactly these rows: the
        // look costs as much as there are uploads cancelled by a person, not as much as there are operations.
        var cancelled = Db.Query($"""
            SELECT o.tracked_item_id, o.reason FROM operation o INDEXED BY ix_operation_declined
            JOIN tracked_item i ON i.id=o.tracked_item_id AND i.state=0 AND i.disposition=0
            WHERE o.set_id=? AND o.kind=0 AND o.state=7 AND o.reason IN ('{Store.CancelledByEngineer}', '{Store.KeptByEngineer}')
              AND NOT EXISTS (SELECT 1 FROM operation n WHERE n.tracked_item_id=o.tracked_item_id AND n.kind=0 AND n.id>o.id)
              AND NOT EXISTS (SELECT 1 FROM binding b WHERE b.tracked_item_id=o.tracked_item_id)
            """, r => (ItemId: r.L(0), Reason: r.S(1)), set.Id);
        foreach (var c in cancelled) Decline(c.ItemId, c.Reason);
    }

    private void Decline(long itemId, string decision) =>
        Db.Exec("UPDATE tracked_item SET disposition=?, upload_wanted=0, reason=? WHERE id=?", Disposition.Declined, $"Left out by an engineer's decision ({decision}).", itemId);

    /// <summary>Queue uploads that were waiting: live mail always, historical mail while the set's queue has room.</summary>
    private void DrainWanted(Pass pass)
    {
        var set = pass.Set;
        var waiting = Db.Query($"SELECT {Store.ItemCols} FROM tracked_item WHERE set_id=? AND upload_wanted=1 AND state=0 AND lane<>?", Store.MapItem, set.Id, Lane.Historical);
        if (pass.Room > 0)
            waiting.AddRange(Db.Query($"SELECT {Store.ItemCols} FROM tracked_item WHERE set_id=? AND upload_wanted=1 AND state=0 AND lane=? ORDER BY received DESC LIMIT ?", Store.MapItem, set.Id, Lane.Historical, pass.Room));
        foreach (var page in waiting.Chunk(2000))
            Db.Tx(() =>
            {
                foreach (var item in page)
                {
                    if (item.Lane == Lane.Historical && pass.Room <= 0) break;
                    if (item.Classified && Store.BindingForItem(item.Id) == null && PlanUpload(pass, item, reason: "upload to mapped folder (queued when the queue had room, or planned again)")) pass.Planned++;
                    // Whatever happened (queued, a live operation already exists, no longer in scope), it is no longer waiting.
                    Db.Exec("UPDATE tracked_item SET upload_wanted=0 WHERE id=?", item.Id);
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
            SELECT {Store.ItemColsOf("v")} FROM tracked_item v WHERE v.set_id=? AND v.state=1 AND v.vanished_at<=?
              AND NOT EXISTS (SELECT 1 FROM tracked_item c WHERE c.set_id=v.set_id AND c.corr_key=v.corr_key AND c.classified=0 AND c.state=0)
            """, Store.MapItem, set.Id, cutoff);
        if (rows.Count == 0) return 0;
        Db.Tx(() =>
        {
            foreach (var v in rows)
            {
                Db.Exec("UPDATE tracked_item SET state=?, departed_at=?, upload_wanted=0, reason=IFNULL(reason,'') || ' Left the monitored scope; destination copy retained.' WHERE id=?", ItemState.Departed, Store.Now, v.Id);
                CancelPending(v.Id, "source left the monitored scope before upload");
                var b = Store.BindingForItem(v.Id);
                if (b != null) Store.AddEvidence(b.Id, "source-departed", "source occurrence no longer in any monitored folder; destination retained");
            }
        });
        return rows.Count;
    }

    /// <summary>
    /// A mapping that does not monitor is complete once its snapshot is closed and every in-scope item of it has
    /// a destination copy. The time is recorded once.
    /// </summary>
    private void CloseCompletedSnapshots(ReplicationSet set)
    {
        foreach (var m in ctx.Mappings.Where(m => m.SetId == set.Id && (m.History == HistoryMode.HistoricalOnly || !m.Monitor)))
        {
            var open = Db.Scalar<long>("SELECT COUNT(*) FROM mapping WHERE id=? AND snapshot_at IS NOT NULL AND completed_at IS NULL", m.Id) > 0;
            if (!open) continue;
            var folders = Store.Folders(m.SourceAccountId).Where(f => f.Present && ctx.Mapping.Resolve(set.Id, EngineContext.ToRef(f))?.Mapping.Id == m.Id).Select(f => f.Id).ToList();
            long outstanding = 0;
            foreach (var chunk in folders.Chunk(200))
                outstanding += Db.Scalar<long>($"""
                    SELECT COUNT(*) FROM tracked_item i WHERE i.set_id=? AND i.folder_id IN ({string.Join(",", chunk)}) AND i.state=0 AND i.disposition=0
                      AND NOT EXISTS (SELECT 1 FROM binding b WHERE b.tracked_item_id=i.id)
                    """, set.Id);
            if (outstanding == 0) Db.Exec("UPDATE mapping SET completed_at=? WHERE id=? AND completed_at IS NULL", Store.Now, m.Id);
        }
    }

    /// <summary>
    /// Full Mirror only: propose (never perform) soft deletion for owned copies whose source message was seen to be
    /// gone by a complete listing of its folder, on a source where that means something, once the grace period has
    /// passed and every folder of the source account has been completely scanned since. Mail that merely stopped
    /// being offered (POP3) and mail in a folder that can no longer be seen never qualifies.
    /// </summary>
    public int ProposeSoftDeletes()
    {
        var total = 0;
        foreach (var set in Store.Sets().Where(s => s.Enabled && !s.Paused && s.Policy == ReplicationPolicy.FullMirror && s.Switches.DeletionHandling))
        {
            var cutoff = ctx.Now.AddHours(-set.SoftDeleteGraceHours);
            var rows = Db.Query($"""
                SELECT {Store.ItemColsOf("i")} FROM tracked_item i
                JOIN binding b ON b.tracked_item_id=i.id AND b.ownership=? AND b.state=?
                JOIN source_folder f ON f.id=i.folder_id AND f.present=1
                WHERE i.set_id=? AND i.state=2 AND i.departed_at<=? AND i.departure_cause=?
                  AND NOT EXISTS (SELECT 1 FROM operation o WHERE o.tracked_item_id=i.id AND o.kind=?)
                  AND NOT EXISTS (SELECT 1 FROM source_folder g WHERE g.account_id=f.account_id AND g.present=1 AND (g.last_complete_started IS NULL OR g.last_complete_started < i.departed_at)
                                  AND EXISTS (SELECT 1 FROM set_folder sf WHERE sf.folder_id=g.id AND sf.set_id=i.set_id))
                """, Store.MapItem, Ownership.Created, BindingState.Active, set.Id, cutoff, DepartureCause.AbsentFromCompleteListing, OperationKind.SoftDelete);
            // Second guard, independent of what was recorded: the account as it is configured now must be one
            // whose listings prove absence.
            var meaningful = new Dictionary<long, bool>();
            var items = rows.Where(i => meaningful.TryGetValue(i.FolderId, out var ok) ? ok : meaningful[i.FolderId] = AbsenceIsMeaningful(Store.Folder(i.FolderId)?.AccountId)).ToList();
            if (items.Count == 0) continue;
            Db.Tx(() =>
            {
                var summary = $"{items.Count} migrated message(s) in replication set '{set.Name}' no longer exist in any monitored source folder and the {set.SoftDeleteGraceHours}-hour grace period has passed. Approve to move their Microsoft 365 copies to Deleted Items (recoverable). Nothing is purged.";
                var approval = Db.Insert("INSERT INTO approval(kind,set_id,created,summary,items) VALUES('soft-delete',?,?,?,?)", set.Id, Store.Now, summary, items.Count);
                foreach (var item in items)
                {
                    var b = Store.BindingForItem(item.Id)!;
                    Store.Enqueue(OperationKind.SoftDelete, item, b.MailboxId, Lane.Move, set.Revision, b.Path, null, "source deleted; awaiting approval", b.Id, OperationState.Blocked, approval);
                }
                Store.AddConflict(ConflictKind.SoftDeleteApproval, set.Id, null, null, approval, summary, new { approvalId = approval, items = items.Count });
            });
            total += items.Count;
        }
        return total;
    }

    private bool AbsenceIsMeaningful(string? accountId)
    {
        var account = accountId == null ? null : Store.SourceAccount(accountId);
        if (account == null || account.Kind == SourceKind.Pop3) return false;
        try { return ctx.Source(account).Capabilities.DisappearanceIsMeaningful; }
        catch (Exception ex) when (ex is not OperationCanceledException) { return false; }   // unknown is not proof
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
                : Db.Exec("UPDATE operation SET state=?, updated=?, reason=? WHERE approval_id=? AND state=?", OperationState.Cancelled, Store.Now, Store.RejectedByEngineer, approvalId, OperationState.Blocked);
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
            PlanUpload(NewPass(set), item, Lane.Live);
            Store.CloseConflict(conflictId, ConflictStatus.Resolved, "copy", reason, actor);
        });
    }

    /// <summary>
    /// Engineer decision on an operation frozen for review (possible existing match, or a write with an unknown
    /// outcome). <paramref name="proceed"/> releases the operation: a held upload is sent as a new copy.
    /// Otherwise the operation is cancelled and the destination is left exactly as it is; the source occurrence
    /// of a dismissed upload is recorded as declined, so it is not planned again. A frozen move can only be
    /// cancelled: it is never re-sent on a guess.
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
            else
            {
                Store.SetOpState(op.Id, OperationState.Cancelled, Store.KeptByEngineer);
                if (op.Kind == OperationKind.Upload) Decline(op.ItemId, Store.KeptByEngineer);
            }
        });
        return true;
    }
}
