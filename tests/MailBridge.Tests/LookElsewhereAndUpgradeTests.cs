using MailBridge.Core;
using MailBridge.Engine;
using MailBridge.Storage;
using MailBridge.Testing;
using Xunit.Abstractions;

namespace MailBridge.Tests;

/// <summary>
/// The look for a departed message outside the selection must never hold up scanning or loop on one unreadable
/// folder; deletion batches proposed under earlier rules do not survive an upgrade; a paused mapping writes nothing.
/// </summary>
public class LookElsewhereAndUpgradeTests(ITestOutputHelper output)
{
    private const string S = Rigs.S, D = Rigs.D;
    private static ReplicationSet MirrorDeletions(ReplicationSet s) => s with { Switches = s.Switches with { DeletionHandling = true }, SoftDeleteGraceHours = 24 };

    /// <summary>A message deleted from Inbox, departed, grace over, everything listed again; the look outside the selection has not been made.</summary>
    private static async Task<SynItem> DepartedAndDueForTheLookAsync(Rig rig, SyntheticStore src)
    {
        var gone = src.Deliver("Inbox", Mime.Build("deleted from the mapped folders"));
        await rig.SyncAsync();
        src.Delete("Inbox", gone);
        await rig.SyncAsync();
        await rig.SettleAsync();
        rig.Time.Advance(TimeSpan.FromHours(25));
        await rig.ScanAndCorrelateAsync();
        Assert.Single(rig.Engine.Correlation.DeparturesToLookForElsewhere());
        return gone;
    }

    [Fact]
    public async Task Scheduler_keeps_scanning_and_planning_while_folders_outside_the_selection_are_read()
    {
        var (rig, src, dst) = Rigs.Abc(ReplicationPolicy.FullMirror, MirrorDeletions);
        await using var _ = rig;
        src.Deliver("Personal", Mime.Build("not mapped"));
        await DepartedAndDueForTheLookAsync(rig, src);

        using var reading = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        // A large folder outside the selection: reading its metadata takes as long as the test holds it.
        src.MetadataPageRead = (path, _) => { if (path == "Personal") { reading.Set(); release.Wait(); } };
        rig.Engine.Start();
        try
        {
            Assert.True(reading.Wait(20000), "the look outside the selection never started");
            var inboxListingsBefore = src.Folder("Inbox").Listings;
            src.Deliver("Inbox", Mime.Build("new mail during the look"), notify: true);
            await Task.Delay(8000);                                  // normally a notified folder is read and its mail uploaded within a second or two
            var uploadedDuringLook = dst.Subjects("INBOX").Contains("new mail during the look");
            var inboxListedDuringLook = src.Folder("Inbox").Listings - inboxListingsBefore;
            output.WriteLine($"during the look: Inbox listed {inboxListedDuringLook} time(s); new mail uploaded: {uploadedDuringLook}");
            release.Set();
            var sw = System.Diagnostics.Stopwatch.StartNew();
            await Rigs.UntilAsync(() => dst.Subjects("INBOX").Contains("new mail during the look"));
            output.WriteLine($"after the look ended the new mail was uploaded within {sw.ElapsedMilliseconds} ms");
            Assert.True(uploadedDuringLook, $"New mail in a mapped, healthy folder was neither scanned ({inboxListedDuringLook} listings) nor uploaded for the whole time the unmapped folder was being read.");
        }
        finally { release.Set(); await rig.Engine.StopAsync(); }
    }

