using MailBridge.Core;
using MailBridge.Testing;

namespace MailBridge.Tests;

/// <summary>Section 1 of the specification: the scenario that must be proven first.</summary>
public class OpeningScenarioTests
{
    private static async Task<(Rig Rig, SyntheticStore Src, SyntheticMailbox Dst)> SalesAsync(ReplicationPolicy policy = ReplicationPolicy.MirrorMoves)
    {
        var rig = new Rig();
        var src = rig.AddSource("sales@old.example", kind: SourceKind.Outlook);
        var dst = rig.AddMailbox("sales@new.example");
        rig.AddSet("sales", policy);
        src.Folder("Inbox"); src.Folder("Sent Items"); src.Folder("Customers"); src.Folder("Customers/ABC Ltd");
        rig.Map("sales", "sales@old.example", "Inbox", "sales@new.example", "INBOX");
        rig.Map("sales", "sales@old.example", "Sent Items", "sales@new.example", "Sent Items");
        rig.Map("sales", "sales@old.example", "Customers", "sales@new.example", "Customers", children: true);
        await Task.CompletedTask;
        return (rig, src, dst);
    }

    [Fact]
    public async Task Received_message_is_copied_then_follows_a_move_to_the_customer_folder()
    {
        var (rig, src, dst) = await SalesAsync();
        await using var _ = rig;
        var unrelated = dst.UserAdd("INBOX", Mime.Build("Unrelated mail already in Microsoft 365", messageId: "unrelated@new.example"));

        var msg = src.Deliver("Inbox", Mime.Build("Order 1001 from ABC Ltd"));
        await rig.SyncAsync();
        Assert.Equal(["Order 1001 from ABC Ltd", "Unrelated mail already in Microsoft 365"], dst.Subjects("INBOX"));

        // The user drags it to Customers/ABC Ltd.
        src.Move("Inbox", msg, "Customers/ABC Ltd");
        await rig.SyncAsync();

        Assert.Equal(["Order 1001 from ABC Ltd"], dst.Subjects("Customers/ABC Ltd"));      // one migrated copy in the new location
        Assert.Equal(["Unrelated mail already in Microsoft 365"], dst.Subjects("INBOX"));   // none left behind, unrelated mail untouched
        Assert.Contains(dst.Folders["INBOX"].Messages, m => m.Uid == unrelated.Uid);
        Assert.Equal(1, dst.AppendCalls);                                                    // moved server-side, not re-uploaded
        Assert.Equal(1, dst.MoveCalls);
        Assert.Equal(1, rig.Ops(OperationKind.Move, OperationState.Verified));
        Assert.Equal(0, rig.Count("SELECT COUNT(*) FROM conflict WHERE status=0"));
    }

    [Fact]
    public async Task Copy_that_leaves_the_original_in_place_results_in_both_locations()
    {
        var (rig, src, dst) = await SalesAsync();
        await using var _ = rig;
        var msg = src.Deliver("Inbox", Mime.Build("Order 1002 from ABC Ltd"));
        await rig.SyncAsync();

        src.Copy(msg, "Customers/ABC Ltd");
        await rig.SyncAsync();

        Assert.Equal(["Order 1002 from ABC Ltd"], dst.Subjects("INBOX"));
        Assert.Equal(["Order 1002 from ABC Ltd"], dst.Subjects("Customers/ABC Ltd"));
        Assert.Equal(2, dst.AppendCalls);
        Assert.Equal(0, dst.MoveCalls);
        Assert.Equal(1, rig.Count("SELECT COUNT(*) FROM tracked_item WHERE decision='Copy'"));
    }

    [Fact]
    public async Task Works_while_a_second_account_is_importing_history()
    {
        var (rig, src, dst) = await SalesAsync();
        await using var _ = rig;
        var accounts = rig.AddSource("accounts@old.example");
        var finance = rig.AddMailbox("finance@new.example", "tenant-b");
        rig.AddSet("accounts");
        for (var i = 0; i < 150; i++) accounts.Deliver("Inbox", Mime.Build($"Invoice {i}", to: "accounts@old.example"));
        rig.Map("accounts", "accounts@old.example", "Inbox", "finance@new.example", "Legacy Accounts/Inbox");

        var msg = src.Deliver("Inbox", Mime.Build("Order 1003"));
        await rig.SyncAsync();
        src.Move("Inbox", msg, "Customers/ABC Ltd");
        accounts.Deliver("Inbox", Mime.Build("Invoice late", to: "accounts@old.example"));
        await rig.SyncAsync();

        Assert.Equal(["Order 1003"], dst.Subjects("Customers/ABC Ltd"));
        Assert.Empty(dst.Subjects("INBOX"));
        Assert.Equal(151, finance.Count("Legacy Accounts/Inbox"));
        Assert.Equal(0, finance.Count("INBOX"));                 // nothing leaked into the other tenant's default folder
        Assert.Equal(1, dst.Total);                              // and nothing from accounts@ reached sales@
    }

    [Fact]
    public async Task Copy_only_policy_leaves_the_old_destination_copy_in_place()
    {
        var (rig, src, dst) = await SalesAsync(ReplicationPolicy.CopyOnly);
        await using var _ = rig;
        var msg = src.Deliver("Inbox", Mime.Build("Order 1004"));
        await rig.SyncAsync();
        src.Move("Inbox", msg, "Customers/ABC Ltd");
        await rig.SyncAsync();

        Assert.Equal(["Order 1004"], dst.Subjects("INBOX"));
        Assert.Equal(["Order 1004"], dst.Subjects("Customers/ABC Ltd"));
        Assert.Equal(0, dst.MoveCalls);
    }

    [Fact]
    public async Task Source_is_never_written_to()
    {
        var (rig, src, dst) = await SalesAsync();
        await using var _ = rig;
        var msg = src.Deliver("Inbox", Mime.Build("Unread message"));
        await rig.SyncAsync();
        Assert.Equal(MailFlags.None, msg.Flags);                 // still unread at the source
        Assert.Single(src.Folder("Inbox").Items);
        Assert.Equal(MailFlags.None, dst.Folders["INBOX"].Messages.Single().Flags);
    }
}
