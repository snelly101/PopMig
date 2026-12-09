using MailBridge.App.ViewModels;
using MailBridge.Core;
using MailBridge.Engine;
using MailBridge.Ipc;
using MailBridge.Testing;

namespace MailBridge.App.Tests;

/// <summary>The view models driven against the real agent host, engine and control channel (synthetic mail accounts behind them).</summary>
public class HostDrivenTests
{
    private static FolderNode Node(SetEditorViewModel e, string path) => e.SourceTree.SelectMany(r => r.Descendants().Prepend(r)).First(n => n.Path == path);

    [Fact]
    public async Task First_launch_guide_configures_and_starts_the_opening_scenario()
    {
        await using var f = new HostFixture();
        foreach (var p in new[] { "Inbox", "Sent Items", "Customers", "Customers/ABC Ltd", "Customers/Old leads", "Deleted Items" }) f.Source.Folder(p);
        f.Accounts.Folder("Inbox");
        var shell = new ShellViewModel(f.Services);
        await shell.InitialiseAsync();
        Assert.True(shell.IsConnected);
        Assert.True(shell.GuideOpen);                                   // no replication set yet
        Assert.Equal("No active mappings", shell.Summary.Headline);
        var guide = shell.Guide!;

        // 1. customer details
        guide.Customer = "Example Ltd"; guide.Engineer = "R. Jones"; guide.Reference = "MIG-1042";
        await guide.NextCommand.ExecuteAsync(null);
        Assert.True(guide.IsSources);
        Assert.Equal("Example Ltd", (await f.Gateway.CallAsync<JobDetails>(Api.JobGet)).Customer);

        // 2. sources (the synthetic kind stands in for Outlook/IMAP; the same list and view model are used)
        Assert.False(guide.CanNext);
        await f.AddSourceAsync();
        await f.AddSourceAsync("accounts", "accounts@old.example", "accounts@old.example");
        await guide.Sources.RefreshAsync();
        Assert.Equal(2, guide.Sources.Items.Count);
        guide.Sources.Selected = guide.Sources.Items[0];
        await guide.Sources.TestCommand.ExecuteAsync(null);
        Assert.Contains("connection succeeded", guide.Sources.TestResult);
        await guide.NextCommand.ExecuteAsync(null);

        // 3. Microsoft 365: the mailbox address is typed; the sign-in is a different person => shared mailbox
        Assert.True(guide.IsMailboxes);
        foreach (var (name, address) in new[] { ("Sales", "sales@new.example"), ("Finance", "finance@new.example") })
        {
            guide.Mailboxes.AddCommand.Execute(null);
            guide.Mailboxes.Editor!.Name = name;
            guide.Mailboxes.Editor.MailboxAddress = address;
            await guide.Mailboxes.SaveCommand.ExecuteAsync(null);
            Assert.Null(guide.Mailboxes.Error);
        }
        Assert.Equal(2, f.Kit.SignIn.SignIns);
        var sales = guide.Mailboxes.Items.Single(m => m.Address == "sales@new.example");
        Assert.True(sales.IsShared);
        Assert.Equal("engineer@new.example", sales.SignedIn);
        Assert.Equal("home-1", sales.View.Mailbox.Setting("homeAccountId"));
        guide.Mailboxes.Selected = sales;
        await guide.Mailboxes.TestCommand.ExecuteAsync(null);
        Assert.Contains("connection succeeded", guide.Mailboxes.TestResult);
        await guide.NextCommand.ExecuteAsync(null);

        // 4. map folders: Inbox, Sent Items, Customers (+children, one excluded) -> sales@new.example
        Assert.True(guide.IsMap);
        var editor = guide.Editor!;
        await editor.Pending;
        Assert.Equal("Example Ltd", editor.Name);
        editor.SelectedSource = editor.SourceAccounts.Single(s => s.Id == "src");
        editor.SelectedMailbox = editor.Mailboxes.Single(m => m.Address == "sales@new.example");
        await editor.Pending;
        Assert.False(guide.CanNext);
        Node(editor, "Inbox").IsChecked = true;
        Node(editor, "Sent Items").IsChecked = true;
        Node(editor, "Customers").IsChecked = true;
        Assert.True(Node(editor, "Customers/ABC Ltd").IsChecked);       // include subfolders ticks the children
        Node(editor, "Customers/Old leads").IsChecked = false;          // an exclusion
        editor.MapSelectedCommand.Execute(null);
        // accounts@old.example Inbox -> finance@new.example, by drag and drop onto the destination tree
        editor.SelectedSource = editor.SourceAccounts.Single(s => s.Id == "accounts");
        editor.SelectedMailbox = editor.Mailboxes.Single(m => m.Address == "finance@new.example");
        await editor.Pending;
        editor.DropOnDestination(Node(editor, "Inbox"), editor.DestTree.Single(n => n.Path == "INBOX"));
        await editor.Pending;
        Assert.Equal(4, editor.Drafts.Count);
        Assert.Equal("INBOX", editor.Drafts.Single(d => d.SourcePath == "Inbox" && d.SourceAccountId == "src").TargetPath);
        Assert.Equal("Sent Items", editor.Drafts.Single(d => d.SourcePath == "Sent Items").TargetPath);
        Assert.Single(editor.Drafts.Single(d => d.SourcePath == "Customers").ExcludedFolderIds);
        await guide.NextCommand.ExecuteAsync(null);

        // 5. behaviour: Mirror Moves is the default
        Assert.True(guide.IsBehaviour);
        Assert.Equal(ReplicationPolicy.MirrorMoves, editor.Policy);
        await guide.NextCommand.ExecuteAsync(null);

        // 6. preflight: tests, validation, preview of effective paths, estimated volume — all before anything is saved
        Assert.True(guide.IsPreflight);
        Assert.False(guide.CanNext);
        await guide.RunPreflightCommand.ExecuteAsync(null);
        Assert.Equal(4, guide.Tests.Count);
        Assert.All(guide.Tests, t => Assert.True(t.Ok));
        Assert.Contains(editor.Preview, p => p.SourcePath == "Customers/ABC Ltd" && p.TargetPath == "Customers/ABC Ltd" && p.TargetMailbox == "sales@new.example");
        Assert.DoesNotContain(editor.Preview, p => p.SourcePath == "Customers/Old leads");
        Assert.Contains(editor.Preview, p => p.SourceAccount == "accounts@old.example" && p.TargetMailbox == "finance@new.example" && p.TargetPath == "INBOX");
        Assert.False(editor.HasErrors);
        Assert.Contains("items in 5 folders", editor.EstimatedVolume);
        Assert.Empty(await f.Gateway.CallAsync<List<SetView>>(Api.SetsList));
        Assert.True(guide.CanNext, guide.NextBlocker);
        await guide.NextCommand.ExecuteAsync(null);

        // 7. start
        await guide.StartCommand.ExecuteAsync(null);
        Assert.False(shell.GuideOpen);
        Assert.Same(shell.Dashboard, shell.CurrentPage);
        var sets = await f.Gateway.CallAsync<List<SetView>>(Api.SetsList);
        Assert.Equal(4, Assert.Single(sets).Mappings.Count);

        // The scenario itself: copied to Inbox, then moved to Customers/ABC Ltd -> follows server-side; a copy stays in both.
        var item = f.Source.Deliver("Inbox", Mime.Build("Order 77"), notify: true);
        var kept = f.Source.Deliver("Inbox", Mime.Build("Kept in both"), notify: true);
        f.Accounts.Deliver("Inbox", Mime.Build("Invoice 12", to: "accounts@old.example"), notify: true);
        await HostFixture.WaitAsync(() => f.Mailbox.Count("INBOX") == 2 && f.Finance.Count("INBOX") == 1, "the first copies");
        f.Source.Move("Inbox", item, "Customers/ABC Ltd");
        f.Source.Copy(kept, "Customers/ABC Ltd");
        await shell.DeltaNowCommand.ExecuteAsync(null);
        await HostFixture.WaitAsync(() => f.Mailbox.Count("Customers/ABC Ltd") == 2 && f.Mailbox.Count("INBOX") == 1, "the move and the copy");
        Assert.Equal(1, f.Mailbox.MoveCalls);                           // moved server-side, not uploaded again
        Assert.Equal(3, f.Mailbox.AppendCalls);                         // two originals + the intentional copy
        Assert.Equal(1, f.Finance.Count("INBOX"));

        await HostFixture.WaitAsync(async () => { await shell.PollStatusAsync(); return shell.Status!.UpToDate; }, "up to date");
        Assert.Equal(StatusSummary.UpToDateText, shell.Summary.Headline);
        Assert.Equal(StatusCategory.Healthy, shell.Dashboard.Summary.Category);
        Assert.Equal(4, shell.Dashboard.Mappings.Count);
        Assert.Contains(shell.Dashboard.Tiles, t => t.Label == "Moves followed" && t.Value == "1");
        Assert.Contains(shell.Dashboard.Sources, s => s.Name == "sales@old.example" && s.State == "Connected");
    }

