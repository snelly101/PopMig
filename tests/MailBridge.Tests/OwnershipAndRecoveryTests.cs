using MailBridge.Core;
using MailBridge.Engine;
using MailBridge.Testing;

namespace MailBridge.Tests;

/// <summary>
/// Ownership of destination mail is only ever claimed on proof, and an interrupted write is inspected before
/// anything is sent again. Synthetic accounts with fault injection; simulation, not live proof.
/// </summary>
public class OwnershipAndRecoveryTests
{
    private const string S = Rigs.S, D = Rigs.D;

    // ---- uncertain uploads -----------------------------------------------------------------------------

    [Fact]
    public async Task Mail_delivered_independently_after_a_failed_upload_is_never_claimed_as_owned_or_moved()
    {
        var (rig, src, dst) = Rigs.Abc();
        await using var _ = rig;
        var bytes = Mime.Build("dual delivered", messageId: "dual@sender.example");
        var m = src.Deliver("Inbox", bytes);
        dst.NextAppend = Fault.FailBefore;                      // connection lost: nothing was appended
        await rig.SyncAsync();
        Assert.Equal(0, dst.Count("INBOX"));
        Assert.Equal(1, rig.Ops(OperationKind.Upload, OperationState.Uncertain));

        // The same message reaches the Microsoft 365 mailbox by another route (forwarding while both systems run).
        var native = dst.UserAdd("INBOX", bytes, rig.Time.GetUtcNow());
        rig.Time.AdvanceSeconds(10);
        await rig.SyncAsync();

        // Same headers, size and content, but not the internal date that was sent: no proof that MailBridge wrote it.
        Assert.Equal(1, rig.Bindings(Ownership.Unknown));
        Assert.Equal(0, rig.Bindings(Ownership.Created));
        Assert.Equal(1, rig.OpenIssues("upload-unconfirmed"));   // the uncertainty is reported
        Assert.Equal(1, dst.AppendCalls);                        // and no second copy is sent on a guess
        Assert.Equal(1, dst.Count("INBOX"));

        // The user files the old-mailbox copy. The message MailBridge never created must stay where it is.
        src.Move("Inbox", m, "A");
        await rig.SyncAsync();
        await rig.SettleAsync();
        Assert.Contains(dst.Folders["INBOX"].Messages, x => x.Uid == native.Uid);
        Assert.Equal(0, dst.MoveCalls);
        Assert.Equal(0, dst.Count("Deleted Items"));
        Assert.Equal(["dual delivered"], dst.Subjects("A"));     // the filed location gets its own, owned copy
        Assert.Equal(1, rig.Bindings(Ownership.Created));
    }

    [Fact]
    public async Task Upload_whose_answer_was_lost_is_found_by_reading_the_folder_even_when_the_servers_counters_have_not_caught_up()
    {
        var (rig, src, dst) = Rigs.Abc();
        await using var _ = rig;
        src.Deliver("Inbox", Mime.Build("first"));
        await rig.SyncAsync();
        Assert.Equal(1, dst.AppendCalls);

        // The look before a write trusts the server's counters when they say that nothing is new. Working out
        // what a write did must not: a counter that trails the folder would make a stored upload look unsent.
        src.Deliver("Inbox", Mime.Build("answer lost, counters behind"));
        dst.NextAppend = Fault.FailAfter;                        // stored by the server; the acknowledgement never arrives
        dst.StatusLagsBy = 1;                                    // and the folder's counters do not show it yet
        await rig.SyncAsync();
        rig.Time.AdvanceSeconds(10);
        await rig.SyncAsync();
        await rig.SettleAsync();

        Assert.Equal(2, dst.AppendCalls);                        // never sent a second time
        Assert.Equal(2, dst.Count("INBOX"));
        Assert.Equal(2, rig.Bindings(Ownership.Created));
        Assert.Equal(1, rig.Count("SELECT COUNT(*) FROM binding WHERE verification=?", VerificationLevel.Reconciled));
        Assert.Equal(0, rig.Ops(OperationKind.Upload, OperationState.Uncertain));
        Assert.Equal(0, rig.OpenConflicts(ConflictKind.UncertainWrite));
    }

    [Fact]
    public async Task Move_is_confirmed_by_reading_the_folder_even_when_the_servers_counters_have_not_caught_up()
    {
        var (rig, src, dst) = Rigs.Abc();
        await using var _ = rig;
        var m = src.Deliver("Inbox", Mime.Build("to be filed"));
        await rig.SyncAsync();

        dst.StatusLagsBy = 1;
        src.Move("Inbox", m, "A");
        await rig.SyncAsync();
        await rig.SettleAsync();

        Assert.Equal(1, dst.MoveCalls);
        Assert.Equal(["to be filed"], dst.Subjects("A"));
        Assert.Equal(1, dst.Total);
        Assert.Equal(1, rig.Ops(OperationKind.Move, OperationState.Verified));
        Assert.Equal(0, rig.OpenConflicts(ConflictKind.UncertainWrite));                  // not frozen for review because a counter was late
    }

