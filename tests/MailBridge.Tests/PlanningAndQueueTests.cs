using MailBridge.Core;
using MailBridge.Engine;
using MailBridge.Storage;
using MailBridge.Testing;

namespace MailBridge.Tests;

/// <summary>
/// What gets planned, in which order it runs, and what limits it: re-planning, releasing blocked work, priority,
/// fairness, bounds and the concurrency settings. Synthetic accounts; simulation, not live proof.
/// </summary>
public class PlanningAndQueueTests
{
    private const string S = Rigs.S, D = Rigs.D;

    // ---- nothing in scope is left without a plan -----------------------------------------------------------

    [Fact]
    public async Task Item_that_drops_out_of_one_listing_and_returns_is_still_uploaded()
    {
        var (rig, src, dst) = Rigs.Abc();
        await using var _ = rig;
        var m = src.Deliver("Inbox", Mime.Build("flapping"));
        await rig.ScanAndCorrelateAsync();                       // upload planned, not yet run
        src.Folder("Inbox").Items.Remove(m);                     // one listing does not show it
        await rig.ScanAndCorrelateAsync();
        await rig.ExecuteAsync(D);
        Assert.Equal(0, rig.Ops(OperationKind.Upload, OperationState.Cancelled));   // waiting, not given up
        src.Folder("Inbox").Items.Add(m);                        // the same identifier is listed again
        await rig.SyncAsync();
        await rig.SettleAsync();
        Assert.Equal(["flapping"], dst.Subjects("INBOX"));
        Assert.Equal(1, dst.AppendCalls);
        Assert.True(rig.Engine.Status().UpToDate);
    }

    [Fact]
    public async Task Mapping_removed_and_restored_resumes_its_backlog()
    {
        var (rig, src, dst) = Rigs.Abc();
        await using var _ = rig;
        for (var i = 0; i < 5; i++) src.Deliver("A", Mime.Build($"backlog {i}"));
        await rig.ScanAndCorrelateAsync();
        var without = rig.Store.Mappings().Where(x => x.SetId == "s" && x.SourcePath != "A").ToList();
        rig.Store.SaveSetWithMappings(rig.Store.Set("s")!, without, "edit", "engineer");
        rig.Engine.ConfigurationChanged();
        await rig.SyncAsync();
        Assert.Equal(0, dst.Count("A"));
        Assert.Equal(5, rig.Ops(OperationKind.Upload, OperationState.Cancelled));

        rig.Map("s", S, "A", D, "A");                            // the engineer puts the mapping back
        await rig.SyncAsync();
        await rig.SettleAsync();
        Assert.Equal(5, dst.Count("A"));
        Assert.Equal(5, dst.AppendCalls);
    }

    [Fact]
    public async Task In_scope_item_with_no_copy_and_no_operation_is_never_called_up_to_date_and_is_planned_again()
    {
        var (rig, src, dst) = Rigs.Single();
        await using var _ = rig;
        src.Deliver("Inbox", Mime.Build("lost its plan"));
        await rig.ScanAndCorrelateAsync();
        // Its plan falls away for a reason that is not a person's decision.
        rig.Store.Db.Exec("UPDATE operation SET state=?, reason='superseded plan'", OperationState.Cancelled);

        var status = rig.Engine.Status();
        Assert.Equal(1, status.WithoutDestinationCopy);
        Assert.False(status.UpToDate);
        Assert.NotEqual("monitoring", status.State);
        Assert.Equal("NotReady", status.CutoverReadiness);
        Assert.Contains(status.CutoverReasons, r => r.Contains("do not have a copy"));

        await rig.Engine.CorrelateAsync(default);                // the next pass plans it again by itself
        Assert.Equal(1, rig.Ops(OperationKind.Upload, OperationState.Planned));
        await rig.SyncAsync();
        Assert.Equal(["lost its plan"], dst.Subjects("INBOX"));
        Assert.True(rig.Engine.Status().UpToDate);
    }

    [Fact]
    public async Task Upload_cancelled_by_an_engineer_stays_cancelled_is_reported_as_an_exception_and_can_be_requested_again()
    {
        var (rig, src, dst) = Rigs.Single();
        await using var _ = rig;
        src.Deliver("Inbox", Mime.Build("wanted"));
        src.Deliver("Inbox", Mime.Build("not wanted"));
        await rig.ScanAndCorrelateAsync();
        var cancelled = rig.Count("SELECT o.id FROM operation o JOIN tracked_item i ON i.id=o.tracked_item_id ORDER BY i.id DESC LIMIT 1");
        // Exactly what the control channel records when an engineer cancels a queued operation.
        rig.Store.Db.Exec("UPDATE operation SET state=?, updated=?, reason=? WHERE id=?", OperationState.Cancelled, rig.Store.Now, Store.CancelledByEngineer, cancelled);

        await rig.SyncAsync();
        await rig.SettleAsync();
        Assert.Equal(["wanted"], dst.Subjects("INBOX"));
        Assert.Equal(1, dst.AppendCalls);                        // not planned again behind the engineer's back
        Assert.Equal(1, rig.Count("SELECT COUNT(*) FROM tracked_item WHERE disposition=?", Disposition.Declined));
        var cutover = await rig.Engine.CutoverCheckAsync(VerifyLevel.Standard, default);
        Assert.Equal("ReadyWithAcknowledgedExceptions", cutover.Readiness);   // left out is never reported as migrated
        Assert.Contains(cutover.Reasons, r => r.Contains("engineer's decision"));
        Assert.Equal(1, cutover.Verification.Folders.Sum(f => f.Excluded));

        // The engineer changes their mind and ticks the cancelled operation for retry.
        Assert.Equal(1, rig.Engine.Retry("engineer", [cancelled]));
        await rig.SyncAsync();
        Assert.Equal(["not wanted", "wanted"], dst.Subjects("INBOX"));
        Assert.Equal("Ready", (await rig.Engine.CutoverCheckAsync(VerifyLevel.Standard, default)).Readiness);
    }

