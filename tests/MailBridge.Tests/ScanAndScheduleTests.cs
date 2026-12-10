using MailBridge.Core;
using MailBridge.Engine;
using MailBridge.Testing;

namespace MailBridge.Tests;

/// <summary>
/// What a scan may conclude, when scans run, and what the engine reports while its view of the source is
/// incomplete. Synthetic accounts; simulation, not live proof.
/// </summary>
public class ScanAndScheduleTests
{
    private const string S = Rigs.S, D = Rigs.D;

    // ---- one scan of a folder at a time ----------------------------------------------------------------------

    [Fact]
    public async Task Two_scans_of_one_folder_never_overlap_and_new_mail_between_them_is_not_lost()
    {
        var (rig, src, dst) = Rigs.Single();
        await using var _ = rig;
        src.Deliver("Inbox", Mime.Build("already there"));
        await rig.SyncAsync();
        var account = rig.Store.SourceAccounts().Single();
        var folder = rig.Store.Folders().Single(f => f.Path == "Inbox");

        // One pass (the cutover check, say) lists the Inbox; the reply is slow.
        var hold = src.HoldNextListing();
        var slow = Task.Run(() => rig.Engine.Scanner.ScanFolderAsync(account, folder, "delta", default));
        await src.ListingHeld.Task.WaitAsync(TimeSpan.FromSeconds(20));

        // New mail arrives and a second pass (the background scheduler, woken by the notification) wants the same folder.
        src.Deliver("Inbox", Mime.Build("new mail during the overlap"));
        var second = Task.Run(() => rig.Engine.Scanner.ScanFolderAsync(account, rig.Store.Folder(folder.Id)!, "hint", default));
        await Task.Delay(300);
        Assert.False(second.IsCompleted);                        // it waits its turn instead of listing alongside
        Assert.Equal(1, src.Folder("Inbox").Listings - 1);       // one listing since the first sync: the slow one
        // A scan made between the pages of another folder's scan does not wait for a busy folder at all: it steps aside.
        Assert.False((await rig.Engine.Scanner.ScanFolderIfFreeAsync(account, folder, "hint", default)).Ran);

        hold.SetResult();
        Assert.Equal(0, (await slow).Added);                     // the older listing did not contain the new mail
        Assert.Equal(1, (await second).Added);                   // the second took its own, newer listing afterwards
        Assert.Equal(1, src.Folder("Inbox").ListingsInFlight.Peak);

        await rig.SyncAsync();
        await rig.SettleAsync();
        await rig.SettleAsync();
        Assert.Equal(["already there", "new mail during the overlap"], dst.Subjects("INBOX"));
        Assert.Equal(0, rig.Count("SELECT COUNT(*) FROM observation WHERE kind='vanished'"));   // nothing was taken for gone
        Assert.Equal(0, rig.Ops(OperationKind.Upload, OperationState.Cancelled));
        Assert.True(rig.Engine.Status().UpToDate);
    }

    [Fact]
    public async Task Pending_rescans_count_a_request_until_its_new_listing_has_finished()
    {
        var (rig, src, dst) = Rigs.Abc();
        await using var _ = rig;
        src.Deliver("Inbox", Mime.Build("one"));
        await rig.SyncAsync();
        Assert.Equal(0, rig.Engine.Status().PendingRescans);

        Assert.Equal(4, rig.Engine.RequestDelta("engineer"));
        Assert.Equal(4, rig.Engine.Status().PendingRescans);
        var hold = src.HoldNextListing();
        var run = Task.Run(() => rig.SyncAsync());
        await src.ListingHeld.Task.WaitAsync(TimeSpan.FromSeconds(20));
        Assert.Equal(4, rig.Engine.Status().PendingRescans);     // three waiting, and the one being listed is not done yet
        hold.SetResult();
        await run;
        Assert.Equal(0, rig.Engine.Status().PendingRescans);
    }

    [Fact]
    public async Task Scan_stopped_part_way_keeps_its_request_so_the_folder_is_listed_again()
    {
        var (rig, src, dst) = Rigs.Single();
        await using var _ = rig;
        src.Deliver("Inbox", Mime.Build("one"));
        await rig.SyncAsync();
        src.Deliver("Inbox", Mime.Build("arrived before the stop"), notify: true);
        Assert.Equal(1, rig.Engine.Status().PendingRescans);

        src.HoldNextListing();                                   // the listing is in progress when the agent is stopped
        using var cts = new CancellationTokenSource();
        var cycle = rig.Engine.AccountCycleAsync(rig.Store.SourceAccounts().Single(), false, cts.Token);
        await src.ListingHeld.Task.WaitAsync(TimeSpan.FromSeconds(20));
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => cycle);

