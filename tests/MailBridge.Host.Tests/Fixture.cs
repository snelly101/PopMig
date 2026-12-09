using MailBridge.Auth;
using MailBridge.Core;
using MailBridge.Hosting;
using MailBridge.Ipc;
using MailBridge.Testing;
using CliP = MailBridge.Cli.Program;

namespace MailBridge.Host.Tests;

/// <summary>The real agent host, control channel and command line, with synthetic mail accounts behind them.</summary>
public sealed class HostFixture : IAsyncDisposable
{
    public const string Tenant = "11111111-1111-1111-1111-111111111111";
    public const string OtherTenant = "22222222-2222-2222-2222-222222222222";

    private sealed class Dest(HostFixture f) : IDestinationFactory
    {
        public IDestinationMailbox Create(TargetMailbox mailbox)
        {
            var plain = new SyntheticDestination(f.Mailbox);
            return f.WrapDestination?.Invoke(plain) ?? plain;
        }
    }

    /// <summary>The synthetic source, reporting <see cref="SynItem.BodyPending"/> items as headers-only the way a cached Outlook store does.</summary>
    private sealed class HeadersAwareSource(SyntheticStore store) : ISourceConnector, MailBridge.Engine.IChangeTokenProvider
    {
        private readonly SyntheticSource _inner = new(store);
        public SourceKind Kind => _inner.Kind;
        public SourceCapabilities Capabilities => _inner.Capabilities;
        public event Action<string?>? ChangeHint { add => _inner.ChangeHint += value; remove => _inner.ChangeHint -= value; }
        public Task<ConnectionTestResult> TestAsync(CancellationToken ct) => _inner.TestAsync(ct);
        public Task<IReadOnlyList<SourceFolderInfo>> ListFoldersAsync(CancellationToken ct) => _inner.ListFoldersAsync(ct);
        public Task<FolderListing> ListItemsAsync(string folderId, CancellationToken ct) => _inner.ListItemsAsync(folderId, ct);
        public Task<string?> GetChangeTokenAsync(string folderId, CancellationToken ct) => _inner.GetChangeTokenAsync(folderId, ct);
        public async Task<IReadOnlyList<SourceItemMeta>> FetchMetadataAsync(string folderId, IReadOnlyCollection<string> itemIds, CancellationToken ct)
        {
            var metadata = await _inner.FetchMetadataAsync(folderId, itemIds, ct);
            HashSet<string> pending;
            lock (store.Gate) pending = store.Folders.Where(f => f.Id == folderId).SelectMany(f => f.Items).Where(i => i.BodyPending).Select(i => i.Id).ToHashSet();
            return metadata.Select(m => pending.Contains(m.ItemId) ? m with { BodyAvailable = false } : m).ToList();
        }
        public Task<FetchedMessage?> FetchMimeAsync(string folderId, string itemId, CancellationToken ct) => _inner.FetchMimeAsync(folderId, itemId, ct);
        public Task SubscribeAsync(IReadOnlyCollection<string> folderIds, CancellationToken ct) => _inner.SubscribeAsync(folderIds, ct);
        public ValueTask DisposeAsync() => _inner.DisposeAsync();
    }

    private readonly Func<HostFixture, IDestinationFactory>? _destinations;
    private readonly ISourceTokenAcquirer? _sourceTokens;

    public string Dir { get; } = Path.Combine(Path.GetTempPath(), "mailbridge-host", Guid.NewGuid().ToString("N"));
    public string Pipe { get; } = "mailbridge-test-" + Guid.NewGuid().ToString("N");
    public AppPaths Paths { get; }
    public SyntheticStore Source { get; } = new();
    public SyntheticMailbox Mailbox { get; } = new();
    public MemorySecretStore Secrets { get; } = new();
    /// <summary>Lets a test give the synthetic mailbox extra abilities (the write test, for example).</summary>
    public Func<SyntheticDestination, IDestinationMailbox>? WrapDestination { get; set; }
    public AgentHost Host { get; private set; } = null!;
    public bool HostRunning { get; private set; }
    public int HostStarts { get; private set; }

    /// <param name="destinations">Replaces the synthetic mailbox, e.g. with the real Exchange Online factory and a fake token source.</param>
    public HostFixture(Func<HostFixture, IDestinationFactory>? destinations = null, ISourceTokenAcquirer? sourceTokens = null, bool start = true)
    {
        _destinations = destinations;
        _sourceTokens = sourceTokens;
        Paths = new AppPaths(Path.Combine(Dir, "user"), Path.Combine(Dir, "machine"));
        Directory.CreateDirectory(Paths.HealthDirectory);
        if (start) StartHost();
    }

    public void StartHost()
    {
        Host = new AgentHost(Paths, (s, _) => s.Register(SourceKind.Synthetic, _ => new HeadersAwareSource(Source)), Pipe, Secrets,
            _destinations?.Invoke(this) ?? new Dest(this), _sourceTokens);
        Host.Start();
        HostRunning = true;
        HostStarts++;
    }