    // ---- sets and mailboxes do not hold each other up --------------------------------------------------------

    [Fact]
    public async Task Paused_set_does_not_hold_up_another_set_in_the_same_mailbox()
    {
        await using var rig = new Rig();
        var src = rig.AddSource(S);
        var dst = rig.AddMailbox(D);
        src.Folder("Inbox"); src.Folder("Old");
        rig.AddSet("p"); rig.AddSet("q");
        rig.Map("p", S, "Inbox", D, "P");
        rig.Map("q", S, "Old", D, "Q");
        for (var i = 0; i < 5; i++) src.Deliver("Old", Mime.Build($"older {i}"));       // delivered first: older, so later in the queue
        for (var i = 0; i < 60; i++) src.Deliver("Inbox", Mime.Build($"newer {i}"));
        await rig.ScanAndCorrelateAsync();
        rig.Engine.Pause("engineer", setId: "p");
        await rig.SyncAsync();
        Assert.Equal(0, dst.Count("P"));
        Assert.Equal(5, dst.Count("Q"));                         // not stuck behind sixty operations that may not run
        Assert.Equal(60, rig.Ops(OperationKind.Upload, OperationState.Planned));

        rig.Engine.Resume("engineer", setId: "p");
        await rig.SyncAsync();
        Assert.Equal(60, dst.Count("P"));
    }

    [Fact]
    public async Task Messages_the_destination_cannot_take_do_not_stop_the_mailbox()
    {
        var (rig, src, dst) = Rigs.Single();
        await using var _ = rig;
        rig.Store.Save(rig.Store.TargetMailbox(D)! with { Settings = new(StringComparer.OrdinalIgnoreCase) { ["maxMessageBytes"] = "20000" } });
        src.Deliver("Inbox", Mime.Build("small and older"));
        for (var i = 0; i < 6; i++) src.Deliver("Inbox", Mime.Build($"too big {i}", attachments: [("blob.bin", new byte[40_000])]));
        await rig.SyncAsync();
        Assert.Equal(["small and older"], dst.Subjects("INBOX"));               // six refusals in a row did not open the breaker
        Assert.Equal(6, rig.Ops(OperationKind.Upload, OperationState.Failed));
        Assert.Equal(BreakerState.Closed, rig.Engine.Context.TargetBreaker(D).State);
        Assert.Equal(6, rig.OpenIssues("item-rejected"));                       // each one is reported
        Assert.All(rig.Engine.Status().Targets, t => Assert.Equal("connected", t.State));
    }

    [Fact]
    public void Upload_size_limit_defaults_to_35_MiB_and_a_configured_or_advertised_limit_takes_its_place()
    {
        var mailbox = new TargetMailbox { Id = "m", Name = "m", MailboxAddress = "m@new.example" };
        var configured = mailbox with { Settings = new(StringComparer.OrdinalIgnoreCase) { ["maxMessageBytes"] = "157286400" } };
        const long mib = 1024 * 1024;
        Assert.Equal(35 * mib, Executor.AppendLimit(new DestinationCapabilities(), mailbox));                                     // Exchange Online's documented default
        Assert.Equal(150 * mib, Executor.AppendLimit(new DestinationCapabilities(), configured));                                 // the engineer raised it for this mailbox
        Assert.Equal(50 * mib, Executor.AppendLimit(new DestinationCapabilities { AppendLimitBytes = 50 * mib }, mailbox));        // the server says what it takes
        Assert.Equal(50 * mib, Executor.AppendLimit(new DestinationCapabilities { AppendLimitBytes = 50 * mib }, configured));     // never more than the server takes
        Assert.Equal(10 * mib, Executor.AppendLimit(new DestinationCapabilities { AppendLimitBytes = 50 * mib }, mailbox with { Settings = new() { ["maxMessageBytes"] = (10 * mib).ToString() } }));
    }

    // ---- bulk changes ----------------------------------------------------------------------------------------

    [Fact]
    public async Task Mass_move_seen_over_several_passes_still_waits_for_approval()
    {
        var (rig, src, dst) = Rigs.Abc(set: s => s with { BulkChangeThreshold = 10 });
        await using var _ = rig;
        var items = Enumerable.Range(0, 24).Select(i => src.Deliver("Inbox", Mime.Build($"rule {i}"))).ToList();
        await rig.SyncAsync();
        // A rule files 24 messages into three folders; each folder's scan is correlated in a pass of its own.
        var account = rig.Store.SourceAccounts().Single();
        for (var i = 0; i < 24; i++) src.Move("Inbox", items[i], i < 8 ? "A" : i < 16 ? "B" : "C");
        await rig.Engine.Scanner.ScanFolderAsync(account, rig.Store.Folders().Single(f => f.Path == "Inbox"), "test", default);
        foreach (var name in new[] { "A", "B", "C" })
        {
            await rig.Engine.Scanner.ScanFolderAsync(account, rig.Store.Folders().Single(f => f.Path == name), "test", default);
            await rig.Engine.CorrelateAsync(default);
        }
        await rig.ExecuteAsync(D);

        Assert.Equal(0, dst.MoveCalls);                          // not even the first eight, which alone were under the threshold
        Assert.Equal(24, dst.Count("INBOX"));
        Assert.Equal(24, rig.Ops(OperationKind.Move, OperationState.Blocked));
        var approval = Assert.Single(rig.Store.Db.Query("SELECT id, items FROM approval WHERE status='pending' AND kind='bulk-move'", r => (Id: r.L(0), Items: r.I(1))));
        Assert.Equal(24, approval.Items);
        Assert.Equal(1, rig.OpenConflicts(ConflictKind.BulkChangeApproval));

        rig.Engine.Correlation.DecideApproval(approval.Id, true, "engineer", "the customer's new rule");
        await rig.SyncAsync();
        Assert.Equal(8, dst.Count("A")); Assert.Equal(8, dst.Count("B")); Assert.Equal(8, dst.Count("C"));
        Assert.Equal(24, dst.AppendCalls);
    }