        Assert.Equal(1, rig.Engine.Status().PendingRescans);     // the request was not lost with the interrupted scan
        Assert.Equal(1, rig.Count("SELECT COUNT(*) FROM scan WHERE error='interrupted'"));
        await rig.RestartAsync();
        await rig.Engine.RunUntilIdleAsync(forceScan: false, default);
        Assert.Equal(["arrived before the stop", "one"], dst.Subjects("INBOX"));
    }

    // ---- what disappearance may and may not mean ----------------------------------------------------------------

    [Fact]
    public async Task Mail_no_longer_offered_by_a_pop3_server_is_never_proposed_for_deletion()
    {
        await using var rig = new Rig();
        var src = rig.AddSource(S, kind: SourceKind.Pop3);
        src.DisappearanceMeaningful = false;
        var dst = rig.AddMailbox(D);
        src.Folder("Inbox");
        rig.AddSet("s", ReplicationPolicy.FullMirror, s => s with { Switches = s.Switches with { DeletionHandling = true }, SoftDeleteGraceHours = 24 });
        rig.Map("s", S, "Inbox", D, "INBOX");
        var items = Enumerable.Range(0, 3).Select(i => src.Deliver("Inbox", Mime.Build($"pop {i}"))).ToList();
        await rig.SyncAsync();
        foreach (var i in items) src.Delete("Inbox", i);         // server retention expired them, or another client downloaded them
        await rig.SyncAsync();
        rig.Time.Advance(TimeSpan.FromHours(25));
        await rig.SyncAsync();
        rig.Time.Advance(TimeSpan.FromDays(30));
        await rig.SyncAsync();

        Assert.Equal(0, rig.Count("SELECT COUNT(*) FROM approval"));
        Assert.Equal(0, rig.Count("SELECT COUNT(*) FROM operation WHERE kind=?", OperationKind.SoftDelete));
        Assert.Equal(3, dst.Count("INBOX"));
        Assert.Equal(3, rig.Count("SELECT COUNT(*) FROM tracked_item WHERE state=? AND departure_cause=?", ItemState.Departed, DepartureCause.NotOfferedBySource));
    }

    [Fact]
    public async Task Mail_in_a_folder_that_can_no_longer_be_seen_is_never_proposed_for_deletion()
    {
        var (rig, src, dst) = Rigs.Abc(ReplicationPolicy.FullMirror, s => s with { Switches = s.Switches with { DeletionHandling = true }, SoftDeleteGraceHours = 24 });
        await using var _ = rig;
        for (var i = 0; i < 4; i++) src.Deliver("A", Mime.Build($"in A {i}"));
        await rig.SyncAsync();
        src.Folder("A").Hidden = true;                           // access to the folder was removed: discovery no longer shows it
        await rig.SyncAsync();
        await rig.SettleAsync();
        rig.Time.Advance(TimeSpan.FromHours(25));
        await rig.SyncAsync();

        Assert.Equal(0, rig.Count("SELECT COUNT(*) FROM approval"));
        Assert.Equal(0, rig.Count("SELECT COUNT(*) FROM operation WHERE kind=?", OperationKind.SoftDelete));
        Assert.Equal(4, dst.Count("A"));
        Assert.Equal(4, rig.Count("SELECT COUNT(*) FROM tracked_item WHERE departure_cause=?", DepartureCause.FolderLost));
    }

    // ---- deletion proposals need a complete view, and a move out of the selection is not a deletion ---------------

    private static ReplicationSet MirrorDeletions(ReplicationSet s) => s with { Switches = s.Switches with { DeletionHandling = true }, SoftDeleteGraceHours = 24 };

    private static long Proposals(Rig rig) => rig.Count("SELECT COUNT(*) FROM approval WHERE kind='soft-delete'");

    private static async Task GraceAsync(Rig rig, int hours = 25)
    {
        await rig.SyncAsync();
        await rig.SettleAsync();
        rig.Time.Advance(TimeSpan.FromHours(hours));
        await rig.SyncAsync();
    }

    [Fact]
    public async Task Message_filed_into_a_mapped_folder_that_was_never_listed_completely_is_not_proposed_for_deletion()
    {
        var (rig, src, dst) = Rigs.Abc(ReplicationPolicy.FullMirror, MirrorDeletions);
        await using var _ = rig;
        var m = src.Deliver("Inbox", Mime.Build("filed, not deleted"));
        await rig.SyncAsync();
        // A folder that is mapped but that the source cannot list completely (partly synchronised).
        src.Folder("Partly").IncompleteListing = true;
        rig.Map("s", S, "Partly", D, "Partly");
        src.Deliver("Partly", Mime.Build("listed"));
        src.Deliver("Partly", Mime.Build("also there but not listed"));
        src.Move("Inbox", m, "Partly");                          // the user files the message there: it is in the half that is not listed
        await GraceAsync(rig);

        Assert.Equal(0, Proposals(rig));                         // a folder the set covers has never been seen whole: unknown, not gone
        Assert.Equal(["filed, not deleted"], dst.Subjects("INBOX"));

        src.Folder("Partly").IncompleteListing = false;          // repaired at the source: the message is found where it was filed
        rig.Time.AdvanceSeconds(rig.Store.Settings.LightReconcileSeconds + 1);
        await rig.SyncAsync();
        await rig.SettleAsync();
        Assert.Equal(0, Proposals(rig));
        Assert.Contains("filed, not deleted", dst.Subjects("Partly"));   // and its copy follows it
        Assert.Empty(dst.Subjects("INBOX"));
        Assert.Equal(0, dst.Count("Deleted Items"));
    }

    [Fact]
    public async Task Message_moved_to_another_account_of_the_set_that_cannot_be_read_is_not_proposed_for_deletion()
    {
        await using var rig = new Rig();
        var live = rig.AddSource("live@old.example");
        var archive = rig.AddSource("archive@old.example");
        var dst = rig.AddMailbox(D);
        live.Folder("Inbox"); archive.Folder("Archive");
        rig.AddSet("s", ReplicationPolicy.FullMirror, MirrorDeletions);
        rig.Map("s", "live@old.example", "Inbox", D, "INBOX");
        rig.Map("s", "archive@old.example", "Archive", D, "Archive");
        var bytes = Mime.Build("archived, not deleted");
        var m = live.Deliver("Inbox", bytes);
        await rig.SyncAsync();
        // The user drags it to the archive store; that store then cannot be read (a disconnected PST).
        live.Delete("Inbox", m);
        archive.Deliver("Archive", bytes);
        archive.Unavailable = true;
        await GraceAsync(rig);

        Assert.Equal(0, Proposals(rig));                         // an account of the set is unreachable: unknown, so nothing is proposed
        Assert.Equal(["archived, not deleted"], dst.Subjects("INBOX"));

        archive.Unavailable = false;                             // connected again: the message is found in the archive
        rig.Time.Advance(TimeSpan.FromMinutes(10));
        await rig.SyncAsync();
        await rig.SettleAsync();
        Assert.Equal(0, Proposals(rig));
        Assert.Equal(["archived, not deleted"], dst.Subjects("Archive"));
        Assert.Empty(dst.Subjects("INBOX"));
        Assert.Equal(1, dst.AppendCalls);
    }

    [Fact]
    public async Task Nothing_is_proposed_while_a_mapped_folder_has_not_been_listed_since_the_message_left()
    {
        var (rig, src, dst) = Rigs.Abc(ReplicationPolicy.FullMirror, MirrorDeletions);
        await using var _ = rig;
        var m = src.Deliver("Inbox", Mime.Build("filed into a folder that is not being read"));
        await rig.SyncAsync();
        rig.Engine.Pause("engineer", mappingId: $"s:{S}:C");     // C was inventoried before, but is not listed while its mapping is paused
        src.Move("Inbox", m, "C");
        await GraceAsync(rig);
        Assert.Equal(0, Proposals(rig));

        rig.Engine.Resume("engineer", mappingId: $"s:{S}:C");
        await rig.SyncAsync();
        await rig.SettleAsync();
        Assert.Equal(0, Proposals(rig));
        Assert.Equal(["filed into a folder that is not being read"], dst.Subjects("C"));
        Assert.Equal(1, dst.Total);
    }

    [Fact]
    public async Task Message_moved_to_a_folder_outside_the_selection_is_not_proposed_for_deletion_and_one_that_is_nowhere_is()
    {
        var (rig, src, dst) = Rigs.Abc(ReplicationPolicy.FullMirror, MirrorDeletions);
        await using var _ = rig;
        var kept = src.Deliver("Inbox", Mime.Build("kept in a folder that is not migrated"));
        var deleted = src.Deliver("Inbox", Mime.Build("deleted for good"));
        await rig.SyncAsync();
        src.Move("Inbox", kept, "Personal");                     // 'Personal' is not mapped: a move out of the selection
        src.Delete("Inbox", deleted);
        await GraceAsync(rig);

        var (items, summary) = Assert.Single(rig.Store.Db.Query("SELECT items, summary FROM approval WHERE kind='soft-delete' AND status='pending'", r => (r.I(0), r.S(1))));
        Assert.Equal(1, items);                                  // only the message that is in no folder of the account
        Assert.Contains("no longer in any mapped source folder", summary);
        Assert.Contains("were not found there either", summary);
        Assert.DoesNotContain("exist in any", summary);          // what was looked at, never a claim that a message no longer exists
        Assert.Equal(1, rig.Count("SELECT COUNT(*) FROM tracked_item WHERE state=? AND departure_cause=?", ItemState.Departed, DepartureCause.MovedOutsideSelection));
        Assert.Equal(1, src.Folder("Personal").Listings);        // the folder outside the selection was read for this...
        Assert.Equal(0, rig.Count("SELECT COUNT(*) FROM tracked_item i JOIN source_folder f ON f.id=i.folder_id WHERE f.path='Personal'"));   // ...and nothing about its mail was stored

        rig.Engine.Correlation.DecideApproval(rig.Count("SELECT id FROM approval WHERE kind='soft-delete'"), true, "engineer", "customer confirmed");
        await rig.SyncAsync();
        Assert.Equal(["deleted for good"], dst.Subjects("Deleted Items"));
        Assert.Equal(["kept in a folder that is not migrated"], dst.Subjects("INBOX"));   // retained: its source was moved, not deleted
        rig.Time.Advance(TimeSpan.FromDays(3));
        await rig.SyncAsync();
        Assert.Equal(1, Proposals(rig));                         // and it is not proposed later either
    }

    [Fact]
    public async Task When_a_folder_outside_the_selection_cannot_be_read_the_proposal_says_what_is_known_and_no_more()
    {
        var (rig, src, dst) = Rigs.Abc(ReplicationPolicy.FullMirror, MirrorDeletions);
        await using var _ = rig;
        src.Deliver("Elsewhere", Mime.Build("not mapped one"));
        src.Deliver("Elsewhere", Mime.Build("not mapped two"));
        src.Folder("Elsewhere").IncompleteListing = true;        // a folder outside the selection that the source cannot list completely
        var gone = src.Deliver("Inbox", Mime.Build("gone from the mapped folders"));
        await rig.SyncAsync();
        src.Delete("Inbox", gone);
        await GraceAsync(rig);

        var summary = Assert.Single(rig.Store.Db.Query("SELECT summary FROM approval WHERE kind='soft-delete' AND status='pending'", r => r.S(0)));
        Assert.Contains("no longer in any mapped source folder", summary);
        Assert.Contains("is not known", summary);                // whether it still exists outside the selection
        Assert.DoesNotContain("not found there either", summary);
        Assert.Contains("other folders could not all be read", rig.Store.Db.Scalar<string>("SELECT reason FROM operation WHERE kind=?", OperationKind.SoftDelete));
        Assert.Equal(["gone from the mapped folders"], dst.Subjects("INBOX"));   // proposed only: nothing moves without the engineer
    }

    [Fact]
    public async Task Folders_outside_the_selection_are_read_for_a_proposal_at_most_once_per_full_reconciliation_interval()
    {
        var (rig, src, dst) = Rigs.Abc(ReplicationPolicy.FullMirror, MirrorDeletions);
        await using var _ = rig;
        src.Deliver("Personal", Mime.Build("not mapped"));
        var first = src.Deliver("Inbox", Mime.Build("deleted first"));
        var second = src.Deliver("Inbox", Mime.Build("deleted half a day later"));
        await rig.SyncAsync();
        src.Delete("Inbox", first);
        await rig.SyncAsync();
        await rig.SettleAsync();
        rig.Time.Advance(TimeSpan.FromHours(12));
        src.Delete("Inbox", second);
        await rig.SyncAsync();
        await rig.SettleAsync();

        rig.Time.Advance(TimeSpan.FromHours(13));                // the first is past its grace period
        await rig.SyncAsync();
        Assert.Equal(1, src.Folder("Personal").Listings);
        Assert.Equal(1, Proposals(rig));
        rig.Time.Advance(TimeSpan.FromHours(12));                // so is the second now, half a day after the folder was read
        await rig.SyncAsync();
        Assert.Equal(1, src.Folder("Personal").Listings);        // not read again yet
        Assert.Equal(1, Proposals(rig));
        rig.Time.Advance(TimeSpan.FromHours(13));
        await rig.SyncAsync();
        Assert.Equal(2, src.Folder("Personal").Listings);
        Assert.Equal(2, Proposals(rig));
        Assert.Equal(2, dst.Count("INBOX"));
    }

    [Fact]
    public async Task Folder_hidden_by_permission_loss_causes_no_moves_or_deletions_is_reported_and_recovers_without_duplicates()
    {
        var (rig, src, dst) = Rigs.Abc();
        await using var _ = rig;
        for (var i = 0; i < 4; i++) src.Deliver("A", Mime.Build($"in A {i}"));
        src.Deliver("Inbox", Mime.Build("in the inbox"));
        await rig.SyncAsync();
        Assert.Equal("Ready", (await rig.Engine.CutoverCheckAsync(VerifyLevel.Standard, default)).Readiness);

        src.Folder("A").Hidden = true;
        await rig.SyncAsync();
        await rig.SettleAsync();
        Assert.Equal(4, dst.Count("A"));                         // kept
        Assert.Equal(0, dst.MoveCalls);
        Assert.Equal(0, dst.Count("Deleted Items"));
        Assert.Equal(5, dst.AppendCalls);
        Assert.Equal(1, rig.OpenIssues("source-folder-missing"));
        Assert.Equal(1, rig.Activities("folder-missing"));
        var cutover = await rig.Engine.CutoverCheckAsync(VerifyLevel.Standard, default);
        Assert.Equal("NotReady", cutover.Readiness);             // a folder that cannot be read is a blind spot

        src.Folder("A").Hidden = false;                          // access is restored
        src.Deliver("A", Mime.Build("arrived while hidden"));
        await rig.SyncAsync();
        await rig.SettleAsync();
        Assert.Equal(0, rig.OpenIssues("source-folder-missing"));
        Assert.Equal(5, dst.Count("A"));
        Assert.Equal(6, dst.AppendCalls);                        // only the new message; the four were recognised, not uploaded again
        Assert.Equal(0, dst.MoveCalls);
        Assert.Equal("Ready", (await rig.Engine.CutoverCheckAsync(VerifyLevel.Standard, default)).Readiness);
    }

    // ---- folders that cannot be read normally ---------------------------------------------------------------------

    [Fact]
    public async Task Folder_that_cannot_hold_mail_under_an_include_children_mapping_does_not_block_up_to_date_or_cutover()
    {
        await using var rig = new Rig();
        var src = rig.AddSource(S);
        var dst = rig.AddMailbox(D);
        src.Folder("Mailbox"); src.Folder("Mailbox/Inbox");
        src.Folder("Mailbox/Calendar").Selectable = false;       // a calendar folder, or an IMAP container that cannot be selected
        rig.AddSet("s");
        rig.Map("s", S, "Mailbox", D, "Migrated", children: true);
        src.Deliver("Mailbox/Inbox", Mime.Build("mail"));
        await rig.SyncAsync();
        var cutover = await rig.Engine.CutoverCheckAsync(VerifyLevel.Standard, default);
        var status = rig.Engine.Status();

        Assert.Equal(["mail"], dst.Subjects("Migrated/Inbox"));
        Assert.Equal(0, src.Folder("Mailbox/Calendar").Listings);
        Assert.True(status.UpToDate);
        Assert.Equal("Ready", cutover.Readiness);
        Assert.DoesNotContain(cutover.Verification.Folders, f => f.SourcePath == "Mailbox/Calendar");
        var folders = rig.Store.Folders().Select(EngineContext.ToRef).ToList();
        var preview = rig.Engine.Context.Mapping.Preview(rig.Store.Sets(), rig.Store.SourceAccounts(), rig.Store.TargetMailboxes(), folders);
        Assert.DoesNotContain(preview, p => p.SourcePath == "Mailbox/Calendar");
        Assert.False(dst.Folders.ContainsKey("Migrated/Calendar"));
    }

    [Fact]
    public async Task Folder_that_cannot_be_listed_completely_is_retried_at_the_reconciliation_interval_and_reported()
    {
        var (rig, src, dst) = Rigs.Abc();
        await using var _ = rig;
        for (var i = 0; i < 4; i++) src.Deliver("A", Mime.Build($"damaged folder {i}"));
        var a = src.Folder("A");
        a.IncompleteListing = true;                              // a damaged item, a partly synchronised folder
        await rig.SyncAsync();
        Assert.Equal(1, a.Listings);                             // listed once in the whole pass, not once per round
        Assert.Equal(2, dst.Count("A"));                         // what was listed is migrated
        Assert.Equal(1, rig.OpenIssues("listing-incomplete"));
        Assert.False(rig.Engine.Status().UpToDate);
        Assert.NotEqual("Ready", rig.Engine.Status().CutoverReadiness);

        var account = rig.Store.SourceAccounts().Single();
        for (var i = 0; i < 5; i++) { rig.Time.AdvanceSeconds(61); await rig.Engine.AccountCycleAsync(account, false, default); }
        Assert.Equal(1, a.Listings);                             // ordinary polls leave it alone
        src.Notify("A");
        await rig.Engine.AccountCycleAsync(account, false, default);
        Assert.Equal(2, a.Listings);                             // a change notification is honoured...
        src.Notify("A");
        await rig.Engine.AccountCycleAsync(account, false, default);
        Assert.Equal(2, a.Listings);                             // ...but not straight after an attempt
        rig.Time.AdvanceSeconds(61);
        await rig.Engine.AccountCycleAsync(account, false, default);
        Assert.Equal(3, a.Listings);                             // only once the poll interval has passed
        rig.Time.AdvanceSeconds(rig.Store.Settings.LightReconcileSeconds + 1);
        await rig.Engine.AccountCycleAsync(account, false, default);
        Assert.Equal(4, a.Listings);                             // and without a notification it is retried at the reconciliation interval

        a.IncompleteListing = false;                             // repaired at the source
        rig.Time.AdvanceSeconds(rig.Store.Settings.LightReconcileSeconds + 1);
        await rig.SyncAsync();
        Assert.Equal(4, dst.Count("A"));
        Assert.Equal(0, rig.OpenIssues("listing-incomplete"));
        Assert.True(rig.Engine.Status().UpToDate);
    }

    [Fact]
    public async Task Folder_that_cannot_be_listed_backs_off_by_itself_is_reported_and_keeps_no_other_folder_waiting()
    {
        var (rig, src, dst) = Rigs.Abc();
        await using var _ = rig;
        src.Deliver("C", Mime.Build("in C before it broke"));
        await rig.SyncAsync();
        var account = rig.Store.SourceAccounts().Single();
        var c = src.Folder("C");
        c.FailListing = true;                                    // no permission any more, or a damaged folder; the account itself is fine
        src.Notify("C");

        // An hour of the scheduler's own cycles, nothing forced, with new mail arriving in the Inbox on the way.
        for (var minute = 1; minute <= 60; minute++)
        {
            rig.Time.AdvanceSeconds(61);
            if (minute == 3) src.Deliver("Inbox", Mime.Build("new mail"), received: rig.Time.GetUtcNow());
            await rig.Engine.AccountCycleAsync(account, false, default);
            await rig.Engine.CorrelateAsync(default);
            await rig.ExecuteAsync(D);
            if (minute == 3) Assert.Equal(["new mail"], dst.Subjects("INBOX"));   // seen at the very next poll, as if nothing were wrong with C
        }

        Assert.InRange(c.FailedListings, 6, 8);                  // one, two, four, eight, then fifteen minutes apart: not once a minute
        var issue = Assert.Single(rig.Store.Issues(), i => i.Code == "source-folder-unreadable");
        Assert.Equal(IssueSeverity.Error, issue.Severity);
        Assert.Equal(c.FailedListings, issue.Occurrences);
        Assert.Contains("'C'", issue.Message);
        Assert.Contains("still read", issue.Message);
        var status = rig.Engine.Status();
        Assert.Equal("connected", status.Sources.Single().State);   // the account is not called unavailable because of one folder
        Assert.Equal(BreakerState.Closed, rig.Engine.Context.SourceBreaker(S).State);
        Assert.Equal(0, rig.OpenIssues("source-unavailable"));
        Assert.False(status.UpToDate);                           // but a folder that cannot be read is a blind spot, and status says so
        Assert.Equal(1, status.PendingRescans);
        Assert.Equal("NotReady", status.CutoverReadiness);
        Assert.True(src.Folder("Inbox").Listings >= 4);          // the others kept being reconciled all along

        c.FailListing = false;                                   // repaired at the source
        src.Deliver("C", Mime.Build("arrived while C could not be read"));
        rig.Time.AdvanceSeconds(rig.Store.Settings.LightReconcileSeconds + 1);
        await rig.Engine.RunUntilIdleAsync(forceScan: false, default);
        Assert.Equal(0, rig.OpenIssues("source-folder-unreadable"));
        Assert.Equal(["arrived while C could not be read", "in C before it broke"], dst.Subjects("C"));
        Assert.True(rig.Engine.Status().UpToDate);
    }

    [Fact]
    public async Task When_the_account_itself_does_not_answer_it_is_reported_as_unavailable_and_no_folder_is_blamed()
    {
        var (rig, src, dst) = Rigs.Abc();
        await using var _ = rig;
        src.Deliver("Inbox", Mime.Build("one"));
        await rig.SyncAsync();
        var account = rig.Store.SourceAccounts().Single();

        src.Unavailable = true;                                  // the whole store is disconnected; folder discovery is not due yet
        rig.Time.AdvanceSeconds(61);
        await rig.Engine.AccountCycleAsync(account, false, default);
        Assert.Equal(0, rig.OpenIssues("source-folder-unreadable"));
        Assert.Equal(1, rig.OpenIssues("source-unavailable"));
        Assert.Equal("unavailable", rig.Engine.Status().Sources.Single().State);
        Assert.Equal(BreakerState.Open, rig.Engine.Context.SourceBreaker(S).State);

        src.Unavailable = false;
        src.Deliver("Inbox", Mime.Build("two"));
        rig.Time.Advance(TimeSpan.FromMinutes(2));
        await rig.Engine.RunUntilIdleAsync(forceScan: false, default);   // no folder had started to back off: all are read at once
        Assert.Equal(["one", "two"], dst.Subjects("INBOX"));
        Assert.Equal(0, rig.OpenIssues("source-unavailable"));
        Assert.Equal("connected", rig.Engine.Status().Sources.Single().State);
    }

    [Fact]
    public async Task Failure_in_a_folder_served_between_the_pages_of_a_long_inventory_does_not_end_that_inventory()
    {
        var (rig, src, dst) = Rigs.Single();
        await using var _ = rig;
        src.Deliver("Inbox", Mime.Build("before"));
        await rig.SyncAsync();

        const int archived = ScanService.MetadataPage * 2 + 10;
        src.Folder("Archive");
        for (var i = 0; i < archived; i++) src.Deliver("Archive", Mime.Build($"archived {i}"));
        rig.Map("s", S, "Archive", D, "Archive");
        var broke = false;
        src.MetadataPageRead = (path, _) =>
        {
            if (path != "Archive" || broke) return;
            broke = true;
            src.Folder("Inbox").FailListing = true;              // the Inbox is notified while Archive is being read, and cannot be listed
            src.Deliver("Inbox", Mime.Build("urgent"), received: rig.Time.GetUtcNow(), notify: true);
        };
        await rig.Engine.AccountCycleAsync(rig.Store.SourceAccounts().Single(), true, default);
        src.MetadataPageRead = null;

        Assert.Equal(1, src.Folder("Inbox").FailedListings);     // it was served between two pages of Archive, and failed
        Assert.Equal(archived, rig.Count("SELECT COUNT(*) FROM tracked_item i JOIN source_folder f ON f.id=i.folder_id WHERE f.path='Archive'"));
        Assert.NotNull(rig.Store.Folders().Single(f => f.Path == "Archive").LastCompleteStarted);   // Archive's inventory ran to its end
        Assert.Equal(1, rig.OpenIssues("source-folder-unreadable"));

        src.Folder("Inbox").FailListing = false;
        rig.Time.AdvanceSeconds(61);
        await rig.SyncAsync();
        Assert.Equal(["before", "urgent"], dst.Subjects("INBOX"));
        Assert.Equal(archived, dst.Count("Archive"));
        Assert.Equal(0, rig.OpenIssues("source-folder-unreadable"));
    }

    // ---- new mail is not kept waiting by an inventory -----------------------------------------------------------

    [Fact]
    public async Task Change_notification_during_a_cycle_is_served_before_the_remaining_folders()
    {
        await using var rig = new Rig();
        var src = rig.AddSource(S);
        var dst = rig.AddMailbox(D);
        rig.AddSet("s");
        foreach (var f in new[] { "Inbox", "X1", "X2", "X3" }) { src.Folder(f); rig.Map("s", S, f, D, f); }
        foreach (var f in new[] { "Inbox", "X1", "X2", "X3" }) src.Deliver(f, Mime.Build($"first in {f}"));
        await rig.SyncAsync();

        foreach (var f in new[] { "X1", "X2", "X3" }) src.Deliver(f, Mime.Build($"second in {f}"));
        rig.Time.AdvanceSeconds(61);
        src.ListingLog.Clear();
        var notified = false;
        src.MetadataPageRead = (path, _) =>
        {
            if (path != "X1" || notified) return;
            notified = true;
            src.Deliver("Inbox", Mime.Build("urgent"), received: rig.Time.GetUtcNow(), notify: true);   // arrives while X1 is being read
        };
        await rig.Engine.AccountCycleAsync(rig.Store.SourceAccounts().Single(), false, default);

        Assert.Equal(["X1", "Inbox", "X2", "X3"], src.ListingLog);   // the Inbox had had its turn; it got another before X2 and X3
        await rig.SyncAsync();
        Assert.Contains("urgent", dst.Subjects("Inbox"));
    }

    [Fact]
    public async Task Long_first_inventory_is_recorded_page_by_page_and_gives_way_to_new_mail()
    {
        var (rig, src, dst) = Rigs.Single();
        await using var _ = rig;
        src.Deliver("Inbox", Mime.Build("before"));
        await rig.SyncAsync();

        const int pages = 3;
        src.Folder("Archive");
        for (var i = 0; i < ScanService.MetadataPage * pages - 100; i++) src.Deliver("Archive", Mime.Build($"archived {i}"));
        rig.Map("s", S, "Archive", D, "Archive");
        long Tracked(string path) => rig.Count("SELECT COUNT(*) FROM tracked_item i JOIN source_folder f ON f.id=i.folder_id WHERE f.path=?", path);
        var archiveRecorded = new List<long>();
        var inboxRecorded = new List<long>();
        src.MetadataPageRead = (path, _) =>
        {
            if (path != "Archive") return;
            archiveRecorded.Add(Tracked("Archive"));             // what is already durable when the next page has just been read
            inboxRecorded.Add(Tracked("Inbox"));
            if (archiveRecorded.Count == 1) src.Deliver("Inbox", Mime.Build("urgent"), received: rig.Time.GetUtcNow(), notify: true);
        };
        await rig.Engine.AccountCycleAsync(rig.Store.SourceAccounts().Single(), true, default);

        Assert.Equal([0, ScanService.MetadataPage, ScanService.MetadataPage * 2], archiveRecorded);   // each page was committed before the next was read
        Assert.Equal([1, 2, 2], inboxRecorded);                  // the new mail was recorded after the first page, not after the last
        src.MetadataPageRead = null;
        await rig.SyncAsync();
        Assert.Equal(["before", "urgent"], dst.Subjects("INBOX"));
        Assert.Equal(ScanService.MetadataPage * pages - 100, dst.Count("Archive"));
    }

    // ---- the reconciliation schedule ------------------------------------------------------------------------------

    [Fact]
    public async Task Reconciliation_listing_runs_at_its_interval_even_when_the_change_token_never_changes()
    {
        var (rig, src, dst) = Rigs.Abc();
        await using var _ = rig;
        src.Deliver("Inbox", Mime.Build("steady"));
        await rig.SyncAsync();
        var account = rig.Store.SourceAccounts().Single();
        var before = src.Folder("Inbox").Listings;
        for (var i = 0; i < 60; i++) { rig.Time.AdvanceSeconds(61); await rig.Engine.AccountCycleAsync(account, false, default); }   // an hour of normal polling

        var reconciles = rig.Count("SELECT COUNT(*) FROM scan s JOIN source_folder f ON f.id=s.folder_id WHERE s.kind='reconcile' AND f.path='Inbox'");
        Assert.InRange(reconciles, 3, 4);                        // every fifteen minutes, not never and not on every poll
        Assert.Equal(reconciles, src.Folder("Inbox").Listings - before);
        Assert.True(rig.Engine.Status().UpToDate);               // the cheap polls in between keep the view current
    }

    [Fact]
    public async Task Daily_full_reconciliation_is_due_by_a_stored_time_and_survives_restarts()
    {
        var (rig, src, dst) = Rigs.Abc();
        await using var _ = rig;
        src.Deliver("Inbox", Mime.Build("one"));
        await rig.SyncAsync();
        Assert.Null(rig.Engine.StartDueFullReconcile(default));  // first run: the initial inventory was the full reconciliation

        rig.Time.Advance(TimeSpan.FromHours(20));
        await rig.RestartAsync();                                // a laptop that is switched off every night
        Assert.Null(rig.Engine.StartDueFullReconcile(default));  // twenty hours: not yet
        rig.Time.Advance(TimeSpan.FromHours(5));
        await rig.RestartAsync();
        await rig.SyncAsync();                                   // catches up after the gap; nothing is waiting any more
        Assert.Equal(0, rig.Engine.Status().PendingRescans);
        Assert.Equal(0, rig.Count("SELECT COUNT(*) FROM verification_run"));

        var verification = rig.Engine.StartDueFullReconcile(default);
        Assert.NotNull(verification);                            // due although this process started a moment ago
        await verification;
        Assert.Equal(4, rig.Engine.Status().PendingRescans);     // every folder is to be listed again
        Assert.Equal(1, rig.Count("SELECT COUNT(*) FROM verification_run WHERE finished IS NOT NULL"));
        Assert.Equal(1, rig.Activities("full-reconcile"));
        Assert.Null(rig.Engine.StartDueFullReconcile(default));  // and not again until another day has passed
    }

    [Fact]
    public async Task Sleep_gap_without_a_restart_is_recorded_blocks_cutover_and_is_cleared_once_every_folder_was_listed_again()
    {
        var (rig, src, dst) = Rigs.Abc();
        await using var _ = rig;
        var m = src.Deliver("Inbox", Mime.Build("filed while asleep"));
        await rig.SyncAsync();
        rig.Time.Advance(TimeSpan.FromMinutes(2));
        Assert.False(rig.Engine.HeartbeatStep());                // an ordinary interval is not a gap
        Assert.Null(rig.Engine.Status().MonitoringGapFrom);

        rig.Time.Advance(TimeSpan.FromHours(3));                 // the laptop slept; the process stayed alive
        src.Move("Inbox", m, "A");
        src.Deliver("Inbox", Mime.Build("arrived while asleep"));
        Assert.True(rig.Engine.HeartbeatStep());
        var status = rig.Engine.Status();
        Assert.Equal(TimeSpan.FromHours(3), status.MonitoringGapTo - status.MonitoringGapFrom);
        Assert.Equal(4, status.PendingRescans);                  // every folder is listed again
        Assert.Equal("NotReady", status.CutoverReadiness);
        Assert.Contains(status.CutoverReasons, r => r.Contains("Monitoring was interrupted"));

        // Listing some folders is not enough.
        var account = rig.Store.SourceAccounts().Single();
        await rig.Engine.Scanner.ScanFolderAsync(account, rig.Store.Folders().Single(f => f.Path == "Inbox"), "hint", default);
        Assert.False(rig.Engine.CloseMonitoringGapIfReconciled());
        Assert.NotNull(rig.Engine.Status().MonitoringGapFrom);

        await rig.SyncAsync();
        await rig.SettleAsync();
        Assert.Null(rig.Engine.Status().MonitoringGapFrom);      // reconciled: no longer shown as open
        Assert.Equal(1, rig.Activities("gap-detected"));         // but the activity log keeps it
        Assert.Equal(1, rig.Activities("gap-closed"));
        Assert.Equal(["filed while asleep"], dst.Subjects("A"));
        Assert.Equal(["arrived while asleep"], dst.Subjects("INBOX"));
        Assert.Equal("Ready", (await rig.Engine.CutoverCheckAsync(VerifyLevel.Standard, default)).Readiness);
    }

    // ---- snapshots ---------------------------------------------------------------------------------------------

    [Fact]
    public async Task Mail_that_arrived_after_the_snapshot_of_a_mapping_that_does_not_monitor_is_reported_at_cutover()
    {
        var (rig, src, dst) = Rigs.Single(map: m => m with { Monitor = false });
        await using var _ = rig;
        var mapping = rig.Store.Mappings().Single();
        src.Deliver("Inbox", Mime.Build("history"));
        Assert.Null(rig.Store.MappingSnapshot(mapping.Id));
        await rig.SyncAsync();
        Assert.Equal(rig.Time.GetUtcNow(), rig.Store.MappingSnapshot(mapping.Id));    // the snapshot was closed when the folder had been inventoried
        Assert.Equal(rig.Time.GetUtcNow(), rig.Store.MappingCompleted(mapping.Id));   // and completed when everything in it had a copy
        Assert.Equal("Full history (snapshot taken 2026-03-02 09:00 UTC; later arrivals are not migrated)", rig.Engine.Status().Mappings.Single().Scope);
        Assert.Equal("Ready", (await rig.Engine.CutoverCheckAsync(VerifyLevel.Standard, default)).Readiness);

        rig.Time.Advance(TimeSpan.FromHours(1));
        src.Deliver("Inbox", Mime.Build("arrived before cutover"));
        rig.Engine.RequestDelta("engineer");
        var cutover = await rig.Engine.CutoverCheckAsync(VerifyLevel.Standard, default);

        Assert.Equal(["history"], dst.Subjects("INBOX"));        // by configuration: this mapping took a snapshot and does not monitor
        Assert.Equal(1, cutover.LateArrivals);                   // but the cutover says so
        Assert.True(cutover.SourceStillActive);
        Assert.Equal("ReadyWithAcknowledgedExceptions", cutover.Readiness);
        Assert.Contains(cutover.Reasons, r => r.Contains("after the snapshot"));
        Assert.Equal(1, cutover.Verification.Folders.Sum(f => f.Excluded));
    }
}
