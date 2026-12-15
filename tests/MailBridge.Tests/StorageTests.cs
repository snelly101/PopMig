using MailBridge.Core;
using MailBridge.Storage;
using MailBridge.Testing;

namespace MailBridge.Tests;

/// <summary>The state database: schema upgrades in place, and the rules the store itself enforces.</summary>
public class StorageTests
{
    private static string TempDb() => Path.Combine(Path.GetTempPath(), "mailbridge-tests", Guid.NewGuid().ToString("N"), "state.db");

    [Fact]
    public void Database_at_the_first_schema_version_is_upgraded_in_place_and_keeps_its_data()
    {
        var path = TempDb();
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        using (var old = new Database(path))
        {
            // Exactly what version 1 of the product created.
            old.Exec("CREATE TABLE schema_version(version INTEGER PRIMARY KEY, name TEXT NOT NULL, applied_at INTEGER NOT NULL)");
            old.Tx(() =>
            {
                old.Exec(Migrations.All[0].Sql);
                old.Exec("INSERT INTO schema_version(version,name,applied_at) VALUES(1,'initial schema',0)");
            });
            old.Exec("INSERT INTO replication_set(id,json) VALUES('s','{\"Id\":\"s\",\"Name\":\"s\"}')");
            old.Exec("INSERT INTO source_folder(id,account_id,provider_id,path,first_seen,last_complete_started) VALUES(7,'old@example','F1','Inbox',1,1000)");
            old.Exec("INSERT INTO tracked_item(id,set_id,folder_id,item_id,corr_key,corr_strong,state,classified,observed_at,first_gen,last_gen) VALUES(3,'s',7,'42','k',1,2,1,1,1,1)");
            old.Exec("INSERT INTO operation(id,kind,set_id,tracked_item_id,mailbox_id,lane,state,created,updated) VALUES(5,0,'s',3,'m@new.example',2,0,1,1)");
            // Blocked operations exactly as version 1 recorded them: the cause only as text, for all but a missing MOVE.
            old.Exec("INSERT INTO tracked_item(id,set_id,folder_id,item_id,corr_key,corr_strong,state,classified,observed_at,first_gen,last_gen) VALUES(4,'s',7,'43','k2',1,0,1,1,1,1)");
            old.Exec("INSERT INTO operation(id,kind,set_id,tracked_item_id,mailbox_id,lane,state,created,updated,reason) VALUES(6,0,'s',4,'m@new.example',2,5,1,1,'destination folder missing')");
            old.Exec("INSERT INTO operation(id,kind,set_id,tracked_item_id,mailbox_id,lane,state,created,updated,reason) VALUES(7,1,'s',4,'m@new.example',1,5,1,1,'destination folder missing and automatic creation is off')");
            old.Exec("INSERT INTO operation(id,kind,set_id,tracked_item_id,mailbox_id,lane,state,created,updated,reason,approval_id) VALUES(8,2,'s',4,'m@new.example',1,5,1,1,'Deleted Items folder could not be identified',1)");
            old.Exec("INSERT INTO tracked_item(id,set_id,folder_id,item_id,corr_key,corr_strong,state,classified,observed_at,first_gen,last_gen) VALUES(9,'s',7,'44','k3',1,0,1,1,1,1)");
            old.Exec("INSERT INTO operation(id,kind,set_id,tracked_item_id,mailbox_id,lane,state,created,updated,reason) VALUES(9,0,'s',9,'m@new.example',2,5,1,1,'possible existing match held for review')");
            old.Exec("INSERT INTO meta(key,value) VALUES('seq','41')");
        }

        using var store = new Store(path);
        Assert.Equal(Migrations.All[^1].Version, store.Db.Scalar<long>("SELECT MAX(version) FROM schema_version"));
        Assert.Equal(Migrations.All.Count, store.Db.Scalar<long>("SELECT COUNT(*) FROM schema_version"));
        var op = store.Operation(5)!;
        Assert.Equal("old@example", op.AccountId);               // filled in from the item's folder, so fair turns apply to old work too
        Assert.Equal(0, op.MappingPriority);
        // What was blocked by a cause someone can remove carries that cause now, so Retry and saving the mapping release it...
        Assert.Equal(ErrorClass.FolderMissing, store.Operation(6)!.ErrorClass);
        Assert.Equal(ErrorClass.FolderMissing, store.Operation(7)!.ErrorClass);
        Assert.Equal(ErrorClass.TrashMissing, store.Operation(8)!.ErrorClass);
        Assert.Null(store.Operation(9)!.ErrorClass);             // ...and what waits for a person's decision still does
        // A deletion that had not started is withdrawn by the upgrade (it rested on the earlier, weaker evidence), so it is
        // not among the operations released: its message is assessed again under the current rules.
        Assert.Equal(OperationState.Cancelled, store.Operation(8)!.State);
        Assert.Equal(Store.WithdrawnForReassessment, store.Operation(8)!.Reason);
        Assert.Equal(2, store.ReleaseFixableBlocks());
        Assert.Equal(OperationState.Blocked, store.Operation(9)!.State);
        // An occurrence that had departed counts as departed at the upgrade: everything is listed again before it could be proposed.
        Assert.Equal(41, store.Db.Scalar<long>("SELECT departed_seq FROM tracked_item WHERE id=3"));
        Assert.Equal(0, store.Db.Scalar<long>("SELECT departed_seq + elsewhere FROM tracked_item WHERE id=4"));
        var folder = store.Folder(7)!;
        Assert.Equal(folder.LastCompleteStarted, folder.LastListed);
        Assert.Null(folder.IncompleteSince);
        var item = store.Item(3)!;
        Assert.Equal(0, item.MovePending);
        Assert.Equal(DepartureCause.Unknown, item.DepartureCause);   // an old departure has no recorded cause: it can never be proposed for deletion
        Assert.Equal("ok", store.Db.IntegrityCheck());
    }

