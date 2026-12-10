using System.Text.Json;
using MailBridge.App.ViewModels;
using MailBridge.Auth;
using MailBridge.Core;
using MailBridge.Hosting;
using MailBridge.Ipc;
using MailBridge.Testing;

namespace MailBridge.App.Tests;

public sealed class FakeDialogs : IDialogService
{
    public bool ConfirmAnswer { get; set; } = true;
    public string? Reason { get; set; } = "test reason";
    public List<string> Confirms { get; } = [];
    public List<string> ReasonPrompts { get; } = [];
    public List<string> Messages { get; } = [];
    public Task<bool> ConfirmAsync(string title, string message, string confirmText = "OK") { Confirms.Add(title + "|" + message); return Task.FromResult(ConfirmAnswer); }
    public Task<string?> AskReasonAsync(string title, string message) { ReasonPrompts.Add(title + "|" + message); return Task.FromResult(Reason); }
    public Task ShowMessageAsync(string title, string message) { Messages.Add(message); return Task.CompletedTask; }
}

public sealed class FakeFiles : IFilePicker
{
    public string? Open { get; set; }
    public string? Save { get; set; }
    public string? Folder { get; set; }
    public string? OpenFile(string title, string filter) => Open;
    public string? SaveFile(string title, string filter, string defaultName) => Save;
    public string? PickFolder(string title) => Folder;
}

/// <summary>Stands in for the interactive Microsoft sign-in window: answers with what the test prepared and records what it was asked.</summary>
public sealed class FakeSignIn : ISignInService
{
    public SignInResult Result { get; set; } = new("11111111-1111-1111-1111-111111111111", "engineer@new.example", "home-1");
    public Exception? Throw { get; set; }
    public int SignIns { get; private set; }
    /// <summary>Every sign-in that was asked for, mailbox and source alike.</summary>
    public List<SignInRequest> Requests { get; } = [];
    public List<SourceKind> SourceKinds { get; } = [];
    public List<string?> Hints { get; } = [];
    public List<string> SignedOut { get; } = [];

    private Task<SignInResult> Answer(SignInRequest request)
    {
        SignIns++;
        Requests.Add(request);
        Hints.Add(request.LoginHint);
        return Throw != null ? Task.FromException<SignInResult>(Throw) : Task.FromResult(Result);
    }

    public Task<SignInResult> SignInAsync(SignInRequest request, CancellationToken ct = default) => Answer(request);
    public Task<SignInResult> SignInForSourceAsync(SignInRequest request, SourceKind kind, CancellationToken ct = default) { SourceKinds.Add(kind); return Answer(request); }
    public Task SignOutAsync(TargetMailbox mailbox, SignInConfig config) { SignedOut.Add(mailbox.Id); return Task.CompletedTask; }
    public Task SignOutAsync(SourceAccount account, SignInConfig config) { SignedOut.Add(account.Id); return Task.CompletedTask; }
}

public sealed class TestClock : IClock
{
    public DateTimeOffset Now { get; set; } = new(2026, 12, 7, 9, 0, 0, TimeSpan.Zero);
    public void Advance(double seconds) => Now = Now.AddSeconds(seconds);
}

public sealed class FakeShell : IShellService
{
    public List<string> Opened { get; } = [];
    public void Open(string path) => Opened.Add(path);
    public string? LicencesPath { get; set; } = "/app/licences";
    public string ApplicationVersion => "0.1.0-test";
}

public sealed class RecordingNotifier : INotifier
{
    public List<(string Title, string Message, NotificationKind Kind)> Sent { get; } = [];
    public void Notify(string title, string message, NotificationKind kind) => Sent.Add((title, message, kind));
}

public sealed class FakeTheme : IThemeService
{
    public List<string> Applied { get; } = [];
    public void Apply(string theme) => Applied.Add(theme);
}

/// <summary>A gateway whose answers are scripted per method. Anything not scripted fails loudly.</summary>
public sealed class FakeGateway : IAgentGateway
{
    private readonly Dictionary<string, Func<JsonElement?, object?>> _handlers = [];
    public List<(string Method, JsonElement? Args)> Calls { get; } = [];
    public AgentConnection Connection { get; set; } = AgentConnection.Connected;
    public string? ConnectionError { get; set; }
    public HelloResult? Hello { get; set; } = new(IpcProtocol.Version, "0.1.0", "tester", 1, DateTimeOffset.UnixEpoch, "/data/mailbridge");
    public bool Reachable { get; set; } = true;

    public FakeGateway On(string method, Func<JsonElement?, object?> handler) { _handlers[method] = handler; return this; }
    public FakeGateway On(string method, object? result) => On(method, _ => result);
    public IEnumerable<T> ArgsOf<T>(string method) => Calls.Where(c => c.Method == method).Select(c => c.Args!.Value.Deserialize<T>(IpcProtocol.Json)!);
    public int Count(string method) => Calls.Count(c => c.Method == method);

