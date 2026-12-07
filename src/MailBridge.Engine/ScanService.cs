using MailBridge.Core;
using MailBridge.Core.Mappings;
using MailBridge.Storage;

namespace MailBridge.Engine;

public sealed record ScanOutcome(bool Ran, bool Complete, int Added, int Vanished, string? Error);

/// <summary>
/// Reads source folders (metadata only) and turns each listing into durable observations:
/// additions become unclassified tracked items, disappearances mark items as vanished.
/// It never decides what a change means; that is the correlator's job.
/// </summary>
public sealed class ScanService(EngineContext ctx)
{
    private Store Store => ctx.Store;

    /// <summary>Folder discovery for one account. A successful discovery is a complete view of which folders exist.</summary>
    public async Task DiscoverAsync(SourceAccount account, CancellationToken ct)
    {
        var connector = ctx.Source(account);
        var folders = await connector.ListFoldersAsync(ct);
        var before = ctx.Mapping;
        var (added, renamed, missing) = Store.UpsertFolders(account.Id, folders);
        if (added.Count + renamed.Count + missing.Count > 0) ctx.InvalidateMapping();

        foreach (var (was, newPath) in renamed)
        {
            Store.Activity(account.Name, newPath, "folder-renamed", "observed", detail: $"was '{was.Path}'");
            HandleRename(account, was, newPath, before);
        }
        foreach (var gone in missing)
        {
            // The folder is gone from a successful, complete folder listing. Its items are "vanished": they can
            // be matched as moves if they reappear elsewhere; otherwise they depart and their targets are retained.
            var now = Store.Now;
            var n = Store.Db.Exec("UPDATE tracked_item SET state=?, vanished_at=?, reason='source folder no longer exists' WHERE folder_id=? AND state=?", ItemState.Vanished, now, gone.Id, ItemState.Present);
            Store.Activity(account.Name, gone.Path, "folder-missing", "observed", detail: $"{n} tracked item(s) marked vanished; destination copies are kept");
        }
        foreach (var f in added) Store.Activity(account.Name, f.Path, "folder-discovered", "observed");

        var mapped = Store.Folders(account.Id).Where(f => f.Present && ctx.TargetsFor(f, includePaused: true).Count > 0).Select(f => f.ProviderId).ToList();
        if (connector.Capabilities.PushHints && mapped.Count > 0) await connector.SubscribeAsync(mapped, ct);
        Store.SetMeta("discovered:" + account.Id, Store.Now.ToString());
        Store.Db.Exec("DELETE FROM meta WHERE key=?", "rediscover:" + account.Id);
    }

    private void HandleRename(SourceAccount account, FolderRow was, string newPath, MappingEngine before)
    {
        var after = ctx.Mapping;
        foreach (var set in Store.Sets().Where(s => s.Enabled))
        {
            var oldTarget = before.Resolve(set.Id, EngineContext.ToRef(was));
            var newTarget = after.Resolve(set.Id, new SourceFolderRef(was.AccountId, was.ProviderId, newPath, was.Special));
            if (oldTarget == null || newTarget == null) continue;
            if (oldTarget.TargetMailboxId == newTarget.TargetMailboxId && PathUtil.Equal(oldTarget.TargetPath, newTarget.TargetPath)) continue;
            var owned = Store.Db.Scalar<long>("""
                SELECT COUNT(*) FROM binding b JOIN tracked_item i ON i.id=b.tracked_item_id
                WHERE i.set_id=? AND i.folder_id=? AND b.ownership=? AND b.state=?
                """, set.Id, was.Id, Ownership.Created, BindingState.Active);
            var summary = $"Source folder '{was.Path}' is now '{newPath}'. Its destination changes from '{oldTarget.TargetPath}' to '{newTarget.TargetPath}'. {owned} migrated item(s) are in the old destination folder.";
            if (set.Switches.FolderRenames && set.Policy != ReplicationPolicy.CopyOnly && owned > 0)
            {
                // Never rename the destination folder itself: it may hold unrelated mail. Owned items are moved
                // one by one into the new path, and only after the engineer approves the previewed batch.
                Store.Db.Tx(() =>
                {
                    var approval = Store.Db.Insert("INSERT INTO approval(kind,set_id,created,summary,items) VALUES('folder-restructure',?,?,?,?)", set.Id, Store.Now, summary, owned);
                    var items = Store.Db.Query($"SELECT {Store.ItemCols.Split(',').Select(c => "i." + c).Aggregate((a, b) => a + "," + b)} FROM tracked_item i JOIN binding b ON b.tracked_item_id=i.id WHERE i.set_id=? AND i.folder_id=? AND i.state=0 AND b.ownership=? AND b.state=?",
                        Store.MapItem, set.Id, was.Id, Ownership.Created, BindingState.Active);
                    foreach (var item in items)
                        Store.Enqueue(OperationKind.Move, item, newTarget.TargetMailboxId, Lane.Move, set.Revision, oldTarget.TargetPath, newTarget.TargetPath,
                            "source folder renamed; awaiting approval", state: OperationState.Blocked, approvalId: approval);
                    Store.AddConflict(ConflictKind.FolderRestructure, set.Id, null, null, approval, summary, new { approvalId = approval, from = oldTarget.TargetPath, to = newTarget.TargetPath, items = owned });
                });
            }
            else
            {
                Store.RaiseIssue(IssueSeverity.Info, "folder-renamed", $"{set.Id}:{was.Id}", summary + " Existing destination items stay where they are; new mail goes to the new path.",
                    "Enable 'Folder renames' for the replication set if destination items should follow, then review the preview.");
            }
        }
    }