    [Fact]
    public async Task Moves_spread_over_more_than_the_bulk_window_are_not_added_up()
    {
        var (rig, src, dst) = Rigs.Abc(set: s => s with { BulkChangeThreshold = 10, BulkChangeWindowSeconds = 600 });
        await using var _ = rig;
        var items = Enumerable.Range(0, 16).Select(i => src.Deliver("Inbox", Mime.Build($"filed {i}"))).ToList();
        await rig.SyncAsync();
        foreach (var i in items.Take(8)) src.Move("Inbox", i, "A");
        await rig.SyncAsync();
        rig.Time.Advance(TimeSpan.FromMinutes(30));              // ordinary filing later in the day
        foreach (var i in items.Skip(8)) src.Move("Inbox", i, "B");
        await rig.SyncAsync();
        await rig.SettleAsync();
        Assert.Equal(0, rig.Count("SELECT COUNT(*) FROM approval"));
        Assert.Equal(8, dst.Count("A")); Assert.Equal(8, dst.Count("B"));
        Assert.Equal(16, dst.MoveCalls);
    }

    [Fact]
    public async Task Rejected_bulk_move_leaves_copies_in_place_and_is_not_planned_again()
    {
        var (rig, src, dst) = Rigs.Abc(set: s => s with { BulkChangeThreshold = 3 });
        await using var _ = rig;
        var items = Enumerable.Range(0, 6).Select(i => src.Deliver("Inbox", Mime.Build($"mass {i}"))).ToList();
        await rig.SyncAsync();
        foreach (var i in items) src.Move("Inbox", i, "A");
        await rig.SyncAsync();
        var approval = rig.Count("SELECT MAX(id) FROM approval WHERE status='pending'");
        rig.Engine.Correlation.DecideApproval(approval, false, "engineer", "not wanted");
        await rig.SyncAsync();
        await rig.SettleAsync();
        Assert.Equal(6, dst.Count("INBOX"));
        Assert.Equal(0, dst.MoveCalls);
        Assert.Equal(6, rig.Ops(OperationKind.Move, OperationState.Cancelled));
        Assert.Equal(0, rig.Count("SELECT COUNT(*) FROM operation WHERE kind=? AND state IN (0,1,2,4,5)", OperationKind.Move));   // the decision stands
        Assert.Equal(0, rig.Count("SELECT COUNT(*) FROM approval WHERE status='pending'"));
        Assert.False((await rig.Engine.VerifyAsync(VerifyLevel.Standard, default)).Clean);   // copies are not where the source is: visible
    }

    // ---- blocked work is released when its cause is fixed -----------------------------------------------------

    [Fact]
    public async Task Upload_blocked_for_a_missing_folder_is_released_by_retry_once_the_folder_exists()
    {
        var (rig, src, dst) = Rigs.Single(targetPath: "Projects", map: m => m with { AutoCreateFolders = false });
        await using var _ = rig;
        src.Deliver("Inbox", Mime.Build("needs its folder"));
        await rig.SyncAsync();
        Assert.Equal(1, rig.Ops(OperationKind.Upload, OperationState.Blocked));
        Assert.Equal(1, rig.OpenIssues("target-folder-missing"));
        Assert.Equal(0, dst.FoldersCreated);                     // automatic creation is off: nothing was created
        Assert.Equal(0, src.FetchCount);                         // and the message was not even read for nothing

        Assert.Equal(1, rig.Engine.Retry("engineer"));           // released to look again...
        await rig.SyncAsync();
        Assert.Equal(1, rig.Ops(OperationKind.Upload, OperationState.Blocked));   // ...and blocked again: nothing was fixed

        dst.Ensure("Projects");                                  // the engineer follows the remediation text
        rig.Engine.Retry("engineer");
        await rig.SyncAsync();
        Assert.Equal(["needs its folder"], dst.Subjects("Projects"));
        Assert.Equal(0, rig.OpenIssues("target-folder-missing"));
        Assert.Equal(0, rig.Ops(OperationKind.Upload, OperationState.Blocked));
    }

    [Fact]
    public async Task Upload_blocked_for_a_missing_folder_is_released_by_saving_the_mapping_with_automatic_creation()
    {
        var (rig, src, dst) = Rigs.Single(targetPath: "Projects", map: m => m with { AutoCreateFolders = false });
        await using var _ = rig;
        src.Deliver("Inbox", Mime.Build("needs its folder"));
        await rig.SyncAsync();
        Assert.Equal(1, rig.Ops(OperationKind.Upload, OperationState.Blocked));

        rig.Map("s", S, "Inbox", D, "Projects", customise: m => m with { AutoCreateFolders = true });
        await rig.SyncAsync();
        Assert.Equal(["needs its folder"], dst.Subjects("Projects"));
        Assert.Equal(1, dst.FoldersCreated);
    }

