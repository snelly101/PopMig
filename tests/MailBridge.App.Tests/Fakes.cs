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

/// <summary>A state of the application to look at. BothSizes: at 1366x768 and in the smallest supported window; otherwise only in the smallest.</summary>
public sealed record RenderState(string Name, bool BothSizes = true);

/// <summary>
/// The screens and states added to the application, reached through the view models exactly as an engineer
/// would reach them. The rendering test draws a picture at every stop; the view-model tests walk the same
/// path without a window, so the path itself is checked wherever the tests run.
/// It starts from the opening scenario of the rendering test: sources "src" and "accounts", mailboxes Sales
/// and Finance, one saved replication set, everything copied, and a source folder "Projects" that is not mapped.
/// The destination must offer the write test (<see cref="ProbingDestination"/>).
/// </summary>
public static class NewScreens
{
    private static FolderNode Node(SetEditorViewModel editor, string path) => editor.SourceTree.SelectMany(r => r.Descendants().Prepend(r)).First(n => n.Path == path);

    private static async Task ChooseAsync(SetEditorViewModel editor, string sourceId, string mailboxAddress)
    {
        await editor.Pending;
        editor.SelectedSource = editor.SourceAccounts.Single(s => s.Id == sourceId);
        editor.SelectedMailbox = editor.Mailboxes.Single(m => m.Address == mailboxAddress);
        await editor.Pending;
    }

