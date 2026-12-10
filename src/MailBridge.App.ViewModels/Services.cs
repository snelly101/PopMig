using System.Text.Json;
using MailBridge.Auth;
using MailBridge.Core;
using MailBridge.Ipc;

namespace MailBridge.App.ViewModels;

public enum AgentConnection { Connecting, Connected, Unavailable }

/// <summary>
/// The only way the desktop application reaches data: the per-user agent over its local control channel.
/// The application never opens the state database itself.
/// </summary>
public interface IAgentGateway
{
    AgentConnection Connection { get; }
    /// <summary>Why the agent cannot be reached, when <see cref="Connection"/> is Unavailable.</summary>
    string? ConnectionError { get; }
    HelloResult? Hello { get; }
    /// <summary>Connects (starting the agent when it is not running). Returns false when it stays unreachable.</summary>
    Task<bool> EnsureConnectedAsync(CancellationToken ct = default);
    Task<T> CallAsync<T>(string method, object? args = null, CancellationToken ct = default);
    Task CallAsync(string method, object? args = null, CancellationToken ct = default);
}

/// <summary>Starts MailBridge.Agent.exe for the current user when it is not running.</summary>
public interface IAgentLauncher
{
    /// <summary>Returns null on success, otherwise a message for the engineer.</summary>
    string? TryStart();
}

public interface IDialogService
{
    Task<bool> ConfirmAsync(string title, string message, string confirmText = "OK");
    /// <summary>Asks for a reason that is written to the audit trail. Null when cancelled; never empty.</summary>
    Task<string?> AskReasonAsync(string title, string message);
    Task ShowMessageAsync(string title, string message);
}

public interface IFilePicker
{
    string? OpenFile(string title, string filter);
    string? SaveFile(string title, string filter, string defaultName);
    string? PickFolder(string title);
}

/// <summary>
/// What an interactive sign-in is asked to use. ClientId is the Entra application (client) id in force for the
/// account (its own setting, otherwise what the agent reports with <c>signin.get</c>); TenantId is the tenant the
/// account is bound to, or empty to let any work or school tenant sign in.
/// </summary>
public sealed record SignInRequest(string ClientId, bool UseBroker, string TenantId, string? LoginHint);

/// <summary>
/// Interactive Microsoft sign-in. Lives in the desktop application because it needs a window. The view models
/// never see a token: a sign-in returns who signed in and in which tenant, nothing else.
/// </summary>
public interface ISignInService
{
    /// <summary>Sign-in for a destination mailbox (Exchange Online IMAP).</summary>
    Task<SignInResult> SignInAsync(SignInRequest request, CancellationToken ct = default);
    /// <summary>Sign-in for an IMAP or POP3 source hosted by Microsoft 365; asks for that protocol only.</summary>
    Task<SignInResult> SignInForSourceAsync(SignInRequest request, SourceKind kind, CancellationToken ct = default);
    /// <summary>Removes the cached sign-in of a mailbox. <paramref name="config"/> is what the agent reports with <c>signin.get</c>.</summary>
    Task SignOutAsync(TargetMailbox mailbox, SignInConfig config);
    /// <summary>Removes the cached sign-in of a source account that signs in with Microsoft.</summary>
    Task SignOutAsync(SourceAccount account, SignInConfig config);
}

public interface IClock { DateTimeOffset Now { get; } }
public sealed class SystemClock : IClock { public DateTimeOffset Now => DateTimeOffset.Now; }

/// <summary>Opens files and folders with Windows; nothing else.</summary>
public interface IShellService
{
    void Open(string path);
    /// <summary>The bundled licence texts (licences folder or docs/third-party-licences.md), or null when not found.</summary>
    string? LicencesPath { get; }
    string ApplicationVersion { get; }
}

public enum NotificationKind { Info, Warning, Error }
public interface INotifier { void Notify(string title, string message, NotificationKind kind); }
public interface IThemeService { void Apply(string theme); }

