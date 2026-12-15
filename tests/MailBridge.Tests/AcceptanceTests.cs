using MailBridge.Core;
using MailBridge.Engine;
using MailBridge.Testing;

namespace MailBridge.Tests;

/// <summary>
/// Section 13 acceptance gate, exercised on synthetic accounts with fault injection. These prove the engine's
/// decisions and recovery logic. They are simulations: they do not replace the Windows, Outlook and
/// Exchange Online gates listed in docs/test-matrix.md.
/// </summary>
public class AcceptanceTests
{
    private const string S = "user@old.example", D = "user@new.example";

    private static (Rig Rig, SyntheticStore Src, SyntheticMailbox Dst) Abc(ReplicationPolicy policy = ReplicationPolicy.MirrorMoves, Func<ReplicationSet, ReplicationSet>? set = null, bool strongIds = false)
    {
        var rig = new Rig();
        var src = rig.AddSource(S);
        src.StrongIds = strongIds;
        var dst = rig.AddMailbox(D);
        rig.AddSet("s", policy, set);
        foreach (var f in new[] { "Inbox", "A", "B", "C" }) src.Folder(f);
        rig.Map("s", S, "Inbox", D, "INBOX");
        rig.Map("s", S, "A", D, "A");
        rig.Map("s", S, "B", D, "B");
        rig.Map("s", S, "C", D, "C");
        return (rig, src, dst);
    }

    // ---- move chains, ordering and timing -----------------------------------------------------------

    [Fact]
    public async Task Chain_of_moves_A_to_B_to_C_between_two_scans_ends_in_C_with_one_copy()
    {
        var (rig, src, dst) = Abc();
        await using var _ = rig;
        var m = src.Deliver("A", Mime.Build("chain"));
        await rig.SyncAsync();
        m = src.Move("A", m, "B");
        m = src.Move("B", m, "C");
        await rig.SyncAsync();
        await rig.SettleAsync();
        Assert.Equal(["chain"], dst.Subjects("C"));
        Assert.Equal(1, dst.Total);
        Assert.Equal(1, dst.AppendCalls);
    }

    [Fact]
    public async Task Chain_observed_step_by_step_and_back_again()
    {
        var (rig, src, dst) = Abc();
        await using var _ = rig;
        var m = src.Deliver("A", Mime.Build("there and back"));
        await rig.SyncAsync();
        m = src.Move("A", m, "B"); await rig.SyncAsync();
        m = src.Move("B", m, "C"); await rig.SyncAsync();
        m = src.Move("C", m, "A"); await rig.SyncAsync();
        await rig.SettleAsync();
        Assert.Equal(["there and back"], dst.Subjects("A"));
        Assert.Equal(1, dst.Total);
        Assert.Equal(1, dst.AppendCalls);
        Assert.Equal(3, dst.MoveCalls);
    }

    [Fact]
    public async Task Destination_folder_scanned_before_the_origin_is_not_mistaken_for_a_copy()
    {
        // Reversed events: the item appears in B while A's last listing is older and still shows it.
        var (rig, src, dst) = Abc();
        await using var _ = rig;
        var m = src.Deliver("A", Mime.Build("reversed"));
        await rig.SyncAsync();
        src.Move("A", m, "B");

        var account = rig.Store.SourceAccounts().Single();
        var folderB = rig.Store.Db.Scalar<long>("SELECT id FROM source_folder WHERE path='B'");
        await rig.Engine.Scanner.ScanFolderAsync(account, rig.Store.Folder(folderB)!, "test", default);
        await rig.Engine.CorrelateAsync(default);
        foreach (var mb in rig.Store.TargetMailboxes()) while (await rig.Engine.Executor.ExecuteNextAsync(mb, default)) { }
        Assert.Equal(1, dst.AppendCalls);                       // nothing uploaded on half the evidence

        await rig.SyncAsync();
        await rig.SettleAsync();
        Assert.Equal(["reversed"], dst.Subjects("B"));
        Assert.Empty(dst.Subjects("A"));
        Assert.Equal(1, dst.AppendCalls);
    }

    [Fact]
    public async Task Bulk_move_by_a_rule_while_the_application_is_closed_is_followed_after_restart()
    {
        var (rig, src, dst) = Abc();
        await using var _ = rig;
        var items = Enumerable.Range(0, 60).Select(i => src.Deliver("Inbox", Mime.Build($"bulk {i}"))).ToList();
        await rig.SyncAsync();
        await rig.Engine.DisposeAsync();
        foreach (var i in items.Take(40)) src.Move("Inbox", i, "A");
        rig.Time.Advance(TimeSpan.FromHours(9));
        await rig.RestartAsync();
        var afterRestart = rig.Engine.Status();
        Assert.Equal(TimeSpan.FromHours(9), afterRestart.MonitoringGapTo - afterRestart.MonitoringGapFrom);   // the gap is recorded, not hidden
        Assert.Equal(4, afterRestart.PendingRescans);
        Assert.NotEqual("Ready", afterRestart.CutoverReadiness);
        await rig.SyncAsync();
        await rig.SettleAsync();
        Assert.Equal(20, dst.Count("INBOX"));
        Assert.Equal(40, dst.Count("A"));
        Assert.Equal(60, dst.AppendCalls);
        Assert.Equal(40, dst.MoveCalls);
        Assert.Null(rig.Engine.Status().MonitoringGapFrom);     // every folder was listed again: no longer open
        Assert.Equal(1, rig.Activities("gap-detected"));        // the activity log keeps it
        Assert.Equal(1, rig.Activities("gap-closed"));
    }

    [Fact]
    public async Task Bulk_change_above_the_threshold_waits_for_approval()
    {
        var (rig, src, dst) = Abc(set: s => s with { BulkChangeThreshold = 10 });
        await using var _ = rig;
        var items = Enumerable.Range(0, 25).Select(i => src.Deliver("Inbox", Mime.Build($"mass {i}"))).ToList();
        await rig.SyncAsync();
        foreach (var i in items) src.Move("Inbox", i, "A");
        await rig.SyncAsync();
        await rig.SettleAsync();
        Assert.Equal(25, dst.Count("INBOX"));                    // nothing moved yet
        Assert.Equal(0, dst.MoveCalls);
        var approval = rig.Count("SELECT IFNULL(MAX(id),0) FROM approval WHERE status='pending'");
        Assert.True(approval > 0);

        rig.Engine.Correlation.DecideApproval(approval, true, "engineer", "expected reorganisation");
        await rig.SyncAsync();
        Assert.Equal(25, dst.Count("A"));
        Assert.Equal(0, dst.Count("INBOX"));
        Assert.Equal(25, dst.AppendCalls);
    }

    // ---- identity ------------------------------------------------------------------------------------