    /// <summary>Cheap poll: skip the listing when the provider can prove nothing changed.</summary>
    public async Task<ScanOutcome> PollFolderAsync(SourceAccount account, FolderRow folder, CancellationToken ct)
    {
        var connector = ctx.Source(account);
        if (connector is IChangeTokenProvider tokens && folder.StatusToken != null && folder.LastCompleteStarted != null && !folder.Hint)
        {
            var started = ctx.Now;
            var startSeq = Store.NextSeq();
            string? token;
            try { token = await tokens.GetChangeTokenAsync(folder.ProviderId, ct); }
            catch (Exception ex) when (ex is not OperationCanceledException) { return Fail(folder, ex); }
            if (token != null && token == folder.StatusToken)
            {
                // Same item set as the last complete listing: every tracked item is confirmed present as of now.
                Store.Db.Exec("UPDATE source_folder SET last_scan_started=?, last_complete_started=?, last_complete_finished=?, start_seq=?, finish_seq=?, last_error=NULL WHERE id=?", started, started, ctx.Now, startSeq, Store.NextSeq(), folder.Id);
                return new ScanOutcome(true, true, 0, 0, null);
            }
        }
        return await ScanFolderAsync(account, folder, "poll", ct);
    }

    private ScanOutcome Fail(FolderRow folder, Exception ex)
    {
        // Unknown is unknown: record the failure, change no item state, infer nothing.
        Store.Db.Exec("UPDATE source_folder SET last_error=? WHERE id=?", Describe(ex), folder.Id);
        return new ScanOutcome(false, false, 0, 0, Describe(ex));
    }

    public static string Describe(Exception ex) => $"{ex.GetType().Name}: {ex.Message}";

