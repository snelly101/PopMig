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
        Assert.True(rig.Count("SELECT COUNT(*) FROM issue WHERE resolved=0") + rig.Count("SELECT COUNT(*) FROM conflict") > 0);   // reported, not silent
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
        Assert.True(rig.Count("SELECT COUNT(*) FROM issue WHERE resolved=0") > 0);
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
}
