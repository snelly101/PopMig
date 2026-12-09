using System.Reflection;
using System.Text.Json;
using MailBridge.App.ViewModels;
using MailBridge.Core;
using MailBridge.Engine;
using MailBridge.Ipc;
using MailBridge.Storage;

namespace MailBridge.App.Tests;

/// <summary>View-model rules checked against a scripted gateway (every call still round-trips through the wire format).</summary>
public class ViewModelTests
{
    private static readonly DateTimeOffset T0 = new(2026, 12, 7, 8, 0, 0, TimeSpan.Zero);

    private static OperationView Op(long id, string state = "Planned", string lane = "Live", string kind = "Upload") =>
        new(id, kind, state, lane, "set", "src", "Inbox", "mbx", null, "Inbox", 1024, 0, T0, T0, null, null, null, null, "Secret subject", null);

    private static IssueRow Issue(long id, string code, IssueSeverity severity = IssueSeverity.Error, long? op = null, bool ack = false, string message = "Could not copy") =>
        new(id, T0, T0, severity, code, "sales@old.example / Inbox", message, "Fix it", null, op, 1, ack, ack ? "agreed with customer" : null, false);

    private static FakeGateway Basics(FakeGateway g, EngineSettings? settings = null) => g
        .On(Api.SettingsGet, settings ?? new EngineSettings())
        .On(Api.SourcesList, new List<SourceView>())
        .On(Api.MailboxesList, new List<MailboxView>())
        .On(Api.ApprovalsList, new List<ApprovalView>())
        .On(Api.ConflictsList, new List<ConflictRow>());

    // ---- status headline ----

    [Fact]
    public void Up_to_date_is_shown_only_when_the_engine_says_so()
    {
        var healthy = StatusSummary.From(new EngineStatus { State = "monitoring", StateText = "Up to date — Monitoring", UpToDate = true }, AgentConnection.Connected, null);
        Assert.Equal(StatusSummary.UpToDateText, healthy.Headline);
        Assert.Equal(StatusCategory.Healthy, healthy.Category);

        var notYet = StatusSummary.From(new EngineStatus { State = "monitoring", StateText = "Up to date — Monitoring", UpToDate = false }, AgentConnection.Connected, null);
        Assert.NotEqual(StatusSummary.UpToDateText, notYet.Headline);
        Assert.NotEqual(StatusCategory.Healthy, notYet.Category);

        var down = StatusSummary.From(new EngineStatus { State = "monitoring", UpToDate = true }, AgentConnection.Unavailable, "not running");
        Assert.Equal(StatusCategory.Disconnected, down.Category);
        Assert.Equal("MailBridge is not running", down.Headline);

        var stopped = StatusSummary.From(new EngineStatus { State = "monitoring", UpToDate = true, SafetyStop = true }, AgentConnection.Connected, null);
        Assert.Equal(StatusCategory.SafetyStop, stopped.Category);
        Assert.DoesNotContain("Up to date", stopped.Headline);
    }

    [Fact]
    public void A_monitoring_gap_is_explained()
    {
        var s = StatusSummary.From(new EngineStatus { State = "reconciling", MonitoringGapFrom = T0, MonitoringGapTo = T0.AddHours(9) }, AgentConnection.Connected, null);
        Assert.NotNull(s.GapText);
        Assert.Contains("asleep, switched off or signed out", s.GapText);
        Assert.Contains("signed in to Windows", StatusSummary.UnavailableExplanation);
    }

    // ---- CSV ----

    [Theory]
    [InlineData("=HYPERLINK(\"http://x\")", "\"'=HYPERLINK(\"\"http://x\"\")\"")]
    [InlineData("+1", "'+1")]
    [InlineData("-1", "'-1")]
    [InlineData("@SUM(A1)", "'@SUM(A1)")]
    [InlineData("plain", "plain")]
    [InlineData("a,b", "\"a,b\"")]
    public void Csv_cells_cannot_become_formulas(string input, string expected) => Assert.Equal(expected, Csv.Cell(input));

