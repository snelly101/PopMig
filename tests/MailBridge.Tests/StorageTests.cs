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
        }

        using var store = new Store(path);
        Assert.Equal(Migrations.All[^1].Version, store.Db.Scalar<long>("SELECT MAX(version) FROM schema_version"));
        var op = store.Operation(5)!;
        Assert.Equal("old@example", op.AccountId);               // filled in from the item's folder, so fair turns apply to old work too
        Assert.Equal(0, op.MappingPriority);
        var folder = store.Folder(7)!;
        Assert.Equal(folder.LastCompleteStarted, folder.LastListed);
        Assert.Null(folder.IncompleteSince);
        var item = store.Item(3)!;
        Assert.Equal(0, item.MovePending);
        Assert.Equal(DepartureCause.Unknown, item.DepartureCause);   // an old departure has no recorded cause: it can never be proposed for deletion
        Assert.Equal("ok", store.Db.IntegrityCheck());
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
}