    [Fact]
    public async Task Identical_messages_are_each_migrated_and_a_move_of_one_moves_exactly_one()
    {
        var (rig, src, dst) = Abc();
        await using var _ = rig;
        var bytes = Mime.Build("newsletter", messageId: "same@list.example");
        var one = src.Deliver("Inbox", bytes);
        src.Deliver("Inbox", bytes);
        src.Deliver("Inbox", bytes);
        await rig.SyncAsync();
        Assert.Equal(3, dst.Count("INBOX"));

        src.Move("Inbox", one, "A");
        await rig.SyncAsync();
        await rig.SettleAsync();
        Assert.Equal(2, dst.Count("INBOX"));
        Assert.Equal(1, dst.Count("A"));
        Assert.Equal(3, dst.AppendCalls);
    }

    [Fact]
    public async Task Messages_without_message_id_are_migrated_and_a_move_is_followed_by_content()
    {
        var (rig, src, dst) = Abc();
        await using var _ = rig;
        var m = src.Deliver("Inbox", Mime.Build("no id one", messageId: ""));
        src.Deliver("Inbox", Mime.Build("no id two", messageId: ""));
        await rig.SyncAsync();
        Assert.Equal(2, dst.Count("INBOX"));
        src.Move("Inbox", m, "B");
        await rig.SyncAsync();
        await rig.SettleAsync();
        Assert.Equal(["no id two"], dst.Subjects("INBOX"));
        Assert.Equal(["no id one"], dst.Subjects("B"));
        Assert.Equal(2, dst.AppendCalls);
    }

    [Fact]
    public async Task Reused_message_id_with_different_content_is_never_treated_as_the_same_message()
    {
        var (rig, src, dst) = Abc();
        await using var _ = rig;
        var first = src.Deliver("Inbox", Mime.Build("first body", messageId: "reused@bad.example", body: "one"));
        await rig.SyncAsync();
        // The first is deleted and a different message with the same Message-ID arrives elsewhere.
        src.Delete("Inbox", first);
        src.Deliver("A", Mime.Build("second body", messageId: "reused@bad.example", body: "completely different"));
        await rig.SyncAsync();
        await rig.SettleAsync();
        Assert.Equal(["first body"], dst.Subjects("INBOX"));     // not moved, not deleted
        Assert.Equal(["second body"], dst.Subjects("A"));
        Assert.Equal(0, dst.MoveCalls);
    }

    [Fact]
    public async Task Strong_provider_identity_follows_a_move_even_when_headers_are_identical()
    {
        var (rig, src, dst) = Abc(strongIds: true);
        await using var _ = rig;
        var bytes = Mime.Build("twin", messageId: "twin@list.example");
        var a = src.Deliver("Inbox", bytes);
        src.Deliver("Inbox", bytes);
        await rig.SyncAsync();
        src.Move("Inbox", a, "C");
        await rig.SyncAsync();
        Assert.Equal(1, dst.Count("INBOX"));
        Assert.Equal(1, dst.Count("C"));
        Assert.Equal(1, dst.MoveCalls);
    }

    // ---- protecting the destination ------------------------------------------------------------------

    [Fact]
    public async Task Pre_existing_identical_destination_mail_is_matched_not_duplicated_and_never_moved()
    {
        var (rig, src, dst) = Abc();
        await using var _ = rig;
        var bytes = Mime.Build("already migrated by hand");
        var existing = dst.UserAdd("INBOX", bytes);
        var m = src.Deliver("Inbox", bytes);
        await rig.SyncAsync();
        Assert.Equal(1, dst.Count("INBOX"));
        Assert.Equal(0, dst.AppendCalls);

        // The source item is filed. The destination copy is not ours, so it stays and a migrated copy is created.
        src.Move("Inbox", m, "A");
        await rig.SyncAsync();
        await rig.SettleAsync();
        Assert.Contains(dst.Folders["INBOX"].Messages, x => x.Uid == existing.Uid);
        Assert.Equal(0, dst.MoveCalls);
        Assert.Equal(1, dst.Count("A"));
    }

    [Fact]
    public async Task User_moving_the_migrated_copy_in_the_destination_stops_mailbridge_touching_it()
    {
        var (rig, src, dst) = Abc();
        await using var _ = rig;
        var m = src.Deliver("Inbox", Mime.Build("moved by the user in M365"));
        await rig.SyncAsync();
        dst.Ensure("Personal");
        dst.UserMove("INBOX", dst.Folders["INBOX"].Messages.Single().Uid, "Personal");

        src.Move("Inbox", m, "A");
        await rig.SyncAsync();
        await rig.SettleAsync();
        Assert.Equal(["moved by the user in M365"], dst.Subjects("Personal"));   // left exactly where the user put it
        Assert.Equal(0, dst.MoveCalls);
        Assert.Equal(1, dst.Total);                                               // and not re-created in the folder the source moved to
        Assert.Equal(1, dst.AppendCalls);
        Assert.Equal(1, rig.OpenConflicts(ConflictKind.DestinationChanged));      // an explicit conflict, not a silent difference
        Assert.Equal(1, rig.Bindings(Ownership.UserModified));
        Assert.NotEqual("Ready", rig.Engine.Status().CutoverReadiness);
    }

    [Fact]
    public async Task Mirror_moves_never_deletes_when_source_mail_is_deleted_or_purged()
    {
        var (rig, src, dst) = Abc();
        await using var _ = rig;
        var items = Enumerable.Range(0, 5).Select(i => src.Deliver("Inbox", Mime.Build($"keep {i}"))).ToList();
        await rig.SyncAsync();
        foreach (var i in items) src.Delete("Inbox", i);
        await rig.SyncAsync();
        rig.Time.Advance(TimeSpan.FromDays(10));
        await rig.SyncAsync();
        Assert.Equal(5, dst.Count("INBOX"));
        Assert.Equal(0, dst.Count("Deleted Items"));
        Assert.Equal(0, rig.Count("SELECT COUNT(*) FROM operation WHERE kind=?", OperationKind.SoftDelete));
    }

    [Fact]
    public async Task Move_to_an_unmapped_folder_such_as_deleted_items_leaves_the_destination_copy_in_place()
    {
        var (rig, src, dst) = Abc();
        await using var _ = rig;
        src.Folder("Deleted Items").Special = SpecialFolder.Deleted;
        var m = src.Deliver("Inbox", Mime.Build("binned"));
        await rig.SyncAsync();
        src.Move("Inbox", m, "Deleted Items");
        await rig.SyncAsync();
        await rig.SettleAsync();
        Assert.Equal(["binned"], dst.Subjects("INBOX"));
        Assert.Equal(1, dst.Total);
    }