    [Fact]
    public async Task Issue_export_neutralises_formulas_and_keeps_accepted_exceptions_marked()
    {
        var kit = new Kit();
        var g = Basics(new FakeGateway()).On(Api.IssuesList, new List<IssueRow> { Issue(1, "upload-failed", message: "=cmd|' /C calc'!A0"), Issue(2, "too-large", IssueSeverity.Warning, ack: true) });
        var vm = new IssuesViewModel(kit.Services(g));
        await vm.RefreshAsync();
        var csv = vm.BuildCsv();
        Assert.Contains("'=cmd|", csv);
        Assert.DoesNotContain(",=cmd", csv);
        Assert.Contains(IssueItem.AcceptedText, csv);
    }

    // ---- issues ----

    [Fact]
    public async Task Issues_are_grouped_by_cause_and_acknowledging_needs_a_reason()
    {
        var kit = new Kit();
        var rows = new List<IssueRow> { Issue(1, "upload-failed", op: 11), Issue(2, "upload-failed", op: 12), Issue(3, "too-large", IssueSeverity.Warning) };
        var g = Basics(new FakeGateway()).On(Api.IssuesList, _ => rows).On(Api.IssuesAcknowledge, _ => null).On(Api.QueueRetry, new CountResult(2));
        var vm = new IssuesViewModel(kit.Services(g));
        await vm.RefreshAsync();

        Assert.Equal(2, vm.Groups.Count);
        Assert.Equal("upload-failed", vm.Groups[0].Code);
        Assert.Equal(2, vm.Groups[0].Open);
        vm.SelectedGroup = vm.Groups[0];
        Assert.Equal(2, vm.Items.Count);

        // No tick: nothing happens and the engineer is told why.
        await vm.AcknowledgeCommand.ExecuteAsync(null);
        Assert.Equal(0, g.Count(Api.IssuesAcknowledge));
        Assert.NotNull(vm.Error);

        // Reason dialog cancelled: nothing is acknowledged.
        vm.Items[0].IsSelected = true;
        kit.Dialogs.Reason = null;
        await vm.AcknowledgeCommand.ExecuteAsync(null);
        Assert.Equal(0, g.Count(Api.IssuesAcknowledge));
        Assert.Contains("NOT migrated", kit.Dialogs.ReasonPrompts.Single());

        kit.Dialogs.Reason = "Customer accepts the loss";
        rows[0] = rows[0] with { Acknowledged = true, AckReason = "Customer accepts the loss" };
        await vm.AcknowledgeCommand.ExecuteAsync(null);
        var sent = g.ArgsOf<AcknowledgeArgs>(Api.IssuesAcknowledge).Single();
        Assert.Equal(1, sent.Id);
        Assert.Equal("Customer accepts the loss", sent.Reason);
        var accepted = vm.Items.Single(i => i.Id == 1);
        Assert.Equal("Accepted exception — not migrated", accepted.Status);
        Assert.False(accepted.IsOpen);
        Assert.Contains("not migrated", vm.Summary);

        // Retry goes by operation id.
        vm.Items.Single(i => i.Id == 2).IsSelected = true;
        await vm.RetrySelectedCommand.ExecuteAsync(null);
        Assert.Contains(12, g.ArgsOf<IdsArgs>(Api.QueueRetry).Last().Ids!);
    }

    [Fact]
    public async Task Conflicts_are_resolved_as_copy_or_kept_with_a_reason_and_approvals_are_not_decided_here()
    {
        var kit = new Kit();
        var conflicts = new List<ConflictRow>
        {
            new(5, ConflictKind.AmbiguousMove, "set", null, null, null, ConflictStatus.Open, T0, null, "Two candidates", null, null, null),
            new(6, ConflictKind.SoftDeleteApproval, "set", null, null, null, ConflictStatus.Open, T0, null, "40 deletions", null, null, null),
        };
        var g = Basics(new FakeGateway()).On(Api.IssuesList, new List<IssueRow>()).On(Api.ConflictsList, conflicts).On(Api.ConflictsResolve, _ => null);
        var vm = new IssuesViewModel(kit.Services(g));
        await vm.RefreshAsync();
        Assert.False(vm.Conflicts.Single(c => c.Row.Id == 6).CanResolve);

        vm.SelectedConflict = vm.Conflicts.Single(c => c.Row.Id == 6);
        await vm.ResolveAsCopyCommand.ExecuteAsync(null);
        Assert.Equal(0, g.Count(Api.ConflictsResolve));

        vm.SelectedConflict = vm.Conflicts.Single(c => c.Row.Id == 5);
        kit.Dialogs.Reason = "Independent copy";
        await vm.ResolveAsCopyCommand.ExecuteAsync(null);
        await vm.KeepBothCommand.ExecuteAsync(null);
        var sent = g.ArgsOf<ResolveArgs>(Api.ConflictsResolve).ToList();
        Assert.Equal(["copy", "dismiss"], sent.Select(s => s.Resolution));
        Assert.All(sent, s => Assert.Equal("Independent copy", s.Reason));
    }