    [Fact]
    public async Task Move_blocked_because_the_server_had_no_move_is_released_by_retry_when_it_has()
    {
        var (rig, src, dst) = Rigs.Abc();
        await using var _ = rig;
        dst.SupportsMove = false;
        var m = src.Deliver("Inbox", Mime.Build("waits for MOVE"));
        await rig.SyncAsync();
        src.Move("Inbox", m, "A");
        await rig.SyncAsync();
        await rig.SettleAsync();
        Assert.Equal(1, rig.Ops(OperationKind.Move, OperationState.Blocked));
        Assert.Equal(BreakerState.Closed, rig.Engine.Context.TargetBreaker(D).State);   // a missing capability is not an outage

        dst.SupportsMove = true;                                 // the capability is there now
        Assert.Equal(1, rig.Engine.Retry("engineer"));
        await rig.SyncAsync();
        Assert.Equal(["waits for MOVE"], dst.Subjects("A"));
        Assert.Equal(1, dst.Total);
        Assert.Equal(1, dst.AppendCalls);
        Assert.Equal(0, rig.OpenIssues("move-unsupported"));
    }

    [Fact]
    public async Task Approved_soft_deletion_blocked_for_want_of_a_deleted_items_folder_is_released_by_retry_while_a_pending_batch_is_not()
    {
        var (rig, src, dst) = Rigs.Abc(ReplicationPolicy.FullMirror, s => s with { Switches = s.Switches with { DeletionHandling = true }, SoftDeleteGraceHours = 24, BulkChangeThreshold = 2 });
        await using var _ = rig;
        var gone = src.Deliver("Inbox", Mime.Build("deleted at the source"));
        var filed = Enumerable.Range(0, 3).Select(i => src.Deliver("Inbox", Mime.Build($"filed {i}"))).ToList();
        await rig.SyncAsync();
        src.Delete("Inbox", gone);
        await rig.SyncAsync();
        await rig.SettleAsync();
        rig.Time.Advance(TimeSpan.FromHours(25));
        await rig.SyncAsync();
        var softDelete = rig.Count("SELECT id FROM approval WHERE kind='soft-delete' AND status='pending'");

        dst.DeletedItemsPath = null;                             // the server does not say which folder is Deleted Items
        rig.Engine.Correlation.DecideApproval(softDelete, true, "engineer", "customer confirmed");
        await rig.SyncAsync();
        Assert.Equal(1, rig.Ops(OperationKind.SoftDelete, OperationState.Blocked));
        Assert.Equal(0, dst.Count("Deleted Items"));

        foreach (var i in filed) src.Move("Inbox", i, "A");      // meanwhile a bulk move waits for its own approval
        await rig.SyncAsync();
        Assert.Equal(3, rig.Ops(OperationKind.Move, OperationState.Blocked));

        dst.DeletedItemsPath = "Deleted Items";
        Assert.Equal(1, rig.Engine.Retry("engineer"));           // the approved deletion only; the pending batch stays the engineer's call
        await rig.SyncAsync();
        Assert.Equal(["deleted at the source"], dst.Subjects("Deleted Items"));
        Assert.Equal(3, rig.Ops(OperationKind.Move, OperationState.Blocked));
        Assert.Equal(3, dst.Count("INBOX"));
        Assert.Equal(1, dst.MoveCalls);
    }

    [Fact]
    public async Task Retry_all_never_fails_and_closes_a_failed_operation_that_a_newer_one_has_taken_over_from()
    {
        var (rig, src, dst) = Rigs.Single();
        await using var _ = rig;
        rig.Store.Save(rig.Store.TargetMailbox(D)! with { Settings = new(StringComparer.OrdinalIgnoreCase) { ["maxMessageBytes"] = "20000" } });
        src.Deliver("Inbox", Mime.Build("too big for now", attachments: [("blob.bin", new byte[40_000])]));
        await rig.SyncAsync();
        Assert.Equal(1, rig.Ops(OperationKind.Upload, OperationState.Failed));
        List<(long Id, OperationState State)> Operations() => rig.Store.Db.Query("SELECT id, state FROM operation ORDER BY id", r => (r.L(0), r.E<OperationState>(1)));

        // The engineer queues the missing message again from the verification review: a failed and a live upload for one item.
        Assert.Equal(1, rig.Engine.Verifier.QueueMissing("engineer"));
        Assert.Equal(0, rig.Engine.Retry("engineer"));           // "Retry all": nothing to bring back, and no error
        Assert.Equal([OperationState.Cancelled, OperationState.Planned], Operations().Select(o => o.State));
        Assert.Equal("superseded by a newer operation for the same item", rig.Store.Operation(Operations()[0].Id)!.Reason);

        // The newer one fails as well, and the message is queued a third time, which fails too: two failed uploads for one item.
        await rig.SyncAsync();
        Assert.Equal(1, rig.Engine.Verifier.QueueMissing("engineer"));
        await rig.SyncAsync();
        Assert.Equal([OperationState.Cancelled, OperationState.Failed, OperationState.Failed], Operations().Select(o => o.State));
        Assert.Equal(0, rig.Engine.Retry("engineer", [Operations()[1].Id]));   // the older of the two, named on its own, is not revived either
        Assert.Equal(1, rig.Engine.Retry("engineer"));           // the newest is
        Assert.Equal([OperationState.Cancelled, OperationState.Cancelled, OperationState.Retryable], Operations().Select(o => o.State));

        rig.Store.Save(rig.Store.TargetMailbox(D)! with { Settings = new(StringComparer.OrdinalIgnoreCase) });   // the limit is lifted
        await rig.SyncAsync();
        Assert.Equal(["too big for now"], dst.Subjects("INBOX"));
        Assert.Equal(1, dst.AppendCalls);
        Assert.Equal(0, rig.Engine.Status().Failed);
        Assert.Equal(0, rig.Engine.Retry("engineer"));
    }