    /// <summary>
    /// Rewrite a database file as the first version of the schema would hold the same content: the tables of
    /// that version, with the columns of that version, and every row copied across.
    /// </summary>
    private static void RewriteAsFirstSchemaVersion(string path, Action<Database> asVersionOneWroteIt)
    {
        var rewritten = path + ".v1";
        using (var v1 = new Database(rewritten))
        {
            v1.Exec("CREATE TABLE schema_version(version INTEGER PRIMARY KEY, name TEXT NOT NULL, applied_at INTEGER NOT NULL)");
            v1.Tx(() =>
            {
                v1.Exec(Migrations.All[0].Sql);
                v1.Exec("INSERT INTO schema_version(version,name,applied_at) VALUES(1,'initial schema',0)");
            });
            var tables = v1.Query("SELECT name FROM sqlite_master WHERE type='table' AND name NOT LIKE 'sqlite_%' AND name<>'schema_version'", r => r.S(0));
            v1.Exec($"ATTACH DATABASE '{path}' AS newer");
            foreach (var table in tables)
            {
                var columns = string.Join(",", v1.Query($"SELECT name FROM pragma_table_info('{table}')", r => r.S(0)));
                v1.Exec($"INSERT INTO main.{table}({columns}) SELECT {columns} FROM newer.{table}");
            }
            v1.Exec("DETACH DATABASE newer");
            asVersionOneWroteIt(v1);
        }
        foreach (var file in Directory.GetFiles(Path.GetDirectoryName(path)!, Path.GetFileName(path) + "*").Where(f => !f.StartsWith(rewritten, StringComparison.Ordinal))) File.Delete(file);
        File.Move(rewritten, path);
    }

