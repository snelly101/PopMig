using MailBridge.Core;
using MailBridge.Core.Mappings;
using MailBridge.Storage;

namespace MailBridge.Engine;

/// <param name="Error">Set when the folder could not be listed. The scan then did not run, the request for it stands, and nothing was concluded.</param>
/// <param name="ErrorClass">The <see cref="Core.ErrorClass"/> of that failure.</param>
public sealed record ScanOutcome(bool Ran, bool Complete, int Added, int Vanished, string? Error, string? ErrorClass = null);

/// <summary>
/// Reads source folders (metadata only) and turns each listing into durable observations:
/// additions become unclassified tracked items, disappearances mark items as vanished.
/// It never decides what a change means; that is the correlator's job.
/// </summary>
public sealed class ScanService(EngineContext ctx)
{
    /// <summary>Items whose metadata is fetched and recorded together. Each page is committed before the next is fetched.</summary>
    public const int MetadataPage = 500;

    private Store Store => ctx.Store;

    /// <summary>Folder discovery for one account. A successful discovery is a complete view of which folders exist.</summary>
    public async Task DiscoverAsync(SourceAccount account, CancellationToken ct)
    {
        var gate = ctx.LockFor("discover:" + account.Id);
        await gate.WaitAsync(ct);
        try
        {
            var connector = ctx.Source(account);
            // Taken before the folders are asked for: whatever is discovered was there after this position.
            var discoverySeq = Store.NextSeq();
            var folders = await connector.ListFoldersAsync(ct);
            var before = ctx.Mapping;
            var known = Store.Folders(account.Id);
            var (added, renamed, missing) = Store.UpsertFolders(account.Id, folders);
            var listed = folders.Select(f => f.FolderId).ToHashSet();
            var returned = known.Where(f => !f.Present && listed.Contains(f.ProviderId)).ToList();
            var selectableNow = folders.GroupBy(f => f.FolderId).ToDictionary(g => g.Key, g => g.Last().Selectable);
            var selectableChanged = known.Any(k => selectableNow.TryGetValue(k.ProviderId, out var selectable) && selectable != k.Selectable);
            if (added.Count + renamed.Count + missing.Count + returned.Count > 0 || selectableChanged) ctx.InvalidateMapping();

            foreach (var (was, newPath) in renamed)
            {
                Store.Activity(account.Name, newPath, "folder-renamed", "observed", detail: $"was '{was.Path}'");
                HandleRename(account, was, newPath, before);
            }
            foreach (var gone in missing)
            {
                // The folder is no longer in a successful folder listing: deleted, hidden, or permission to it was
                // lost. What happened to its items is unknown. They can still be matched as moves if they reappear
                // elsewhere; otherwise their destination copies are kept. The recorded cause keeps them out of every
                // deletion proposal, whatever the policy.
                var now = Store.Now;
                var n = Store.Db.Exec("UPDATE tracked_item SET state=?, vanished_at=?, departure_cause=?, reason='source folder is no longer visible; what happened to the item is unknown' WHERE folder_id=? AND state=?",
                    ItemState.Vanished, now, DepartureCause.FolderLost, gone.Id, ItemState.Present);
                Store.Activity(account.Name, gone.Path, "folder-missing", "observed", detail: $"{n} tracked item(s) marked as unknown; destination copies are kept");
                var mapped = Store.Sets().Any(s => s.Enabled && before.Resolve(s.Id, EngineContext.ToRef(gone)) != null);
                if (n > 0 && mapped)
                    Store.RaiseIssue(IssueSeverity.Error, "source-folder-missing", FolderScope(gone),
                        $"Source folder '{gone.Path}' of '{account.Name}' is no longer listed by the account. It may have been deleted, or access to it may have been lost. Its {n} migrated message(s) stay in Microsoft 365: nothing is moved or deleted, because the folder can no longer be read.",
                        "Check the folder and its permissions at the source. Monitoring of it resumes by itself when it is listed again. If it was removed on purpose, acknowledge this message.");
            }
            foreach (var back in returned)
            {
                Store.Db.Exec("UPDATE source_folder SET hint=1 WHERE id=?", back.Id);
                Store.ResolveIssues("source-folder-missing", FolderScope(back));
                Store.Activity(account.Name, back.Path, "folder-returned", "observed", detail: "listed again; it will be scanned completely");
            }
            foreach (var f in added) Store.Activity(account.Name, f.Path, "folder-discovered", "observed");

            var subscribe = Store.Folders(account.Id).Where(f => f.Present && ctx.TargetsFor(f, includePaused: true).Count > 0).Select(f => f.ProviderId).ToList();
            if (connector.Capabilities.PushHints && subscribe.Count > 0) await connector.SubscribeAsync(subscribe, ct);
            Store.SetMeta("discovered:" + account.Id, Store.Now.ToString());
            Store.SetMeta(EngineContext.DiscoveredSeqKey(account.Id), discoverySeq.ToString());
            Store.Db.Exec("DELETE FROM meta WHERE key=?", "rediscover:" + account.Id);
        }
        finally { gate.Release(); }
    }