    public async Task<ScanOutcome> ScanFolderAsync(SourceAccount account, FolderRow folder, string kind, CancellationToken ct)
    {
        var targets = ctx.TargetsFor(folder);
        if (targets.Count == 0) return new ScanOutcome(false, false, 0, 0, null);
        var connector = ctx.Source(account);
        var started = ctx.Now;
        var startSeq = Store.NextSeq();
        var gen = Store.Db.Insert("INSERT INTO scan(folder_id,kind,started) VALUES(?,?,?)", folder.Id, kind, started);
        Store.Db.Exec("UPDATE source_folder SET last_scan_started=?, hint=0 WHERE id=?", started, folder.Id);

        FolderListing listing;
        Dictionary<string, SourceItemMeta> metas;
        string? token = null;
        bool epochChanged;
        try
        {
            if (connector is IChangeTokenProvider tokens) token = await tokens.GetChangeTokenAsync(folder.ProviderId, ct);
            listing = await connector.ListItemsAsync(folder.ProviderId, ct);
            epochChanged = folder.Epoch != null && folder.Epoch != listing.Epoch;

            // Metadata is fetched only for identifiers some set has not seen yet (or all, after an epoch reset).
            HashSet<string> need;
            if (epochChanged) need = listing.Items.Keys.ToHashSet();
            else
            {
                need = [];
                foreach (var (set, _) in targets)
                {
                    var known = Store.Db.Query("SELECT item_id FROM tracked_item WHERE set_id=? AND folder_id=? AND state IN (0,1)", r => r.S(0), set.Id, folder.Id).ToHashSet();
                    foreach (var id in listing.Items.Keys) if (!known.Contains(id)) need.Add(id);
                }
            }
            metas = new Dictionary<string, SourceItemMeta>(need.Count);
            foreach (var page in need.Chunk(500))
            {
                ct.ThrowIfCancellationRequested();
                foreach (var m in await connector.FetchMetadataAsync(folder.ProviderId, page, ct)) metas[m.ItemId] = m;
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Store.Db.Exec("UPDATE scan SET finished=?, error=? WHERE id=?", ctx.Now, Describe(ex), gen);
            Store.Db.Exec("UPDATE source_folder SET hint=1 WHERE id=?", folder.Id);
            Fail(folder, ex);
            throw;
        }

        var finished = ctx.Now;
        var finishSeq = Store.NextSeq();
        int added = 0, vanished = 0;
        var logSubjects = ctx.Settings.LogSubjects;
        Store.Db.Tx(() =>
        {
            foreach (var (set, target) in targets)
            {
                var (a, v) = ApplyToSet(set, target, folder, connector.Capabilities, listing, metas, gen, finished, finishSeq, epochChanged, logSubjects);
                added += a; vanished += v;
            }
            if (listing.Complete)
                Store.Db.Exec("UPDATE source_folder SET epoch=?, status_token=?, last_complete_started=?, last_complete_finished=?, start_seq=?, finish_seq=?, last_error=NULL, item_count=? WHERE id=?",
                    listing.Epoch, token, started, finished, startSeq, finishSeq, listing.Items.Count, folder.Id);
            else
                Store.Db.Exec("UPDATE source_folder SET last_error=?, hint=1 WHERE id=?", "Incomplete listing: " + (listing.IncompleteReason ?? "provider could not enumerate the whole folder"), folder.Id);
            Store.Db.Exec("UPDATE scan SET finished=?, complete=?, items=?, added=?, vanished=? WHERE id=?", finished, listing.Complete, listing.Items.Count, added, vanished, gen);
        });
        if (added + vanished > 0)
            Store.Activity(account.Name, folder.Path, "scan", listing.Complete ? "complete" : "partial", (long)(finished - started).TotalMilliseconds, detail: $"{added} new, {vanished} no longer present, {listing.Items.Count} total");
        return new ScanOutcome(true, listing.Complete, added, vanished, null);
    }

    private (int Added, int Vanished) ApplyToSet(ReplicationSet set, ResolvedTarget target, FolderRow folder, SourceCapabilities caps, FolderListing listing,
        Dictionary<string, SourceItemMeta> metas, long gen, DateTimeOffset finished, long finishSeq, bool epochChanged, bool logSubjects)
    {
        var db = Store.Db;
        var mapping = target.Mapping;
        var firstInventory = db.Scalar<long?>("SELECT inventoried_at FROM set_folder WHERE set_id=? AND folder_id=?", set.Id, folder.Id) == null;
        var baseline = Database.Date(db.Scalar<long?>("SELECT baseline_at FROM mapping WHERE id=?", mapping.Id));
        if (baseline == null)
        {
            baseline = finished;
            db.Exec("UPDATE mapping SET baseline_at=? WHERE id=?", finished, mapping.Id);
        }

        var existing = db.Query("SELECT id,item_id,state,flags,corr_key FROM tracked_item WHERE set_id=? AND folder_id=? AND state IN (0,1)",
            r => (Id: r.L(0), ItemId: r.S(1), State: r.E<ItemState>(2), Flags: (MailFlags)r.I(3), Key: r.S(4)), set.Id, folder.Id);
        int added = 0, vanished = 0;
        var seenExisting = new HashSet<long>();

        if (epochChanged)
        {
            // Every identifier of the folder is void. Re-identify tracked items by correlation key, preserving
            // multiplicity; nothing is fabricated: unmatched old rows vanish, unmatched new rows are new observations.
            db.Exec("UPDATE tracked_item SET item_id='~'||id WHERE set_id=? AND folder_id=? AND state IN (0,1)", set.Id, folder.Id);
            var byKey = existing.GroupBy(e => e.Key).ToDictionary(g => g.Key, g => new Queue<(long Id, string ItemId, ItemState State, MailFlags Flags, string Key)>(g.OrderBy(e => e.Id)));
            foreach (var (itemId, flags) in listing.Items)
            {
                if (!metas.TryGetValue(itemId, out var meta)) continue;
                if (byKey.TryGetValue(meta.CorrelationKey, out var q) && q.Count > 0)
                {
                    var e = q.Dequeue();
                    seenExisting.Add(e.Id);
                    db.Exec("UPDATE tracked_item SET item_id=?, state=?, vanished_at=NULL, flags=?, last_gen=? WHERE id=?", itemId, ItemState.Present, flags, gen, e.Id);
                }
                else { Insert(meta, flags); added++; }
            }
            db.Exec("INSERT INTO observation(at,gen,set_id,folder_id,item_id,kind,detail) VALUES(?,?,?,?,'*','epoch-reset',?)", finished, gen, set.Id, folder.Id, $"identifier epoch changed from {folder.Epoch} to {listing.Epoch}; {seenExisting.Count} item(s) re-identified");
        }
        else
        {
            var byId = existing.ToDictionary(e => e.ItemId);
            foreach (var (itemId, flags) in listing.Items)
            {
                if (byId.TryGetValue(itemId, out var e))
                {
                    seenExisting.Add(e.Id);
                    if (e.State == ItemState.Vanished)
                    {
                        db.Exec("UPDATE tracked_item SET state=?, vanished_at=NULL, flags=?, last_gen=?, reason='reappeared at the same location' WHERE id=?", ItemState.Present, flags, gen, e.Id);
                        db.Exec("INSERT INTO observation(at,gen,set_id,folder_id,item_id,kind,tracked_item_id) VALUES(?,?,?,?,?,'reappeared',?)", finished, gen, set.Id, folder.Id, itemId, e.Id);
                    }
                    else if (e.Flags != flags)
                    {
                        db.Exec("UPDATE tracked_item SET flags=? WHERE id=?", flags, e.Id);
                        if (set.Switches.ReadState || set.Switches.Flags) PlanFlagSync(set, e.Id, target);
                    }
                }
                else if (metas.TryGetValue(itemId, out var meta)) { Insert(meta, flags); added++; }
            }
        }

        if (listing.Complete)
        {
            foreach (var e in existing)
            {
                if (seenExisting.Contains(e.Id) || e.State != ItemState.Present) continue;
                vanished++;
                if (caps.DisappearanceIsMeaningful)
                    db.Exec("UPDATE tracked_item SET state=?, vanished_at=? WHERE id=?", ItemState.Vanished, finished, e.Id);
                else
                    // POP3: the server no longer lists it (retention, another client). That says nothing about deletion.
                    db.Exec("UPDATE tracked_item SET state=?, vanished_at=?, departed_at=?, reason='no longer offered by the POP3 server; not treated as a deletion' WHERE id=?", ItemState.Departed, finished, finished, e.Id);
                db.Exec("INSERT INTO observation(at,gen,set_id,folder_id,item_id,kind,tracked_item_id) VALUES(?,?,?,?,?,'vanished',?)", finished, gen, set.Id, folder.Id, e.ItemId, e.Id);
            }
            if (firstInventory) db.Exec("INSERT OR IGNORE INTO set_folder(set_id,folder_id,inventoried_at) VALUES(?,?,?)", set.Id, folder.Id, finished);
        }
        return (added, vanished);

        void Insert(SourceItemMeta meta, MailFlags flags)
        {
            var disposition = Disposition.None;
            var lane = firstInventory ? Lane.Historical : Lane.Live;
            if (firstInventory)
            {
                if (mapping.History == HistoryMode.NewMailOnly && folder.FirstSeen <= baseline && (meta.ReceivedDate == null || meta.ReceivedDate < baseline))
                    disposition = Disposition.Baseline;
            }
            else if (mapping.History == HistoryMode.HistoricalOnly || !mapping.Monitor)
                disposition = Disposition.AfterSnapshot;
            if (disposition == Disposition.None && !MappingEngine.InDateRange(mapping, meta.ReceivedDate ?? meta.HeaderDate))
                disposition = Disposition.OutsideDateRange;

            var id = db.Insert("""
                INSERT INTO tracked_item(set_id,folder_id,item_id,corr_key,corr_strong,header_fp,message_id,size,received,header_date,flags,body_available,state,classified,disposition,lane,observed_at,observed_seq,first_gen,last_gen,subject)
                VALUES(?,?,?,?,?,?,?,?,?,?,?,?,?,0,?,?,?,?,?,?,?)
                """, set.Id, folder.Id, meta.ItemId, meta.CorrelationKey, meta.CorrelationStrong, meta.HeaderFingerprint, meta.MessageId, meta.Size, meta.ReceivedDate, meta.HeaderDate,
                flags, meta.BodyAvailable, ItemState.Present, disposition, lane, finished, finishSeq, gen, gen, logSubjects ? meta.Subject : null);
            db.Exec("INSERT INTO observation(at,gen,set_id,folder_id,item_id,kind,tracked_item_id) VALUES(?,?,?,?,?,'added',?)", finished, gen, set.Id, folder.Id, meta.ItemId, id);
        }
    }

    private void PlanFlagSync(ReplicationSet set, long itemId, ResolvedTarget target)
    {
        var item = Store.Item(itemId);
        var binding = Store.BindingForItem(itemId);
        if (item == null || binding is not { Ownership: Ownership.Created, State: BindingState.Active }) return;
        Store.Enqueue(OperationKind.SyncFlags, item, binding.MailboxId, Lane.Live, set.Revision, binding.Path, binding.Path, "source read/flag state changed", binding.Id);
    }
}