    [Theory]
    [InlineData(true)]    // the engineer creates the folder and uses Retry
    [InlineData(false)]   // the engineer saves the mapping with automatic creation switched on
    public async Task Work_recorded_under_the_first_schema_version_carries_on_after_the_upgrade_queued_uploads_run_and_blocked_ones_are_released(bool byRetry)
    {
        const string s = Rigs.S, d = Rigs.D;
        await using var rig = new Rig();
        var src = rig.AddSource(s);
        var dst = rig.AddMailbox(d);
        src.Folder("Inbox"); src.Folder("Projects");
        rig.AddSet("s");
        rig.Map("s", s, "Inbox", d, "INBOX");
        rig.Map("s", s, "Projects", d, "Projects", customise: m => m with { AutoCreateFolders = false });
        src.Deliver("Inbox", Mime.Build("queued before the upgrade"));
        src.Deliver("Projects", Mime.Build("blocked before the upgrade"));
        await rig.ScanAndCorrelateAsync();
        await rig.ExecuteAsync(d, 1);                            // the newer one first: its folder is missing and may not be created
        Assert.Equal(1, rig.Ops(OperationKind.Upload, OperationState.Blocked));
        Assert.Equal(1, rig.Ops(OperationKind.Upload, OperationState.Planned));

        // The same state as the first version of the product left it in its database.
        await rig.RestartAsync(whileStopped: path => RewriteAsFirstSchemaVersion(path, v1 =>
            Assert.Equal(1, v1.Exec("UPDATE operation SET error_class=NULL, reason='destination folder missing' WHERE state=5"))));
        Assert.Equal(Migrations.All[^1].Version, rig.Count("SELECT MAX(version) FROM schema_version"));
        Assert.Equal(Migrations.All.Count, rig.Count("SELECT COUNT(*) FROM schema_version"));
        Assert.Equal("ok", rig.Store.Db.IntegrityCheck());

        await rig.ExecuteAsync(d);                               // the upload that was queued runs, with nothing scanned or planned anew
        Assert.Equal(["queued before the upgrade"], dst.Subjects("INBOX"));
        Assert.Equal(1, rig.Ops(OperationKind.Upload, OperationState.Blocked));
        Assert.Equal(0, dst.Count("Projects"));

        if (byRetry)
        {
            dst.Ensure("Projects");
            Assert.Equal(1, rig.Engine.Retry("engineer"));       // released, although the old version recorded its cause only as text
        }
        else rig.Map("s", s, "Projects", d, "Projects", customise: m => m with { AutoCreateFolders = true });
        await rig.SyncAsync();
        Assert.Equal(["blocked before the upgrade"], dst.Subjects("Projects"));
        Assert.Equal(2, dst.AppendCalls);                        // each message once: the inventory was recognised, not taken again
        Assert.Equal(0, rig.Ops(OperationKind.Upload, OperationState.Blocked));
        Assert.Equal(2, rig.Count("SELECT COUNT(*) FROM tracked_item"));
        Assert.True(rig.Engine.Status().UpToDate);
    }

    [Fact]
    public void Newer_database_is_refused_rather_than_misread()
    {
        var path = TempDb();
        using (var store = new Store(path))
            store.Db.Exec("INSERT INTO schema_version(version,name,applied_at) VALUES(?,?,0)", Migrations.All[^1].Version + 1, "from a later version");
        var ex = Assert.Throws<InvalidOperationException>(() => new Store(path));
        Assert.Contains("only understands up to", ex.Message);
    }

    [Fact]
    public void Reused_statements_give_the_same_answers_as_fresh_ones_including_inside_a_running_query()
    {
        using var store = new Store(TempDb());
        var db = store.Db;
        db.Exec("CREATE TABLE t(id INTEGER PRIMARY KEY, name TEXT)");
        for (var i = 1; i <= 50; i++) Assert.Equal(i, db.Insert("INSERT INTO t(name) VALUES(?)", "row " + i));
        for (var i = 1; i <= 50; i++) Assert.Equal("row " + i, db.Scalar<string>("SELECT name FROM t WHERE id=?", i));
        // The same text is asked for again while its first use is still being read.
        var nested = db.Query("SELECT id FROM t WHERE id<=? ORDER BY id", r => db.Query("SELECT id FROM t WHERE id<=? ORDER BY id", inner => inner.L(0), r.L(0)).Count, 5);
        Assert.Equal([1, 2, 3, 4, 5], nested);
        // Far more distinct statements than are kept.
        for (var i = 0; i < 600; i++) Assert.Equal(i, db.Scalar<long>($"SELECT {i} + COUNT(*) * 0 FROM t"));
        Assert.Equal(50, db.Scalar<long>("SELECT COUNT(*) FROM t"));
        Assert.Throws<ArgumentException>(() => db.Scalar<long>("SELECT COUNT(*) FROM t WHERE id=?", 1, 2));   // wrong number of values is refused, not guessed
        Assert.Equal(1, db.Scalar<long>("SELECT COUNT(*) FROM t WHERE id=?", 1));
        // A failed transaction leaves reused statements usable.
        Assert.Throws<InvalidOperationException>(() => db.Tx(() => { db.Exec("DELETE FROM t WHERE id=?", 1); throw new InvalidOperationException("roll back"); }));
        Assert.Equal("row 1", db.Scalar<string>("SELECT name FROM t WHERE id=?", 1));
    }