    /// <summary>
    /// Look for departed messages in the folders outside a replication set's selection (<see cref="EngineContext.FoldersOutside"/>),
    /// by correlation key. A message that left the mapped folders and is found there was moved out of the
    /// selection: it is recorded as such and is never proposed for deletion. For the others the result says
    /// whether every one of those folders could be read completely, because only then is "in no other folder"
    /// known. The folders are read like any other (listing and metadata, never content); nothing about the
    /// mail in them is stored. When an account cannot be asked at all, nothing is concluded and the look is
    /// made again later. Returns the number of messages a conclusion was recorded for.
    /// </summary>
    public async Task<int> LookElsewhereAsync(ReplicationSet set, IReadOnlyList<ItemRow> departed, CancellationToken ct)
    {
        if (departed.Count == 0) return 0;
        var keys = departed.Select(i => i.CorrKey).ToHashSet();
        var found = new Dictionary<string, FolderRow>();
        var accounts = new Dictionary<string, SourceAccount>();
        foreach (var id in ctx.AccountsOf(set.Id))
        {
            // An account that cannot be asked now leaves the question open for all of them.
            if (Store.SourceAccount(id) is not { Enabled: true } account || ctx.SourceBreaker(id).Blocks(ctx.Now)) return 0;
            accounts[id] = account;
        }
        var outside = ctx.FoldersOutside(set.Id);
        bool everythingRead = true, asked = true;
        (SourceAccount Account, string Class, string Message)? refused = null;
        var unreadable = new List<string>();
        var read = 0;
        foreach (var folder in outside)
        {
            if (found.Count == keys.Count) break;                // each of them has been found somewhere: no need to read on
            var account = accounts[folder.AccountId];
            var gate = ctx.LockFor("scan:" + folder.Id);
            await gate.WaitAsync(ct);
            try
            {
                var connector = ctx.Source(account);
                var listing = await connector.ListItemsAsync(folder.ProviderId, ct);
                if (!listing.Complete) everythingRead = false;
                foreach (var page in listing.Items.Keys.Chunk(MetadataPage))
                {
                    ct.ThrowIfCancellationRequested();
                    foreach (var meta in await connector.FetchMetadataAsync(folder.ProviderId, page, ct))
                        if (keys.Contains(meta.CorrelationKey)) found.TryAdd(meta.CorrelationKey, folder);
                }
                read++;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                var cls = ErrorClass.Classify(ex);
                ctx.Log.Write("warn", $"folder {folder.Id} outside the selection could not be read [{cls}]: {ex.GetType().Name}");
                if (cls is ErrorClass.Auth or ErrorClass.Throttled)
                {
                    // The account itself refuses. What was found stands; nothing else is concluded now, and the look
                    // waits (see below). The account's own breaker is left to the account cycle: an optional look
                    // outside the selection must never stop the mapped folders from being read.
                    asked = false;
                    refused = (account, cls, ex.Message);
                    break;
                }
                // Anything else (a time-out, a protocol error, a folder that has gone) concerns this folder only:
                // what it holds is not known, and the other folders are still read.
                everythingRead = false;
                unreadable.Add(folder.Path);
            }
            finally { gate.Release(); }
        }

        return Store.Db.Tx(() =>
        {
            var recorded = 0;
            foreach (var item in departed)
            {
                if (found.TryGetValue(item.CorrKey, out var where))
                {
                    if (Store.Db.Exec("UPDATE tracked_item SET departure_cause=?, reason=? WHERE id=? AND state=?", DepartureCause.MovedOutsideSelection,
                            $"Found in '{where.Path}', a folder that is not mapped: moved out of the selection, not deleted. Destination copy retained.", item.Id, ItemState.Departed) == 0) continue;
                    if (Store.BindingForItem(item.Id) is { } binding)
                        Store.AddEvidence(binding.Id, "source-moved-out", $"the source message is in '{where.Path}', a folder outside the selection; this is not a deletion and the destination copy is retained");
                    recorded++;
                }
                else if (asked)
                    recorded += Store.Db.Exec("UPDATE tracked_item SET elsewhere=? WHERE id=? AND state=? AND elsewhere=?",
                        everythingRead ? SeenElsewhere.InNoOtherFolder : SeenElsewhere.NotKnown, item.Id, ItemState.Departed, SeenElsewhere.NotLookedFor);
            }
            var deferredKey = EngineContext.LookElsewhereDeferredKey(set.Id);
            var scope = "set:" + set.Id + ":look-elsewhere";
            if (asked)
            {
                // Told once per set, and withdrawn when a later look reads everything: a deletion proposed meanwhile says
                // that it is not known whether the message still exists outside the selection.
                if (unreadable.Count > 0)
                    Store.RaiseIssue(IssueSeverity.Warning, "look-elsewhere-incomplete", scope,
                        $"Before a deletion is proposed for replication set '{set.Name}', MailBridge checks that the message was not filed outside the selection. {unreadable.Count} folder(s) outside the selection could not be read ({string.Join(", ", unreadable.Take(5).Select(p => "'" + p + "'"))}{(unreadable.Count > 5 ? ", …" : "")}), so for the messages concerned it is not known whether they still exist there.",
                        "Nothing is deleted without approval, and the approval request says what is not known. The check is repeated at the next full reconciliation.");
                else Store.ResolveIssues("look-elsewhere-incomplete", scope);
                Store.SetMeta(EngineContext.LookedElsewhereKey(set.Id), Store.Now.ToString());
                if (Store.GetMeta(deferredKey) is { Length: > 0 }) { Store.SetMeta(deferredKey, ""); Store.ResolveIssues("look-elsewhere-deferred", scope); }
            }
            else if (refused is { } r)
            {
                // Wait longer each time, up to the full-reconciliation interval, and tell the engineer why proposals wait.
                var failures = Store.GetMeta(deferredKey)?.Split('|') is { Length: 2 } previous && int.TryParse(previous[1], out var n) ? n + 1 : 1;
                var wait = TimeSpan.FromSeconds(Math.Min(ctx.Settings.FullReconcileSeconds, 60 * Math.Pow(2, Math.Min(failures - 1, 16))));
                Store.SetMeta(deferredKey, $"{(ctx.Now + wait).ToUnixTimeMilliseconds()}|{failures}");
                Store.RaiseIssue(IssueSeverity.Warning, "look-elsewhere-deferred", scope,
                    $"Before a deletion is proposed for replication set '{set.Name}', MailBridge checks that the message was not filed outside the selection. Source account '{r.Account.Name}' refused that check ({(r.Class == ErrorClass.Auth ? "sign-in required" : "the server asked to slow down")}), so no deletion is proposed for now.",
                    "Nothing is deleted. Sign in to the account again if it asks for it; the check is repeated automatically.");
            }
            if (read > 0 || found.Count > 0)
                Store.Activity(null, null, "looked-elsewhere", "observed",
                    detail: $"replication set '{set.Name}': {read} folder(s) outside the selection read for {departed.Count} message(s) that left the mapped folders; {found.Count} found there (moved, not deleted)");
            return recorded;
        });
    }

