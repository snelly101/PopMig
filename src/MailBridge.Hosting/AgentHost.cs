using System.Text.Json;
using MailBridge.Auth;
using MailBridge.Core;
using MailBridge.Engine;
using MailBridge.Ipc;
using MailBridge.Storage;

namespace MailBridge.Hosting;

/// <summary>What the RMM may read: counts and states only. Never an address list, subject, credential or content.</summary>
public sealed record HealthSnapshot
{
    public string Version { get; init; } = "";
    public string User { get; init; } = "";
    public bool SessionAvailable { get; init; } = true;
    public DateTimeOffset Heartbeat { get; init; }
    public string State { get; init; } = "";
    public int ActiveAccounts { get; init; }
    public int ActiveMappings { get; init; }
    public HealthProgress Progress { get; init; } = new(0, 0, 0, 0);
    public long BytesCopied { get; init; }
    public long QueueDepth { get; init; }
    public long PendingMoves { get; init; }
    public long Conflicts { get; init; }
    public long Errors { get; init; }
    public DateTimeOffset? LastSuccessfulCheck { get; init; }
    public bool AuthRequired { get; init; }
    public string CutoverReadiness { get; init; } = "notReady";

    public static HealthSnapshot From(EngineStatus s, string state) => new()
    {
        Version = s.Version,
        User = string.IsNullOrEmpty(Environment.UserDomainName) ? Environment.UserName : Environment.UserDomainName + "\\" + Environment.UserName,
        Heartbeat = s.GeneratedAt,
        State = state,
        ActiveAccounts = s.Sources.Count(a => a.Enabled),
        ActiveMappings = s.ActiveMappings,
        Progress = new(s.Mappings.Sum(m => m.InScope), s.Mappings.Sum(m => m.Done), s.Mappings.Sum(m => m.Pending), s.Mappings.Sum(m => m.Failed)),
        BytesCopied = s.BytesCopied,
        QueueDepth = s.QueueLive + s.QueueHistorical + s.QueueMoves + s.QueueRetry + s.QueueUncertain,
        PendingMoves = s.QueueMoves,
        Conflicts = s.OpenConflicts,
        Errors = s.OpenErrors + s.Failed,
        LastSuccessfulCheck = s.LastSuccessfulScan,
        AuthRequired = s.AuthRequired,
        CutoverReadiness = char.ToLowerInvariant(s.CutoverReadiness[0]) + s.CutoverReadiness[1..],
    };
}

public sealed record HealthProgress(long InScope, long Done, long Pending, long Failed);

/// <summary>
/// The per-user background agent: owns the database and the engine, serves the control channel and writes
/// the health snapshot. It runs only inside an interactive user session, never as a service or as SYSTEM.
/// </summary>
public sealed class AgentHost : IAsyncDisposable
{
    /// <summary>Meta key of this user's own Entra application (client) id (set with <see cref="Api.SignInSet"/>).</summary>
    public const string UserClientIdKey = "entraClientId";

    private static readonly JsonSerializerOptions HealthJson = new(JsonSerializerDefaults.Web) { WriteIndented = true };
    private readonly AppPaths _paths;
    private readonly FileLog _log;
    private readonly PipeServer _server;
    private readonly ISecretStore _secrets;
    private readonly MicrosoftIdentity _identity;
    private readonly CancellationTokenSource _cts = new();
    private readonly SemaphoreSlim _removeGate = new(1, 1);
    private Task? _housekeeping;
    private volatile string _userClientId;
    private LocalStateRemoved? _removed;
    private bool _disposed;

    public Store Store { get; }
    public MigrationEngine Engine { get; }
    public AgentService Service { get; }
    public SourceFactory Sources { get; }

    /// <param name="sourceTokens">Token source for IMAP/POP3 accounts that sign in with Microsoft. Defaults to this user's own Microsoft sign-in.</param>
    public AgentHost(AppPaths paths, Action<SourceFactory, AppPaths>? registerConnectors = null, string? pipeName = null,
        ISecretStore? secrets = null, IDestinationFactory? destinations = null, ISourceTokenAcquirer? sourceTokens = null)
    {
        _paths = paths;
        paths.EnsureUserDirectories();
        _log = new FileLog(paths.Logs);
        Store = new Store(paths.Database);
        _secrets = secrets ?? new DpapiSecretStore(paths.Secrets);
        _userClientId = UserClientId(Store.GetMeta(UserClientIdKey));
        // Read at every use: a client id changed in the settings (or installed afresh) applies without a restart.
        _identity = new MicrosoftIdentity(() => MachineConfig.Load(paths).ToEntra(_userClientId), paths.Identity);
        Sources = new SourceFactory(_secrets, paths.Temp, new SourceTokenProvider(sourceTokens ?? _identity), () => Store.Settings.PerSourceConcurrency).WithNetworkConnectors();
        registerConnectors?.Invoke(Sources, paths);
        destinations ??= new ExchangeOnlineFactory(new MailboxTokenProvider(_identity), null, paths.Temp);
        Engine = new MigrationEngine(Store, Sources, destinations, paths.Temp, null, _log);
        Service = new AgentService(Engine, _secrets, Sources, destinations, paths, _log)
        {
            GetSignIn = GetSignIn,
            SetUserClientId = SetUserClientId,
            RemoveLocalState = RemoveLocalStateAsync,
        };
        Engine.Executor.HistoricalAllowed = () =>
        {
            var (allowed, reason) = DeviceConditions.BackfillAllowed(Store.Settings, TimeProvider.System);
            Service.BackfillHold = reason;
            return allowed;
        };
        _server = new PipeServer(pipeName ?? IpcProtocol.PipeName(), Service.HandleAsync, m => _log.Write("warn", m));
    }