    // ---- queue ----

    [Fact]
    public async Task Queue_tabs_filter_at_the_agent_and_subjects_follow_the_setting()
    {
        var kit = new Kit();
        var g = Basics(new FakeGateway()).On(Api.QueueList, new QueuePage([Op(1), Op(2)], 450));
        var vm = new QueueViewModel(kit.Services(g));
        await vm.RefreshAsync();
        Assert.False(vm.ShowSubjects);
        Assert.Equal("1–2 of 450", vm.PageText);

        vm.Tab = vm.Tabs.Single(t => t.Key == "live");
        await vm.RefreshAsync();
        var live = g.ArgsOf<QueueArgs>(Api.QueueList).Last();
        Assert.Equal("Planned", live.State);
        Assert.Equal("Live", live.Lane);
        Assert.Equal(QueueViewModel.PageSize, live.Limit);

        vm.Tab = vm.Tabs.Single(t => t.Key == "historical");
        await vm.RefreshAsync();
        Assert.Equal("Historical", g.ArgsOf<QueueArgs>(Api.QueueList).Last().Lane);

        await vm.NextPageCommand.ExecuteAsync(null);
        Assert.Equal(200, g.ArgsOf<QueueArgs>(Api.QueueList).Last().Offset);
        Assert.Contains(vm.Tabs, t => t.Key == "uncertain" && t.Help.Contains("cannot be cancelled"));
    }

    [Fact]
    public async Task Cancelling_reports_what_could_not_be_cancelled_and_approvals_need_a_reason()
    {
        var kit = new Kit();
        var approvals = new List<ApprovalView> { new(9, "soft-delete", "set", "Main", T0, "pending", "40 messages deleted at the source", 40, null, null) };
        var g = Basics(new FakeGateway()).On(Api.QueueList, new QueuePage([Op(1), Op(2, "Uncertain")], 2))
            .On(Api.ApprovalsList, approvals).On(Api.QueueCancel, new CountResult(1)).On(Api.ApprovalsDecide, new CountResult(40));
        var vm = new QueueViewModel(kit.Services(g));
        await vm.RefreshAsync();

        await vm.CancelSelectedCommand.ExecuteAsync(null);
        Assert.Equal(0, g.Count(Api.QueueCancel));
        Assert.Equal("Tick the operations to cancel.", vm.Error);

        vm.SelectAllCommand.Execute(null);
        await vm.CancelSelectedCommand.ExecuteAsync(null);
        Assert.Equal([1L, 2L], g.ArgsOf<IdsArgs>(Api.QueueCancel).Single().Ids);
        Assert.Contains("1 of 2", vm.Notice);
        Assert.Contains("left alone", vm.Notice);

        vm.SelectedApproval = vm.Approvals.Single();
        Assert.Equal("Soft-delete batch", vm.SelectedApproval.Kind);
        kit.Dialogs.Reason = null;
        await vm.ApproveCommand.ExecuteAsync(null);
        Assert.Equal(0, g.Count(Api.ApprovalsDecide));

        kit.Dialogs.Reason = "Confirmed with the mailbox owner";
        await vm.RejectCommand.ExecuteAsync(null);
        var decided = g.ArgsOf<DecideArgs>(Api.ApprovalsDecide).Single();
        Assert.False(decided.Approve);
        Assert.Equal("Confirmed with the mailbox owner", decided.Reason);
    }

    // ---- activity ----