/// <summary>Small per-user preferences of the window itself. No secrets, no migration state.</summary>
public sealed record UiState
{
    public bool CloseNoticeShown { get; init; }
    /// <summary>Mirror of the "start at sign-in" setting so the --startup launch can decide without the agent.</summary>
    public bool StartAtSignIn { get; init; } = true;
    /// <summary>
    /// Where earlier builds kept this user's Entra application (client) id. It now lives with the agent
    /// (<c>signin.get</c> / <c>signin.set</c>); a value found here is handed over once and then cleared.
    /// </summary>
    public string ClientId { get; init; } = "";
}

public interface IUiStateStore
{
    UiState Load();
    void Save(UiState state);
}

public sealed class FileUiStateStore(string path) : IUiStateStore
{
    private static readonly JsonSerializerOptions J = new(JsonSerializerDefaults.Web) { WriteIndented = true };
    public UiState Load()
    {
        try { if (File.Exists(path)) return JsonSerializer.Deserialize<UiState>(File.ReadAllText(path), J) ?? new(); }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException) { }
        return new();
    }
    public void Save(UiState state)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, JsonSerializer.Serialize(state, J));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* a preference only */ }
    }
}

public sealed class MemoryUiStateStore : IUiStateStore
{
    public UiState State { get; set; } = new();
    public UiState Load() => State;
    public void Save(UiState state) => State = state;
}

/// <summary>Everything a view model may use from outside.</summary>
public sealed record AppServices(IAgentGateway Agent, IDialogService Dialogs, IFilePicker Files, ISignInService SignIn, IClock Clock,
    IShellService Shell, INotifier Notifier, IThemeService Theme, IUiStateStore UiState);