    private static string FolderScope(FolderRow f) => $"src:{f.AccountId}:folder:{f.Id}";

    private void HandleRename(SourceAccount account, FolderRow was, string newPath, MappingEngine before)
    {
        var after = ctx.Mapping;
        foreach (var set in Store.Sets().Where(s => s.Enabled))
        {
            var oldTarget = before.Resolve(set.Id, EngineContext.ToRef(was));
            var newTarget = after.Resolve(set.Id, new SourceFolderRef(was.AccountId, was.ProviderId, newPath, was.Special, was.Selectable));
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
                    var items = Store.Db.Query($"SELECT {Store.ItemColsOf("i")} FROM tracked_item i JOIN binding b ON b.tracked_item_id=i.id WHERE i.set_id=? AND i.folder_id=? AND i.state=0 AND b.ownership=? AND b.state=?",
                        Store.MapItem, set.Id, was.Id, Ownership.Created, BindingState.Active);
                    foreach (var item in items)
                        Store.Enqueue(OperationKind.Move, item, newTarget.TargetMailboxId, Lane.Move, set.Revision, oldTarget.TargetPath, newTarget.TargetPath,
                            "source folder renamed; awaiting approval", state: OperationState.Blocked, approvalId: approval, mappingPriority: newTarget.Mapping.Priority);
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
    public Task<ScanOutcome> PollFolderAsync(SourceAccount account, FolderRow folder, CancellationToken ct, Func<CancellationToken, Task>? betweenPages = null) =>
        OneAtATimeAsync(folder, ct, async current =>
        {
            var connector = ctx.Source(account);
            if (connector is IChangeTokenProvider tokens && current.StatusToken != null && current.LastCompleteStarted != null && !current.Hint && current.IncompleteSince == null)
            {
                var started = ctx.Now;
                var startSeq = Store.NextSeq();
                string? token;
                try { token = await tokens.GetChangeTokenAsync(current.ProviderId, ct); }
                catch (Exception ex) when (ex is not OperationCanceledException && !IsAccountFault(ex)) { return Fail(current, ex); }
                if (token != null && token == current.StatusToken)
                {
                    // Same item set as the last complete listing: every tracked item is confirmed present as of now.
                    // last_listed is deliberately left alone, so the periodic reconciliation listing still becomes due.
                    Store.Db.Exec("UPDATE source_folder SET last_scan_started=?, last_complete_started=?, last_complete_finished=?, start_seq=?, finish_seq=?, last_error=NULL WHERE id=?", started, started, ctx.Now, startSeq, Store.NextSeq(), current.Id);
                    if (ctx.FolderListed(current.Id)) Store.ResolveIssues("source-folder-unreadable", FolderScope(current));
                    return new ScanOutcome(true, true, 0, 0, null);
                }
            }
            return await ScanLockedAsync(account, current, "poll", betweenPages, ct);
        });

    private ScanOutcome Fail(FolderRow folder, Exception ex)
    {
        // Unknown is unknown: record the failure, change no item state, infer nothing.
        Store.Db.Exec("UPDATE source_folder SET last_error=? WHERE id=?", Describe(ex), folder.Id);
        return new ScanOutcome(false, false, 0, 0, Describe(ex), ErrorClass.Classify(ex));
    }

    public static string Describe(Exception ex) => $"{ex.GetType().Name}: {ex.Message}";

    /// <summary>
    /// Failures that are always about the account, never about one folder: sign-in is needed, or the server asked
    /// to slow down. They end the account's cycle. Anything else may be the folder's own problem (no permission,
    /// a damaged folder), so the scan reports it as its outcome and the cycle goes on to the other folders.
    /// </summary>
    private static bool IsAccountFault(Exception ex) => ErrorClass.Classify(ex) is ErrorClass.Auth or ErrorClass.Throttled;

    /// <summary>
    /// A folder could not be listed while its account answers: say so, and let the folder back off by itself.
    /// Called by the account's cycle once it knows that the failure is the folder's and not the account's.
    /// </summary>
    public void ReportUnreadable(SourceAccount account, FolderRow folder, string error)
    {
        var again = ctx.FolderFailed(folder.Id);
        Store.RaiseIssue(IssueSeverity.Error, "source-folder-unreadable", FolderScope(folder),
            $"Folder '{folder.Path}' of '{account.Name}' could not be listed: {error}. The other folders of the account are still read. Nothing is concluded about this folder while it cannot be read: no moves out of it, no deletions, and new mail in it is not seen.",
            "MailBridge tries the folder again by itself, at growing intervals up to the reconciliation interval. Check the folder and the permissions on it at the source. If it is no longer wanted, remove it from the mapping.");
        ctx.Log.Write("warn", $"source folder {folder.Id} of account {account.Id} could not be listed; next attempt at {again:u}");
    }

    /// <summary>
    /// List one folder and record what changed. <paramref name="betweenPages"/> is called after each committed
    /// page of new items, so that a long first inventory can give way to folders with fresh change notifications.
    /// </summary>
    public Task<ScanOutcome> ScanFolderAsync(SourceAccount account, FolderRow folder, string kind, CancellationToken ct, Func<CancellationToken, Task>? betweenPages = null) =>
        OneAtATimeAsync(folder, ct, current => ScanLockedAsync(account, current, kind, betweenPages, ct));

    /// <summary>
    /// As <see cref="ScanFolderAsync"/>, but when the folder is already being scanned it does not wait: nothing is
    /// done and the outcome says the scan did not run. Used for scans that run between the pages of another scan,
    /// where holding one folder while waiting for another could leave two passes waiting for each other.
    /// </summary>
    public Task<ScanOutcome> ScanFolderIfFreeAsync(SourceAccount account, FolderRow folder, string kind, CancellationToken ct) =>
        OneAtATimeAsync(folder, ct, current => ScanLockedAsync(account, current, kind, null, ct), onlyIfFree: true);

    /// <summary>
    /// At most one scan of a folder runs at a time. A second caller waits and then takes its own listing, which
    /// is therefore newer than the one applied before it: an older listing can never overwrite a newer one.
    /// </summary>
    private async Task<ScanOutcome> OneAtATimeAsync(FolderRow folder, CancellationToken ct, Func<FolderRow, Task<ScanOutcome>> scan, bool onlyIfFree = false)
    {
        var gate = ctx.LockFor("scan:" + folder.Id);
        if (onlyIfFree) { if (!gate.Wait(0, CancellationToken.None)) return new ScanOutcome(false, false, 0, 0, null); }
        else await gate.WaitAsync(ct);
        ctx.ScansInProgress[folder.Id] = 1;
        try { return await scan(Store.Folder(folder.Id) ?? folder); }   // the row may have moved on while waiting
        finally
        {
            ctx.ScansInProgress.TryRemove(folder.Id, out _);
            gate.Release();
        }
    }

    /// <summary>What a scan needs to know about one replication set that covers the folder, captured before anything is written.</summary>
    private sealed class SetPass
    {
        public required ReplicationSet Set { get; init; }
        public required ResolvedTarget Target { get; init; }
        public required bool FirstInventory { get; init; }
        public required DateTimeOffset Baseline { get; init; }
        /// <summary>Identifiers the set already tracks at this location (present or vanished).</summary>
        public required HashSet<string> Known { get; init; }
        public int Added, Vanished;
    }

    private async Task<ScanOutcome> ScanLockedAsync(SourceAccount account, FolderRow folder, string kind, Func<CancellationToken, Task>? betweenPages, CancellationToken ct)
    {
        var targets = ctx.TargetsFor(folder);
        if (targets.Count == 0) return new ScanOutcome(false, false, 0, 0, null);
        var db = Store.Db;
        var connector = ctx.Source(account);
        var started = ctx.Now;
        var startSeq = Store.NextSeq();
        var gen = db.Insert("INSERT INTO scan(folder_id,kind,started) VALUES(?,?,?)", folder.Id, kind, started);
        db.Exec("UPDATE source_folder SET last_scan_started=?, hint=0 WHERE id=?", started, folder.Id);
        var logSubjects = ctx.Settings.LogSubjects;

        FolderListing listing;
        var metas = new Dictionary<string, SourceItemMeta>();
        string? token = null;
        bool epochChanged;
        List<SetPass> passes;
        try
        {
            if (connector is IChangeTokenProvider tokens) token = await tokens.GetChangeTokenAsync(folder.ProviderId, ct);
            listing = await connector.ListItemsAsync(folder.ProviderId, ct);
            epochChanged = folder.Epoch != null && folder.Epoch != listing.Epoch;

            passes = targets.Select(t =>
            {
                var baseline = Database.Date(db.Scalar<long?>("SELECT baseline_at FROM mapping WHERE id=?", t.Target.Mapping.Id));
                if (baseline == null)
                {
                    baseline = started;
                    db.Exec("UPDATE mapping SET baseline_at=? WHERE id=? AND baseline_at IS NULL", started, t.Target.Mapping.Id);
                }
                return new SetPass
                {
                    Set = t.Set, Target = t.Target, Baseline = baseline.Value,
                    FirstInventory = db.Scalar<long?>("SELECT inventoried_at FROM set_folder WHERE set_id=? AND folder_id=?", t.Set.Id, folder.Id) == null,
                    Known = db.Query("SELECT item_id FROM tracked_item WHERE set_id=? AND folder_id=? AND state IN (0,1)", r => r.S(0), t.Set.Id, folder.Id).ToHashSet(),
                };
            }).ToList();

            if (epochChanged)
            {
                // Every identifier of the folder is void, so every item must be re-identified by its metadata
                // before anything can be concluded. Nothing is recorded until all of it has been read.
                foreach (var page in listing.Items.Keys.Chunk(MetadataPage))
                {
                    ct.ThrowIfCancellationRequested();
                    foreach (var m in await connector.FetchMetadataAsync(folder.ProviderId, page, ct)) metas[m.ItemId] = m;
                }
            }
            else
            {
                // Metadata is fetched only for identifiers some set has not seen yet, a page at a time. Each page is
                // committed before the next is read: a long first inventory makes its progress durable, its items
                // can be planned while it continues, and other folders get a turn in between.
                var need = listing.Items.Keys.Where(id => passes.Any(p => !p.Known.Contains(id))).ToList();
                foreach (var page in need.Chunk(MetadataPage))
                {
                    ct.ThrowIfCancellationRequested();
                    var fetched = await connector.FetchMetadataAsync(folder.ProviderId, page, ct);
                    if (fetched.Count > 0)
                        db.Tx(() =>
                        {
                            var at = ctx.Now;
                            var seq = Store.NextSeq();
                            foreach (var p in passes)
                                foreach (var meta in fetched)
                                {
                                    if (p.Known.Contains(meta.ItemId) || !listing.Items.TryGetValue(meta.ItemId, out var flags)) continue;
                                    if (Insert(p, folder, meta, flags, gen, at, seq, logSubjects)) p.Added++;
                                    p.Known.Add(meta.ItemId);
                                }
                        });
                    if (betweenPages != null)
                    {
                        // What is done between two pages concerns other folders. Whatever goes wrong there is not a
                        // failure of this inventory and must not end it.
                        try { await betweenPages(ct); }
                        catch (Exception ex) when (ex is not OperationCanceledException) { ctx.Log.Write("warn", $"work between two pages of folder {folder.Id} failed: {ex.GetType().Name}"); }
                    }
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Stopped part-way (shutdown): the request for this scan stands. Pages already committed are kept.
            db.Exec("UPDATE scan SET finished=?, error='interrupted' WHERE id=?", ctx.Now, gen);
            db.Exec("UPDATE source_folder SET hint=1 WHERE id=?", folder.Id);
            throw;
        }
        catch (Exception ex)
        {
            // The request for this scan stands. Pages already committed are kept; nothing is concluded.
            db.Exec("UPDATE scan SET finished=?, error=? WHERE id=?", ctx.Now, Describe(ex), gen);
            db.Exec("UPDATE source_folder SET hint=1 WHERE id=?", folder.Id);
            var failed = Fail(folder, ex);
            if (IsAccountFault(ex)) throw;
            // Possibly this folder's own problem: the caller is told, and goes on to the other folders.
            return failed;
        }

        var finished = ctx.Now;
        var finishSeq = Store.NextSeq();
        var superseded = false;
        db.Tx(() =>
        {
            // Belt and braces behind the one-scan-at-a-time rule: a listing that began before a newer complete
            // listing was applied proves nothing about absence and must not be recorded as the newest view.
            superseded = (Store.Folder(folder.Id)?.FinishSeq ?? 0) > startSeq;
            var absenceKnown = listing.Complete && !superseded;
            foreach (var p in passes)
            {
                Reconcile(p, folder, connector.Capabilities, listing, metas, gen, finished, finishSeq, epochChanged, absenceKnown, logSubjects);
                if (absenceKnown && p.FirstInventory) db.Exec("INSERT OR IGNORE INTO set_folder(set_id,folder_id,inventoried_at) VALUES(?,?,?)", p.Set.Id, folder.Id, finished);
            }
            if (absenceKnown)
                db.Exec("UPDATE source_folder SET epoch=?, status_token=?, last_complete_started=?, last_complete_finished=?, last_listed=?, incomplete_since=NULL, start_seq=?, finish_seq=?, last_error=NULL, item_count=? WHERE id=?",
                    listing.Epoch, token, started, finished, started, startSeq, finishSeq, listing.Items.Count, folder.Id);
            else if (!listing.Complete)
                // No hint: an incomplete listing is tried again at the reconciliation interval, not on every pass.
                db.Exec("UPDATE source_folder SET last_error=?, incomplete_since=IFNULL(incomplete_since,?) WHERE id=?",
                    "Incomplete listing: " + (listing.IncompleteReason ?? "provider could not enumerate the whole folder"), started, folder.Id);
            db.Exec("UPDATE scan SET finished=?, complete=?, items=?, added=?, vanished=?, error=? WHERE id=?", finished, absenceKnown, listing.Items.Count,
                passes.Sum(p => p.Added), passes.Sum(p => p.Vanished), superseded ? "superseded by a newer listing" : null, gen);
        });

        var added = passes.Sum(p => p.Added);
        var vanished = passes.Sum(p => p.Vanished);
        var scope = FolderScope(folder);
        ctx.FolderListed(folder.Id);                             // it answered: whatever kept it from being read is over
        Store.ResolveIssues("source-folder-unreadable", scope);
        if (listing.Complete && !superseded)
        {
            Store.ResolveIssues("listing-incomplete", scope);
            foreach (var p in passes.Where(p => p.FirstInventory)) CloseSnapshotIfInventoried(p, finished);
        }
        else if (!listing.Complete)
            Store.RaiseIssue(IssueSeverity.Warning, "listing-incomplete", scope,
                $"Folder '{folder.Path}' of '{account.Name}' could not be listed completely: {listing.IncompleteReason ?? "the provider could not enumerate the whole folder"}. Mail that was listed is migrated. Nothing is concluded from what is missing: moves out of this folder and deletions cannot be recognised until a complete listing succeeds.",
                "MailBridge lists the folder again at every reconciliation interval. If the cause is a damaged item or a folder that is only partly synchronised, repair or synchronise it at the source.");
        if (added + vanished > 0)
            Store.Activity(account.Name, folder.Path, "scan", listing.Complete ? "complete" : "partial", (long)(finished - started).TotalMilliseconds, detail: $"{added} new, {vanished} no longer present, {listing.Items.Count} total");
        return new ScanOutcome(true, listing.Complete && !superseded, added, vanished, null);
    }

    /// <summary>Record one newly seen occurrence. Returns false when the location is already tracked.</summary>
    private bool Insert(SetPass p, FolderRow folder, SourceItemMeta meta, MailFlags flags, long gen, DateTimeOffset at, long seq, bool logSubjects)
    {
        var db = Store.Db;
        if (db.Scalar<long?>("SELECT id FROM tracked_item WHERE set_id=? AND folder_id=? AND item_id=? AND state IN (0,1)", p.Set.Id, folder.Id, meta.ItemId) != null) return false;
        var mapping = p.Target.Mapping;
        var disposition = Disposition.None;
        var lane = p.FirstInventory ? Lane.Historical : Lane.Live;
        if (p.FirstInventory)
        {
            if (mapping.History == HistoryMode.NewMailOnly && folder.FirstSeen <= p.Baseline && (meta.ReceivedDate == null || meta.ReceivedDate < p.Baseline))
                disposition = Disposition.Baseline;
        }
        else if (mapping.History == HistoryMode.HistoricalOnly || !mapping.Monitor)
            disposition = Disposition.AfterSnapshot;
        if (disposition == Disposition.None && !MappingEngine.InDateRange(mapping, meta.ReceivedDate ?? meta.HeaderDate))
            disposition = Disposition.OutsideDateRange;

        var id = db.Insert("""
            INSERT INTO tracked_item(set_id,folder_id,item_id,corr_key,corr_strong,header_fp,message_id,size,received,header_date,flags,body_available,state,classified,disposition,lane,observed_at,observed_seq,first_gen,last_gen,subject)
            VALUES(?,?,?,?,?,?,?,?,?,?,?,?,?,0,?,?,?,?,?,?,?)
            """, p.Set.Id, folder.Id, meta.ItemId, meta.CorrelationKey, meta.CorrelationStrong, meta.HeaderFingerprint, meta.MessageId, meta.Size, meta.ReceivedDate, meta.HeaderDate,
            flags, meta.BodyAvailable, ItemState.Present, disposition, lane, at, seq, gen, gen, logSubjects ? meta.Subject : null);
        db.Exec("INSERT INTO observation(at,gen,set_id,folder_id,item_id,kind,tracked_item_id) VALUES(?,?,?,?,?,'added',?)", at, gen, p.Set.Id, folder.Id, meta.ItemId, id);
        return true;
    }

    /// <summary>
    /// Bring what one set tracks at this location in line with the listing: reappearances, flag changes and, only
    /// when the listing is a complete and current view of the folder, disappearances.
    /// </summary>
    private void Reconcile(SetPass p, FolderRow folder, SourceCapabilities caps, FolderListing listing, Dictionary<string, SourceItemMeta> metas,
        long gen, DateTimeOffset finished, long finishSeq, bool epochChanged, bool absenceKnown, bool logSubjects)
    {
        var db = Store.Db;
        var set = p.Set;
        var existing = db.Query("SELECT id,item_id,state,flags,corr_key FROM tracked_item WHERE set_id=? AND folder_id=? AND state IN (0,1)",
            r => (Id: r.L(0), ItemId: r.S(1), State: r.E<ItemState>(2), Flags: (MailFlags)r.I(3), Key: r.S(4)), set.Id, folder.Id);
        var seen = new HashSet<long>();
        // Read and flagged state are copied only when the set's switches say so; a change in any other flag plans nothing.
        var mirrored = Executor.MirroredFlags(set);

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
                    seen.Add(e.Id);
                    db.Exec("UPDATE tracked_item SET item_id=?, state=?, vanished_at=NULL, departure_cause=0, flags=?, last_gen=? WHERE id=?", itemId, ItemState.Present, flags, gen, e.Id);
                    if (((e.Flags ^ flags) & mirrored) != 0) PlanFlagSync(set, e.Id, p.Target);
                }
                else if (Insert(p, folder, meta, flags, gen, finished, finishSeq, logSubjects)) p.Added++;
            }
            db.Exec("INSERT INTO observation(at,gen,set_id,folder_id,item_id,kind,detail) VALUES(?,?,?,?,'*','epoch-reset',?)", finished, gen, set.Id, folder.Id, $"identifier epoch changed from {folder.Epoch} to {listing.Epoch}; {seen.Count} item(s) re-identified");
        }
        else
        {
            foreach (var e in existing)
            {
                if (!listing.Items.TryGetValue(e.ItemId, out var flags)) continue;
                seen.Add(e.Id);
                if (e.State == ItemState.Vanished)
                {
                    db.Exec("UPDATE tracked_item SET state=?, vanished_at=NULL, departure_cause=0, flags=?, last_gen=?, reason='reappeared at the same location' WHERE id=?", ItemState.Present, flags, gen, e.Id);
                    db.Exec("INSERT INTO observation(at,gen,set_id,folder_id,item_id,kind,tracked_item_id) VALUES(?,?,?,?,?,'reappeared',?)", finished, gen, set.Id, folder.Id, e.ItemId, e.Id);
                    // It may have been read or flagged while it was out of sight; the row has the new state now.
                    if (((e.Flags ^ flags) & mirrored) != 0) PlanFlagSync(set, e.Id, p.Target);
                }
                else if (e.Flags != flags)
                {
                    db.Exec("UPDATE tracked_item SET flags=? WHERE id=?", flags, e.Id);
                    if (((e.Flags ^ flags) & mirrored) != 0) PlanFlagSync(set, e.Id, p.Target);
                }
            }
        }

        if (!absenceKnown) return;
        foreach (var e in existing)
        {
            if (seen.Contains(e.Id) || e.State != ItemState.Present) continue;
            int changed;
            if (caps.DisappearanceIsMeaningful)
                changed = db.Exec("UPDATE tracked_item SET state=?, vanished_at=?, departure_cause=? WHERE id=? AND folder_id=? AND state=?",
                    ItemState.Vanished, finished, DepartureCause.AbsentFromCompleteListing, e.Id, folder.Id, ItemState.Present);
            else
                // POP3: the server no longer lists it (retention, another client). That says nothing about deletion.
                changed = db.Exec("UPDATE tracked_item SET state=?, vanished_at=?, departed_at=?, departure_cause=?, reason='no longer offered by the POP3 server; not treated as a deletion' WHERE id=? AND folder_id=? AND state=?",
                    ItemState.Departed, finished, finished, DepartureCause.NotOfferedBySource, e.Id, folder.Id, ItemState.Present);
            if (changed == 0) continue;
            p.Vanished++;
            db.Exec("INSERT INTO observation(at,gen,set_id,folder_id,item_id,kind,tracked_item_id) VALUES(?,?,?,?,?,'vanished',?)", finished, gen, set.Id, folder.Id, e.ItemId, e.Id);
        }
    }

    /// <summary>
    /// A mapping that does not monitor takes a bounded snapshot. It is closed, and the time recorded, once every
    /// folder the mapping covers has been inventoried. Mail that turns up later is recorded as arriving after it.
    /// </summary>
    private void CloseSnapshotIfInventoried(SetPass p, DateTimeOffset at)
    {
        var mapping = p.Target.Mapping;
        if (mapping.History != HistoryMode.HistoricalOnly && mapping.Monitor) return;
        var db = Store.Db;
        if (db.Scalar<long?>("SELECT snapshot_at FROM mapping WHERE id=?", mapping.Id) != null) return;
        var covered = Store.Folders(mapping.SourceAccountId).Where(f => f.Present && ctx.Mapping.Resolve(p.Set.Id, EngineContext.ToRef(f))?.Mapping.Id == mapping.Id);
        if (covered.All(f => db.Scalar<long?>("SELECT inventoried_at FROM set_folder WHERE set_id=? AND folder_id=?", p.Set.Id, f.Id) != null))
            db.Exec("UPDATE mapping SET snapshot_at=? WHERE id=? AND snapshot_at IS NULL", at, mapping.Id);
    }

    private void PlanFlagSync(ReplicationSet set, long itemId, ResolvedTarget target)
    {
        var item = Store.Item(itemId);
        var binding = Store.BindingForItem(itemId);
        if (item == null || binding is not { Ownership: Ownership.Created, State: BindingState.Active }) return;
        Store.Enqueue(OperationKind.SyncFlags, item, binding.MailboxId, Lane.Live, set.Revision, binding.Path, binding.Path, "source read/flag state changed", binding.Id, mappingPriority: target.Mapping.Priority);
    }
}