    [Fact]
    public async Task Activity_hides_subjects_unless_subject_logging_is_on()
    {
        var rows = new List<ActivityRow> { new(1, T0, "sales@old.example", "Inbox", "upload", "done", 120, 2048, "Quarterly figures", null) };
        var kit = new Kit();
        var off = new ActivityViewModel(kit.Services(Basics(new FakeGateway()).On(Api.ActivityList, rows)));
        await off.RefreshAsync();
        Assert.False(off.ShowSubjects);
        Assert.Equal("", off.Items.Single().Subject);

        var gOn = Basics(new FakeGateway(), new EngineSettings { LogSubjects = true }).On(Api.ActivityList, rows);
        var on = new ActivityViewModel(kit.Services(gOn));
        await on.RefreshAsync();
        Assert.True(on.ShowSubjects);
        Assert.Equal("Quarterly figures", on.Items.Single().Subject);

        on.Action = "move";
        await on.RefreshAsync();
        var args = gOn.ArgsOf<ActivityArgs>(Api.ActivityList).Last();
        Assert.Equal("move", args.Action);
        Assert.Null(args.Account);
        Assert.NotNull(args.Since);
    }

    // ---- sources and mailboxes ----

    [Fact]
    public void Network_sources_offer_only_encrypted_connections()
    {
        var kit = new Kit();
        var vm = new SourcesViewModel(kit.Services(new FakeGateway()));
        vm.AddImapCommand.Execute(null);
        var editor = vm.Editor!;
        Assert.Equal(["TLS", "STARTTLS"], editor.SecurityOptions);
        Assert.Equal("993", editor.Port);
        editor.Security = "STARTTLS";
        Assert.Equal("143", editor.Port);
        editor.Name = "Sales"; editor.Host = "imap.old.example"; editor.User = "sales";
        Assert.Equal("Enter the password.", editor.Validate(passwordGiven: false));
        Assert.Null(editor.Validate(passwordGiven: true));
        Assert.Equal("starttls", editor.ToAccount().Settings["security"]);

        vm.AddPop3Command.Execute(null);
        Assert.Equal("995", vm.Editor!.Port);
        Assert.Contains("moves cannot be followed", vm.Editor.Pop3Limitations);
    }

    [Fact]
    public void No_view_model_holds_a_password_secret_or_token()
    {
        var offenders = typeof(ShellViewModel).Assembly.GetTypes()
            .SelectMany(t => t.GetProperties(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.DeclaredOnly)
                .Where(p => p.CanWrite && p.PropertyType == typeof(string))
                // "PasswordState" and the like are labels ("Stored", "Not set"), not the secret itself.
                .Where(p => !p.Name.EndsWith("State", StringComparison.Ordinal) && !p.Name.EndsWith("Hint", StringComparison.Ordinal))
                .Where(p => p.Name.Contains("Password", StringComparison.OrdinalIgnoreCase) || p.Name.Contains("Secret", StringComparison.OrdinalIgnoreCase) || p.Name.Contains("Token", StringComparison.OrdinalIgnoreCase))
                .Select(p => $"{t.Name}.{p.Name}"))
            .ToList();
        Assert.Empty(offenders);
    }

    [Fact]
    public async Task A_shared_mailbox_keeps_the_typed_address_and_a_wrong_tenant_saves_nothing()
    {
        var kit = new Kit();
        var saved = new List<TargetMailbox>();
        var g = new FakeGateway().On(Api.MailboxesList, _ => saved.Select(m => new MailboxView(m, "unknown", null, null, null, 0)).ToList())
            .On(Api.MailboxesSave, a => { var m = a!.Value.Deserialize<TargetMailbox>(IpcProtocol.Json)! with { Id = "m1" }; saved.Add(m); return m; })
            .On(Api.MailboxesSignedIn, _ => null);
        var vm = new MailboxesViewModel(kit.Services(g));
        await vm.RefreshAsync();

        // Wrong tenant: rejected before anything reaches the agent.
        vm.AddCommand.Execute(null);
        vm.Editor!.Name = "Sales"; vm.Editor.MailboxAddress = "sales@new.example"; vm.Editor.TenantId = "22222222-2222-2222-2222-222222222222";
        await vm.SaveCommand.ExecuteAsync(null);
        Assert.Equal(0, g.Count(Api.MailboxesSave));
        Assert.Contains("Nothing was saved", vm.Editor!.Error);

        // Right tenant, signed in as a delegate: the typed mailbox address is what is saved.
        vm.Editor.TenantId = "";
        await vm.SaveCommand.ExecuteAsync(null);
        var m = saved.Single();
        Assert.Equal("sales@new.example", m.MailboxAddress);
        Assert.Equal("engineer@new.example", m.SignedInIdentity);
        Assert.Equal("11111111-1111-1111-1111-111111111111", m.TenantId);
        Assert.Equal("home-1", m.Settings["homeAccountId"]);
        Assert.Equal("m1", g.ArgsOf<IdArgs>(Api.MailboxesSignedIn).Single().Id);
        Assert.Contains("shared mailbox", vm.Notice);
        Assert.Null(vm.Editor);
    }