    [Fact]
    public async Task Upload_whose_answer_was_lost_is_claimed_when_size_date_and_content_match_and_is_then_followed()
    {
        var (rig, src, dst) = Rigs.Abc();
        await using var _ = rig;
        var m = src.Deliver("Inbox", Mime.Build("answer lost"));
        dst.NextAppend = Fault.FailAfter;                        // stored by the server; the acknowledgement never arrives
        await rig.SyncAsync();
        rig.Time.AdvanceSeconds(10);
        await rig.SyncAsync();
        Assert.Equal(1, dst.AppendCalls);
        Assert.Equal(1, rig.Bindings(Ownership.Created));
        Assert.Equal(1, rig.Count("SELECT COUNT(*) FROM binding WHERE verification=?", VerificationLevel.Reconciled));
        Assert.Equal(0, rig.OpenIssues("upload-unconfirmed"));

        src.Move("Inbox", m, "A");
        await rig.SyncAsync();
        await rig.SettleAsync();
        Assert.Equal(["answer lost"], dst.Subjects("A"));
        Assert.Equal(1, dst.Total);
        Assert.Equal(1, dst.MoveCalls);
    }

    [Fact]
    public async Task Lookalike_without_message_id_and_with_other_content_is_not_taken_for_the_lost_upload()
    {
        var (rig, src, dst) = Rigs.Abc();
        await using var _ = rig;
        var date = new DateTimeOffset(2026, 1, 5, 9, 0, 0, TimeSpan.Zero);
        var item = src.Deliver("Inbox", Mime.Build("Scan from copier", messageId: "", date: date, body: "page 1 of the contract"));
        dst.NextAppend = Fault.FailBefore;
        await rig.SyncAsync();
        // Another scan with the same date, participants and subject arrives in the mailbox, even with the same internal date.
        dst.UserAdd("INBOX", Mime.Build("Scan from copier", messageId: "", date: date, body: "a different scan altogether"), item.Received);
        rig.Time.AdvanceSeconds(10);
        await rig.SyncAsync();

        Assert.Equal(0, rig.Count("SELECT COUNT(*) FROM binding"));                       // it is not this message's copy
        Assert.Equal(1, rig.Ops(OperationKind.Upload, OperationState.Blocked));           // held, not retried blindly
        Assert.Equal(1, rig.OpenConflicts(ConflictKind.UncertainWrite));
        Assert.Equal(1, dst.Count("INBOX"));
        Assert.NotEqual("Ready", rig.Engine.Status().CutoverReadiness);
    }