    [Fact]
    public async Task Verification_page_survives_its_drop_downs_reporting_nothing_selected()
    {
        await using var f = new HostFixture();
        var (shell, _) = await ConfiguredAsync(f);
        await shell.NavigateAsync("verification");
        // What a WPF drop-down writes into the view model while its list is being refilled.
        shell.Verification.ScopeSetId = null!;
        shell.Verification.ScopeMappingId = null!;
        Assert.Equal("", shell.Verification.ScopeSetId);
        Assert.Equal("", shell.Verification.ScopeMappingId);
        await shell.NavigateAsync("dashboard");
        await shell.NavigateAsync("verification");               // reloads the lists
        Assert.Null(shell.Verification.Error);
        await shell.Verification.RunVerificationAsync();
        Assert.Null(shell.Verification.Error);
        Assert.True(shell.Verification.HasReport);
    }

    private static async Task<(ShellViewModel Shell, SynItem Item)> ConfiguredAsync(HostFixture f)
    {
        f.Source.Folder("Inbox"); f.Source.Folder("Filed");
        await f.AddSourceAsync();
        await f.Gateway.CallAsync<TargetMailbox>(Api.MailboxesSave, new TargetMailbox { Id = "dst", Name = "Sales", MailboxAddress = "sales@new.example", SignedInIdentity = "sales@new.example", TenantId = "t" });
        var shell = new ShellViewModel(f.Services);
        await shell.InitialiseAsync();
        await shell.Guide!.SkipCommand.ExecuteAsync(null);
        await shell.NavigateAsync("mappings");
        await shell.Mappings.NewSetCommand.ExecuteAsync(null);
        var editor = shell.Mappings.Editor!;
        await editor.Pending;
        editor.Name = "Main";
        editor.Defaults.IncludeChildren = false;
        foreach (var n in editor.SourceTree) n.IsChecked = true;
        editor.MapSameNameCommand.Execute(null);
        editor.Drafts.Single(d => d.SourcePath == "Inbox").TargetPath = "INBOX";
        await editor.ValidateAsync();
        Assert.True(editor.CanSave, editor.SaveBlocker);
        await shell.Mappings.SaveEditorCommand.ExecuteAsync(null);
        Assert.Null(shell.Mappings.Editor);
        Assert.Equal(2, shell.Mappings.Mappings.Count);
        var item = f.Source.Deliver("Inbox", Mime.Build("Hello"), notify: true);
        await HostFixture.WaitAsync(() => f.Mailbox.Count("INBOX") == 1, "the first copy");
        return (shell, item);
    }