    [Fact]
    public async Task Sign_in_without_a_client_id_is_refused_with_guidance()
    {
        var kit = new Kit();
        kit.SignIn.ClientIdConfigured = false;
        var g = new FakeGateway().On(Api.MailboxesList, new List<MailboxView>());
        var vm = new MailboxesViewModel(kit.Services(g));
        await vm.RefreshAsync();
        Assert.Contains("No Entra application (client) id", vm.ClientIdStatus);
        vm.AddCommand.Execute(null);
        vm.Editor!.Name = "Sales"; vm.Editor.MailboxAddress = "sales@new.example";
        await vm.SaveCommand.ExecuteAsync(null);
        Assert.Equal(0, kit.SignIn.SignIns);
        Assert.Equal(0, g.Count(Api.MailboxesSave));
        Assert.Contains("docs/entra-setup.md", vm.Editor!.Error);
    }

    // ---- verification and reports ----

    [Fact]
    public async Task Reports_are_redacted_unless_a_full_report_is_confirmed()
    {
        var kit = new Kit();
        var g = new FakeGateway().On(Api.SetsList, new List<SetView>()).On(Api.ReportExport, new PathResult("/reports/summary.pdf"));
        var vm = new VerificationViewModel(kit.Services(g));
        await vm.RefreshAsync();

        await vm.ExportCommand.ExecuteAsync(null);
        Assert.True(g.ArgsOf<ReportArgs>(Api.ReportExport).Single().Redact);
        Assert.StartsWith("Redacted report", vm.Notice);

        vm.ExportFull = true;
        kit.Dialogs.ConfirmAnswer = false;
        await vm.ExportCommand.ExecuteAsync(null);
        Assert.Equal(1, g.Count(Api.ReportExport));

        kit.Dialogs.ConfirmAnswer = true;
        vm.ExportFormat = "csv"; vm.ExportKind = "exceptions";
        await vm.ExportCommand.ExecuteAsync(null);
        var full = g.ArgsOf<ReportArgs>(Api.ReportExport).Last();
        Assert.False(full.Redact);
        Assert.Equal("csv", full.Format);
        Assert.Equal("exceptions", full.Kind);

        vm.OpenReportFolderCommand.Execute(null);
        Assert.Equal("/reports", kit.Shell.Opened.Single().Replace('\\', '/'));   // the path separator is the platform's
    }

    [Fact]
    public async Task Verification_reports_and_only_queues_missing_items_after_confirmation()
    {
        var kit = new Kit();
        var folder = new FolderVerification { SetName = "Main", SourceAccount = "sales@old.example", SourcePath = "Inbox", TargetMailbox = "sales@new.example", TargetPath = "Inbox", Missing = 3, Discrepancies = ["Missing: <a@b>"] };
        var report = new VerificationReport(1, VerifyLevel.Standard, T0, T0.AddMinutes(1), [folder]);
        var g = new FakeGateway().On(Api.SetsList, new List<SetView>()).On(Api.Verify, report);
        var vm = new VerificationViewModel(kit.Services(g));
        await vm.RunVerificationCommand.ExecuteAsync(null);
        Assert.False(g.ArgsOf<VerifyArgs>(Api.Verify).Single().QueueMissing);
        Assert.True(vm.CanQueueMissing);
        Assert.Equal("Missing: <a@b>", vm.Discrepancies.Single());

        kit.Dialogs.ConfirmAnswer = false;
        await vm.QueueMissingCommand.ExecuteAsync(null);
        Assert.Equal(1, g.Count(Api.Verify));

        kit.Dialogs.ConfirmAnswer = true;
        await vm.QueueMissingCommand.ExecuteAsync(null);
        Assert.True(g.ArgsOf<VerifyArgs>(Api.Verify).Last().QueueMissing);
        Assert.Contains("Nothing is deleted or overwritten", kit.Dialogs.Confirms.Last());
    }

