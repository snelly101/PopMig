using MailBridge.Core;
using MailBridge.Engine;
using MailBridge.Storage;

namespace MailBridge.Testing;

/// <summary>A complete engine over synthetic accounts and a real SQLite database in a temporary directory.</summary>
public sealed class Rig : IAsyncDisposable
{
    private sealed class Factory(Rig rig) : ISourceConnectorFactory, IDestinationFactory
    {
        public ISourceConnector Create(SourceAccount account) => new SyntheticSource(rig.Sources[account.Id], account.Kind);
        public IDestinationMailbox Create(TargetMailbox mailbox) => new SyntheticDestination(rig.Mailboxes[mailbox.Id]);
    }

    public string Dir { get; }
    public ManualTime Time { get; }
    public Dictionary<string, SyntheticStore> Sources { get; }
    public Dictionary<string, SyntheticMailbox> Mailboxes { get; }
    public Store Store { get; private set; }
    public MigrationEngine Engine { get; private set; }

    public Rig()
    {
        Dir = Path.Combine(Path.GetTempPath(), "mailbridge-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Dir);
        Time = new ManualTime();
        Sources = new();
        Mailboxes = new();
        (Store, Engine) = Open();
    }

    private (Store, MigrationEngine) Open()
    {
        var store = new Store(Path.Combine(Dir, "state.db"), Time);
        var factory = new Factory(this);
        var engine = new MigrationEngine(store, factory, factory, Path.Combine(Dir, "tmp"), Time);
        engine.Recover();
        return (store, engine);
    }

    /// <summary>Simulate process exit and restart on the same database; the synthetic accounts live on.</summary>
    public async Task RestartAsync(bool deleteDatabase = false)
    {
        await Engine.DisposeAsync();
        Store.Dispose();
        if (deleteDatabase) foreach (var f in Directory.GetFiles(Dir, "state.db*")) File.Delete(f);
        (Store, Engine) = Open();
    }

    public SyntheticStore AddSource(string id, string address = "", SourceKind kind = SourceKind.Synthetic)
    {
        var s = new SyntheticStore();
        Sources[id] = s;
        Store.Save(new SourceAccount { Id = id, Name = id, Kind = kind, Address = address.Length > 0 ? address : id });
        return s;
    }

    public SyntheticMailbox AddMailbox(string id, string tenant = "tenant-a")
    {
        var m = new SyntheticMailbox();
        Mailboxes[id] = m;
        Store.Save(new TargetMailbox { Id = id, Name = id, MailboxAddress = id, SignedInIdentity = id, TenantId = tenant });
        return m;
    }

    public ReplicationSet AddSet(string id, ReplicationPolicy policy = ReplicationPolicy.MirrorMoves, Func<ReplicationSet, ReplicationSet>? customise = null)
    {
        var set = new ReplicationSet { Id = id, Name = id, Policy = policy };
        if (customise != null) set = customise(set);
        Store.Save(set);
        return set;
    }

    public Mapping Map(string setId, string sourceId, string sourcePath, string mailboxId, string targetPath, bool children = false, Func<Mapping, Mapping>? customise = null)
    {
        var folder = Sources[sourceId].Folder(sourcePath);
        var m = new Mapping
        {
            Id = $"{setId}:{sourceId}:{sourcePath}", SetId = setId, SourceAccountId = sourceId, SourceFolderId = folder.Id, SourcePath = sourcePath,
            IncludeChildren = children, TargetMailboxId = mailboxId, TargetPath = targetPath,
        };
        if (customise != null) m = customise(m);
        var all = Store.Mappings().Where(x => x.SetId == setId && x.Id != m.Id).Append(m).ToList();
        Store.SaveSetWithMappings(Store.Set(setId)!, all, "test", "test");
        Engine.ConfigurationChanged();
        return m;
    }

    /// <summary>Scan everything, correlate and execute until nothing more happens.</summary>
    public Task SyncAsync() => Engine.RunUntilIdleAsync(forceScan: true, CancellationToken.None);

    /// <summary>Let the settlement window pass, then sync again.</summary>
    public async Task SettleAsync(int seconds = 125)
    {
        Time.AdvanceSeconds(seconds);
        await SyncAsync();
    }

    public long Count(string sql, params object?[] args) => Store.Db.Scalar<long>(sql, args);
    public long Ops(OperationKind kind, OperationState state) => Count("SELECT COUNT(*) FROM operation WHERE kind=? AND state=?", kind, state);
    public long OpenConflicts(ConflictKind kind) => Count("SELECT COUNT(*) FROM conflict WHERE kind=? AND status=0", kind);

    public async ValueTask DisposeAsync()
    {
        await Engine.DisposeAsync();
        Store.Dispose();
        try { Directory.Delete(Dir, true); } catch { /* best effort */ }
    }
}