    [Fact]
    public async Task Full_mirror_soft_deletes_only_after_grace_and_explicit_approval_and_only_owned_items()
    {
        var (rig, src, dst) = Abc(ReplicationPolicy.FullMirror, s => s with { Switches = s.Switches with { DeletionHandling = true }, SoftDeleteGraceHours = 24 });
        await using var _ = rig;
        var preExisting = Mime.Build("was already there");
        dst.UserAdd("INBOX", preExisting);
        var matched = src.Deliver("Inbox", preExisting);
        var owned = src.Deliver("Inbox", Mime.Build("uploaded by MailBridge"));
        await rig.SyncAsync();

        src.Delete("Inbox", matched);
        src.Delete("Inbox", owned);
        await rig.SyncAsync();
        await rig.SettleAsync();
        Assert.Equal(2, dst.Count("INBOX"));                                      // inside the grace period

        rig.Time.Advance(TimeSpan.FromHours(25));
        await rig.SyncAsync();
        Assert.Equal(2, dst.Count("INBOX"));                                      // proposed, awaiting approval
        var approval = rig.Count("SELECT IFNULL(MAX(id),0) FROM approval WHERE status='pending'");
        Assert.True(approval > 0);
        rig.Engine.Correlation.DecideApproval(approval, true, "engineer", "customer confirmed");
        await rig.SyncAsync();

        Assert.Equal(["was already there"], dst.Subjects("INBOX"));               // matched-existing mail is never deleted
        Assert.Equal(["uploaded by MailBridge"], dst.Subjects("Deleted Items"));  // recoverable, not purged
    }

    // ---- failure and recovery ------------------------------------------------------------------------

    [Theory]
    [InlineData(Fault.FailBefore, 2)]
    [InlineData(Fault.FailAfter, 1)]
    public async Task Connection_lost_around_append_never_duplicates_and_never_loses(Fault fault, int expectedAppendCalls)
    {
        var (rig, src, dst) = Abc();
        await using var _ = rig;
        dst.NextAppend = fault;
        src.Deliver("Inbox", Mime.Build("exactly once"));
        await rig.SyncAsync();
        rig.Time.Advance(TimeSpan.FromMinutes(40));
        await rig.SyncAsync();
        Assert.Equal(["exactly once"], dst.Subjects("INBOX"));
        Assert.Equal(expectedAppendCalls, dst.AppendCalls);
        Assert.Equal(1, rig.Ops(OperationKind.Upload, OperationState.Verified));
    }