    [Fact]
    public async Task The_cutover_wizard_only_pauses_sets_when_the_engineer_decides_to_stop()
    {
        var kit = new Kit();
        var sets = new List<SetView> { new(new ReplicationSet { Id = "s1", Name = "Main" }, []), new(new ReplicationSet { Id = "s2", Name = "Finance" }, []) };
        var g = new FakeGateway().On(Api.SetsList, sets).On(Api.Pause, _ => null)
            .On(Api.Cutover, new CutoverReport("NotReady", ["3 items failed"], T0, T0, true, 2, new VerificationReport(1, VerifyLevel.Standard, T0, T0, [])));
        var wizard = new CutoverWizardViewModel(kit.Services(g));
        Assert.Contains("never changes DNS", wizard.BoundariesText);
        Assert.Contains("never removes accounts", wizard.BoundariesText);
        Assert.Contains("never uninstalls", wizard.BoundariesText);
        Assert.False(wizard.CanNext);

        await wizard.StopMonitoringCommand.ExecuteAsync(null);
        Assert.Equal(0, g.Count(Api.Pause));
        Assert.Equal("Run the cutover check first.", wizard.Error);

        while (!wizard.IsCheck) { wizard.Current.State = StepState.Attention; wizard.StepIndex++; }
        await wizard.RunStepCommand.ExecuteAsync(null);
        Assert.Equal("NotReady", wizard.ResultKey);
        Assert.Equal(StepState.Attention, wizard.Current.State);
        Assert.Contains("2 late arrival(s)", wizard.LateArrivalsText);
        Assert.Contains("still active", wizard.SourceActiveText);

        kit.Dialogs.ConfirmAnswer = false;
        await wizard.StopMonitoringCommand.ExecuteAsync(null);
        Assert.Equal(0, g.Count(Api.Pause));
        Assert.Contains("NOT READY", kit.Dialogs.Confirms.Last());

        kit.Dialogs.ConfirmAnswer = true;
        await wizard.StopMonitoringCommand.ExecuteAsync(null);
        Assert.Equal(["s1", "s2"], g.ArgsOf<ScopeArgs>(Api.Pause).Select(a => a.SetId));
        Assert.True(wizard.MonitoringStopped);
        // Pause is the only thing the decision calls.
        Assert.All(g.Calls, c => Assert.Contains(c.Method, new[] { Api.SetsList, Api.Pause, Api.Cutover }));
    }

    // ---- settings ----