    [Fact]
    public async Task Retry_does_not_release_operations_that_wait_for_a_decision()
    {
        var (rig, src, dst) = Rigs.Single(map: m => m with { Duplicates = DuplicatePolicy.ReviewUncertain });
        await using var _ = rig;
        var bytes = Mime.Build("maybe already there", messageId: "");
        dst.UserAdd("INBOX", bytes);
        src.Deliver("Inbox", bytes);
        await rig.SyncAsync();
        Assert.Equal(1, rig.Ops(OperationKind.Upload, OperationState.Blocked));

        Assert.Equal(0, rig.Engine.Retry("engineer"));
        rig.Map("s", S, "Inbox", D, "INBOX", customise: m => m with { Duplicates = DuplicatePolicy.ReviewUncertain });
        await rig.SyncAsync();
        Assert.Equal(1, rig.Ops(OperationKind.Upload, OperationState.Blocked));   // still the engineer's call
        Assert.Equal(1, rig.OpenConflicts(ConflictKind.UncertainMatch));
        Assert.Equal(1, dst.Count("INBOX"));
    }

    // ---- order of work ----------------------------------------------------------------------------------------

    [Fact]
    public async Task Higher_priority_mapping_goes_first_and_the_lower_one_is_slower_but_never_starved()
    {
        await using var rig = new Rig();
        var src = rig.AddSource(S);
        var dst = rig.AddMailbox(D);
        src.Folder("Low"); src.Folder("High");
        rig.AddSet("s");
        rig.Map("s", S, "Low", D, "Low", customise: m => m with { Priority = 0 });
        rig.Map("s", S, "High", D, "High", customise: m => m with { Priority = 100 });
        for (var i = 0; i < 20; i++) src.Deliver("High", Mime.Build($"important {i}"));   // older mail
        for (var i = 0; i < 20; i++) src.Deliver("Low", Mime.Build($"bulk {i}"));         // newer mail: first by age alone
        await rig.ScanAndCorrelateAsync();

        await rig.ExecuteAsync(D, Executor.AgeingInterval - 1);
        Assert.Equal(Executor.AgeingInterval - 1, dst.Count("High"));
        Assert.Equal(0, dst.Count("Low"));
        await rig.ExecuteAsync(D, Executor.AgeingInterval + 1);  // sixteen in all: every eighth turn went to the longest-waiting lower-priority work
        Assert.Equal(14, dst.Count("High"));
        Assert.Equal(2, dst.Count("Low"));

        // Priorities are swapped in the mapping editor: waiting work follows.
        rig.Map("s", S, "Low", D, "Low", customise: m => m with { Priority = 100 });
        rig.Map("s", S, "High", D, "High", customise: m => m with { Priority = 0 });
        await rig.ExecuteAsync(D, Executor.AgeingInterval - 1);
        Assert.Equal(14, dst.Count("High"));
        Assert.Equal(9, dst.Count("Low"));

        await rig.SyncAsync();
        Assert.Equal(20, dst.Count("High")); Assert.Equal(20, dst.Count("Low"));
        Assert.Equal(40, dst.AppendCalls);
    }

    [Fact]
    public async Task Source_accounts_that_share_a_mailbox_take_turns()
    {
        await using var rig = new Rig();
        var big = rig.AddSource("big@old.example");
        var small = rig.AddSource("small@old.example");
        var dst = rig.AddMailbox(D);
        big.Folder("Inbox"); small.Folder("Inbox");
        rig.AddSet("big"); rig.AddSet("small");
        rig.Map("big", "big@old.example", "Inbox", D, "Big");
        rig.Map("small", "small@old.example", "Inbox", D, "Small");
        var old = new DateTimeOffset(2020, 1, 1, 0, 0, 0, TimeSpan.Zero);
        for (var i = 0; i < 6; i++) small.Deliver("Inbox", Mime.Build($"small {i}"), received: old.AddMinutes(i));   // older than everything in the big account
        for (var i = 0; i < 60; i++) big.Deliver("Inbox", Mime.Build($"big {i}"));
        await rig.ScanAndCorrelateAsync();

        await rig.ExecuteAsync(D, 12);
        Assert.Equal(6, dst.Count("Small"));                     // not behind sixty newer messages of the other account
        Assert.Equal(6, dst.Count("Big"));
        await rig.SyncAsync();
        Assert.Equal(60, dst.Count("Big"));
    }

    [Fact]
    public async Task Operations_recorded_without_a_source_account_are_still_executed_beside_other_work()
    {
        var (rig, src, dst) = Rigs.Abc();
        await using var _ = rig;
        for (var i = 0; i < 5; i++) src.Deliver("A", Mime.Build($"old {i}"));
        await rig.ScanAndCorrelateAsync();
        // As an older version queued them: no source account and no mapping priority on the operation.
        rig.Store.Db.Exec("UPDATE operation SET account_id=NULL, mapping_priority=0");
        for (var i = 0; i < 5; i++) src.Deliver("B", Mime.Build($"new {i}"));
        await rig.ScanAndCorrelateAsync();
        await rig.ExecuteAsync(D);
        Assert.Equal(5, dst.Count("A"));                         // not left behind by the turns the accounts take
        Assert.Equal(5, dst.Count("B"));
        Assert.Equal(10, dst.AppendCalls);
    }