    private static string UserClientId(string? stored) => Guid.TryParse(stored, out _) ? stored!.Trim() : "";

    private SignInConfig GetSignIn()
    {
        var machine = MachineConfig.Load(_paths);
        return new SignInConfig(_userClientId, machine.EntraClientId, machine.ToEntra(_userClientId).ClientId, machine.UseBroker);
    }

    private void SetUserClientId(string clientId)
    {
        Store.SetMeta(UserClientIdKey, clientId);
        _userClientId = clientId;
    }

    public void Start()
    {
        _log.Write("info", $"MailBridge agent {MigrationEngine.Version} starting for {Environment.UserName} (process {Environment.ProcessId}).");
        Engine.Start();
        _server.Start();
        _housekeeping = Task.Run(HousekeepingAsync);
    }

    private async Task HousekeepingAsync()
    {
        while (!_cts.IsCancellationRequested)
        {
            WriteHealth(null);
            try { await Task.Delay(TimeSpan.FromSeconds(30), _cts.Token); } catch (OperationCanceledException) { break; }
        }
    }

    /// <summary>Health states: syncing, idle, paused, attention, error, stopped.</summary>
    public static string HealthState(EngineStatus s) =>
        s.Paused ? "paused"
        : s.AuthRequired || s.OpenConflicts > 0 || s.QueueBlocked > 0 ? "attention"
        : s.OpenErrors > 0 || s.Failed > 0 ? "error"
        : s.UpToDate || s.ActiveMappings == 0 ? "idle" : "syncing";

    private void WriteHealth(string? forcedState)
    {
        try
        {
            if (!Store.Settings.HealthSnapshotEnabled || !MachineConfig.Load(_paths).HealthSnapshots) return;
            if (!Directory.Exists(_paths.HealthDirectory)) return;   // created with the right permissions by the installer only
            var status = Engine.Status();
            var snapshot = HealthSnapshot.From(status, forcedState ?? HealthState(status));
            var tmp = _paths.HealthFile + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(snapshot, HealthJson));
            File.Move(tmp, _paths.HealthFile, true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            _log.Write("warn", "Health snapshot could not be written: " + ex.GetType().Name);
        }
    }

    /// <summary>
    /// Confirmed local state removal (the confirmation text was checked by the caller): stop the engine, sign
    /// out and remove cached authentication, delete stored source passwords, the state database, spool and logs,
    /// then let the process exit. Mailbox content is never touched; nothing here connects to a mailbox.
    /// </summary>
    private async Task<LocalStateRemoved> RemoveLocalStateAsync()
    {
        await _removeGate.WaitAsync();
        try
        {
            if (_removed != null) return _removed;
            _log.Write("warn", "Confirmed removal of the local migration state was requested. Stopping the engine.");
            await StopHousekeepingAsync();
            await Engine.DisposeAsync();
            // While the configuration can still be read: which sign-ins and which passwords belong to it.
            var clientIds = LocalStateRemover.ClientIds(Store, MachineConfig.Load(_paths));
            var accounts = Store.SourceAccounts().Select(a => a.Id).ToList();
            WriteHealth("stopped");
            await _identity.SignOutEverythingAsync(clientIds);
            foreach (var id in accounts) _secrets.Remove(SourceFactory.SecretKey(id));
            Store.Dispose();
            _log.Close();
            _removed = LocalStateRemover.DeleteFiles(_paths);
            // The answer has to reach the caller before the process goes away.
            _ = Task.Run(async () => { await Task.Delay(750); Service.ShutdownRequested.TrySetResult(); });
            return _removed;
        }
        finally { _removeGate.Release(); }
    }

    private async Task StopHousekeepingAsync()
    {
        _cts.Cancel();
        if (_housekeeping != null) { try { await _housekeeping; } catch { /* stopping */ } }
    }

    /// <summary>Runs until a client asks for shutdown, the session ends or the token is cancelled.</summary>
    public async Task RunAsync(CancellationToken ct)
    {
        Start();
        var cancelled = new TaskCompletionSource();
        using var reg = ct.Register(() => cancelled.TrySetResult());
        await Task.WhenAny(Service.ShutdownRequested.Task, cancelled.Task);
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed) return;
        _disposed = true;
        await StopHousekeepingAsync();
        await _server.DisposeAsync();
        if (_removed == null)
        {
            await Engine.DisposeAsync();     // stops cleanly: in-flight writes are journalled and reconciled on next start
            WriteHealth("stopped");
            Store.Dispose();
            _log.Write("info", "MailBridge agent stopped.");
        }
        _cts.Dispose();
    }
}