    [Fact]
    public async Task Settings_validate_confirm_subject_logging_and_offer_no_way_to_remove_state()
    {
        var kit = new Kit();
        var stored = new EngineSettings();
        var g = new FakeGateway().On(Api.SettingsGet, _ => stored).On(Api.JobGet, new JobDetails())
            .On(Api.SettingsSet, a => { stored = a!.Value.Deserialize<EngineSettings>(IpcProtocol.Json)!; return null; })
            .On(Api.SafetyStop, _ => null).On(Api.MailboxesList, new List<MailboxView>());
        var vm = new SettingsViewModel(kit.Services(g));
        await vm.RefreshAsync();
        Assert.False(vm.IsDirty);
        Assert.False(vm.LogSubjects);

        vm.IncrementalPollSeconds = 5;
        await vm.SaveCommand.ExecuteAsync(null);
        Assert.Equal(0, g.Count(Api.SettingsSet));
        Assert.Contains("between 15 and 3,600", vm.Error);
        vm.IncrementalPollSeconds = 30;
        vm.BackfillHours = "evening";
        Assert.Contains("HH:mm-HH:mm", vm.Validate());
        vm.BackfillHours = "18:00-07:00";

        // Subject logging needs an explicit confirmation carrying the privacy warning.
        vm.LogSubjects = true;
        kit.Dialogs.ConfirmAnswer = false;
        await vm.SaveCommand.ExecuteAsync(null);
        Assert.Equal(0, g.Count(Api.SettingsSet));
        Assert.False(vm.LogSubjects);
        Assert.Contains("personal or confidential", kit.Dialogs.Confirms.Last());

        vm.LogSubjects = true;
        vm.Notifications = true;
        vm.SafetyStop = true;
        vm.Theme = "Dark";
        kit.Dialogs.ConfirmAnswer = true;
        EngineSettings? raised = null;
        vm.Saved += s => raised = s;
        await vm.SaveCommand.ExecuteAsync(null);
        Assert.True(stored.LogSubjects);
        Assert.Equal(30, stored.IncrementalPollSeconds);
        Assert.Equal("18:00-07:00", stored.BackfillHours);
        Assert.True(g.ArgsOf<SafetyArgs>(Api.SafetyStop).Single().On);
        Assert.Equal("Dark", kit.Theme.Applied.Last());
        Assert.NotNull(raised);
        Assert.False(vm.IsDirty);

        // There is guidance instead of any action that removes local state.
        Assert.Contains("no button to remove its local state", vm.RemoveStateGuidanceText);
        var commands = typeof(SettingsViewModel).GetProperties().Where(p => p.Name.EndsWith("Command", StringComparison.Ordinal)).Select(p => p.Name).ToList();
        Assert.DoesNotContain(commands, c => c.Contains("Remove") || c.Contains("Delete") || c.Contains("Reset") || c.Contains("Clear") || c.Contains("Wipe"));
    }

    [Fact]
    public async Task The_client_id_override_is_kept_per_user_and_written_to_each_mailbox()
    {
        var kit = new Kit();
        var mailbox = new TargetMailbox { Id = "m1", Name = "Sales", MailboxAddress = "sales@new.example" };
        var saved = new List<TargetMailbox>();
        var g = new FakeGateway().On(Api.SettingsGet, new EngineSettings()).On(Api.JobGet, new JobDetails()).On(Api.SettingsSet, _ => null)
            .On(Api.MailboxesList, new List<MailboxView> { new(mailbox, "connected", null, null, null, 0) })
            .On(Api.MailboxesSave, a => { var m = a!.Value.Deserialize<TargetMailbox>(IpcProtocol.Json)!; saved.Add(m); return m; });
        var vm = new SettingsViewModel(kit.Services(g));
        await vm.RefreshAsync();
        vm.ClientId = "not-a-guid";
        Assert.Contains("must be a GUID", vm.Validate());
        vm.ClientId = "33333333-3333-3333-3333-333333333333";
        await vm.SaveCommand.ExecuteAsync(null);
        Assert.Equal("33333333-3333-3333-3333-333333333333", kit.UiState.Load().ClientId);
        Assert.Equal("33333333-3333-3333-3333-333333333333", saved.Single().Settings["clientId"]);
    }

    // ---- shell ----

    private static (ShellViewModel Shell, FakeGateway Gateway, Kit Kit, Func<EngineStatus, EngineStatus> Set) Shell(EngineSettings settings)
    {
        var kit = new Kit();
        var status = new EngineStatus { State = "backfilling", StateText = "Importing existing mail" };
        var g = Basics(new FakeGateway(), settings).On(Api.Status, _ => status)
            .On(Api.SetsList, new List<SetView> { new(new ReplicationSet { Id = "s1", Name = "Main" }, []) })
            .On(Api.QueueList, new QueuePage([], 0));
        return (new ShellViewModel(kit.Services(g)), g, kit, s => status = s);
    }