    [Fact]
    public async Task Pages_work_against_the_running_agent()
    {
        await using var f = new HostFixture();
        var (shell, _) = await ConfiguredAsync(f);

        // Pause / resume, globally and per set and mapping.
        await shell.PauseAllCommand.ExecuteAsync(null);
        Assert.True(shell.IsPaused);
        Assert.Equal(StatusCategory.Paused, shell.Summary.Category);
        Assert.NotEqual(StatusSummary.UpToDateText, shell.Summary.Headline);
        await shell.ResumeAllCommand.ExecuteAsync(null);
        Assert.False(shell.IsPaused);
        await shell.Mappings.RefreshAsync();
        await shell.Mappings.PauseSetCommand.ExecuteAsync(null);
        Assert.Equal("Paused", shell.Mappings.Selected!.State);
        await shell.Mappings.ResumeSetCommand.ExecuteAsync(null);
        shell.Mappings.SelectedMapping = shell.Mappings.Mappings[0];
        await shell.Mappings.PauseMappingCommand.ExecuteAsync(null);
        Assert.Contains(shell.Mappings.Mappings, m => m.Paused);
        await shell.Mappings.ResumeMappingCommand.ExecuteAsync(null);
        Assert.DoesNotContain(shell.Mappings.Mappings, m => m.Paused);

        // Queue: completed work is listed; subjects are not shown unless opted in.
        await shell.NavigateAsync("queue");
        shell.Queue.Tab = shell.Queue.Tabs.Single(t => t.Key == "done");
        await shell.Queue.RefreshAsync();
        var done = Assert.Single(shell.Queue.Items);
        Assert.Equal("Copy", done.Kind);
        Assert.Equal("INBOX", done.ToPath);
        Assert.Equal("", done.Subject);
        Assert.False(shell.Queue.ShowSubjects);
        foreach (var tab in shell.Queue.Tabs.Where(t => t.Key != "done"))
        {
            shell.Queue.Tab = tab;
            await shell.Queue.RefreshAsync();
            Assert.Null(shell.Queue.Error);
            Assert.Empty(shell.Queue.Items);
        }

        // Activity, without subjects.
        await shell.NavigateAsync("activity");
        Assert.Contains(shell.Activity.Items, a => a.Action == "upload" && a.Outcome == "done" && a.Subject == "");
        shell.Activity.Action = "scan";
        await shell.Activity.RefreshAsync();
        Assert.All(shell.Activity.Items, a => Assert.Equal("scan", a.Action));

        // Verification: evidence per folder, then a redacted report in the report folder.
        await shell.NavigateAsync("verification");
        shell.Verification.Level = VerifyLevel.Deep;
        await shell.Verification.RunVerificationCommand.ExecuteAsync(null);
        Assert.Null(shell.Verification.Error);
        Assert.Equal(2, shell.Verification.Folders.Count);
        Assert.All(shell.Verification.Folders, r => Assert.True(r.Clean, r.Result));
        Assert.Equal(1, shell.Verification.Folders.Single(r => r.Source.EndsWith("/ Inbox")).Migrated);
        Assert.False(shell.Verification.CanQueueMissing);
        shell.Verification.ExportFormat = "json";
        await shell.Verification.ExportCommand.ExecuteAsync(null);
        Assert.True(File.Exists(shell.Verification.LastExport), shell.Verification.Error);
        Assert.DoesNotContain("sales@old.example", File.ReadAllText(shell.Verification.LastExport!));   // redacted by default
        shell.Verification.OpenReportFolderCommand.Execute(null);
        Assert.Equal(f.Paths.Reports, f.Kit.Shell.Opened.Last());

        // Settings round-trip and exports.
        await shell.NavigateAsync("settings");
        Assert.Equal(f.Paths.UserData, shell.Settings.DataDirectory);
        shell.Settings.IncrementalPollSeconds = 120;
        shell.Settings.Theme = "Dark";
        shell.Settings.Customer = "Example Ltd";
        await shell.Settings.SaveCommand.ExecuteAsync(null);
        Assert.Null(shell.Settings.Error);
        var stored = await f.Gateway.CallAsync<EngineSettings>(Api.SettingsGet);
        Assert.Equal(120, stored.IncrementalPollSeconds);
        Assert.Equal("Dark", stored.Theme);
        Assert.Equal("Dark", f.Kit.Theme.Applied.Last());
        f.Kit.Files.Save = Path.Combine(f.Dir, "config.json");
        await shell.Settings.ExportConfigurationCommand.ExecuteAsync(null);
        Assert.Contains("Example Ltd", File.ReadAllText(f.Kit.Files.Save));
        f.Kit.Files.Save = Path.Combine(f.Dir, "diag.zip");
        await shell.Settings.ExportDiagnosticsCommand.ExecuteAsync(null);
        Assert.True(new FileInfo(f.Kit.Files.Save).Length > 0);

        // Removing an account that is mapped is refused by the agent, and its message is shown.
        await shell.NavigateAsync("sources");
        shell.Sources.Selected = shell.Sources.Items.Single();
        Assert.Equal(2, shell.Sources.Selected.MappingCount);
        await shell.Sources.RemoveCommand.ExecuteAsync(null);
        Assert.Contains("used by 2 folder mapping(s)", shell.Sources.Error);
        Assert.Single(shell.Sources.Items);

        // Errors and warnings load (none here) and the CSV has its header.
        await shell.NavigateAsync("issues");
        Assert.Null(shell.Issues.Error);
        Assert.StartsWith("Code,Severity,Status", shell.Issues.BuildCsv());
    }