/// <summary>
/// Real gateway: one pipe connection, re-established on demand. When nothing answers it asks the launcher to
/// start the agent and retries with back-off. It never invents data: a call either returns what the agent
/// said or throws. An agent that stopped by itself (a crash) is started again; an agent that was stopped on
/// purpose (Exit in this application, local state removal, or <c>MailBridge.exe --shutdown</c>) never is.
/// </summary>
/// <param name="shutdownSignalled">True once <c>MailBridge.exe --shutdown</c> has signalled this user's application; asked before every start of the agent.</param>
public sealed class AgentGateway(Func<CancellationToken, Task<AgentClient>> connect, IAgentLauncher? launcher = null, int[]? backoffMs = null, Func<bool>? shutdownSignalled = null)
    : IAgentGateway, IAsyncDisposable
{
    public const string StoppedOnPurpose = "MailBridge was stopped on purpose for this Windows user. The background agent is not started again until MailBridge is opened again.";

    private readonly int[] _backoff = backoffMs ?? [250, 500, 1000, 2000, 4000];
    private readonly SemaphoreSlim _gate = new(1, 1);
    private AgentClient? _client;
    private volatile bool _stopRequested;

    public AgentConnection Connection { get; private set; } = AgentConnection.Connecting;
    public string? ConnectionError { get; private set; }
    public HelloResult? Hello { get; private set; }

    /// <summary>True once the agent was stopped on purpose. From then on it is never relaunched by this gateway.</summary>
    public bool StopRequested => _stopRequested || shutdownSignalled?.Invoke() == true;

    /// <summary>
    /// Deliberate stop of the whole application: no relaunch from now on, and the agent is asked to exit when it
    /// can still be reached. Never throws; waits at most <paramref name="limit"/> for the agent's answer.
    /// </summary>
    public async Task StopAgentAsync(TimeSpan limit)
    {
        _stopRequested = true;
        var client = _client;
        if (client is not { IsConnected: true }) return;
        try { await client.CallAsync(Api.Shutdown, null, limit).ConfigureAwait(false); }
        catch (Exception ex) when (ex is AgentNotRunningException or AgentNotRespondingException or IpcException or ObjectDisposedException) { /* already gone, or the command line asked it too */ }
    }

    public async Task<bool> EnsureConnectedAsync(CancellationToken ct = default)
    {
        if (_client is { IsConnected: true }) return true;
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_client is { IsConnected: true }) return true;
            if (_client != null) { await _client.DisposeAsync().ConfigureAwait(false); _client = null; }
            string? launchError = null;
            var launched = false;
            for (var attempt = 0; ; attempt++)
            {
                try
                {
                    var client = await connect(ct).ConfigureAwait(false);
                    try
                    {
                        var hello = await client.HelloAsync(ct).ConfigureAwait(false);
                        if (hello.Protocol != IpcProtocol.Version)
                        {
                            await client.DisposeAsync().ConfigureAwait(false);
                            return Fail($"The background agent speaks protocol {hello.Protocol} but this application expects {IpcProtocol.Version}. Exit MailBridge from the notification area and start it again, or reinstall so both parts match.");
                        }
                        Hello = hello;
                    }
                    catch (Exception ex) when (ex is AgentNotRunningException or IpcException)
                    {
                        await client.DisposeAsync().ConfigureAwait(false);
                        throw new AgentNotRunningException();
                    }
                    _client = client;
                    Connection = AgentConnection.Connected;
                    ConnectionError = null;
                    return true;
                }
                catch (AgentNotRunningException)
                {
                    // Asked immediately before every start: a deliberate stop is never undone by a relaunch.
                    if (StopRequested) return Fail(StoppedOnPurpose);
                    if (!launched && launcher != null) { launchError = launcher.TryStart(); launched = true; }
                    if (launcher == null || launchError != null || attempt >= _backoff.Length)
                        return Fail(launchError ?? (launcher == null
                            ? "The MailBridge background agent is not running for this Windows user."
                            : "The MailBridge background agent was started but did not answer. Check the log folder, then choose Try again."));
                    await Task.Delay(_backoff[attempt], ct).ConfigureAwait(false);
                }
            }
        }
        finally { _gate.Release(); }
    }

    private bool Fail(string message)
    {
        Connection = AgentConnection.Unavailable;
        ConnectionError = message;
        return false;
    }

    public async Task<T> CallAsync<T>(string method, object? args = null, CancellationToken ct = default)
    {
        if (!await EnsureConnectedAsync(ct).ConfigureAwait(false)) throw new AgentNotRunningException();
        // Stopping the agent through this gateway is a deliberate stop. The mark is set before the request goes
        // out, because the agent may be gone before its answer is read; a refused request takes it back.
        var stops = method is Api.Shutdown or Api.LocalStateRemove;
        if (stops) _stopRequested = true;
        try { return await _client!.CallAsync<T>(method, args, ct).ConfigureAwait(false); }
        catch (IpcException) when (stops)
        {
            _stopRequested = false;
            throw;
        }
        catch (AgentNotRunningException)
        {
            Connection = AgentConnection.Unavailable;
            ConnectionError = stops ? StoppedOnPurpose : "The connection to the MailBridge background agent was lost.";
            throw;
        }
    }

    public Task CallAsync(string method, object? args = null, CancellationToken ct = default) => CallAsync<JsonElement?>(method, args, ct);

    public async ValueTask DisposeAsync()
    {
        if (_client != null) await _client.DisposeAsync().ConfigureAwait(false);
        _gate.Dispose();
    }
}

/// <summary>Starts the agent executable that sits next to the application, without a window.</summary>
public sealed class ProcessAgentLauncher(string agentPath) : IAgentLauncher
{
    public string? TryStart()
    {
        if (!File.Exists(agentPath))
            return $"MailBridge.Agent.exe was not found next to the application ({Path.GetDirectoryName(agentPath)}). Repair or reinstall MailBridge.";
        try
        {
            using var p = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(agentPath)
            {
                UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = Path.GetDirectoryName(agentPath)!,
            });
            return p == null ? "Windows did not start the MailBridge background agent." : null;
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException or IOException)
        {
            return "The MailBridge background agent could not be started: " + ex.Message;
        }
    }
}