    public Task<bool> EnsureConnectedAsync(CancellationToken ct = default)
    {
        Connection = Reachable ? AgentConnection.Connected : AgentConnection.Unavailable;
        ConnectionError = Reachable ? null : "The MailBridge background agent is not running for this Windows user.";
        return Task.FromResult(Reachable);
    }

    public Task<T> CallAsync<T>(string method, object? args = null, CancellationToken ct = default)
    {
        if (!Reachable) { Connection = AgentConnection.Unavailable; throw new AgentNotRunningException(); }
        var element = args == null ? (JsonElement?)null : JsonSerializer.SerializeToElement(args, args.GetType(), IpcProtocol.Json);
        Calls.Add((method, element));
        if (!_handlers.TryGetValue(method, out var h)) throw new InvalidOperationException($"FakeGateway: '{method}' was not scripted.");
        var result = h(element);
        if (result == null) return Task.FromResult(default(T)!);
        // Round-trip through the wire format so the view models see exactly what the pipe would deliver.
        return Task.FromResult(JsonSerializer.SerializeToElement(result, result.GetType(), IpcProtocol.Json).Deserialize<T>(IpcProtocol.Json)!);
    }

    public Task CallAsync(string method, object? args = null, CancellationToken ct = default) => CallAsync<JsonElement?>(method, args, ct);
}

public sealed class Kit
{
    public FakeDialogs Dialogs { get; } = new();
    public FakeFiles Files { get; } = new();
    public FakeSignIn SignIn { get; } = new();
    public TestClock Clock { get; } = new();
    public FakeShell Shell { get; } = new();
    public RecordingNotifier Notifier { get; } = new();
    public FakeTheme Theme { get; } = new();
    public MemoryUiStateStore UiState { get; } = new();
    public AppServices Services(IAgentGateway gateway) => new(gateway, Dialogs, Files, SignIn, Clock, Shell, Notifier, Theme, UiState);
}

/// <summary>The synthetic mailbox with the optional write test of a real destination, recording what the test was asked to do.</summary>
public sealed class ProbingDestination(SyntheticDestination inner, List<string> probed, bool moveWorks) : IDestinationMailbox, IDestinationProbe
{
    public async Task<DestinationProbeResult> ProbeWritesAsync(string testFolderPath, CancellationToken ct)
    {
        probed.Add(testFolderPath);
        var folder = await inner.EnsureFolderAsync(testFolderPath, ct);
        return new DestinationProbeResult
        {
            FolderCreated = folder.CreatedNow, Appended = true, AppendIdentityReturned = true, FlagsPreserved = true, InternalDatePreserved = true, BytesIdentical = true,
            FlagsChangeable = true, ServerSideMove = moveWorks, AppendLimitBytes = 36_700_160, Quota = "1.2 GB of 50 GB", TestFolderPath = testFolderPath,
            Notes = moveWorks ? ["Left behind: one test message in the test folder. Nothing was deleted."] : ["The server did not move the test message; moves cannot be mirrored for this mailbox."],
        };
    }

    public Task<DestinationCapabilities> ConnectAsync(CancellationToken ct) => inner.ConnectAsync(ct);
    public Task<IReadOnlyList<DestFolderInfo>> ListFoldersAsync(CancellationToken ct) => inner.ListFoldersAsync(ct);
    public Task<DestFolderState?> GetFolderAsync(string path, CancellationToken ct) => inner.GetFolderAsync(path, ct);
    public Task<DestFolderState> EnsureFolderAsync(string path, CancellationToken ct) => inner.EnsureFolderAsync(path, ct);
    public Task<AppendResult> AppendAsync(string path, Stream mime, MailFlags flags, DateTimeOffset internalDate, CancellationToken ct) => inner.AppendAsync(path, mime, flags, internalDate, ct);
    public Task<MoveResult> MoveAsync(string fromPath, uint uid, string toPath, CancellationToken ct) => inner.MoveAsync(fromPath, uid, toPath, ct);
    public Task<IReadOnlyList<DestItemMeta>> FetchIndexAsync(string path, uint minUid, CancellationToken ct) => inner.FetchIndexAsync(path, minUid, ct);
    public Task<IReadOnlyList<uint>> ListUidsAsync(string path, CancellationToken ct) => inner.ListUidsAsync(path, ct);
    public Task<Stream?> FetchMimeAsync(string path, uint uid, CancellationToken ct) => inner.FetchMimeAsync(path, uid, ct);
    public Task<DestItemMeta?> FetchOneAsync(string path, uint uid, CancellationToken ct) => inner.FetchOneAsync(path, uid, ct);
    public Task SetFlagsAsync(string path, uint uid, MailFlags flags, MailFlags mask, CancellationToken ct) => inner.SetFlagsAsync(path, uid, flags, mask, ct);
    public Task<string?> GetDeletedItemsPathAsync(CancellationToken ct) => inner.GetDeletedItemsPathAsync(ct);
    public ValueTask DisposeAsync() => inner.DisposeAsync();
}