    [Fact]
    public async Task Folder_outside_the_selection_that_cannot_be_read_does_not_make_the_look_start_over_on_every_pass()
    {
        var (rig, src, dst) = Rigs.Abc(ReplicationPolicy.FullMirror, MirrorDeletions);
        await using var _ = rig;
        for (var i = 0; i < 3; i++) src.Deliver("Aaa big unmapped folder", Mime.Build("not mapped " + i));
        src.Deliver("Zzz damaged", Mime.Build("not mapped either"));
        await DepartedAndDueForTheLookAsync(rig, src);
        // What MailKit's ImapProtocolException, TimeoutException or FolderNotFoundException become in the IMAP connector, for this folder only.
        src.Folder("Zzz damaged").ListError = () => new ProviderUnavailableException("synthetic: reading this folder: connection lost or server unreachable");

        var account = rig.Store.SourceAccount(S)!;
        var ct = CancellationToken.None;
        const int passes = 6;
        var blockedCycles = 0;
        for (var pass = 0; pass < passes; pass++)
        {
            await rig.Engine.LookForDeparturesElsewhereAsync(ct);
            if (rig.Engine.Context.SourceBreaker(S).State != BreakerState.Closed)
            {
                // The account's own cycle is refused while the breaker the look tripped is open: mapped folders are not read.
                var inbox = src.Folder("Inbox").Listings;
                src.Deliver("Inbox", Mime.Build("new mail " + pass), notify: true);
                await rig.Engine.AccountCycleAsync(account, false, ct);
                if (src.Folder("Inbox").Listings == inbox) blockedCycles++;
            }
            rig.Time.AdvanceSeconds(31);                             // the breaker's cool-down for 'unavailable'
            await rig.Engine.AccountCycleAsync(account, false, ct);
            await rig.Engine.CorrelateAsync(ct);
        }
        var healthyRead = src.Folder("Aaa big unmapped folder").Listings;
        var issues = rig.Count("SELECT COUNT(*) FROM issue WHERE resolved=0");
        var status = rig.Engine.Status();
        output.WriteLine($"{passes} passes: healthy unmapped folder read {healthyRead} times, damaged folder tried {src.Folder("Zzz damaged").FailedListings} times, " +
                         $"account cycles refused {blockedCycles}, open issues {issues}, source state '{status.Sources[0].State}', elsewhere still 0 for {rig.Count("SELECT COUNT(*) FROM tracked_item WHERE state=2 AND elsewhere=0")} item(s), proposals {rig.Count("SELECT COUNT(*) FROM approval")}");
        Assert.True(healthyRead <= 2, $"The whole look was started over {healthyRead} times in {passes} passes (no back-off, no memory of what was read).");
        Assert.True(issues > 0, "Nobody is told that the look cannot be completed.");
        Assert.Equal(0, blockedCycles);
    }

    private static void RewriteAsSchemaVersion2(string path, Action<Database> asVersionTwoWroteIt)
    {
        var rewritten = path + ".v2";
        using (var v2 = new Database(rewritten))
        {
            v2.Exec("CREATE TABLE schema_version(version INTEGER PRIMARY KEY, name TEXT NOT NULL, applied_at INTEGER NOT NULL)");
            v2.Tx(() =>
            {
                v2.Exec(Migrations.All[0].Sql);
                v2.Exec("INSERT INTO schema_version(version,name,applied_at) VALUES(1,'initial schema',0)");
            });
            v2.Tx(() =>
            {
                v2.Exec(Migrations.All[1].Sql);
                v2.Exec("INSERT INTO schema_version(version,name,applied_at) VALUES(2,'v2',0)");
            });
            var tables = v2.Query("SELECT name FROM sqlite_master WHERE type='table' AND name NOT LIKE 'sqlite_%' AND name<>'schema_version'", r => r.S(0));
            v2.Exec($"ATTACH DATABASE '{path}' AS newer");
            foreach (var table in tables)
            {
                var columns = string.Join(",", v2.Query($"SELECT name FROM pragma_table_info('{table}')", r => r.S(0)));
                v2.Exec($"INSERT INTO main.{table}({columns}) SELECT {columns} FROM newer.{table}");
            }
            v2.Exec("DETACH DATABASE newer");
            asVersionTwoWroteIt(v2);
        }
        foreach (var file in Directory.GetFiles(Path.GetDirectoryName(path)!, Path.GetFileName(path) + "*").Where(f => !f.StartsWith(rewritten, StringComparison.Ordinal))) File.Delete(file);
        File.Move(rewritten, path);
    }