    [Fact]
    public void Transactions_stay_atomic_after_a_nested_unit_failed_and_its_caller_carried_on()
    {
        using var store = new Store(TempDb());
        var db = store.Db;
        db.Exec("CREATE TABLE t(id INTEGER PRIMARY KEY)");

        // A nested unit of work fails; the outer one catches the exception and carries on.
        var outer = Assert.Throws<InvalidOperationException>(() => db.Tx(() =>
        {
            db.Exec("INSERT INTO t(id) VALUES(1)");
            Assert.Throws<FormatException>(() => db.Tx(() => { db.Exec("INSERT INTO t(id) VALUES(2)"); throw new FormatException("inner"); }));
            db.Exec("INSERT INTO t(id) VALUES(3)");               // written after the failure, still part of the same unit
        }));
        Assert.Contains("rolled back", outer.Message);            // the caller is told: half a unit of work is never taken for done
        Assert.Equal(0, db.Scalar<long>("SELECT COUNT(*) FROM t"));

        // Transactions after it are transactions: a failure still rolls everything back...
        Assert.Throws<InvalidOperationException>(() => db.Tx(() => { db.Exec("INSERT INTO t(id) VALUES(4)"); throw new InvalidOperationException("roll back"); }));
        Assert.Equal(0, db.Scalar<long>("SELECT COUNT(*) FROM t"));
        // ...including a failure two levels down that nobody catches...
        Assert.Throws<FormatException>(() => db.Tx(() => { db.Exec("INSERT INTO t(id) VALUES(5)"); db.Tx(() => db.Tx(() => throw new FormatException("deep"))); }));
        Assert.Equal(0, db.Scalar<long>("SELECT COUNT(*) FROM t"));
        // ...and nested units that succeed are saved together with the outer one, not before it.
        db.Tx(() =>
        {
            db.Tx(() => db.Exec("INSERT INTO t(id) VALUES(6)"));
            db.Tx(() => db.Tx(() => db.Exec("INSERT INTO t(id) VALUES(7)")));
        });
        Assert.Equal(2, db.Scalar<long>("SELECT COUNT(*) FROM t"));
        Assert.Throws<InvalidOperationException>(() => db.Tx(() =>
        {
            db.Tx(() => db.Exec("INSERT INTO t(id) VALUES(8)"));   // this nested unit succeeded...
            throw new InvalidOperationException("the outer unit fails afterwards");
        }));
        Assert.Equal(2, db.Scalar<long>("SELECT COUNT(*) FROM t"));   // ...and went with the outer one
    }

    [Fact]
    public void Settings_and_sets_written_by_anyone_are_seen_at_once()
    {
        using var store = new Store(TempDb());
        Assert.Equal(4, store.Settings.PerTenantConcurrency);    // defaults
        Assert.Equal(20000, store.Settings.MaxQueuedUploadsPerSet);
        store.Settings = store.Settings with { PerTenantConcurrency = 9, SafetyStop = true };
        Assert.Equal(9, store.Settings.PerTenantConcurrency);
        // Written behind the store's back, as another component with the same database would.
        store.Db.Exec("UPDATE meta SET value=REPLACE(value,'\"SafetyStop\":true','\"SafetyStop\":false') WHERE key='settings'");
        Assert.False(store.Settings.SafetyStop);

        store.Save(new ReplicationSet { Id = "s", Name = "first" });
        Assert.Equal("first", store.Set("s")!.Name);
        store.Save(store.Set("s")! with { Name = "renamed", Paused = true });
        Assert.Equal("renamed", store.Sets().Single().Name);
        Assert.True(store.Set("s")!.Paused);
    }

