using MailBridge.Core;
using MailBridge.Engine;
using MailBridge.Testing;

namespace MailBridge.Tests;

/// <summary>Further acceptance-gate cases on synthetic accounts (simulation, not live proof).</summary>
public class EdgeCaseTests
{
    private const string S = "user@old.example";

    [Fact]
    public async Task Move_between_folders_that_map_to_different_mailboxes_copies_and_retains_the_first_copy()
    {
        await using var rig = new Rig();
        var src = rig.AddSource(S);
        var one = rig.AddMailbox("one@new.example");
        var two = rig.AddMailbox("two@new.example");
        src.Folder("Inbox"); src.Folder("Finance");
        rig.AddSet("s");
        rig.Map("s", S, "Inbox", "one@new.example", "INBOX");
        rig.Map("s", S, "Finance", "two@new.example", "Finance");
        var m = src.Deliver("Inbox", Mime.Build("crosses mailboxes"));
        await rig.SyncAsync();
        src.Move("Inbox", m, "Finance");
        await rig.SyncAsync();
        await rig.SettleAsync();

        Assert.Equal(["crosses mailboxes"], two.Subjects("Finance"));   // IMAP cannot move between mailboxes: a copy is made
        Assert.Equal(["crosses mailboxes"], one.Subjects("INBOX"));     // and nothing is deleted from the first mailbox
        Assert.Equal(0, one.MoveCalls + two.MoveCalls);
        Assert.Equal(1, rig.OpenConflicts(ConflictKind.CrossMailboxMove));          // reported for review, not silent
        Assert.Equal(1, rig.Count("SELECT COUNT(*) FROM binding WHERE state=? AND mailbox_id='one@new.example'", BindingState.Retained));
        Assert.Equal(2, one.AppendCalls + two.AppendCalls);
        Assert.NotEqual("Ready", rig.Engine.Status().CutoverReadiness);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Source_folder_rename_never_moves_destination_mail_without_the_switch_and_an_approval(bool followRenames)
    {
        await using var rig = new Rig();
        var src = rig.AddSource(S);
        var dst = rig.AddMailbox("d@new.example");
        src.Folder("Customers"); src.Folder("Customers/ABC");
        rig.AddSet("s", customise: s => s with { Switches = s.Switches with { FolderRenames = followRenames } });
        rig.Map("s", S, "Customers", "d@new.example", "Customers", children: true);
        dst.UserAdd("Customers/ABC", Mime.Build("unrelated in the same destination folder"));
        src.Deliver("Customers/ABC", Mime.Build("abc one"));
        src.Deliver("Customers/ABC", Mime.Build("abc two"));
        await rig.SyncAsync();

        src.Rename("Customers/ABC", "Customers/ABC Limited");
        src.Deliver("Customers/ABC Limited", Mime.Build("after rename"));
        await rig.SyncAsync();
        await rig.SettleAsync();

        Assert.Equal(["after rename"], dst.Subjects("Customers/ABC Limited"));                    // new mail goes to the new path
        Assert.Equal(3, dst.Count("Customers/ABC"));                                              // nothing moved yet either way
        Assert.Equal(3, dst.AppendCalls);                                                         // and nothing re-uploaded

        if (!followRenames) { Assert.Equal(0, rig.Count("SELECT COUNT(*) FROM approval")); return; }
        var approval = rig.Count("SELECT IFNULL(MAX(id),0) FROM approval WHERE status='pending' AND kind='folder-restructure'");
        Assert.True(approval > 0);
        rig.Engine.Correlation.DecideApproval(approval, true, "engineer", "customer renamed the folder");
        await rig.SyncAsync();
        Assert.Equal(["abc one", "abc two", "after rename"], dst.Subjects("Customers/ABC Limited"));
        Assert.Equal(["unrelated in the same destination folder"], dst.Subjects("Customers/ABC")); // unrelated mail is never touched
        Assert.Equal(3, dst.AppendCalls);
    }

    [Fact]
    public async Task Source_folders_that_differ_only_by_case_share_one_destination_folder_and_are_reported()
    {
        await using var rig = new Rig();
        var src = rig.AddSource(S);
        var dst = rig.AddMailbox("d@new.example");
        src.Folder("Projects"); src.Folder("Projects/alpha");
        // IMAP servers are case-sensitive: a sibling that differs only by case is a different folder there.
        var upper = new SynFolder { Id = "F-upper", Path = "Projects/Alpha" };
        src.Folders.Add(upper);
        rig.AddSet("s");
        rig.Map("s", S, "Projects", "d@new.example", "Projects", children: true);
        src.Deliver("Projects/alpha", Mime.Build("lower"));
        upper.Items.Add(new SynItem { Id = "9001", Data = Mime.Build("upper"), Received = new DateTimeOffset(2026, 2, 1, 10, 0, 0, TimeSpan.Zero) });
        await rig.SyncAsync();
        // Exchange folder names are case-insensitive: both land in one destination folder, each exactly once.
        Assert.Equal(2, dst.Total);
        Assert.Equal(2, dst.AppendCalls);
        var findings = rig.Engine.Context.Mapping.Validate(rig.Store.Sets(), rig.Store.SourceAccounts(), rig.Store.TargetMailboxes(),
            rig.Store.Folders().Select(EngineContext.ToRef).ToList());
        Assert.Contains(findings, f => f.Code.Contains("collision"));
    }

    [Fact]
    public async Task Low_disk_space_holds_uploads_without_failing_them_and_resumes()
    {
        await using var rig = new Rig();
        var src = rig.AddSource(S);
        var dst = rig.AddMailbox("d@new.example");
        src.Folder("Inbox");
        rig.AddSet("s");
        rig.Map("s", S, "Inbox", "d@new.example", "INBOX");
        rig.Store.Settings = rig.Store.Settings with { MinFreeDiskBytes = long.MaxValue };   // simulate a full disk
        src.Deliver("Inbox", Mime.Build("waits for disk"));
        await rig.SyncAsync();
        Assert.Equal(0, dst.Total);
        Assert.Equal(0, rig.Ops(OperationKind.Upload, OperationState.Failed));
        Assert.Equal(1, rig.Count("SELECT COUNT(*) FROM issue WHERE resolved=0 AND code='disk' AND scope='local'"));
        Assert.Equal(1, rig.Ops(OperationKind.Upload, OperationState.Retryable));
        Assert.Equal(MailBridge.Engine.BreakerState.Closed, rig.Engine.Context.TargetBreaker("d@new.example").State);   // this computer's disk is not the mailbox's fault
        Assert.NotEqual("Ready", rig.Engine.Status().CutoverReadiness);

        rig.Store.Settings = rig.Store.Settings with { MinFreeDiskBytes = 1 };
        rig.Time.Advance(TimeSpan.FromHours(1));
        await rig.SyncAsync();
        Assert.Equal(1, dst.Total);
    }

    [Fact]
    public async Task Bandwidth_cap_slows_uploads_but_loses_nothing()
    {
        await using var rig = new Rig();
        var src = rig.AddSource(S);
        var dst = rig.AddMailbox("d@new.example");
        src.Folder("Inbox");
        rig.AddSet("s");
        rig.Map("s", S, "Inbox", "d@new.example", "INBOX");
        rig.Store.Settings = rig.Store.Settings with { BandwidthBytesPerSecond = 200_000 };
        src.Deliver("Inbox", Mime.Build("big", attachments: [("blob.bin", new byte[300_000])]));
        var sw = System.Diagnostics.Stopwatch.StartNew();
        await rig.SyncAsync();
        Assert.Equal(1, dst.Total);
        Assert.True(sw.Elapsed > TimeSpan.FromMilliseconds(700), $"took {sw.Elapsed}");   // ~400 kB encoded at 200 kB/s
    }

    [Fact]
    public async Task Headers_only_item_waits_without_failing_and_is_migrated_once_the_body_arrives()
    {
        await using var rig = new Rig();
        var src = rig.AddSource(S);
        var dst = rig.AddMailbox("d@new.example");
        src.Folder("Inbox");
        rig.AddSet("s");
        rig.Map("s", S, "Inbox", "d@new.example", "INBOX");
        var item = src.Deliver("Inbox", Mime.Build("headers only for now"));
        item.BodyPending = true;
        src.Deliver("Inbox", Mime.Build("complete"));
        for (var i = 0; i < 20; i++) { await rig.SyncAsync(); rig.Time.Advance(TimeSpan.FromMinutes(6)); }   // far more tries than the retry budget
        Assert.Equal(["complete"], dst.Subjects("INBOX"));                       // the other message is not held up
        Assert.Equal(0, rig.Ops(OperationKind.Upload, OperationState.Failed));   // waiting is not failing
        Assert.Equal(1, rig.Count("SELECT COUNT(*) FROM issue WHERE code='body-not-downloaded' AND resolved=0"));
        Assert.NotEqual("Ready", rig.Engine.Status().CutoverReadiness);

        item.BodyPending = false;
        rig.Time.Advance(TimeSpan.FromMinutes(6));
        await rig.SyncAsync();
        Assert.Equal(2, dst.Count("INBOX"));
        Assert.Equal(0, rig.Count("SELECT COUNT(*) FROM issue WHERE code='body-not-downloaded' AND resolved=0"));
    }

    [Fact]
    public async Task Historical_only_mapping_stops_after_its_snapshot()
    {
        await using var rig = new Rig();
        var src = rig.AddSource(S);
        var dst = rig.AddMailbox("d@new.example");
        src.Folder("Archive");
        for (var i = 0; i < 5; i++) src.Deliver("Archive", Mime.Build($"archived {i}"));
        rig.AddSet("s");
        rig.Map("s", S, "Archive", "d@new.example", "Historical Archive", customise: m => m with { History = HistoryMode.HistoricalOnly, Monitor = false });
        await rig.SyncAsync();
        Assert.Equal(5, dst.Count("Historical Archive"));
        src.Deliver("Archive", Mime.Build("arrived after the snapshot"));
        await rig.SyncAsync();
        await rig.SettleAsync();
        Assert.Equal(5, dst.Count("Historical Archive"));
    }

    [Fact]
    public async Task Seed_mappings_from_the_specification_validate_and_preview()
    {
        await using var rig = new Rig();
        var sales = rig.AddSource("sales@old.example", kind: SourceKind.Outlook);
        var accounts = rig.AddSource("accounts@old.example", kind: SourceKind.Imap);
        var pst = rig.AddSource("Archive.pst", kind: SourceKind.Pst);
        rig.AddMailbox("sales@new.example");
        rig.AddMailbox("finance@new.example");
        foreach (var f in new[] { "Inbox", "Sent Items", "Customers", "Customers/ABC Ltd" }) sales.Folder(f);
        foreach (var f in new[] { "Inbox", "Sent Items" }) accounts.Folder(f);
        pst.Folder("Archive");
        rig.AddSet("sales"); rig.AddSet("accounts"); rig.AddSet("archive");
        rig.Map("sales", "sales@old.example", "Inbox", "sales@new.example", "Inbox");
        rig.Map("sales", "sales@old.example", "Sent Items", "sales@new.example", "Sent Items");
        rig.Map("sales", "sales@old.example", "Customers", "sales@new.example", "Customers", children: true);
        rig.Map("accounts", "accounts@old.example", "Inbox", "finance@new.example", "Legacy Accounts/Inbox");
        rig.Map("accounts", "accounts@old.example", "Sent Items", "finance@new.example", "Legacy Accounts/Sent Items");
        rig.Map("archive", "Archive.pst", "Archive", "finance@new.example", "Historical Archive");
        await rig.SyncAsync();

        var folders = rig.Store.Folders().Select(EngineContext.ToRef).ToList();
        var findings = rig.Engine.Context.Mapping.Validate(rig.Store.Sets(), rig.Store.SourceAccounts(), rig.Store.TargetMailboxes(), folders);
        Assert.DoesNotContain(findings, f => f.Blocks);
        var preview = rig.Engine.Context.Mapping.Preview(rig.Store.Sets(), rig.Store.SourceAccounts(), rig.Store.TargetMailboxes(), folders);
        Assert.Contains(preview, p => p.SourcePath == "Customers/ABC Ltd" && p.TargetPath == "Customers/ABC Ltd");
        Assert.Contains(preview, p => p.SourcePath == "Archive" && p.TargetPath == "Historical Archive");
        Assert.Equal(7, preview.Count);
    }

    [Fact]
    public async Task Malformed_item_does_not_stop_the_folder_and_is_either_migrated_as_is_or_reported()
    {
        await using var rig = new Rig();
        var src = rig.AddSource(S);
        var dst = rig.AddMailbox("d@new.example");
        src.Folder("Inbox");
        rig.AddSet("s");
        rig.Map("s", S, "Inbox", "d@new.example", "INBOX");
        src.Deliver("Inbox", Mime.Build("before the damaged one"));
        src.Deliver("Inbox", [0x00, 0xFF, 0xFE, 0x0D, 0x0A, 0x0D, 0x0A, 0x80, 0x81]);        // no headers at all
        src.Deliver("Inbox", System.Text.Encoding.ASCII.GetBytes("Subject: header block never ends"));
        src.Deliver("Inbox", Mime.Build("after the damaged one"));
        await rig.SyncAsync();
        rig.Time.Advance(TimeSpan.FromHours(3));
        await rig.SyncAsync();

        var dump = string.Join(" | ", rig.Store.Db.Query("SELECT o.state, IFNULL(o.error,''), IFNULL(o.reason,'') FROM operation o", r => $"{r.I(0)}:{r.S(1)}:{r.S(2)}")) + " || " + string.Join(" | ", rig.Store.Issues().Select(i => i.Code + ":" + i.Message)) + " || items=" + rig.Count("SELECT COUNT(*) FROM tracked_item") + " src=" + rig.Engine.Status().Sources[0].State + ":" + rig.Engine.Status().Sources[0].LastError;
        Assert.True(dst.Subjects("INBOX").Contains("before the damaged one"), dump);
        Assert.Contains("after the damaged one", dst.Subjects("INBOX"));
        // Each damaged item is accounted for: uploaded unchanged, or failed with an issue. Never silently dropped.
        var accounted = dst.Count("INBOX") + rig.Ops(OperationKind.Upload, OperationState.Failed);
        Assert.Equal(4, accounted);
        if (rig.Ops(OperationKind.Upload, OperationState.Failed) > 0)
            Assert.True(rig.Count("SELECT COUNT(*) FROM issue WHERE resolved=0") > 0);
    }

    [Fact]
    public async Task Concurrent_runs_over_the_same_scope_do_not_duplicate_work()
    {
        await using var rig = new Rig();
        var src = rig.AddSource(S);
        var dst = rig.AddMailbox("d@new.example");
        src.Folder("Inbox"); src.Folder("A");
        rig.AddSet("s");
        rig.Map("s", S, "Inbox", "d@new.example", "INBOX");
        rig.Map("s", S, "A", "d@new.example", "A");
        var items = Enumerable.Range(0, 200).Select(i => src.Deliver("Inbox", Mime.Build($"race {i}"))).ToList();
        await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => Task.Run(() => rig.Engine.RunUntilIdleAsync(true, default))));
        foreach (var i in items.Take(50)) src.Move("Inbox", i, "A");
        await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => Task.Run(() => rig.Engine.RunUntilIdleAsync(true, default))));
        await rig.SettleAsync();
        Assert.Equal(200, dst.AppendCalls);
        Assert.Equal(150, dst.Count("INBOX"));
        Assert.Equal(50, dst.Count("A"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Possible_match_held_for_review_is_released_or_dismissed_by_the_engineer(bool uploadCopy)
    {
        await using var rig = new Rig();
        var src = rig.AddSource("held@old.example");
        var dst = rig.AddMailbox("held@new.example");
        rig.AddSet("s");
        src.Folder("Inbox");
        rig.Map("s", "held@old.example", "Inbox", "held@new.example", "INBOX", customise: m => m with { Duplicates = DuplicatePolicy.ReviewUncertain });
        var bytes = Mime.Build("no id, maybe already there", messageId: "");
        dst.UserAdd("INBOX", bytes);
        src.Deliver("Inbox", bytes);
        await rig.SyncAsync();
        Assert.Equal(1, dst.Count("INBOX"));
        Assert.Equal(1, rig.Count("SELECT COUNT(*) FROM operation WHERE state=5"));
        var conflict = rig.Count("SELECT MAX(id) FROM conflict WHERE status=0");

        Assert.True(rig.Engine.Correlation.ResolveHeldOperation(conflict, uploadCopy, "engineer", "reviewed"));
        await rig.SyncAsync();
        Assert.Equal(uploadCopy ? 2 : 1, dst.Count("INBOX"));
        Assert.Equal(0, rig.Count("SELECT COUNT(*) FROM operation WHERE state=5"));
        Assert.Equal(0, rig.Count("SELECT COUNT(*) FROM conflict WHERE status=0"));
    }

    [Fact]
    public async Task Missing_mail_is_never_ready_even_with_acknowledged_exceptions_and_a_scoped_verify_keeps_the_full_record()
    {
        await using var rig = new Rig();
        var src = rig.AddSource("ready@old.example");
        var dst = rig.AddMailbox("ready@new.example");
        rig.AddSet("s");
        src.Folder("Inbox");
        rig.Map("s", "ready@old.example", "Inbox", "ready@new.example", "INBOX");
        for (var i = 0; i < 3; i++) src.Deliver("Inbox", Mime.Build($"ready {i}"));
        await rig.SyncAsync();
        Assert.Equal("Ready", (await rig.Engine.CutoverCheckAsync(VerifyLevel.Standard, default)).Readiness);

        // A verification of one set must not erase the record of the full verification.
        await rig.Engine.VerifyAsync(VerifyLevel.Standard, default, "s");
        Assert.Equal("Ready", rig.Engine.Status().CutoverReadiness);

        // An acknowledged, unrelated warning must not excuse mail that is missing from the destination.
        rig.Store.RaiseIssue(IssueSeverity.Warning, "test-warning", "local", "unrelated", "none");
        rig.Store.Db.Exec("UPDATE issue SET acknowledged=1");
        Assert.Equal("ReadyWithAcknowledgedExceptions", (await rig.Engine.CutoverCheckAsync(VerifyLevel.Standard, default)).Readiness);
        dst.UserDelete("INBOX", dst.Folders["INBOX"].Messages[0].Uid);
        Assert.Equal("NotReady", (await rig.Engine.CutoverCheckAsync(VerifyLevel.Standard, default)).Readiness);
    }
}