    public static async IAsyncEnumerable<RenderState> WalkAsync(HostFixture f, ShellViewModel shell)
    {
        // ---- the safety stop: the headline, and a copy that waits in the queue with its reason ----
        var copied = f.Mailbox.Count("INBOX");
        await f.Gateway.CallAsync(Api.SafetyStop, new SafetyArgs(true));
        f.Source.Deliver("Inbox", Mime.Build("Held while writing is stopped"), notify: true);
        await shell.DeltaNowCommand.ExecuteAsync(null);
        await shell.NavigateAsync("queue");
        await HostFixture.WaitAsync(async () => { await shell.Queue.RefreshAsync(); return shell.Queue.Items.Count == 1; }, "the copy held by the safety stop");
        await shell.PollStatusAsync();
        yield return new("queue-held-by-the-safety-stop");
        await shell.NavigateAsync("dashboard");
        yield return new("dashboard-safety-stop");
        await f.Gateway.CallAsync(Api.SafetyStop, new SafetyArgs(false));
        await HostFixture.WaitAsync(() => f.Mailbox.Count("INBOX") == copied + 1, "the held copy to be made once writing is allowed again");
        await HostFixture.WaitAsync(async () => { await shell.PollStatusAsync(); return shell.Status!.UpToDate; }, "up to date after the safety stop");

        // ---- queue tabs ----
        await shell.NavigateAsync("queue");
        shell.Queue.Tab = shell.Queue.Tabs.Single(t => t.Key == "done");
        await HostFixture.WaitAsync(async () => { await shell.Queue.RefreshAsync(); return shell.Queue.Items.Count > 0; }, "the completed operations");
        yield return new("queue-completed");
        shell.Queue.Tab = shell.Queue.Tabs.Single(t => t.Key == "verification");
        await shell.Queue.RefreshAsync();
        yield return new("queue-verification-tab", BothSizes: false);
        shell.Queue.Tab = shell.Queue.Tabs[0];
        await shell.Queue.RefreshAsync();

        // ---- activity, filtered by folder ----
        await shell.NavigateAsync("activity");
        shell.Activity.Folder = "Customers";
        await shell.Activity.RefreshAsync();
        yield return new("activity-folder-filter");
        shell.Activity.Folder = "";
        await shell.Activity.RefreshAsync();

        // ---- a source that signs in with Microsoft ----
        await shell.NavigateAsync("sources");
        shell.Sources.AddImapCommand.Execute(null);
        var source = shell.Sources.Editor!;
        (source.Name, source.Address, source.User) = ("Old tenant mailbox", "shared@old.example", "shared@old.example");
        source.UseMicrosoft = true;
        yield return new("sources-editor-microsoft-sign-in");
        shell.Sources.CancelEditCommand.Execute(null);

        // ---- the consented write test and its result ----
        await shell.NavigateAsync("mailboxes");
        shell.Mailboxes.Selected = shell.Mailboxes.Items.Single(m => m.Address == "sales@new.example");
        await shell.Mailboxes.RunProbeCommand.ExecuteAsync(null);
        yield return new("mailboxes-write-test");

        // ---- editing a saved set: what the edit changes ----
        await shell.NavigateAsync("mappings");
        shell.Mappings.Selected = shell.Mappings.Sets[0];
        await shell.Mappings.EditSetCommand.ExecuteAsync(null);
        var edit = shell.Mappings.Editor!;
        await ChooseAsync(edit, "src", "sales@new.example");
        Node(edit, "Projects").IsChecked = true;
        edit.MapSelectedCommand.Execute(null);
        await edit.ValidateAsync();
        yield return new("mappings-editor-what-the-edit-changes");
        shell.Mappings.CancelEditCommand.Execute(null);

        // ---- cutover wizard, step by step; monitoring is not stopped ----
        await shell.NavigateAsync("verification");
        await shell.Verification.StartWizardCommand.ExecuteAsync(null);
        var wizard = shell.Verification.Wizard!;
        await wizard.RunStepCommand.ExecuteAsync(null);
        yield return new("cutover-1-connections-scope-permissions");
        wizard.NextCommand.Execute(null);
        await wizard.RunStepCommand.ExecuteAsync(null);
        wizard.NextCommand.Execute(null);
        await HostFixture.WaitAsync(async () => { await wizard.RunStepCommand.ExecuteAsync(null); return wizard.Drained; }, "the final delta and the queue");
        yield return new("cutover-3-delta-and-queue");
        wizard.NextCommand.Execute(null);
        await wizard.RunStepCommand.ExecuteAsync(null);
        yield return new("cutover-4-verified", BothSizes: false);
        wizard.NextCommand.Execute(null);
        await wizard.RunStepCommand.ExecuteAsync(null);
        yield return new("cutover-5-check");
        wizard.NextCommand.Execute(null);
        yield return new("cutover-6-decision");
        shell.Verification.CloseWizardCommand.Execute(null);

        // ---- Settings: what removing the local migration state would remove (not confirmed) ----
        await shell.NavigateAsync("settings");
        await shell.Settings.PreviewRemovalCommand.ExecuteAsync(null);
        yield return new("settings-remove-local-state");
        shell.Settings.CancelRemovalCommand.Execute(null);

        // ---- the set-up guide again, in the smallest window; a page chosen meanwhile leaves it waiting ----
        await shell.NavigateAsync("dashboard");
        await shell.OpenGuideCommand.ExecuteAsync(null);
        var guide = shell.Guide!;
        yield return new("guide-again-1-customer", BothSizes: false);
        await guide.NextCommand.ExecuteAsync(null);
        guide.Sources.Selected = guide.Sources.Items.Single(i => i.Id == "src");
        yield return new("guide-again-2-sources", BothSizes: false);
        await shell.NavigateAsync("queue");
        yield return new("guide-waiting-behind-a-page");
        shell.ResumeGuideCommand.Execute(null);
        await guide.NextCommand.ExecuteAsync(null);
        guide.Mailboxes.Selected = guide.Mailboxes.Items.Single(m => m.Address == "sales@new.example");
        yield return new("guide-again-3-mailboxes", BothSizes: false);
        await guide.NextCommand.ExecuteAsync(null);
        var draft = guide.Editor!;
        draft.Name = "Projects";
        await ChooseAsync(draft, "src", "sales@new.example");
        Node(draft, "Projects").IsChecked = true;
        draft.MapSelectedCommand.Execute(null);
        await draft.Pending;
        yield return new("guide-again-4-map-folders", BothSizes: false);
        await guide.NextCommand.ExecuteAsync(null);
        yield return new("guide-again-5-behaviour", BothSizes: false);
        await guide.NextCommand.ExecuteAsync(null);
        await guide.RunPreflightCommand.ExecuteAsync(null);
        yield return new("guide-again-6-preflight", BothSizes: false);
        await guide.NextCommand.ExecuteAsync(null);
        yield return new("guide-again-7-review", BothSizes: false);
        await shell.LeaveGuideCommand.ExecuteAsync(null);   // nothing is saved: the second set is not created
    }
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