    /// <summary>The agent process going away: after a requested shutdown, or as a crash.</summary>
    public async Task StopHostAsync()
    {
        if (!HostRunning) return;
        HostRunning = false;
        await Host.DisposeAsync();
    }

    public async Task<(int Code, string Out, string Err)> CliAsync(params string[] args) => await CliAsync(null, args);

    public async Task<(int Code, string Out, string Err)> CliAsync(ISessionControl? session, params string[] args)
    {
        var o = new StringWriter();
        var e = new StringWriter();
        var code = await CliP.RunAsync(args, o, e, Paths, Pipe, session);
        return (code, o.ToString(), e.ToString());
    }

    public Task<AgentClient> ClientAsync() => AgentClient.ConnectAsync(5000, Pipe);

    public static TargetMailbox NewMailbox(string id = "dst", string address = "user@new.example", string? identity = null, string tenant = Tenant) =>
        new() { Id = id, Name = "New mailbox", MailboxAddress = address, SignedInIdentity = identity ?? address, TenantId = tenant };

    public async Task ConfigureAsync(AgentClient client)
    {
        Source.Folder("Inbox"); Source.Folder("Filed");
        await client.CallAsync<SourceAccount>(Api.SourcesSave, new SaveSourceArgs(new SourceAccount { Id = "src", Name = "Old mailbox", Kind = SourceKind.Synthetic, Address = "user@old.example" }, "s3cret-value"));
        await client.CallAsync<TargetMailbox>(Api.MailboxesSave, NewMailbox());
        var folders = await client.CallAsync<List<FolderView>>(Api.SourcesFolders, new FoldersArgs("src", true));
        var set = new ReplicationSet { Id = "main", Name = "Main" };
        var mappings = folders.Where(f => f.Path is "Inbox" or "Filed").Select(f => new Mapping
        {
            Id = "m-" + f.Path, SetId = "main", SourceAccountId = "src", SourceFolderId = f.FolderId, SourcePath = f.Path, TargetMailboxId = "dst", TargetPath = f.Path == "Inbox" ? "INBOX" : "Filed",
        }).ToList();
        var check = await client.CallAsync<ValidateResult>(Api.SetsValidate, new ValidateArgs(set, mappings));
        Assert.True(check.CanSave, string.Join("; ", check.Findings.Select(x => x.Message)));
        Assert.Equal(2, check.Preview.Count);
        await client.CallAsync<ReplicationSet>(Api.SetsSave, new SaveSetArgs(set, mappings, "initial set-up", true));
    }

    public async Task WaitAsync(Func<bool> condition, string what, int seconds = 60)
    {
        var until = DateTime.UtcNow.AddSeconds(seconds);
        while (!condition())
        {
            if (DateTime.UtcNow > until) throw new TimeoutException("Timed out waiting for " + what);
            await Task.Delay(100);
        }
    }

    public long Audits(string action) => Host.Store.Db.Scalar<long>("SELECT COUNT(*) FROM audit WHERE action=?", action);

    public async ValueTask DisposeAsync()
    {
        await StopHostAsync();
        try { Directory.Delete(Dir, true); } catch { /* best effort */ }
    }
}

/// <summary>Stands in for the Microsoft sign-in library: hands out whatever token result the test prepared, and counts how often it was asked.</summary>
public sealed class FakeTokens : ITokenAcquirer, ISourceTokenAcquirer
{
    public TokenResult? Next { get; set; }
    public Exception? Throw { get; set; }
    public int Calls { get; private set; }

    public static TokenResult Token(string username, string tenant = HostFixture.Tenant, string value = "token-1") =>
        new(value, tenant, username, DateTimeOffset.UtcNow.AddHours(1), "home-1");

    private Task<TokenResult> Answer()
    {
        Calls++;
        if (Throw != null) return Task.FromException<TokenResult>(Throw);
        return Task.FromResult(Next ?? throw new InvalidOperationException("The test prepared no token."));
    }

    public Task<TokenResult> AcquireSilentAsync(TargetMailbox mailbox, CancellationToken ct) => Answer();
    public Task<TokenResult> AcquireSilentAsync(SourceAccount account, CancellationToken ct) => Answer();
}

/// <summary>What the command line believes about the user's two processes, under the test's control.</summary>
public sealed class FakeSession : ISessionControl
{
    public Func<bool> Ui { get; set; } = () => false;
    public Func<bool> Agent { get; set; } = () => false;
    /// <summary>What the desktop application does when it is signalled. Not called when no application is running.</summary>
    public Action? OnSignal { get; set; }
    public int Signals { get; private set; }

    public bool SignalUiShutdown()
    {
        if (!Ui()) return false;
        Signals++;
        OnSignal?.Invoke();
        return true;
    }
    public bool UiRunning => Ui();
    public bool AgentRunning => Agent();
}