/// <summary>The agent's own token source for sources that sign in with Microsoft: in tests nobody is ever signed in, so no connection to Microsoft is attempted.</summary>
public sealed class NobodySignedIn : ISourceTokenAcquirer
{
    public Task<TokenResult> AcquireSilentAsync(SourceAccount account, CancellationToken ct) =>
        Task.FromException<TokenResult>(new AuthenticationRequiredException($"Nobody is signed in for the source account '{account.Name}'."));
}

/// <summary>The real agent host on a private pipe, with synthetic mail accounts behind it.</summary>
public sealed class HostFixture : IAsyncDisposable
{
    /// <summary>The Entra application (client) id every test host starts with, as this Windows user's own id (there is no installation on a build machine).</summary>
    public const string TestClientId = "33333333-3333-3333-3333-333333333333";

    private sealed class Dest(HostFixture f) : IDestinationFactory
    {
        public IDestinationMailbox Create(TargetMailbox mailbox)
        {
            var plain = new SyntheticDestination(mailbox.MailboxAddress.StartsWith("finance", StringComparison.OrdinalIgnoreCase) ? f.Finance : f.Mailbox);
            return f.WrapDestination?.Invoke(plain) ?? plain;
        }
    }

    /// <summary>Lets a test give the synthetic mailbox extra abilities (the write test, for example).</summary>
    public Func<SyntheticDestination, IDestinationMailbox>? WrapDestination { get; set; }
    /// <summary>The client id the host is given when it starts; null starts it without one.</summary>
    public string? ClientId { get; set; } = TestClientId;

    public string Dir { get; } = Path.Combine(Path.GetTempPath(), "mailbridge-app", Guid.NewGuid().ToString("N"));
    public string Pipe { get; } = "mailbridge-app-test-" + Guid.NewGuid().ToString("N");
    public AppPaths Paths { get; }
    public SyntheticStore Source { get; } = new();
    /// <summary>Second source store, used by the account with id "accounts".</summary>
    public SyntheticStore Accounts { get; } = new();
    public SyntheticMailbox Mailbox { get; } = new();
    public SyntheticMailbox Finance { get; } = new();
    public AgentHost? Host { get; private set; }
    public Kit Kit { get; } = new();
    public AgentGateway Gateway { get; }

    public HostFixture(bool start = true, IAgentLauncher? launcher = null)
    {
        Paths = new AppPaths(Path.Combine(Dir, "user"), Path.Combine(Dir, "machine"));
        Directory.CreateDirectory(Paths.HealthDirectory);
        if (start) StartHost();
        Gateway = new AgentGateway(ct => AgentClient.ConnectAsync(start || launcher != null ? 5000 : 200, Pipe, ct), launcher, [50, 100, 200, 400]);
    }

    public void StartHost()
    {
        Host = new AgentHost(Paths, (s, _) => s.Register(SourceKind.Synthetic, a => new SyntheticSource(a.Id == "accounts" ? Accounts : Source)), Pipe, new MemorySecretStore(), new Dest(this),
            new NobodySignedIn());
        // What "signin.set" does: this user's own Entra application (client) id, kept by the agent.
        if (ClientId != null) Host.Service.SetUserClientId!(ClientId);
        Host.Start();
    }

    public AppServices Services => Kit.Services(Gateway);

    public Task<SourceAccount> AddSourceAsync(string id = "src", string name = "sales@old.example", string address = "sales@old.example") =>
        Gateway.CallAsync<SourceAccount>(Api.SourcesSave, new SaveSourceArgs(new SourceAccount { Id = id, Name = name, Kind = SourceKind.Synthetic, Address = address }));

    public static async Task WaitAsync(Func<bool> condition, string what, int seconds = 60)
    {
        var until = DateTime.UtcNow.AddSeconds(seconds);
        while (!condition())
        {
            if (DateTime.UtcNow > until) throw new TimeoutException("Timed out waiting for " + what);
            await Task.Delay(100);
        }
    }

    public static async Task WaitAsync(Func<Task<bool>> condition, string what, int seconds = 60)
    {
        var until = DateTime.UtcNow.AddSeconds(seconds);
        while (!await condition())
        {
            if (DateTime.UtcNow > until) throw new TimeoutException("Timed out waiting for " + what);
            await Task.Delay(150);
        }
    }

    public async ValueTask DisposeAsync()
    {
        await Gateway.DisposeAsync();
        if (Host != null) await Host.DisposeAsync();
        try { Directory.Delete(Dir, true); } catch { /* best effort */ }
    }
}