    [Fact]
    public async Task Cutover_wizard_runs_every_step_and_only_pauses_on_the_engineers_decision()
    {
        await using var f = new HostFixture();
        var (shell, _) = await ConfiguredAsync(f);
        await shell.NavigateAsync("verification");
        await shell.Verification.StartWizardCommand.ExecuteAsync(null);
        var w = shell.Verification.Wizard!;
        Assert.Contains("never changes DNS", w.BoundariesText);

        Assert.False(w.CanNext);                                        // a step must be run first
        await w.RunStepCommand.ExecuteAsync(null);                      // 1 connections
        Assert.Equal(2, w.Tests.Count);
        Assert.Equal(StepState.Passed, w.Current.State);
        w.NextCommand.Execute(null);
        await w.RunStepCommand.ExecuteAsync(null);                      // 2 final delta
        Assert.Contains("2 mapped folder(s)", w.Current.Result);
        w.NextCommand.Execute(null);
        Assert.True(w.IsDrain);
        await HostFixture.WaitAsync(async () => { await w.RunStepCommand.ExecuteAsync(null); return w.Drained && w.Current.State == StepState.Passed; }, "the queue to drain");
        w.NextCommand.Execute(null);
        await HostFixture.WaitAsync(async () =>                          // 4 verify (scans must be current after the delta)
        {
            await w.RunStepCommand.ExecuteAsync(null);
            return w.Current.State == StepState.Passed;
        }, "a clean verification");
        w.NextCommand.Execute(null);
        await HostFixture.WaitAsync(async () =>                          // 5 cutover check
        {
            await w.RunStepCommand.ExecuteAsync(null);
            return w.Result?.Readiness == "Ready";
        }, "ready for cutover");
        Assert.Equal("Ready for cutover", w.ResultHeadline);
        Assert.Contains("Verified", w.VerifiedText);
        Assert.Contains("late arrival", w.LateArrivalsText, StringComparison.OrdinalIgnoreCase);
        w.NextCommand.Execute(null);
        Assert.True(w.IsDecision);

        // Nothing is paused until the engineer decides; declining changes nothing.
        f.Kit.Dialogs.ConfirmAnswer = false;
        await w.StopMonitoringCommand.ExecuteAsync(null);
        Assert.False(w.MonitoringStopped);
        Assert.All(await f.Gateway.CallAsync<List<SetView>>(Api.SetsList), s => Assert.False(s.Set.Paused));
        f.Kit.Dialogs.ConfirmAnswer = true;
        await w.StopMonitoringCommand.ExecuteAsync(null);
        Assert.True(w.MonitoringStopped);
        Assert.All(await f.Gateway.CallAsync<List<SetView>>(Api.SetsList), s => Assert.True(s.Set.Paused));
        // Accounts, mappings and migrated mail are untouched.
        Assert.Single(await f.Gateway.CallAsync<List<SourceView>>(Api.SourcesList));
        Assert.Equal(1, f.Mailbox.Count("INBOX"));
    }