    [Fact]
    public async Task Uncertain_upload_stays_uncertain_while_the_mailbox_cannot_be_inspected_and_is_never_sent_twice()
    {
        var (rig, src, dst) = Rigs.Abc(map: m => m with { Duplicates = DuplicatePolicy.CopyAll });   // no matching that could hide a second copy
        await using var _ = rig;
        src.Deliver("Inbox", Mime.Build("inspect before retry"));
        dst.NextAppend = Fault.FailAfter;                        // stored; the acknowledgement is lost
        await rig.SyncAsync();
        Assert.Equal(1, rig.Ops(OperationKind.Upload, OperationState.Uncertain));

        dst.Unavailable = true;                                  // and now the mailbox cannot even be inspected
        for (var i = 0; i < 12; i++) { rig.Time.Advance(TimeSpan.FromMinutes(1)); await rig.SyncAsync(); }   // more tries than the retry budget
        Assert.Equal(1, rig.Ops(OperationKind.Upload, OperationState.Uncertain));   // still unknown: neither a plain retry nor a failure
        rig.Engine.Retry("engineer");
        Assert.Equal(1, rig.Ops(OperationKind.Upload, OperationState.Uncertain));   // Retry does not turn it into a blind resend

        dst.Unavailable = false;
        rig.Time.Advance(TimeSpan.FromMinutes(5));
        await rig.SyncAsync();
        Assert.Equal(["inspect before retry"], dst.Subjects("INBOX"));
        Assert.Equal(1, dst.AppendCalls);
        Assert.Equal(1, rig.Bindings(Ownership.Created));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Process_killed_after_the_upload_was_journalled_but_before_it_was_sent_uploads_exactly_once(bool uidPlus)
    {
        var (rig, src, dst) = Rigs.Abc();
        await using var _ = rig;
        dst.UidPlus = uidPlus;
        dst.NextAppend = Fault.HangBefore;                       // journal written, operation in flight, nothing sent yet
        src.Deliver("Inbox", Mime.Build("between journal and send"));
        using var cts = new CancellationTokenSource();
        var run = rig.Engine.RunUntilIdleAsync(true, cts.Token);
        await dst.HangReached.Task.WaitAsync(TimeSpan.FromSeconds(20));
        Assert.Equal(1, rig.Ops(OperationKind.Upload, OperationState.InFlight));
        cts.Cancel();
        try { await run; } catch (OperationCanceledException) { }
        dst.ResetHang();
        Assert.Equal(0, dst.Total);

        await rig.RestartAsync();
        Assert.Equal(1, rig.Ops(OperationKind.Upload, OperationState.Uncertain));   // unknown until the mailbox was inspected
        await rig.SyncAsync();
        Assert.Equal(["between journal and send"], dst.Subjects("INBOX"));
        Assert.Equal(1, dst.Total);
        Assert.Equal(1, rig.Ops(OperationKind.Upload, OperationState.Verified));
        Assert.Equal(1, rig.Bindings(Ownership.Created));
        Assert.Equal(1, rig.Count("SELECT COUNT(*) FROM attempt WHERE outcome='interrupted'"));
    }

    // ---- uploads and source moves that cross -------------------------------------------------------------

    [Fact]
    public async Task Message_filed_while_its_upload_is_in_flight_ends_as_one_copy_in_the_new_folder()
    {
        var (rig, src, dst) = Rigs.Abc();
        await using var _ = rig;
        var m = src.Deliver("Inbox", Mime.Build("large mail"));
        await rig.ScanAndCorrelateAsync();
        dst.NextAppend = Fault.HangAfter;
        var mailbox = rig.Store.TargetMailboxes().Single();
        var upload = Task.Run(() => rig.Engine.Executor.ExecuteNextAsync(mailbox, default));
        await dst.HangReached.Task.WaitAsync(TimeSpan.FromSeconds(20));

        src.Move("Inbox", m, "A");                               // the user files it while the APPEND is still running
        await rig.ScanAndCorrelateAsync();                       // a scheduler pass during the upload
        Assert.Equal(1, rig.Count("SELECT COUNT(*) FROM tracked_item WHERE classified=0 AND decision='Deferred'"));   // waits for the upload's outcome
        Assert.Equal(0, rig.Ops(OperationKind.Upload, OperationState.Planned));

        dst.Hang.SetResult();
        await upload;
        await rig.SyncAsync();
        await rig.SettleAsync();
        Assert.Equal(["large mail"], dst.Subjects("A"));
        Assert.Equal(1, dst.Total);
        Assert.Equal(1, dst.AppendCalls);
        Assert.Equal(1, dst.MoveCalls);
    }

    [Fact]
    public async Task Upload_superseded_while_it_waited_for_the_destination_folder_is_never_sent()
    {
        var (rig, src, dst) = Rigs.Abc();
        await using var _ = rig;
        var m = src.Deliver("Inbox", Mime.Build("overtaken"));
        await rig.ScanAndCorrelateAsync();
        var mailbox = rig.Store.TargetMailboxes().Single();

        // Another writer holds the destination folder: the upload has read its message and waits for its turn.
        var folderLock = rig.Engine.Context.LockFor($"dst:{D}|inbox");
        await folderLock.WaitAsync();
        var upload = Task.Run(() => rig.Engine.Executor.ExecuteNextAsync(mailbox, default));
        await Rigs.UntilAsync(() => src.FetchCount == 1 && src.Fetches.Now == 0);

        // Meanwhile the user files the message and correlation plans the upload to the new location instead.
        src.Move("Inbox", m, "A");
        await rig.ScanAndCorrelateAsync();
        Assert.Equal(1, rig.Ops(OperationKind.Upload, OperationState.Cancelled));
        folderLock.Release();
        await upload;
        Assert.Equal(0, dst.AppendCalls);                        // the cancelled plan did not reach the server

        await rig.SyncAsync();
        await rig.SettleAsync();
        Assert.Equal(["overtaken"], dst.Subjects("A"));
        Assert.Equal(1, dst.Total);
        Assert.Equal(1, dst.AppendCalls);
    }

    // ---- recognised moves are never lost ---------------------------------------------------------------

    [Fact]
    public async Task Crash_between_recognising_a_move_and_queueing_it_still_moves_the_copy()
    {
        var (rig, src, dst) = Rigs.Abc();
        await using var _ = rig;
        var m = src.Deliver("Inbox", Mime.Build("crash window"));
        await rig.SyncAsync();
        src.Move("Inbox", m, "A");
        // The process dies exactly when the move operation is about to be written.
        rig.Store.Db.Exec("CREATE TRIGGER simulated_crash BEFORE INSERT ON operation WHEN NEW.kind=1 BEGIN SELECT RAISE(ABORT,'simulated crash'); END");
        await Assert.ThrowsAnyAsync<Exception>(() => rig.SyncAsync());
        rig.Store.Db.Exec("DROP TRIGGER simulated_crash");
        Assert.Equal(0, rig.Count("SELECT COUNT(*) FROM operation WHERE kind=?", OperationKind.Move));
        Assert.False(rig.Engine.Status().UpToDate);              // a move that is still owed is unresolved work

        await rig.RestartAsync();
        await rig.SyncAsync();
        await rig.SettleAsync();
        Assert.Equal(["crash window"], dst.Subjects("A"));
        Assert.Empty(dst.Subjects("INBOX"));
        Assert.Equal(1, dst.AppendCalls);
        Assert.True((await rig.Engine.VerifyAsync(VerifyLevel.Standard, default)).Clean);
    }

    [Fact]
    public async Task Second_source_move_while_the_first_destination_move_is_uncertain_still_converges()
    {
        var (rig, src, dst) = Rigs.Abc();
        await using var _ = rig;
        var m = src.Deliver("Inbox", Mime.Build("hops"));
        await rig.SyncAsync();
        dst.NextMove = Fault.FailAfter;                          // MOVE carried out by the server, acknowledgement lost
        m = src.Move("Inbox", m, "A");
        await rig.SyncAsync();
        Assert.Equal(1, rig.Ops(OperationKind.Move, OperationState.Uncertain));
        src.Move("A", m, "B");                                   // the user files it again before the first move is settled
        await rig.SyncAsync();
        rig.Time.AdvanceSeconds(30);
        await rig.SyncAsync();
        await rig.SettleAsync();

        Assert.Equal(["hops"], dst.Subjects("B"));
        Assert.Equal(1, dst.Total);
        Assert.Equal(1, dst.AppendCalls);
        var verification = await rig.Engine.VerifyAsync(VerifyLevel.Standard, default);
        Assert.Equal(0, verification.Folders.Sum(f => f.StaleLocation));
        Assert.True(verification.Clean);
    }

    [Fact]
    public async Task Copy_left_in_a_folder_other_than_the_mapped_one_makes_verification_unclean_and_cutover_not_ready()
    {
        var (rig, src, dst) = Rigs.Abc();
        await using var _ = rig;
        src.Deliver("A", Mime.Build("before the edit"));
        await rig.SyncAsync();
        Assert.Equal("Ready", (await rig.Engine.CutoverCheckAsync(VerifyLevel.Standard, default)).Readiness);

        rig.Map("s", S, "A", D, "Renamed A");                    // a mapping edit never moves existing copies
        var cutover = await rig.Engine.CutoverCheckAsync(VerifyLevel.Standard, default);
        Assert.Equal(["before the edit"], dst.Subjects("A"));
        Assert.Equal(0, dst.MoveCalls);
        Assert.Equal(1, cutover.Verification.Folders.Sum(f => f.StaleLocation));
        Assert.False(cutover.Verification.Clean);
        Assert.Equal("NotReady", cutover.Readiness);
        Assert.Contains(cutover.Reasons, r => r.Contains("other than the one now mapped"));

        // Only an explicit acknowledgement lets it through, and then never as a plain "Ready".
        var notice = rig.Store.Issues().Single(i => i.Code == "stale-location");
        rig.Store.AcknowledgeIssue(notice.Id, "old copies stay in A", "engineer");
        Assert.Equal("ReadyWithAcknowledgedExceptions", (await rig.Engine.CutoverCheckAsync(VerifyLevel.Standard, default)).Readiness);
    }

    [Fact]
    public async Task Copy_whose_move_is_queued_is_unclean_for_the_moment_but_raises_no_notice_to_acknowledge()
    {
        var (rig, src, dst) = Rigs.Abc();
        await using var _ = rig;
        var m = src.Deliver("Inbox", Mime.Build("on its way"));
        await rig.SyncAsync();
        src.Move("Inbox", m, "A");
        await rig.ScanAndCorrelateAsync();                       // the move is recognised and queued, not yet carried out
        Assert.Equal(1, rig.Ops(OperationKind.Move, OperationState.Planned));

        var during = await rig.Engine.VerifyAsync(VerifyLevel.Standard, default);
        Assert.Equal(1, during.Folders.Sum(f => f.StaleLocation));
        Assert.False(during.Clean);                              // the copy is not where the source is yet
        Assert.Equal(0, rig.OpenIssues("stale-location"));       // but it is on its way: nothing for a person to decide

        await rig.SyncAsync();
        Assert.Equal(["on its way"], dst.Subjects("A"));
        Assert.True((await rig.Engine.VerifyAsync(VerifyLevel.Standard, default)).Clean);
    }

    [Theory]
    [InlineData(Fault.HangAfter)]    // the server moved it; the answer never arrived
    [InlineData(Fault.HangBefore)]   // journalled, but the command was never sent
    public async Task Process_killed_around_a_move_recovers_with_exactly_one_copy_in_the_new_folder(Fault fault)
    {
        var (rig, src, dst) = Rigs.Abc();
        await using var _ = rig;
        var m = src.Deliver("Inbox", Mime.Build("moved across a kill"));
        await rig.SyncAsync();
        dst.NextMove = fault;
        src.Move("Inbox", m, "A");
        using var cts = new CancellationTokenSource();
        var run = rig.Engine.RunUntilIdleAsync(true, cts.Token);
        await dst.HangReached.Task.WaitAsync(TimeSpan.FromSeconds(20));
        Assert.Equal(1, rig.Ops(OperationKind.Move, OperationState.InFlight));
        cts.Cancel();
        try { await run; } catch (OperationCanceledException) { }
        dst.ResetHang();

        await rig.RestartAsync();
        Assert.Equal(1, rig.Ops(OperationKind.Move, OperationState.Uncertain));     // both folders are inspected before anything is retried
        await rig.SyncAsync();
        await rig.SettleAsync();
        Assert.Equal(["moved across a kill"], dst.Subjects("A"));
        Assert.Empty(dst.Subjects("INBOX"));
        Assert.Equal(1, dst.Total);
        Assert.Equal(1, dst.AppendCalls);
        Assert.Equal(1, rig.Ops(OperationKind.Move, OperationState.Verified));
        Assert.Equal(0, rig.OpenConflicts(ConflictKind.UncertainWrite));
        Assert.True((await rig.Engine.VerifyAsync(VerifyLevel.Standard, default)).Clean);
    }

    [Fact]
    public async Task Move_after_a_destination_identifier_reset_that_shifted_uids_moves_nothing()
    {
        var (rig, src, dst) = Rigs.Abc();
        await using var _ = rig;
        var first = dst.UserAdd("INBOX", Mime.Build("unrelated one"));
        var m = src.Deliver("Inbox", Mime.Build("migrated"));
        await rig.SyncAsync();
        dst.UserAdd("INBOX", Mime.Build("unrelated two"));
        dst.UserDelete("INBOX", first.Uid);
        dst.ResetUidValidity("INBOX");                           // 'migrated' is now UID 1; the recorded UID 2 names 'unrelated two'
        src.Move("Inbox", m, "A");
        await rig.SyncAsync();
        await rig.SettleAsync();

        Assert.Equal(["migrated", "unrelated two"], dst.Subjects("INBOX"));
        Assert.Equal(0, dst.MoveCalls);
        Assert.Equal(0, rig.Bindings(Ownership.Created));        // ownership is not fabricated after the reset
        Assert.Equal(1, rig.Bindings(Ownership.Unknown));
        Assert.False((await rig.Engine.VerifyAsync(VerifyLevel.Standard, default)).Clean);   // the copy is not where the source now is: reported
    }

    // ---- verification beside running work -------------------------------------------------------------------

    /// <summary>
    /// Folders 'Earlier' and 'Later' of the source both arrive in the destination folder 'Filed'. A verification
    /// lists 'Filed' when it starts on 'Earlier' (five messages, each slow to compare) and reaches 'Later' afterwards.
    /// </summary>
    private static async Task<(Rig Rig, SyntheticStore Src, SyntheticMailbox Dst)> TwoFoldersIntoOneAsync()
    {
        var rig = new Rig();
        var src = rig.AddSource(S);
        var dst = rig.AddMailbox(D);
        rig.AddSet("s");
        foreach (var f in new[] { "Inbox", "Earlier", "Later" }) src.Folder(f);
        rig.Map("s", S, "Inbox", D, "INBOX");
        rig.Map("s", S, "Earlier", D, "Filed");
        rig.Map("s", S, "Later", D, "Filed");
        for (var i = 0; i < 5; i++) src.Deliver("Earlier", Mime.Build($"filed long ago {i}"));
        await rig.SyncAsync();
        return (rig, src, dst);
    }

    [Fact]
    public async Task Copy_uploaded_while_a_verification_runs_is_not_taken_for_one_that_someone_removed()
    {
        var (rig, src, dst) = await TwoFoldersIntoOneAsync();
        await using var _ = rig;
        src.Deliver("Later", Mime.Build("arrives during the verification"), received: rig.Time.GetUtcNow());
        await rig.ScanAndCorrelateAsync();                       // planned, not uploaded yet
        Assert.Equal(1, rig.Ops(OperationKind.Upload, OperationState.Planned));

        src.FetchDelay = TimeSpan.FromMilliseconds(300);         // a deep comparison takes a while per message
        var verify = Task.Run(() => rig.Engine.VerifyAsync(VerifyLevel.Deep, default));
        await Rigs.UntilAsync(() => src.Fetches.Now >= 1);       // 'Filed' has been listed; the first message is being compared
        await rig.ExecuteAsync(D);                               // a worker uploads the new message into 'Filed' meanwhile
        var report = await verify;

        Assert.Equal(6, dst.Count("Filed"));
        Assert.Equal(0, rig.OpenConflicts(ConflictKind.DestinationChanged));
        Assert.Equal(6, rig.Bindings(Ownership.Created));        // nothing was downgraded on the strength of an old list
        Assert.Equal(0, report.Folders.Sum(f => f.DestinationChanged));
        Assert.Equal(6, report.Folders.Sum(f => f.Migrated));    // the new copy was looked up on the server and found
        Assert.True(report.Clean);
    }

    [Fact]
    public async Task Copy_moved_by_mailbridge_while_a_verification_runs_is_not_taken_for_one_that_someone_moved()
    {
        var (rig, src, dst) = await TwoFoldersIntoOneAsync();
        await using var _ = rig;
        var filed = src.Deliver("Inbox", Mime.Build("filed during the verification"));
        await rig.SyncAsync();
        src.Move("Inbox", filed, "Later");
        await rig.ScanAndCorrelateAsync();                       // the move of its copy from INBOX to 'Filed' is planned
        Assert.Equal(1, rig.Ops(OperationKind.Move, OperationState.Planned));

        src.FetchDelay = TimeSpan.FromMilliseconds(300);
        var verify = Task.Run(() => rig.Engine.VerifyAsync(VerifyLevel.Deep, default));
        await Rigs.UntilAsync(() => src.Fetches.Now >= 1);       // 'Filed' has been listed without the copy
        await rig.ExecuteAsync(D);                               // the move runs: the copy gets a new identity in 'Filed'
        Assert.Equal(1, dst.MoveCalls);
        var report = await verify;

        Assert.Equal(6, dst.Count("Filed"));
        Assert.Equal(0, dst.Count("INBOX"));
        Assert.Equal(0, rig.OpenConflicts(ConflictKind.DestinationChanged));
        Assert.Equal(6, rig.Bindings(Ownership.Created));
        Assert.Equal(0, rig.Bindings(Ownership.UserModified));
        Assert.Equal(0, report.Folders.Sum(f => f.DestinationChanged));
        Assert.True(report.Clean);
    }

    [Fact]
    public async Task Copy_that_really_is_gone_is_still_reported_and_one_whose_move_is_unsettled_is_left_for_the_next_run()
    {
        var (rig, src, dst) = Rigs.Abc();
        await using var _ = rig;
        src.Deliver("Inbox", Mime.Build("removed in Microsoft 365"));
        var moves = src.Deliver("Inbox", Mime.Build("move without an answer"));
        await rig.SyncAsync();
        var removed = dst.Folders["INBOX"].Messages.Single(m => Rigs.Subject(m) == "removed in Microsoft 365").Uid;

        // 1. MailBridge moves a copy and never hears back: the operation is uncertain, the binding still names the old place.
        dst.NextMove = Fault.FailAfter;
        src.Move("Inbox", moves, "A");
        await rig.ScanAndCorrelateAsync();
        await rig.ExecuteAsync(D, 1);
        Assert.Equal(1, rig.Ops(OperationKind.Move, OperationState.Uncertain));
        // 2. Someone deletes the other copy in Microsoft 365.
        dst.UserDelete("INBOX", removed);

        var report = await rig.Engine.VerifyAsync(VerifyLevel.Standard, default);
        Assert.Equal(1, rig.OpenConflicts(ConflictKind.DestinationChanged));     // the one someone removed: reported, as before
        Assert.Equal(1, rig.Bindings(Ownership.UserModified));
        Assert.Equal(1, rig.Bindings(Ownership.Created));                        // MailBridge's own unsettled move is not blamed on anyone
        Assert.Equal(1, report.Folders.Sum(f => f.DestinationChanged));
        Assert.Equal(1, report.Folders.Sum(f => f.Unverified));
        Assert.False(report.Clean);

        rig.Time.Advance(TimeSpan.FromMinutes(40));
        await rig.SyncAsync();                                                   // the move is inspected and settled
        Assert.Equal(["move without an answer"], dst.Subjects("A"));
        Assert.Equal(1, rig.Ops(OperationKind.Move, OperationState.Verified));
    }

    // ---- read and flagged state --------------------------------------------------------------------------

    [Fact]
    public async Task Read_and_flagged_state_follow_the_source_for_owned_copies_only()
    {
        var (rig, src, dst) = Rigs.Single(set: s => s with { Switches = s.Switches with { ReadState = true, Flags = true } });
        await using var _ = rig;
        var existing = Mime.Build("already in the mailbox");
        dst.UserAdd("INBOX", existing);
        var matched = src.Deliver("Inbox", existing);
        var owned = src.Deliver("Inbox", Mime.Build("uploaded by MailBridge"));
        await rig.SyncAsync();
        Assert.Equal(0, dst.FlagCalls);

        matched.Flags = MailFlags.Seen;                          // the user reads both at the source and flags one
        owned.Flags = MailFlags.Seen | MailFlags.Flagged;
        await rig.SyncAsync();

        var copies = dst.Folders["INBOX"].Messages.ToDictionary(Rigs.Subject, x => x.Flags);
        Assert.Equal(MailFlags.Seen | MailFlags.Flagged, copies["uploaded by MailBridge"]);
        Assert.Equal(MailFlags.None, copies["already in the mailbox"]);   // matched, not owned: never changed
        Assert.Equal(1, dst.FlagCalls);
        Assert.Equal(1, rig.Ops(OperationKind.SyncFlags, OperationState.Verified));
        Assert.Equal(MailFlags.Seen | MailFlags.Flagged, owned.Flags);    // and the source is only ever read
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]   // the switch is off: the copy is moved and its read state is left alone
    public async Task Message_read_and_filed_between_two_scans_is_moved_and_marked_read_when_the_switch_is_on(bool readState)
    {
        var (rig, src, dst) = Rigs.Abc(set: s => s with { Switches = s.Switches with { ReadState = readState } });
        await using var _ = rig;
        var m = src.Deliver("Inbox", Mime.Build("read, then filed"));
        await rig.SyncAsync();
        m.Flags = MailFlags.Seen | MailFlags.Flagged;            // the user reads and flags it, and files it, before the next scan
        src.Move("Inbox", m, "A");
        await rig.SyncAsync();
        await rig.SettleAsync();

        Assert.Equal(["read, then filed"], dst.Subjects("A"));
        Assert.Equal(1, dst.Total);
        Assert.Equal(readState ? MailFlags.Seen : MailFlags.None, dst.Folders["A"].Messages.Single().Flags);   // the flag switch is off in both cases
        Assert.Equal(readState ? 1 : 0, dst.FlagCalls);
        Assert.Equal(readState ? 1 : 0, rig.Count("SELECT COUNT(*) FROM operation WHERE kind=?", OperationKind.SyncFlags));
        Assert.True(rig.Engine.Status().UpToDate);
    }

    [Theory]
    [InlineData(false)]   // missing from one listing and back, read meanwhile
    [InlineData(true)]    // the source folder's identifiers were reset, read meanwhile
    public async Task Message_read_while_it_was_out_of_sight_or_re_identified_is_marked_read(bool identifiersReset)
    {
        var (rig, src, dst) = Rigs.Single(set: s => s with { Switches = s.Switches with { ReadState = true } });
        await using var _ = rig;
        var m = src.Deliver("Inbox", Mime.Build("read meanwhile"));
        src.Deliver("Inbox", Mime.Build("untouched"));
        await rig.SyncAsync();
        if (identifiersReset)
        {
            m.Flags = MailFlags.Seen;
            src.ResetEpoch("Inbox");
        }
        else
        {
            src.Folder("Inbox").Items.Remove(m);                 // one listing does not show it
            await rig.SyncAsync();
            m.Flags = MailFlags.Seen;
            src.Folder("Inbox").Items.Add(m);
        }
        await rig.SyncAsync();
        await rig.SettleAsync();

        var copies = dst.Folders["INBOX"].Messages.ToDictionary(Rigs.Subject, x => x.Flags);
        Assert.Equal(MailFlags.Seen, copies["read meanwhile"]);
        Assert.Equal(MailFlags.None, copies["untouched"]);
        Assert.Equal(1, dst.FlagCalls);
        Assert.Equal(2, dst.AppendCalls);
    }

    [Fact]
    public async Task Read_state_is_left_alone_unless_its_switch_is_on_and_categories_are_never_written()
    {
        var (rig, src, dst) = Rigs.Single(set: s => s with { Switches = s.Switches with { Categories = true } });
        await using var _ = rig;
        var m = src.Deliver("Inbox", Mime.Build("stays unread in Microsoft 365"));
        await rig.SyncAsync();
        m.Flags = MailFlags.Seen | MailFlags.Flagged;
        await rig.SyncAsync();
        Assert.Equal(MailFlags.None, dst.Folders["INBOX"].Messages.Single().Flags);
        Assert.Equal(0, dst.FlagCalls);
        Assert.Equal(0, rig.Count("SELECT COUNT(*) FROM operation WHERE kind=?", OperationKind.SyncFlags));

        // The categories switch is honest about doing nothing.
        var findings = rig.Engine.Context.Mapping.Validate(rig.Store.Sets(), rig.Store.SourceAccounts(), rig.Store.TargetMailboxes(), rig.Store.Folders().Select(EngineContext.ToRef).ToList());
        var finding = Assert.Single(findings, f => f.Code == "categories-unsupported");
        Assert.False(finding.Blocks);
        Assert.Contains("not synchronised", finding.Message);
    }

    [Fact]
    public async Task Read_state_is_not_written_to_another_message_after_a_destination_identifier_reset()
    {
        var (rig, src, dst) = Rigs.Single(set: s => s with { Switches = s.Switches with { ReadState = true } });
        await using var _ = rig;
        var first = dst.UserAdd("INBOX", Mime.Build("unrelated one"));
        var m = src.Deliver("Inbox", Mime.Build("migrated"));
        await rig.SyncAsync();
        dst.UserAdd("INBOX", Mime.Build("unrelated two"));
        dst.UserDelete("INBOX", first.Uid);
        dst.ResetUidValidity("INBOX");                           // the UID recorded for 'migrated' now names 'unrelated two'
        m.Flags = MailFlags.Seen;                                // the user reads the message at the source
        await rig.SyncAsync();
        await rig.SettleAsync();

        Assert.All(dst.Folders["INBOX"].Messages, x => Assert.Equal(MailFlags.None, x.Flags));
        Assert.Equal(0, dst.FlagCalls);
        Assert.Equal(1, rig.Ops(OperationKind.SyncFlags, OperationState.Cancelled));
    }

    [Fact]
    public async Task Flag_update_is_not_sent_when_the_owned_copy_was_removed_from_the_destination()
    {
        var (rig, src, dst) = Rigs.Single(set: s => s with { Switches = s.Switches with { ReadState = true } });
        await using var _ = rig;
        var m = src.Deliver("Inbox", Mime.Build("migrated"));
        await rig.SyncAsync();
        // Someone removes the copy in Microsoft 365; the folder's identifiers stay the same.
        dst.UserDelete("INBOX", dst.Folders["INBOX"].Messages.Single().Uid);
        m.Flags = MailFlags.Seen;
        await rig.SyncAsync();
        Assert.Equal(0, dst.FlagCalls);
        Assert.Equal(1, rig.OpenConflicts(ConflictKind.DestinationChanged));
        Assert.Equal(1, rig.Bindings(Ownership.UserModified));
    }

    [Fact]
    public async Task Flag_update_is_not_sent_when_the_owned_copy_was_replaced_in_the_destination()
    {
        var (rig, src, dst) = Rigs.Single(set: s => s with { Switches = s.Switches with { ReadState = true } });
        await using var _ = rig;
        var m = src.Deliver("Inbox", Mime.Build("migrated"));
        await rig.SyncAsync();
        // Another message is at the recorded place now: same folder, same identifiers, different mail.
        var uid = dst.Folders["INBOX"].Messages.Single().Uid;
        dst.UserReplace("INBOX", uid, Mime.Build("someone else's mail"));
        m.Flags = MailFlags.Seen;                                // the user reads the message at the source
        await rig.SyncAsync();

        var there = dst.Folders["INBOX"].Messages.Single();
        Assert.Equal(uid, there.Uid);                            // the identifier alone would have matched
        Assert.Equal("someone else's mail", Rigs.Subject(there));
        Assert.Equal(MailFlags.None, there.Flags);               // the fingerprint did not: nothing was written to it
        Assert.Equal(0, dst.FlagCalls);
        Assert.Equal(1, rig.Ops(OperationKind.SyncFlags, OperationState.Cancelled));
        Assert.Equal(1, rig.OpenConflicts(ConflictKind.DestinationChanged));
        Assert.Equal(1, rig.Bindings(Ownership.UserModified));
        Assert.Equal(0, rig.Bindings(Ownership.Created));
        Assert.Equal(1, rig.Count("SELECT COUNT(*) FROM evidence WHERE kind='destination-changed'"));
    }

    [Theory]
    [InlineData(false)]   // the source message is filed: the copy would be moved
    [InlineData(true)]    // the source message is deleted under Full Mirror: the copy would go to Deleted Items
    public async Task Move_or_soft_deletion_is_not_sent_when_another_message_is_at_the_recorded_place(bool softDelete)
    {
        var (rig, src, dst) = Rigs.Abc(ReplicationPolicy.FullMirror, s => s with { Switches = s.Switches with { DeletionHandling = true }, SoftDeleteGraceHours = 24 });
        await using var _ = rig;
        var m = src.Deliver("Inbox", Mime.Build("migrated"));
        await rig.SyncAsync();
        var uid = dst.Folders["INBOX"].Messages.Single().Uid;
        dst.UserReplace("INBOX", uid, Mime.Build("someone else's mail"));
        if (softDelete)
        {
            src.Delete("Inbox", m);
            await rig.SyncAsync();
            await rig.SettleAsync();
            rig.Time.Advance(TimeSpan.FromHours(25));
            await rig.SyncAsync();
            rig.Engine.Correlation.DecideApproval(rig.Count("SELECT id FROM approval WHERE kind='soft-delete' AND status='pending'"), true, "engineer", "customer confirmed");
        }
        else src.Move("Inbox", m, "A");
        await rig.SyncAsync();
        await rig.SettleAsync();

        Assert.Equal(["someone else's mail"], dst.Subjects("INBOX"));   // untouched, where it is
        Assert.Equal(1, dst.Total);
        Assert.Equal(0, dst.MoveCalls);
        Assert.Equal(1, dst.AppendCalls);                        // and the message is not uploaded a second time either
        Assert.Equal(1, rig.Ops(softDelete ? OperationKind.SoftDelete : OperationKind.Move, OperationState.Cancelled));
        Assert.Equal(1, rig.OpenConflicts(ConflictKind.DestinationChanged));
        Assert.Equal(1, rig.Bindings(Ownership.UserModified));
    }
}