    [Fact]
    public async Task Continuous_live_mail_does_not_starve_the_backfill()
    {
        var (rig, src, dst) = Rigs.Abc();
        await using var _ = rig;
        for (var i = 0; i < 40; i++) src.Deliver("A", Mime.Build($"history {i:00}"));
        await rig.ScanAndCorrelateAsync();                       // A is inventoried: its mail is historical work
        for (var i = 0; i < 40; i++) src.Deliver("Inbox", Mime.Build($"live {i:00}"), received: rig.Time.GetUtcNow());
        await rig.ScanAndCorrelateAsync();                       // Inbox was inventoried empty: this is new mail
        Assert.Equal(40, rig.Count("SELECT COUNT(*) FROM operation WHERE lane=? AND state=0", Lane.Live));

        await rig.ExecuteAsync(D, 20);
        var burst = rig.Store.Settings.LiveBurst;
        Assert.Equal(20 / (burst + 1), dst.Count("A"));          // one historical operation after every burst of live ones
        Assert.Equal(20 - 20 / (burst + 1), dst.Count("INBOX"));
    }

    // ---- bounds and limits -------------------------------------------------------------------------------------

    [Fact]
    public async Task Upload_queue_is_bounded_per_set_without_dropping_history_or_delaying_new_mail()
    {
        var (rig, src, dst) = Rigs.Abc();
        await using var _ = rig;
        rig.Store.Settings = rig.Store.Settings with { MaxQueuedUploadsPerSet = 5 };
        for (var i = 0; i < 30; i++) src.Deliver("A", Mime.Build($"history {i:00}"));
        await rig.ScanAndCorrelateAsync();
        Assert.Equal(5, rig.Ops(OperationKind.Upload, OperationState.Planned));
        Assert.Equal(30, rig.Count("SELECT COUNT(*) FROM tracked_item WHERE state=0 AND classified=1"));   // all of it is known and decided
        var status = rig.Engine.Status();
        Assert.Equal(25, status.AwaitingQueueSpace);
        Assert.Equal(30, status.WithoutDestinationCopy);
        Assert.Equal("backfilling", status.State);
        Assert.False(status.UpToDate);
        Assert.NotEqual("Ready", status.CutoverReadiness);

        // New mail does not wait for room.
        src.Deliver("Inbox", Mime.Build("new mail"), received: rig.Time.GetUtcNow());
        await rig.ScanAndCorrelateAsync();
        Assert.Equal(1, rig.Count("SELECT COUNT(*) FROM operation WHERE lane=? AND state=0", Lane.Live));
        Assert.Equal(5, rig.Count("SELECT COUNT(*) FROM operation WHERE lane=? AND state=0", Lane.Historical));
        await rig.ExecuteAsync(D, 3);
        Assert.Equal(["new mail"], dst.Subjects("INBOX"));

        // The planner resumes as the queue drains, newest history first.
        await rig.Engine.CorrelateAsync(default);
        Assert.Equal(5, rig.Ops(OperationKind.Upload, OperationState.Planned));
        Assert.Equal(23, rig.Engine.Status().AwaitingQueueSpace);
        Assert.Equal(["history 28", "history 29"], dst.Subjects("A"));

        await rig.SyncAsync();
        Assert.Equal(30, dst.Count("A"));
        Assert.Equal(31, dst.AppendCalls);
        Assert.Equal(0, rig.Engine.Status().AwaitingQueueSpace);
        Assert.True(rig.Engine.Status().UpToDate);
    }

    [Theory]
    [InlineData(false)]   // the mailbox waits for sign-in
    [InlineData(true)]    // the mailbox is over quota
    public async Task Mailbox_that_cannot_be_written_to_does_not_hold_up_history_for_another_mailbox_of_the_same_set_and_loses_nothing(bool quota)
    {
        const string goodId = "good@new.example", stuckId = "stuck@new.example";
        await using var rig = new Rig();
        var src = rig.AddSource(S);
        var good = rig.AddMailbox(goodId);
        var stuck = rig.AddMailbox(stuckId);
        src.Folder("For good"); src.Folder("For stuck");
        rig.AddSet("s");
        rig.Map("s", S, "For good", goodId, "History");
        rig.Map("s", S, "For stuck", stuckId, "History");
        rig.Store.Settings = rig.Store.Settings with { MaxQueuedUploadsPerSet = 5 };
        for (var i = 0; i < 12; i++) src.Deliver("For good", Mime.Build($"good {i:00}"));     // older
        for (var i = 0; i < 12; i++) src.Deliver("For stuck", Mime.Build($"stuck {i:00}"));   // newer: first in line for every free place
        if (quota) stuck.NextAppend = Fault.Quota; else stuck.AuthFailure = true;

        for (var round = 0; round < 3; round++) { await rig.SyncAsync(); rig.Time.Advance(TimeSpan.FromMinutes(2)); }
        long Queued(string mailbox) => rig.Count("SELECT COUNT(*) FROM operation WHERE mailbox_id=? AND kind=? AND state IN (0,4)", mailbox, OperationKind.Upload);
        Assert.Equal(12, good.Count("History"));                 // the healthy mailbox got all of its history
        Assert.Equal(0, stuck.Total);
        Assert.Equal(5, Queued(stuckId));                        // the stuck one holds its own share of the queue and no more
        Assert.Equal(0, Queued(goodId));
        var waiting = rig.Engine.Status();
        Assert.Equal(7, waiting.AwaitingQueueSpace);             // the rest of its history is in the inventory, not dropped
        Assert.False(waiting.UpToDate);
        Assert.Equal(quota ? "quota" : "auth-required", waiting.Targets.Single(t => t.Id == stuckId).State);

        // The cause is removed: the engineer signs in again, or the quota is raised and the wait is over.
        if (quota) rig.Time.Advance(TimeSpan.FromMinutes(31));
        else
        {
            stuck.AuthFailure = false;
            await rig.Engine.AccountChangedAsync(stuckId);
        }
        await rig.SyncAsync();
        Assert.Equal(12, stuck.Count("History"));
        Assert.Equal(12, good.AppendCalls);
        Assert.Equal(quota ? 13 : 12, stuck.AppendCalls);        // the one refused for quota was sent again; nothing else twice
        Assert.Equal(0, rig.Engine.Status().AwaitingQueueSpace);
        Assert.True(rig.Engine.Status().UpToDate);
    }