    [Theory]
    [InlineData(Fault.FailBefore)]
    [InlineData(Fault.FailAfter)]
    public async Task Connection_lost_around_move_never_duplicates_and_never_loses(Fault fault)
    {
        var (rig, src, dst) = Abc();
        await using var _ = rig;
        var m = src.Deliver("Inbox", Mime.Build("moved once"));
        await rig.SyncAsync();
        dst.NextMove = fault;
        src.Move("Inbox", m, "A");
        await rig.SyncAsync();
        rig.Time.Advance(TimeSpan.FromMinutes(40));
        await rig.SyncAsync();
        Assert.Equal(["moved once"], dst.Subjects("A"));
        Assert.Equal(1, dst.Total);
        Assert.Equal(1, dst.AppendCalls);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Process_killed_while_append_is_in_flight_recovers_without_a_duplicate(bool uidPlus)
    {
        var (rig, src, dst) = Abc();
        await using var _ = rig;
        dst.UidPlus = uidPlus;
        dst.NextAppend = Fault.HangAfter;                         // the server stored it; the answer never arrives
        src.Deliver("Inbox", Mime.Build("in flight"));
        using var cts = new CancellationTokenSource();
        var run = rig.Engine.RunUntilIdleAsync(true, cts.Token);
        await dst.HangReached.Task.WaitAsync(TimeSpan.FromSeconds(20));
        cts.Cancel();
        try { await run; } catch (OperationCanceledException) { }
        dst.ResetHang();

        await rig.RestartAsync();
        await rig.SyncAsync();
        Assert.Equal(["in flight"], dst.Subjects("INBOX"));
        Assert.Equal(1, dst.AppendCalls);
        Assert.Equal(1, rig.Ops(OperationKind.Upload, OperationState.Verified));
    }

    [Fact]
    public async Task Server_without_uidplus_is_handled_by_finding_the_appended_message()
    {
        var (rig, src, dst) = Abc();
        await using var _ = rig;
        dst.UidPlus = false;
        var items = Enumerable.Range(0, 8).Select(i => src.Deliver("Inbox", Mime.Build($"no uidplus {i}"))).ToList();
        await rig.SyncAsync();
        Assert.Equal(8, dst.Count("INBOX"));
        src.Move("Inbox", items[3], "B");
        await rig.SyncAsync();
        await rig.SettleAsync();
        Assert.Equal(7, dst.Count("INBOX"));
        Assert.Equal(["no uidplus 3"], dst.Subjects("B"));
        Assert.Equal(8, dst.AppendCalls);
        Assert.True((await rig.Engine.VerifyAsync(VerifyLevel.Deep, default)).Clean);
    }

    [Fact]
    public async Task Server_without_move_blocks_the_move_and_does_not_fall_back_to_copy_and_delete()
    {
        var (rig, src, dst) = Abc();
        await using var _ = rig;
        dst.SupportsMove = false;
        var m = src.Deliver("Inbox", Mime.Build("cannot move"));
        await rig.SyncAsync();
        src.Move("Inbox", m, "A");
        await rig.SyncAsync();
        await rig.SettleAsync();
        Assert.Equal(["cannot move"], dst.Subjects("INBOX"));
        Assert.Equal(1, dst.Total);
        Assert.Equal(1, dst.AppendCalls);
        Assert.Equal(1, rig.Ops(OperationKind.Move, OperationState.Blocked));
        Assert.Equal(1, rig.OpenIssues("move-unsupported"));
        Assert.Equal(1, rig.Count("SELECT COUNT(*) FROM issue WHERE resolved=0"));   // that one cause, reported once
        Assert.Equal("attention", rig.Engine.Status().State);
        Assert.NotEqual("Ready", rig.Engine.Status().CutoverReadiness);
        Assert.False((await rig.Engine.VerifyAsync(VerifyLevel.Standard, default)).Clean);   // the copy is not where the source is
    }

    [Fact]
    public async Task Uidvalidity_reset_at_the_destination_is_recovered_without_duplicates_or_blind_moves()
    {
        var (rig, src, dst) = Abc();
        await using var _ = rig;
        var items = Enumerable.Range(0, 6).Select(i => src.Deliver("Inbox", Mime.Build($"reset {i}"))).ToList();
        await rig.SyncAsync();
        dst.ResetUidValidity("INBOX");
        src.Deliver("Inbox", Mime.Build("after reset"));
        src.Move("Inbox", items[0], "A");
        await rig.SyncAsync();
        await rig.SettleAsync();
        Assert.Equal(7, dst.Total);
        Assert.Equal(7, dst.AppendCalls);
        Assert.Equal(1, dst.Subjects("INBOX").Count(s => s == "after reset"));
        Assert.Equal(7, dst.Subjects("INBOX").Concat(dst.Subjects("A")).Distinct().Count());
        Assert.Equal(0, dst.MoveCalls);                                           // no move on identifiers that no longer prove anything
        Assert.Equal(7, dst.Count("INBOX"));
        Assert.Equal(6, rig.Bindings(Ownership.Unknown));                         // ownership of the six is not fabricated back
        Assert.Equal(1, rig.Bindings(Ownership.Created));                         // only the message uploaded after the reset is owned
        Assert.Equal(1, rig.OpenIssues("target-uidvalidity"));
        Assert.Equal(0, rig.Count("SELECT COUNT(*) FROM operation WHERE kind=? AND state IN (0,1,2,4,5)", OperationKind.Move));
    }

    [Fact]
    public async Task Lost_database_is_rebuilt_from_the_destination_without_duplicating_mail()
    {
        var (rig, src, dst) = Abc();
        await using var _ = rig;
        for (var i = 0; i < 20; i++) src.Deliver("Inbox", Mime.Build($"lost db {i}"));
        await rig.SyncAsync();
        await rig.RestartAsync(deleteDatabase: true);
        // The engineer configures the same job again.
        rig.Store.Save(new SourceAccount { Id = S, Name = S, Kind = SourceKind.Synthetic, Address = S });
        rig.Store.Save(new TargetMailbox { Id = D, Name = D, MailboxAddress = D, SignedInIdentity = D, TenantId = "tenant-a" });
        rig.AddSet("s");
        rig.Map("s", S, "Inbox", D, "INBOX");
        src.Deliver("Inbox", Mime.Build("new after rebuild"));
        await rig.SyncAsync();
        Assert.Equal(21, dst.Count("INBOX"));
        Assert.Equal(21, dst.AppendCalls);                       // 20 before + exactly 1 after
    }

    [Fact]
    public async Task Source_unavailable_then_back_catches_up_and_reports_the_outage()
    {
        var (rig, src, dst) = Abc();
        await using var _ = rig;
        src.Deliver("Inbox", Mime.Build("before outage"));
        await rig.SyncAsync();
        src.Unavailable = true;                                   // PST disconnected, Outlook closed, permission lost
        src.Deliver("Inbox", Mime.Build("during outage"));
        await rig.SyncAsync();
        rig.Time.Advance(TimeSpan.FromMinutes(10));               // well past the settlement window, still unreachable
        await rig.SyncAsync();
        Assert.Equal(1, dst.Count("INBOX"));
        var during = rig.Engine.Status();
        Assert.NotEqual("Ready", during.CutoverReadiness);
        Assert.Equal("offline", during.State);
        Assert.Equal("unavailable", Assert.Single(during.Sources).State);
        Assert.False(during.UpToDate);
        Assert.Equal(1, rig.OpenIssues("source-unavailable"));    // the outage is reported
        // Unknown is not absent: nothing vanished, nothing departed, nothing was moved or queued for deletion.
        Assert.Equal(0, rig.Count("SELECT COUNT(*) FROM tracked_item WHERE state<>0"));
        Assert.Equal(0, rig.Count("SELECT COUNT(*) FROM operation WHERE kind<>?", OperationKind.Upload));
        Assert.Equal(0, dst.MoveCalls);

        src.Unavailable = false;
        rig.Time.Advance(TimeSpan.FromMinutes(30));
        await rig.SyncAsync();
        Assert.Equal(2, dst.Count("INBOX"));
        Assert.Equal(0, rig.OpenIssues("source-unavailable"));
        Assert.Equal("connected", Assert.Single(rig.Engine.Status().Sources).State);
        Assert.True(rig.Engine.Status().UpToDate);
    }

    [Fact]
    public async Task Incomplete_listing_is_never_treated_as_deletion_or_as_the_origin_of_a_move()
    {
        var (rig, src, dst) = Abc();
        await using var _ = rig;
        var m = src.Deliver("A", Mime.Build("offline folder"));
        await rig.SyncAsync();
        src.Folder("A").IncompleteListing = true;                 // e.g. headers-only cache, partial sync
        src.Copy(m, "B");
        await rig.SyncAsync();
        await rig.SettleAsync();
        Assert.Equal(["offline folder"], dst.Subjects("A"));
        Assert.Equal(0, dst.MoveCalls);
    }

    [Theory]
    [InlineData(Fault.Auth)]
    [InlineData(Fault.Quota)]
    [InlineData(Fault.Throttle)]
    public async Task Destination_refusals_pause_work_without_data_loss_and_resume_afterwards(Fault fault)
    {
        var (rig, src, dst) = Abc();
        await using var _ = rig;
        // A second job into another mailbox runs at the same time and must not be affected.
        var otherSource = rig.AddSource("other@old.example");
        var otherMailbox = rig.AddMailbox("other@new.example", "tenant-b");
        otherSource.Folder("Inbox");
        rig.AddSet("other");
        rig.Map("other", "other@old.example", "Inbox", "other@new.example", "INBOX");
        for (var i = 0; i < 3; i++) otherSource.Deliver("Inbox", Mime.Build($"unaffected {i}"));

        dst.NextAppend = fault;
        for (var i = 0; i < 3; i++) src.Deliver("Inbox", Mime.Build($"refused {i}"));
        await rig.SyncAsync();
        Assert.True(dst.Count("INBOX") < 3);
        Assert.Equal(3, otherMailbox.Count("INBOX"));             // the unaffected job continued
        var status = rig.Engine.Status();
        if (fault == Fault.Auth) Assert.True(status.AuthRequired);
        Assert.NotEqual("Ready", status.CutoverReadiness);
        Assert.Equal(0, rig.Ops(OperationKind.Upload, OperationState.Failed));   // waiting, not failed
        // Actionable: the affected mailbox is named with its state, the other one is healthy.
        Assert.Equal(fault == Fault.Auth ? "auth-required" : fault == Fault.Quota ? "quota" : "connected", status.Targets.Single(t => t.Id == D).State);
        Assert.Equal("connected", status.Targets.Single(t => t.Id == "other@new.example").State);
        if (fault != Fault.Throttle) Assert.Equal(1, rig.OpenIssues(fault == Fault.Auth ? "auth-required" : "quota"));

        if (fault == Fault.Auth) await rig.Engine.AccountChangedAsync(D);   // the user signed in again
        rig.Time.Advance(TimeSpan.FromHours(2));
        rig.Engine.Retry("engineer");
        await rig.SyncAsync();
        Assert.Equal(3, dst.Count("INBOX"));
        Assert.Equal(3, dst.Subjects("INBOX").Distinct().Count());
    }

    [Fact]
    public async Task Destination_offline_or_imap_blocked_keeps_everything_queued()
    {
        var (rig, src, dst) = Abc();
        await using var _ = rig;
        dst.Unavailable = true;
        for (var i = 0; i < 4; i++) src.Deliver("Inbox", Mime.Build($"queued {i}"));
        await rig.SyncAsync();
        Assert.Equal(0, dst.Count("INBOX"));
        Assert.Equal(0, rig.Ops(OperationKind.Upload, OperationState.Failed));
        dst.Unavailable = false;
        rig.Time.Advance(TimeSpan.FromHours(1));
        await rig.SyncAsync();
        Assert.Equal(4, dst.Count("INBOX"));
    }

    // ---- configuration changes -----------------------------------------------------------------------

    [Fact]
    public async Task Two_tenants_and_fan_out_stay_isolated()
    {
        await using var rig = new Rig();
        var a = rig.AddSource("a@old.example");
        var b = rig.AddSource("b@old.example");
        var t1 = rig.AddMailbox("one@tenant1.example", "tenant-1");
        var t2 = rig.AddMailbox("two@tenant2.example", "tenant-2");
        var shared = rig.AddMailbox("shared@tenant1.example", "tenant-1");
        a.Folder("Inbox"); a.Folder("Filed"); b.Folder("Inbox");
        rig.AddSet("a-primary"); rig.AddSet("a-archive", ReplicationPolicy.CopyOnly); rig.AddSet("b");
        rig.Map("a-primary", "a@old.example", "Inbox", "one@tenant1.example", "INBOX");
        rig.Map("a-primary", "a@old.example", "Filed", "one@tenant1.example", "Filed");
        rig.Map("a-archive", "a@old.example", "Inbox", "shared@tenant1.example", "Archive/A");     // fan-out of the same folder
        rig.Map("b", "b@old.example", "Inbox", "two@tenant2.example", "INBOX");

        var m = a.Deliver("Inbox", Mime.Build("from a"));
        b.Deliver("Inbox", Mime.Build("from b"));
        await rig.SyncAsync();
        a.Move("Inbox", m, "Filed");
        await rig.SyncAsync();
        await rig.SettleAsync();

        Assert.Equal(["from a"], t1.Subjects("Filed"));
        Assert.Empty(t1.Subjects("INBOX"));
        Assert.Equal(["from a"], shared.Subjects("Archive/A"));   // the Copy Only branch keeps its copy
        Assert.Equal(["from b"], t2.Subjects("INBOX"));
        Assert.Equal(1, t1.Total); Assert.Equal(1, t2.Total); Assert.Equal(1, shared.Total);
    }

    [Fact]
    public async Task Fan_in_from_two_sources_into_one_folder_keeps_both_and_follows_each_move()
    {
        await using var rig = new Rig();
        var a = rig.AddSource("a@old.example");
        var b = rig.AddSource("b@old.example");
        var dst = rig.AddMailbox(D);
        a.Folder("Inbox"); a.Folder("Done"); b.Folder("Inbox");
        rig.AddSet("a"); rig.AddSet("b");
        rig.Map("a", "a@old.example", "Inbox", D, "Team");
        rig.Map("a", "a@old.example", "Done", D, "Team/Done");
        rig.Map("b", "b@old.example", "Inbox", D, "Team");
        var same = Mime.Build("sent to both", messageId: "both@x.example");
        var inA = a.Deliver("Inbox", same);
        b.Deliver("Inbox", same);
        a.Deliver("Inbox", Mime.Build("only a"));
        await rig.SyncAsync();
        a.Move("Inbox", inA, "Done");
        await rig.SyncAsync();
        await rig.SettleAsync();
        Assert.Contains("only a", dst.Subjects("Team"));
        Assert.Contains("sent to both", dst.Subjects("Team"));    // b's view still has it in its Inbox
        Assert.Equal(["sent to both"], dst.Subjects("Team/Done"));
    }

    [Fact]
    public async Task New_subfolder_is_discovered_and_a_move_into_it_is_followed()
    {
        await using var rig = new Rig();
        var src = rig.AddSource(S);
        var dst = rig.AddMailbox(D);
        src.Folder("Inbox"); src.Folder("Customers");
        rig.AddSet("s");
        rig.Map("s", S, "Inbox", D, "INBOX");
        rig.Map("s", S, "Customers", D, "Customers", children: true);
        var m = src.Deliver("Inbox", Mime.Build("for a new customer"));
        await rig.SyncAsync();
        src.Folder("Customers/New Co");
        src.Move("Inbox", m, "Customers/New Co");
        await rig.SyncAsync();
        await rig.SettleAsync();
        Assert.Equal(["for a new customer"], dst.Subjects("Customers/New Co"));
        Assert.Equal(1, dst.Total);
    }

    [Fact]
    public async Task Excluded_subtree_is_not_migrated_and_a_move_into_it_leaves_the_copy()
    {
        await using var rig = new Rig();
        var src = rig.AddSource(S);
        var dst = rig.AddMailbox(D);
        src.Folder("Inbox"); src.Folder("Customers");
        var priv = src.Folder("Customers/Private");
        rig.AddSet("s");
        rig.Map("s", S, "Inbox", D, "INBOX");
        rig.Map("s", S, "Customers", D, "Customers", children: true, customise: m => m with { ExcludedFolderIds = [priv.Id] });
        src.Deliver("Customers/Private", Mime.Build("secret"));
        var m = src.Deliver("Inbox", Mime.Build("goes private"));
        await rig.SyncAsync();
        src.Move("Inbox", m, "Customers/Private");
        await rig.SyncAsync();
        await rig.SettleAsync();
        Assert.Equal(["goes private"], dst.Subjects("INBOX"));
        Assert.Equal(1, dst.Total);
    }

    [Fact]
    public async Task Date_range_boundaries_are_inclusive_in_the_configured_time_zone()
    {
        await using var rig = new Rig();
        var src = rig.AddSource(S);
        var dst = rig.AddMailbox(D);
        src.Folder("Inbox");
        rig.AddSet("s");
        rig.Map("s", S, "Inbox", D, "INBOX", customise: m => m with
        {
            History = HistoryMode.DateRange, RangeFrom = new DateOnly(2025, 3, 30), RangeTo = new DateOnly(2025, 3, 31), TimeZoneId = "Europe/London", Monitor = false,
        });
        // 30 March 2025 is the day British Summer Time starts.
        src.Deliver("Inbox", Mime.Build("just before"), received: new DateTimeOffset(2025, 3, 29, 23, 59, 59, TimeSpan.Zero));
        src.Deliver("Inbox", Mime.Build("first second"), received: new DateTimeOffset(2025, 3, 30, 0, 0, 0, TimeSpan.Zero));
        src.Deliver("Inbox", Mime.Build("last second"), received: new DateTimeOffset(2025, 3, 31, 22, 59, 59, TimeSpan.Zero));   // 23:59:59 BST
        src.Deliver("Inbox", Mime.Build("just after"), received: new DateTimeOffset(2025, 3, 31, 23, 0, 0, TimeSpan.Zero));      // 00:00 BST on 1 April
        await rig.SyncAsync();
        Assert.Equal(["first second", "last second"], dst.Subjects("INBOX"));
    }

    [Fact]
    public async Task New_mail_only_baseline_skips_history_but_follows_new_arrivals()
    {
        await using var rig = new Rig();
        var src = rig.AddSource(S);
        var dst = rig.AddMailbox(D);
        src.Folder("Inbox"); src.Folder("A");
        for (var i = 0; i < 10; i++) src.Deliver("Inbox", Mime.Build($"old {i}"));
        rig.AddSet("s");
        rig.Map("s", S, "Inbox", D, "INBOX", customise: m => m with { History = HistoryMode.NewMailOnly });
        rig.Map("s", S, "A", D, "A", customise: m => m with { History = HistoryMode.NewMailOnly });
        await rig.SyncAsync();
        Assert.Equal(0, dst.Total);
        var old = src.Folder("Inbox").Items[0];
        src.Move("Inbox", old, "A");                               // filing old mail does not import it
        var fresh = src.Deliver("Inbox", Mime.Build("new arrival"));
        await rig.SyncAsync();
        src.Move("Inbox", fresh, "A");
        await rig.SyncAsync();
        await rig.SettleAsync();
        Assert.Equal(["new arrival"], dst.Subjects("A"));
        Assert.Equal(1, dst.Total);
    }

    [Fact]
    public async Task Mapping_edit_retargets_future_work_and_never_moves_already_migrated_mail_silently()
    {
        var (rig, src, dst) = Abc();
        await using var _ = rig;
        src.Deliver("A", Mime.Build("before edit"));
        await rig.SyncAsync();
        rig.Map("s", S, "A", D, "Renamed A");
        src.Deliver("A", Mime.Build("after edit"));
        await rig.SyncAsync();
        await rig.SettleAsync();
        Assert.Equal(["after edit"], dst.Subjects("Renamed A"));
        Assert.Equal(["before edit"], dst.Subjects("A"));
        Assert.Equal(2, dst.AppendCalls);
    }

    [Fact]
    public async Task Live_mail_overtakes_a_large_backfill()
    {
        var (rig, src, dst) = Abc();
        await using var _ = rig;
        for (var i = 0; i < 400; i++) src.Deliver("A", Mime.Build($"history {i:000}"));
        // Scan and plan the history, execute only a little of it.
        foreach (var a in rig.Store.SourceAccounts()) await rig.Engine.AccountCycleAsync(a, true, default);
        await rig.Engine.CorrelateAsync(default);
        var mailbox = rig.Store.TargetMailboxes().Single();
        for (var i = 0; i < 20; i++) await rig.Engine.Executor.ExecuteNextAsync(mailbox, default);

        rig.Time.Advance(TimeSpan.FromMinutes(5));
        src.Deliver("Inbox", Mime.Build("urgent new mail"), received: rig.Time.GetUtcNow(), notify: true);
        foreach (var a in rig.Store.SourceAccounts()) await rig.Engine.AccountCycleAsync(a, false, default);
        await rig.Engine.CorrelateAsync(default);
        for (var i = 0; i < 3; i++) await rig.Engine.Executor.ExecuteNextAsync(mailbox, default);

        Assert.Equal(["urgent new mail"], dst.Subjects("INBOX"));               // delivered within a few operations
        Assert.Equal(22, dst.Count("A"));                                       // it went first, and the backfill carried straight on
        await rig.SyncAsync();
        Assert.Equal(400, dst.Count("A"));
        Assert.Equal(401, dst.AppendCalls);
    }

    [Fact]
    public async Task Global_pause_stops_all_work_and_the_safety_stop_halts_every_write_to_microsoft_365()
    {
        var (rig, src, dst) = Abc(ReplicationPolicy.FullMirror, s => s with { Switches = s.Switches with { ReadState = true, DeletionHandling = true }, SoftDeleteGraceHours = 24 });
        await using var _ = rig;
        rig.Engine.Pause("engineer");
        var m = src.Deliver("Inbox", Mime.Build("paused"));
        var read = src.Deliver("Inbox", Mime.Build("read later"));
        var gone = src.Deliver("Inbox", Mime.Build("deleted at the source"));
        await rig.SyncAsync();
        Assert.Equal(0, dst.Total);
        rig.Engine.Resume("engineer");
        await rig.SyncAsync();
        Assert.Equal(3, dst.Total);
        // A deletion at the source, past its grace period: the batch is proposed and waits for the engineer.
        src.Delete("Inbox", gone);
        await rig.SyncAsync();
        await rig.SettleAsync();
        rig.Time.Advance(TimeSpan.FromHours(25));
        await rig.SyncAsync();
        var softDelete = rig.Count("SELECT id FROM approval WHERE kind='soft-delete' AND status='pending'");
        var foldersBefore = dst.FoldersCreated;

        // The safety stop halts every write: uploads, folder creation, moves, flag changes and soft deletions.
        rig.Engine.SetSafetyStop(true, "engineer");
        rig.Engine.Correlation.DecideApproval(softDelete, true, "engineer", "customer confirmed");   // approved: would move the copy to Deleted Items
        src.Move("Inbox", m, "A");                                // would be a move (and would create the folder A)
        src.Deliver("Inbox", Mime.Build("waits for the stop"));   // would be an upload
        src.Deliver("B", Mime.Build("needs a new folder"));       // would create the folder B
        read.Flags = MailFlags.Seen;                              // would be a flag change
        await rig.SyncAsync();
        await rig.SettleAsync();
        Assert.Equal(3, dst.AppendCalls);
        Assert.Equal(0, dst.MoveCalls);
        Assert.Equal(0, dst.FlagCalls);
        Assert.Equal(foldersBefore, dst.FoldersCreated);
        Assert.Equal(["deleted at the source", "paused", "read later"], dst.Subjects("INBOX"));
        Assert.Equal(0, dst.Count("Deleted Items"));

        // Scanning and correlation carried on, so status is current; the work waits and nothing has failed.
        var stopped = rig.Engine.Status();
        Assert.True(stopped.SafetyStop);
        Assert.False(stopped.UpToDate);
        Assert.Equal(3, stopped.QueueLive + stopped.QueueHistorical);   // the two uploads and the flag change
        Assert.Equal(2, stopped.QueueMoves);                            // the move and the approved soft deletion
        Assert.Equal(0, stopped.Failed);
        Assert.Equal(0, rig.Count("SELECT COUNT(*) FROM operation WHERE state IN (0,4) AND attempts>0"));   // no retry budget was used
        Assert.Equal(0, rig.Count("SELECT COUNT(*) FROM operation WHERE state IN (5,6)"));

        rig.Engine.SetSafetyStop(false, "engineer");
        await rig.SyncAsync();
        Assert.Equal(["paused"], dst.Subjects("A"));
        Assert.Equal(["read later", "waits for the stop"], dst.Subjects("INBOX"));
        Assert.Equal(["needs a new folder"], dst.Subjects("B"));
        Assert.Equal(["deleted at the source"], dst.Subjects("Deleted Items"));
        Assert.Equal(MailFlags.Seen, dst.Folders["INBOX"].Messages.Single(x => Rigs.Subject(x) == "read later").Flags);
        Assert.Equal(5, dst.AppendCalls);
        Assert.Equal(2, dst.MoveCalls);
        Assert.Equal(1, dst.FlagCalls);
    }

    [Theory]
    [InlineData(false)]   // the safety stop
    [InlineData(true)]    // the global pause
    public async Task Stop_or_pause_engaged_while_a_message_is_being_read_defers_the_upload_without_writing(bool pause)
    {
        var (rig, src, dst) = Abc();
        await using var _ = rig;
        src.Deliver("B", Mime.Build("caught mid-way"));           // its destination folder does not exist yet
        await rig.ScanAndCorrelateAsync();
        src.FetchDelay = TimeSpan.FromMilliseconds(400);
        var mailbox = rig.Store.TargetMailboxes().Single();
        var folders = dst.FoldersCreated;
        var upload = Task.Run(() => rig.Engine.Executor.ExecuteNextAsync(mailbox, default));
        await Rigs.UntilAsync(() => src.Fetches.Now == 1);        // the operation was picked before the stop
        Halt(rig, pause, true);
        await upload;

        Assert.Equal(0, dst.AppendCalls);
        Assert.Equal(folders, dst.FoldersCreated);                // creating its folder would have been a write too
        Assert.Equal(1, rig.Count("SELECT COUNT(*) FROM operation WHERE state=? AND attempts=0 AND reason=?", OperationState.Retryable, pause ? Executor.PausedReason : Executor.SafetyStopReason));
        Halt(rig, pause, false);                                  // releasing it lets the deferred work run at once
        await rig.SyncAsync();
        Assert.Equal(["caught mid-way"], dst.Subjects("B"));
    }

    private static void Halt(Rig rig, bool pause, bool on)
    {
        if (!pause) rig.Engine.SetSafetyStop(on, "engineer");
        else if (on) rig.Engine.Pause("engineer");
        else rig.Engine.Resume("engineer");
    }

    public enum LateWrite { Upload, MoveIntoNewFolder, FlagUpdate, SoftDelete }

    /// <summary>
    /// The stop or the pause is engaged at the last moment before a write: the operation was picked, holds its
    /// folder lock and a place among the tenant's writes, and is reading the destination to prove what it is
    /// about to write to. Nothing may be written after that read.
    /// </summary>
    [Theory]
    [InlineData(LateWrite.Upload, false)]
    [InlineData(LateWrite.Upload, true)]
    [InlineData(LateWrite.MoveIntoNewFolder, false)]
    [InlineData(LateWrite.MoveIntoNewFolder, true)]
    [InlineData(LateWrite.FlagUpdate, false)]
    [InlineData(LateWrite.FlagUpdate, true)]
    [InlineData(LateWrite.SoftDelete, false)]
    [InlineData(LateWrite.SoftDelete, true)]
    public async Task Stop_or_pause_engaged_after_the_destination_was_read_still_prevents_the_write(LateWrite write, bool pause)
    {
        var (rig, src, dst) = Abc(ReplicationPolicy.FullMirror, s => s with { Switches = s.Switches with { ReadState = true, DeletionHandling = true }, SoftDeleteGraceHours = 24 });
        await using var _ = rig;
        var m = src.Deliver("Inbox", Mime.Build("the message"));
        if (write != LateWrite.Upload) await rig.SyncAsync();
        OperationKind kind;
        string lastRead;
        switch (write)
        {
            case LateWrite.Upload:
                kind = OperationKind.Upload; lastRead = "EnsureFolder";           // the state of the folder, asked for under the folder lock just before the APPEND
                break;
            case LateWrite.MoveIntoNewFolder:
                src.Move("Inbox", m, "A");                                        // the destination folder A does not exist yet
                kind = OperationKind.Move; lastRead = "FetchOne";                 // the proof that the copy is still MailBridge's own
                break;
            case LateWrite.FlagUpdate:
                m.Flags = MailFlags.Seen;
                kind = OperationKind.SyncFlags; lastRead = "FetchOne";
                break;
            default:
                src.Delete("Inbox", m);
                await rig.SyncAsync();
                await rig.SettleAsync();
                rig.Time.Advance(TimeSpan.FromHours(25));
                await rig.SyncAsync();
                rig.Engine.Correlation.DecideApproval(rig.Count("SELECT id FROM approval WHERE kind='soft-delete' AND status='pending'"), true, "engineer", "customer confirmed");
                kind = OperationKind.SoftDelete; lastRead = "FetchOne";
                break;
        }
        if (write != LateWrite.SoftDelete) await rig.ScanAndCorrelateAsync();
        Assert.Equal(1, rig.Ops(kind, OperationState.Planned));
        var (appends, moves, flags, folders) = (dst.AppendCalls, dst.MoveCalls, dst.FlagCalls, dst.FoldersCreated);

        var engaged = false;
        dst.BeforeRead = read =>
        {
            if (read != lastRead || engaged) return;
            engaged = true;
            Halt(rig, pause, true);
        };
        await rig.ExecuteAsync(D);
        dst.BeforeRead = null;

        Assert.True(engaged);                                     // the operation had got as far as reading the destination
        Assert.Equal((appends, moves, flags, folders), (dst.AppendCalls, dst.MoveCalls, dst.FlagCalls, dst.FoldersCreated));   // and wrote nothing
        Assert.Equal(1, rig.Count("SELECT COUNT(*) FROM operation WHERE kind=? AND state=? AND attempts=0 AND reason=?", kind, OperationState.Retryable, pause ? Executor.PausedReason : Executor.SafetyStopReason));
        Assert.Equal(0, rig.Count("SELECT COUNT(*) FROM operation WHERE state IN (1,2,5,6)"));   // waiting, not in flight, uncertain, blocked or failed

        Halt(rig, pause, false);
        await rig.SyncAsync();
        await rig.SettleAsync();
        Assert.Equal(1, rig.Ops(kind, OperationState.Verified));
        Assert.Equal(1, dst.Total);
        Assert.Equal(["the message"], dst.Subjects(write switch { LateWrite.MoveIntoNewFolder => "A", LateWrite.SoftDelete => "Deleted Items", _ => "INBOX" }));
        if (write == LateWrite.FlagUpdate) Assert.Equal(MailFlags.Seen, dst.Folders["INBOX"].Messages.Single().Flags);
    }

    [Fact]
    public async Task Verification_and_cutover_readiness_reflect_the_true_state()
    {
        var (rig, src, dst) = Abc();
        await using var _ = rig;
        for (var i = 0; i < 5; i++) src.Deliver("Inbox", Mime.Build($"verify {i}"));
        await rig.SyncAsync();
        var cutover = await rig.Engine.CutoverCheckAsync(VerifyLevel.Deep, default);
        Assert.Equal("Ready", cutover.Readiness);

        // Someone deletes a migrated message in Microsoft 365: it must be reported, not hidden.
        dst.UserDelete("INBOX", dst.Folders["INBOX"].Messages[0].Uid);
        var after = await rig.Engine.CutoverCheckAsync(VerifyLevel.Standard, default);
        Assert.NotEqual("Ready", after.Readiness);
        Assert.False(after.Verification.Clean);
    }

    [Fact]
    public async Task Large_inventory_is_processed_with_bounded_work()
    {
        var (rig, src, dst) = Abc();
        await using var _ = rig;
        const int n = 5000;
        for (var i = 0; i < n; i++) src.Deliver(i % 2 == 0 ? "Inbox" : "A", Mime.Build($"bulk {i}"));
        var sw = System.Diagnostics.Stopwatch.StartNew();
        await rig.SyncAsync();
        var first = sw.Elapsed;
        Assert.Equal(n, dst.Total);
        sw.Restart();
        await rig.SyncAsync();                                     // a no-change pass must be cheap
        Assert.Equal(n, dst.AppendCalls);
        // Bounded work is asserted by counts and by the idle pass being far cheaper than the first. No absolute time
        // limit: synchronous=FULL makes every commit wait for the disk, and disks differ by an order of magnitude.
        Assert.True(sw.Elapsed < first / 5, $"idle pass {sw.Elapsed} vs initial {first}");
    }

    // ---- cost of looking at the destination before every write ---------------------------------------

    [Fact]
    public async Task Bulk_upload_looks_at_the_folder_before_every_write_but_reads_its_index_only_when_something_new_is_there()
    {
        var (rig, src, dst) = Abc();
        await using var _ = rig;
        dst.UserAdd("INBOX", Mime.Build("was already there"));
        const int n = 300;
        for (var i = 0; i < n; i++) src.Deliver("Inbox", Mime.Build($"bulk {i}"));
        await rig.SyncAsync();

        Assert.Equal(n, dst.AppendCalls);
        Assert.Equal(n + 1, dst.Count("INBOX"));
        Assert.True(dst.FolderLooks >= n, $"{dst.FolderLooks} looks for {n} writes");   // the look before every write is still made
        Assert.Equal(1, dst.IndexFetches);                                                // the mail that was already there, read once
        Assert.Equal(n, rig.Count("SELECT COUNT(*) FROM binding WHERE ownership=? AND state=?", Ownership.Created, BindingState.Active));
    }

    [Fact]
    public async Task Mail_someone_else_puts_in_the_destination_between_two_uploads_is_read_before_the_next_write()
    {
        var (rig, src, dst) = Abc();
        await using var _ = rig;
        for (var i = 0; i < 5; i++) src.Deliver("Inbox", Mime.Build($"first {i}"));
        await rig.SyncAsync();
        Assert.Equal(0, dst.IndexFetches);                                                // an empty folder, then only MailBridge's own uploads

        // Dual delivery: the same message reaches Microsoft 365 directly and, afterwards, the old account.
        var twin = Mime.Build("arrives twice");
        dst.UserAdd("INBOX", twin);
        src.Deliver("Inbox", twin);
        src.Deliver("Inbox", Mime.Build("after"));
        await rig.SyncAsync();
        await rig.SettleAsync();

        Assert.Equal(6, dst.AppendCalls);                                                 // five, and "after": the twin was recognised
        Assert.Equal(7, dst.Count("INBOX"));
        Assert.Equal(1, rig.Count("SELECT COUNT(*) FROM binding WHERE ownership=?", Ownership.MatchedExisting));
        Assert.InRange(dst.IndexFetches, 1, 2);                                           // read because the server was ahead of the index, not for every message
    }

    [Fact]
    public async Task Upload_into_a_folder_whose_identifiers_were_reset_reads_the_folder_again()
    {
        var (rig, src, dst) = Abc();
        await using var _ = rig;
        for (var i = 0; i < 3; i++) src.Deliver("Inbox", Mime.Build($"before {i}"));
        await rig.SyncAsync();
        var fetches = dst.IndexFetches;

        dst.ResetUidValidity("INBOX");
        src.Deliver("Inbox", Mime.Build("after the reset"));
        await rig.SyncAsync();
        await rig.SettleAsync();

        Assert.True(dst.IndexFetches > fetches);                                          // the index was void and was read afresh
        Assert.Equal(4, dst.Count("INBOX"));
        Assert.Equal(1, rig.Count("SELECT COUNT(*) FROM issue WHERE code='target-uidvalidity'"));
    }

    // ---- warnings about how messages were converted --------------------------------------------------

    [Fact]
    public async Task How_a_source_converts_every_message_is_one_warning_for_the_account_not_one_per_message()
    {
        var (rig, src, dst) = Abc();
        await using var _ = rig;
        src.ConversionNote = "Messages read through Outlook are rebuilt from their Outlook properties (the converter is not available).";
        const int n = 60;
        for (var i = 0; i < n; i++) src.Deliver("Inbox", Mime.Build($"rebuilt {i}"));
        var damaged = src.Deliver("Inbox", Mime.Build("with a damaged attachment"));
        damaged.FidelityNotes.Add("Attachment 'scan.pdf' could not be read (Outlook could not save it) and is NOT in the migrated copy.");
        damaged.FidelityNotes.Add("The message has no Internet Message-ID; none was invented.");
        await rig.SyncAsync();
        Assert.Equal(n + 1, dst.Count("INBOX"));

        // One warning about the account, however many messages it concerns.
        var account = rig.Store.Issues().Where(i => i.Code == "fidelity-conversion").ToList();
        var said = Assert.Single(account);
        Assert.Equal("src:" + S, said.Scope);
        Assert.Null(said.ItemId);
        Assert.Equal(1, said.Occurrences);                                                // said once, not counted up with every message
        Assert.Contains("rebuilt from their Outlook properties", said.Message);
        Assert.False(string.IsNullOrWhiteSpace(said.Remediation));

        // What concerns one message is one warning on that message, and says everything that was noticed.
        var perMessage = rig.Store.Issues().Where(i => i.Code == "fidelity").ToList();
        var note = Assert.Single(perMessage);
        Assert.NotNull(note.ItemId);
        Assert.Contains("scan.pdf", note.Message);
        Assert.Contains("no Internet Message-ID", note.Message);
        Assert.Equal(2, rig.Store.Issues().Count(i => i.Code.StartsWith("fidelity")));

        // A different explanation later (Outlook was updated, say) replaces the warning instead of adding one.
        src.ConversionNote = "Messages read through Outlook are rebuilt from their Outlook properties (another cause).";
        src.Deliver("Inbox", Mime.Build("later"));
        await rig.SyncAsync();
        await rig.SettleAsync();
        said = Assert.Single(rig.Store.Issues(), i => i.Code == "fidelity-conversion");
        Assert.Contains("another cause", said.Message);
    }

    [Fact]
    public async Task The_activity_list_says_where_the_time_of_an_upload_went()
    {
        var (rig, src, dst) = Abc();
        await using var _ = rig;
        src.Deliver("Inbox", Mime.Build("timed"));
        await rig.SyncAsync();
        Assert.Equal(1, dst.Count("INBOX"));
        var detail = rig.Store.Db.Scalar<string>("SELECT detail FROM activity WHERE action='upload' AND outcome='done'");
        Assert.Matches(@"reading the source \d+\.\d s, waiting for its turn \d+\.\d s, writing to Microsoft 365 \d+\.\d s", detail);
    }
}