    [Fact]
    public async Task Status_is_polled_every_second_when_visible_and_every_ten_when_hidden()
    {
        var (shell, g, kit, _) = Shell(new EngineSettings());
        await shell.InitialiseAsync();
        Assert.True(shell.IsConnected);
        Assert.False(shell.GuideOpen);
        var start = g.Count(Api.Status);

        for (var i = 0; i < 10; i++) { kit.Clock.Advance(1); await shell.TickAsync(windowVisible: true); }
        Assert.Equal(start + 10, g.Count(Api.Status));

        start = g.Count(Api.Status);
        for (var i = 0; i < 30; i++) { kit.Clock.Advance(1); await shell.TickAsync(windowVisible: false); }
        Assert.Equal(start + 3, g.Count(Api.Status));

        // The open page refreshes every five seconds, only while the window is visible.
        await shell.NavigateAsync("queue");
        var loads = g.Count(Api.QueueList);
        for (var i = 0; i < 10; i++) { kit.Clock.Advance(1); await shell.TickAsync(windowVisible: false); }
        Assert.Equal(loads, g.Count(Api.QueueList));
        for (var i = 0; i < 10; i++) { kit.Clock.Advance(1); await shell.TickAsync(windowVisible: true); }
        Assert.Equal(loads + 2, g.Count(Api.QueueList));
    }

    [Fact]
    public async Task Notifications_are_sent_only_when_switched_on_and_only_on_a_change()
    {
        var failing = new EngineStatus { State = "backfilling", Failed = 2, AuthRequired = true, Targets = [new("m1", "Sales", "ExchangeOnline", "sales@new.example", true, "quota", null, null, 0, 0)] };

        var (quiet, _, quietKit, setQuiet) = Shell(new EngineSettings { Notifications = false });
        await quiet.InitialiseAsync();
        setQuiet(failing);
        quietKit.Clock.Advance(1); await quiet.TickAsync(true);
        Assert.Empty(quietKit.Notifier.Sent);
        Assert.Equal("1", quiet.Pages.Single(p => p.Key == "mailboxes").Badge);
        Assert.Equal("2", quiet.Pages.Single(p => p.Key == "queue").Badge);

        var (shell, _, kit, set) = Shell(new EngineSettings { Notifications = true });
        await shell.InitialiseAsync();
        set(failing);
        kit.Clock.Advance(1); await shell.TickAsync(true);
        Assert.Equal(["Sign-in required", "Mailbox full", "Items failed"], kit.Notifier.Sent.Select(n => n.Title));
        kit.Clock.Advance(1); await shell.TickAsync(true);
        Assert.Equal(3, kit.Notifier.Sent.Count);

        set(new EngineStatus { State = "backfilling", Failed = 2 });
        kit.Clock.Advance(1); await shell.TickAsync(true);
        set(new EngineStatus { State = "monitoring", UpToDate = true, StateText = "Up to date — Monitoring", Failed = 2 });
        kit.Clock.Advance(1); await shell.TickAsync(true);
        Assert.Equal("Up to date", kit.Notifier.Sent.Last().Title);
        Assert.Equal(StatusSummary.UpToDateText, shell.Summary.Headline);
        Assert.True(shell.TrayTooltip.Length <= 63);
    }

    [Fact]
    public async Task Closing_tells_the_engineer_once_and_exit_must_be_confirmed()
    {
        var (shell, g, kit, _) = Shell(new EngineSettings());
        g.On(Api.Shutdown, _ => null);
        await shell.InitialiseAsync();
        Assert.True(shell.ShouldShowCloseNotice());
        Assert.Equal(ShellViewModel.CloseNotice, shell.CloseNoticeText);
        Assert.False(shell.ShouldShowCloseNotice());

        kit.Dialogs.ConfirmAnswer = false;
        Assert.False(await shell.ConfirmExitAsync());
        Assert.Equal(0, g.Count(Api.Shutdown));
        Assert.Contains("Monitoring and migration stop", kit.Dialogs.Confirms.Last());

        kit.Dialogs.ConfirmAnswer = true;
        Assert.True(await shell.ConfirmExitAsync());
        Assert.Equal(1, g.Count(Api.Shutdown));
    }

    [Fact]
    public async Task An_unreachable_agent_is_shown_as_such_and_never_as_data()
    {
        var kit = new Kit();
        var g = new FakeGateway { Reachable = false };
        var shell = new ShellViewModel(kit.Services(g));
        await shell.InitialiseAsync();
        Assert.True(shell.IsUnavailable);
        Assert.Equal("MailBridge is not running", shell.Summary.Headline);
        Assert.False(shell.Dashboard.HasStatus);
        Assert.Null(shell.Status);
        Assert.NotNull(shell.ConnectionError);
        Assert.Empty(g.Calls);
    }
}