    [Fact]
    public async Task Paused_mapping_does_not_hold_up_history_for_another_mapping_of_the_same_set_and_resumes_its_own()
    {
        var (rig, src, dst) = Rigs.Abc();
        await using var _ = rig;
        rig.Store.Settings = rig.Store.Settings with { MaxQueuedUploadsPerSet = 5 };
        for (var i = 0; i < 10; i++) src.Deliver("A", Mime.Build($"a {i}"));   // older
        for (var i = 0; i < 10; i++) src.Deliver("B", Mime.Build($"b {i}"));   // newer: they take the five places
        await rig.ScanAndCorrelateAsync();
        Assert.Equal(5, rig.Count("SELECT COUNT(*) FROM operation o JOIN tracked_item i ON i.id=o.tracked_item_id JOIN source_folder f ON f.id=i.folder_id WHERE f.path='B' AND o.state=0"));

        rig.Engine.Pause("engineer", mappingId: $"s:{S}:B");
        for (var round = 0; round < 3; round++) { await rig.SyncAsync(); rig.Time.Advance(TimeSpan.FromMinutes(2)); }
        Assert.Equal(10, dst.Count("A"));                        // the running mapping was not kept waiting by the paused one
        Assert.Equal(0, dst.Count("B"));
        Assert.Equal(5, rig.Count("SELECT COUNT(*) FROM operation WHERE kind=? AND state IN (0,4)", OperationKind.Upload));   // the paused work stays as it was: no more is queued for it
        Assert.Equal(5, rig.Engine.Status().AwaitingQueueSpace);
        Assert.False(rig.Engine.Status().UpToDate);

        rig.Engine.Resume("engineer", mappingId: $"s:{S}:B");
        await rig.SyncAsync();
        Assert.Equal(10, dst.Count("B"));                        // nothing was dropped while it was paused
        Assert.Equal(20, dst.AppendCalls);
        Assert.Equal(0, rig.Engine.Status().AwaitingQueueSpace);
        Assert.True(rig.Engine.Status().UpToDate);
    }

    [Fact]
    public async Task History_waiting_in_several_folders_of_one_mailbox_is_queued_newest_first_across_them()
    {
        var (rig, src, dst) = Rigs.Abc();
        await using var _ = rig;
        rig.Store.Settings = rig.Store.Settings with { MaxQueuedUploadsPerSet = 4 };
        var received = new DateTimeOffset(2025, 6, 1, 8, 0, 0, TimeSpan.Zero);
        for (var i = 0; i < 12; i++) src.Deliver(i % 2 == 0 ? "A" : "B", Mime.Build($"{i:00}"), received: received.AddHours(i));
        src.Deliver("C", Mime.Build("no date"), received: DateTimeOffset.UnixEpoch);   // older than everything
        await rig.ScanAndCorrelateAsync();
        await rig.ExecuteAsync(D);                               // the four newest, planned when they were first seen
        Assert.Equal(["09", "11"], dst.Subjects("B"));
        Assert.Equal(["08", "10"], dst.Subjects("A"));

        await rig.Engine.CorrelateAsync(default);                // the next four come from the items that waited, read folder by folder
        await rig.ExecuteAsync(D);
        Assert.Equal(["05", "07", "09", "11"], dst.Subjects("B"));
        Assert.Equal(["04", "06", "08", "10"], dst.Subjects("A"));
        Assert.Equal(0, dst.Count("C"));
        Assert.Equal(5, rig.Engine.Status().AwaitingQueueSpace);

        await rig.SyncAsync();
        Assert.Equal(6, dst.Count("A")); Assert.Equal(6, dst.Count("B")); Assert.Equal(1, dst.Count("C"));
        Assert.Equal(13, dst.AppendCalls);
        Assert.True(rig.Engine.Status().UpToDate);
    }