    [Fact]
    public async Task Deletion_proposed_by_schema_version_2_is_not_carried_out_after_the_upgrade_for_a_message_that_was_only_moved_out_of_the_selection()
    {
        var (rig, src, dst) = Rigs.Abc(ReplicationPolicy.FullMirror, MirrorDeletions);
        await using var _ = rig;
        var kept = src.Deliver("Inbox", Mime.Build("kept in a folder that is not migrated"));
        await rig.SyncAsync();
        src.Move("Inbox", kept, "Personal");                     // 'Personal' is not mapped
        await rig.SyncAsync();
        await rig.SettleAsync();                                 // departed; the grace period has not passed, so this version has proposed nothing
        Assert.Equal(1, rig.Count("SELECT COUNT(*) FROM tracked_item WHERE state=? AND departure_cause=?", ItemState.Departed, DepartureCause.AbsentFromCompleteListing));
        Assert.Equal(0, rig.Count("SELECT COUNT(*) FROM approval"));
        rig.Time.Advance(TimeSpan.FromHours(25));
        var now = rig.Time.GetUtcNow().ToUnixTimeMilliseconds();

        long approval = 0;
        await rig.RestartAsync(whileStopped: path => RewriteAsSchemaVersion2(path, v2 =>
        {
            // The rows exactly as CorrelationService.ProposeSoftDeletes and Store.Enqueue of 7ff52d1 (schema 2) wrote them
            // for this situation: that version proposed once the folders the set had inventoried were listed after the departure.
            var item = v2.Query("SELECT i.id, i.size, b.id, b.mailbox_id, b.path FROM tracked_item i JOIN binding b ON b.tracked_item_id=i.id WHERE i.state=2", r => (Id: r.L(0), Size: r.L(1), Binding: r.L(2), Mailbox: r.S(3), Path: r.S(4))).Single();
            const string summary = "1 migrated message(s) in replication set 's' no longer exist in any monitored source folder and the 24-hour grace period has passed. Approve to move their Microsoft 365 copies to Deleted Items (recoverable). Nothing is purged.";
            approval = v2.Insert("INSERT INTO approval(kind,set_id,created,summary,items) VALUES('soft-delete','s',?,?,1)", now, summary);
            v2.Exec("INSERT INTO operation(kind,set_id,tracked_item_id,binding_id,mailbox_id,lane,priority,state,created,updated,revision,from_path,to_path,reason,approval_id,size,account_id,mapping_priority) VALUES(?,?,?,?,?,?,?,?,?,?,?,?,?,?,?,?,?,?)",
                OperationKind.SoftDelete, "s", item.Id, item.Binding, item.Mailbox, Lane.Move, 0L, OperationState.Blocked, now, now, 4, item.Path, null, "source deleted; awaiting approval", approval, item.Size, S, 0);
            v2.Exec("INSERT INTO conflict(kind,set_id,operation_id,created,summary) VALUES(?,?,?,?,?)", ConflictKind.SoftDeleteApproval, "s", approval, now, summary);
        }));
        Assert.Equal(Migrations.All[^1].Version, rig.Count("SELECT MAX(version) FROM schema_version"));
        src = rig.Sources[S]; dst = rig.Mailboxes[D];

        await rig.SyncAsync();                                   // the upgraded engine runs: scans, correlation, the look outside the selection
        output.WriteLine($"after the upgrade: pending approvals {rig.Count("SELECT COUNT(*) FROM approval WHERE status='pending'")}, blocked soft deletes {rig.Ops(OperationKind.SoftDelete, OperationState.Blocked)}, " +
                         $"departure cause {rig.Store.Db.Scalar<long>("SELECT departure_cause FROM tracked_item WHERE state=2")}, elsewhere {rig.Store.Db.Scalar<long>("SELECT elsewhere FROM tracked_item WHERE state=2")}");
        rig.Engine.Correlation.DecideApproval(approval, true, "engineer", "approving the batch that was waiting before the upgrade");
        await rig.SyncAsync();
        output.WriteLine($"source 'Personal' holds {src.Folder("Personal").Items.Count} message(s); destination INBOX: [{string.Join(", ", dst.Subjects("INBOX"))}], Deleted Items: [{string.Join(", ", dst.Subjects("Deleted Items"))}]");
        Assert.Single(src.Folder("Personal").Items);            // the source message exists
        Assert.Empty(dst.Subjects("Deleted Items"));             // so its copy must not have been soft-deleted
    }

    [Fact]
    public async Task Flag_update_is_not_written_while_its_mapping_is_paused()
    {
        var (rig, src, dst) = Rigs.Single(set: s => s with { Switches = s.Switches with { ReadState = true } });
        await using var _ = rig;
        var m = src.Deliver("Inbox", Mime.Build("read while the mapping is paused"));
        await rig.SyncAsync();
        m.Flags = MailFlags.Seen;
        await rig.ScanAndCorrelateAsync();
        Assert.Equal(1, rig.Ops(OperationKind.SyncFlags, OperationState.Planned));
        rig.Engine.Pause("engineer", mappingId: $"s:{S}:Inbox");
        var ran = await rig.ExecuteAsync(D);
        output.WriteLine($"operations run while the mapping was paused: {ran}; flag writes: {dst.FlagCalls}; state of the flag operation: {rig.Store.Db.Scalar<long>("SELECT state FROM operation WHERE kind=3")}");
        Assert.Equal(0, dst.FlagCalls);
    }
}