    [Fact]
    public async Task Exit_asks_first_and_then_shuts_the_agent_down()
    {
        await using var f = new HostFixture();
        var shell = new ShellViewModel(f.Services);
        await shell.InitialiseAsync();
        f.Kit.Dialogs.ConfirmAnswer = false;
        Assert.False(await shell.ConfirmExitAsync());
        Assert.False(f.Host!.Service.ShutdownRequested.Task.IsCompleted);
        Assert.Contains("Monitoring and migration stop", f.Kit.Dialogs.Confirms.Single());
        f.Kit.Dialogs.ConfirmAnswer = true;
        Assert.True(await shell.ConfirmExitAsync());
        await f.Host.Service.ShutdownRequested.Task.WaitAsync(TimeSpan.FromSeconds(10));
    }

    [Fact]
    public async Task Gateway_starts_the_agent_when_it_is_not_running_and_reports_honestly_when_it_cannot()
    {
        HostFixture? fixture = null;
        var launcher = new StartingLauncher(() => fixture!);
        await using (fixture = new HostFixture(start: false, launcher))
        {
            var shell = new ShellViewModel(fixture.Services);
            await shell.InitialiseAsync();
            Assert.Equal(1, launcher.Starts);
            Assert.True(shell.IsConnected);
            Assert.NotNull(shell.Status);
        }

        await using var none = new HostFixture(start: false);
        var down = new ShellViewModel(none.Services);
        await down.InitialiseAsync();
        Assert.True(down.IsUnavailable);
        Assert.Contains("not running", down.ConnectionError);
        Assert.Null(down.Status);                                       // no invented data
        Assert.False(down.Dashboard.HasStatus);
        Assert.Empty(down.Dashboard.Tiles);
        Assert.Equal(StatusCategory.Disconnected, down.Summary.Category);
        Assert.False(down.GuideOpen);

        // When the agent appears later, the next tick reconnects.
        none.StartHost();
        none.Kit.Clock.Advance(60);
        await down.TickAsync(windowVisible: true);
        Assert.True(down.IsConnected);
        Assert.True(down.Dashboard.HasStatus);
    }

    private sealed class StartingLauncher(Func<HostFixture> f) : IAgentLauncher
    {
        public int Starts { get; private set; }
        public string? TryStart() { Starts++; f().StartHost(); return null; }
    }

    [Fact]
    public async Task Launcher_failure_is_shown_as_the_error_state()
    {
        var gateway = new AgentGateway(ct => AgentClient.ConnectAsync(100, "mailbridge-none-" + Guid.NewGuid().ToString("N"), ct),
            new ProcessAgentLauncher(Path.Combine(Path.GetTempPath(), "missing-" + Guid.NewGuid().ToString("N"), "MailBridge.Agent.exe")), [10]);
        Assert.False(await gateway.EnsureConnectedAsync());
        Assert.Equal(AgentConnection.Unavailable, gateway.Connection);
        Assert.Contains("MailBridge.Agent.exe was not found", gateway.ConnectionError);
        await Assert.ThrowsAsync<AgentNotRunningException>(() => gateway.CallAsync<EngineStatus>(Api.Status));
        await gateway.DisposeAsync();
    }
}