    [Fact]
    public async Task Source_fetches_run_in_parallel_up_to_the_setting_and_follow_a_change_without_restart()
    {
        var (rig, src, dst) = Rigs.Abc();
        await using var _ = rig;
        var folders = new[] { "A", "B", "C" };
        for (var i = 0; i < 30; i++) src.Deliver(folders[i % 3], Mime.Build($"fetch {i:00}"));
        await rig.ScanAndCorrelateAsync();
        rig.Store.Settings = rig.Store.Settings with { PerSourceConcurrency = 2, PerTenantConcurrency = 16 };

        // Every fetch waits until it is let through, so what is in flight is counted, not guessed from timings.
        var hold = src.FetchHold = new Hold();
        var workers = Enumerable.Range(0, 10).Select(_ => Task.Run(() => rig.ExecuteAsync(D))).ToList();
        await Rigs.UntilAsync(() => src.Fetches.Now == 2);       // ten workers want to fetch; two may
        await Task.Delay(700);                                   // longer than a waiting worker takes to look at the limit again
        Assert.Equal(2, src.Fetches.Peak);

        // Raised while those two are still being fetched: more are let in, and nothing had to finish or restart for it.
        rig.Store.Settings = rig.Store.Settings with { PerSourceConcurrency = 5 };
        await Rigs.UntilAsync(() => src.Fetches.Now == 5);
        Assert.Equal(0, dst.Total);                              // the first two are still in flight
        await Task.Delay(700);
        Assert.Equal(5, src.Fetches.Peak);

        // Lowered while five are in flight: none is cut off, the excess drains, and from then on one runs at a time.
        rig.Store.Settings = rig.Store.Settings with { PerSourceConcurrency = 1 };
        hold.Release(5);
        await Rigs.UntilAsync(() => dst.Total == 5 && src.Fetches.Now == 1);
        src.Fetches.Reset();
        hold.Open();
        await Task.WhenAll(workers);
        Assert.Equal(1, src.Fetches.Peak);
        Assert.Equal(30, dst.Total);

        // A value out of range is held to the maximum of 8.
        for (var i = 0; i < 24; i++) src.Deliver(folders[i % 3], Mime.Build($"more {i:00}"));
        await rig.ScanAndCorrelateAsync();
        rig.Store.Settings = rig.Store.Settings with { PerSourceConcurrency = 50 };
        hold = src.FetchHold = new Hold();
        src.Fetches.Reset();
        workers = Enumerable.Range(0, 14).Select(_ => Task.Run(() => rig.ExecuteAsync(D))).ToList();
        await Rigs.UntilAsync(() => src.Fetches.Now == 8);
        await Task.Delay(700);
        Assert.Equal(8, src.Fetches.Peak);
        hold.Open();
        await Task.WhenAll(workers);
        Assert.Equal(54, dst.Total);
        Assert.Equal(54, dst.AppendCalls);
    }

    [Fact]
    public async Task Destination_writes_are_capped_per_tenant_across_its_mailboxes_and_follow_the_setting()
    {
        const string one = "one@contoso.example", two = "two@contoso.example", solo = "solo@fabrikam.example";
        await using var rig = new Rig();
        var src = rig.AddSource(S);
        var mailboxes = new Dictionary<string, SyntheticMailbox>
        {
            [one] = rig.AddMailbox(one, "contoso"),
            [two] = rig.AddMailbox(two, "contoso"),
            [solo] = rig.AddMailbox(solo, "fabrikam"),
        };
        rig.AddSet("s");
        // Several destination folders per mailbox, so that the one-writer-per-folder rule is not what limits the writes.
        var sourceFolders = new List<string>();
        foreach (var id in mailboxes.Keys)
            for (var f = 0; f < 4; f++)
            {
                var path = $"{id.Split('@')[0]} {f}";
                src.Folder(path);
                sourceFolders.Add(path);
                rig.Map("s", S, path, id, $"Folder {f}");
            }
        for (var i = 0; i < 3; i++) foreach (var path in sourceFolders) src.Deliver(path, Mime.Build($"write {path} {i}"));
        await rig.ScanAndCorrelateAsync();
        rig.Store.Settings = rig.Store.Settings with { PerTenantConcurrency = 2, PerSourceConcurrency = 8 };

        // Writes to the two mailboxes of one tenant wait until they are let through; the other tenant's are not held.
        var hold = mailboxes[one].WriteHold = mailboxes[two].WriteHold = new Hold();
        var contoso = rig.TenantWrites["contoso"];
        long Written() => mailboxes[one].Total + mailboxes[two].Total;
        var workers = mailboxes.Keys.SelectMany(id => Enumerable.Range(0, 4).Select(_ => Task.Run(() => rig.ExecuteAsync(id)))).ToList();
        await Rigs.UntilAsync(() => contoso.Now == 2);           // eight workers on the tenant's two mailboxes, two writes at once
        await Rigs.UntilAsync(() => mailboxes[solo].Total == 12);   // the other tenant has its own allowance and was not kept waiting
        await Task.Delay(700);                                   // longer than a waiting worker takes to look at the limit again
        Assert.Equal(2, contoso.Peak);
        Assert.Equal(0, Written());

        // Raised while two writes are in flight: more are let in at once.
        rig.Store.Settings = rig.Store.Settings with { PerTenantConcurrency = 4 };
        await Rigs.UntilAsync(() => contoso.Now == 4);
        Assert.Equal(0, Written());
        await Task.Delay(700);
        Assert.Equal(4, contoso.Peak);

        // Lowered while four are in flight: none is cut off, and from then on the tenant gets one write at a time.
        rig.Store.Settings = rig.Store.Settings with { PerTenantConcurrency = 1 };
        hold.Release(4);
        await Rigs.UntilAsync(() => Written() == 4 && contoso.Now == 1);
        contoso.Reset();
        hold.Open();
        await Task.WhenAll(workers);
        Assert.Equal(1, contoso.Peak);
        Assert.Equal(24, Written());
        Assert.Equal(36, mailboxes.Values.Sum(b => b.Total));
        Assert.Equal(36, mailboxes.Values.Sum(b => b.AppendCalls));
    }
}
