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

public sealed class FakeSignIn : ISignInService
{
    public bool ClientIdConfigured { get; set; } = true;
    public SignInResult Result { get; set; } = new("11111111-1111-1111-1111-111111111111", "engineer@new.example", "home-1");
    public Exception? Throw { get; set; }
    public int SignIns { get; private set; }
    public List<string?> Hints { get; } = [];
    public List<string> SignedOut { get; } = [];
    public bool HasClientId(string overrideClientId) => ClientIdConfigured || Guid.TryParse(overrideClientId, out _);
    public Task<SignInResult> SignInAsync(string overrideClientId, string tenantId, string? loginHint, CancellationToken ct = default)
    {
        SignIns++;
        Hints.Add(loginHint);
        return Throw != null ? Task.FromException<SignInResult>(Throw) : Task.FromResult(Result);
    }
    public Task SignOutAsync(TargetMailbox mailbox) { SignedOut.Add(mailbox.Id); return Task.CompletedTask; }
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

/// <summary>The real agent host on a private pipe, with synthetic mail accounts behind it.</summary>
public sealed class HostFixture : IAsyncDisposable
{
    private sealed class Dest(HostFixture f) : IDestinationFactory
    {
        public IDestinationMailbox Create(TargetMailbox mailbox) =>
            new SyntheticDestination(mailbox.MailboxAddress.StartsWith("finance", StringComparison.OrdinalIgnoreCase) ? f.Finance : f.Mailbox);
    }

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
        Host = new AgentHost(Paths, (s, _) => s.Register(SourceKind.Synthetic, a => new SyntheticSource(a.Id == "accounts" ? Accounts : Source)), Pipe, new MemorySecretStore(), new Dest(this));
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