    [Fact]
    public async Task Finished_operation_is_never_revived_by_a_late_state_change()
    {
        var (rig, src, _) = Rigs.Single();
        await using var __ = rig;
        src.Deliver("Inbox", Mime.Build("one"));
        await rig.ScanAndCorrelateAsync();
        var id = rig.Count("SELECT id FROM operation");
        // A person cancels it; a failure handler or a deferral that was already on its way arrives afterwards.
        rig.Store.Db.Exec("UPDATE operation SET state=?, reason=? WHERE id=?", OperationState.Cancelled, Store.CancelledByEngineer, id);
        Assert.False(rig.Store.SetOpState(id, OperationState.Retryable, "temporary failure; will retry"));
        Assert.False(rig.Store.DeferOp(id, "mapping is paused", rig.Time.GetUtcNow().AddMinutes(1)));
        Assert.Equal(OperationState.Cancelled, rig.Store.Operation(id)!.State);
        Assert.Equal(Store.CancelledByEngineer, rig.Store.Operation(id)!.Reason);
    }

    [Fact]
    public void Upgrade_closes_the_per_message_rebuilt_from_outlook_warnings_and_keeps_the_ones_about_a_message()
    {
        var path = TempDb();
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        using (var v6 = new Database(path))
        {
            // A database exactly as version 6 of the schema left it, in the middle of a migration through Outlook.
            v6.Exec("CREATE TABLE schema_version(version INTEGER PRIMARY KEY, name TEXT NOT NULL, applied_at INTEGER NOT NULL)");
            foreach (var (version, name, sql) in Migrations.All.Where(m => m.Version <= 6))
                v6.Tx(() =>
                {
                    v6.Exec(sql);
                    v6.Exec("INSERT INTO schema_version(version,name,applied_at) VALUES(?,?,0)", version, name);
                });
            for (var item = 1; item <= 500; item++)
                v6.Exec("INSERT INTO issue(at,last_at,severity,code,scope,message,tracked_item_id) VALUES(1,1,1,'fidelity','item',?,?)",
                    "Rebuilt from Outlook item properties because Outlook's own MIME converter could not be used (Outlook's message object cannot be used from another process (IMessage unavailable, 0x80004002)). The result is a reconstruction, not the original message bytes.", item);
            v6.Exec("INSERT INTO issue(at,last_at,severity,code,scope,message,tracked_item_id) VALUES(1,1,1,'fidelity','item','Rebuilt from Outlook item properties (Outlook''s own MIME converter was not used); the result is a reconstruction.',501)");
            v6.Exec("INSERT INTO issue(at,last_at,severity,code,scope,message,tracked_item_id) VALUES(1,1,1,'fidelity','item','Attachment ''scan.pdf'' could not be read (Outlook could not save it) and is NOT in the migrated copy.',502)");
            v6.Exec("INSERT INTO issue(at,last_at,severity,code,scope,message) VALUES(1,1,2,'auth-required','src:old','Sign in again.')");
        }

        using var store = new Store(path, new ManualTime());

        Assert.Equal(Migrations.All[^1].Version, store.Db.Scalar<long>("SELECT MAX(version) FROM schema_version"));
        var open = store.Issues();
        Assert.Equal(2, open.Count);                                                      // what needs a person's attention is visible again
        Assert.Contains(open, i => i.Code == "fidelity" && i.ItemId == 502 && i.Message.Contains("scan.pdf"));
        Assert.Contains(open, i => i.Code == "auth-required");
        Assert.Equal(503, store.Db.Scalar<long>("SELECT COUNT(*) FROM issue"));           // closed, not erased
    }
}
