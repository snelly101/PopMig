using MailBridge.App.ViewModels;
using MailBridge.Core;
using MailBridge.Engine;
using MailBridge.Ipc;
using OperationRow = MailBridge.App.ViewModels.OperationRow;
using Store = MailBridge.Storage.Store;

namespace MailBridge.App.Tests;

/// <summary>Rules of single pages: what the queue says about an operation, when the cutover wizard may move on, and where a typed password may go.</summary>
public class RuleTests
{
    private static readonly DateTimeOffset T0 = new(2026, 12, 7, 9, 0, 0, TimeSpan.Zero);

    private static OperationView Op(string state, string lane = "Live", string kind = "Upload", string? reason = null, string? errorClass = null, string? error = null,
        int attempts = 0, DateTimeOffset? next = null, long? approval = null) =>
        new(1, kind, state, lane, "set", "src", "Inbox", "mbx", null, "Inbox", 1024, attempts, T0, T0, next, reason, errorClass, error, null, approval);

    // ---- dates ----

    [Fact]
    public void Dates_follow_the_windows_regional_setting_so_a_british_computer_shows_the_day_first()
    {
        var before = System.Globalization.CultureInfo.CurrentCulture;
        try
        {
            var ninth = new DateTimeOffset(new DateTime(2026, 12, 9, 21, 42, 0, DateTimeKind.Local));
            System.Globalization.CultureInfo.CurrentCulture = new System.Globalization.CultureInfo("en-GB");
            Assert.Equal("09/12/2026 21:42", Format.Date(ninth));
            Assert.Equal("09/12/2026 21:42:00", Format.DateSeconds(ninth));
            System.Globalization.CultureInfo.CurrentCulture = new System.Globalization.CultureInfo("en-US");
            Assert.StartsWith("12/9/2026", Format.Date(ninth));
            Assert.Equal(Format.None, Format.Date(null));
        }
        finally { System.Globalization.CultureInfo.CurrentCulture = before; }
    }

    // ---- queue: the next action ----

    [Fact]
    public void A_waiting_operation_says_what_holds_it_and_otherwise_which_lane_it_runs_in()
    {
        var none = QueueHolds.None;
        Assert.Equal("Next in line: new mail is handled before history.", OperationRow.Describe(Op("Planned"), none, T0));
        Assert.Contains("moves are handled with new mail, before history", OperationRow.Describe(Op("Planned", "Move", "Move"), none, T0));
        Assert.Contains("queued by a reviewed verification", OperationRow.Describe(Op("Planned", "Verification"), none, T0));
        var history = OperationRow.Describe(Op("Planned", "Historical"), none, T0);
        Assert.Contains("after new mail and moves", history);
        Assert.Contains("working hours and power conditions set in Settings", history);

        // One reason is given, the outermost one first: the whole application, then the set, then the safety stop.
        var set = new HashSet<string> { "set" };
        Assert.Equal("Held: MailBridge is paused. Continues after Resume.", OperationRow.Describe(Op("Planned"), new QueueHolds(true, true, set), T0));
        var bySet = OperationRow.Describe(Op("Planned"), new QueueHolds(false, true, set), T0);
        Assert.Contains("its replication set is paused or disabled", bySet);
        Assert.Contains("Continues when the set is active again", bySet);
        var stopped = OperationRow.Describe(Op("Planned"), new QueueHolds(false, true, new HashSet<string> { "another" }), T0);
        Assert.Contains("Held by the safety stop", stopped);
        Assert.Contains("nothing is written to Microsoft 365 until it is switched off in Settings", stopped);
        // A disabled mailbox holds its operations whatever else is going on; the engine does not touch them.
        var mailboxes = new Dictionary<string, string> { ["mbx"] = "disabled", ["other"] = "auth-required" };
        var disabled = OperationRow.Describe(Op("Planned"), new QueueHolds(false, true, new HashSet<string>(), mailboxes), T0);
        Assert.Contains("its Microsoft 365 mailbox is disabled", disabled);
        Assert.Contains("enabled under Microsoft 365 Accounts", disabled);
        // A mailbox that needs a sign-in, is full or cannot be reached is what has to change first; another mailbox's trouble is not mentioned.
        QueueHolds Mailbox(string id, string state) => new(false, false, new HashSet<string>(), new Dictionary<string, string> { [id] = state });
        Assert.Contains("Waiting for a sign-in", OperationRow.Describe(Op("Planned"), Mailbox("mbx", "auth-required"), T0));
        Assert.Contains("mailbox is full", OperationRow.Describe(Op("Planned", "Historical"), Mailbox("mbx", "quota"), T0));
        Assert.Contains("cannot be reached at the moment", OperationRow.Describe(Op("Planned"), Mailbox("mbx", "unavailable"), T0));
        Assert.StartsWith("Next in line", OperationRow.Describe(Op("Planned"), Mailbox("other", "auth-required"), T0));
        // An attempt that already has its time keeps saying when it is retried.
        Assert.StartsWith("Retried in 1 min", OperationRow.Describe(Op("Retryable", error: "sign-in required", attempts: 1, next: T0.AddMinutes(1)), Mailbox("mbx", "auth-required"), T0));
        // A hold applies to an attempt that is waiting for its time as well.
        Assert.Contains("Held by the safety stop", OperationRow.Describe(Op("Retryable", error: "timeout", attempts: 1, next: T0.AddMinutes(1)), new QueueHolds(false, true, new HashSet<string>()), T0));
    }

    [Fact]
    public void A_retry_says_when_and_which_attempt_and_a_paused_mapping_is_named()
    {
        var none = QueueHolds.None;
        var later = OperationRow.Describe(Op("Retryable", error: "connection reset", errorClass: ErrorClass.Transient, attempts: 2, next: T0.AddMinutes(5)), none, T0);
        Assert.StartsWith("Retried in 5 min (at ", later);
        Assert.EndsWith("attempt 3.", later);
        Assert.Equal("Retried now; attempt 2.", OperationRow.Describe(Op("Retryable", error: "connection reset", attempts: 1, next: T0.AddSeconds(-5)), none, T0));
        // Deferred without a failure (the engine waits for something to settle): no attempt is counted.
        Assert.StartsWith("Tried again in 30 s", OperationRow.Describe(Op("Retryable", reason: "waiting for the folder", next: T0.AddSeconds(30)), none, T0));
        // The engine's own reason for a paused mapping (Executor: Deferred("mapping is paused")).
        var mapping = OperationRow.Describe(Op("Retryable", reason: "mapping is paused", next: T0.AddSeconds(60)), none, T0);
        Assert.StartsWith("Held: its mapping is paused. Checked again in 1 min", mapping);
    }

    [Fact]
    public void A_blocked_failed_or_cancelled_operation_says_who_has_to_do_what()
    {
        var none = QueueHolds.None;
        var everythingHeld = new QueueHolds(true, true, new HashSet<string> { "set" });

        Assert.Equal("Waiting for approval: approve or reject the batch under Approvals below.", OperationRow.Describe(Op("Blocked", kind: "Move", approval: 7), none, T0));
        foreach (var fixable in ErrorClass.Fixable)
        {
            var text = OperationRow.Describe(Op("Blocked", errorClass: fixable, error: "the folder is gone"), none, T0);
            Assert.Contains("Waiting for a fix outside MailBridge", text);
            Assert.Contains("Choose Retry when it is fixed", text);
        }
        Assert.Contains("Waiting for an engineer's decision", OperationRow.Describe(Op("Blocked", reason: "changed at the destination"), none, T0));
        // A decision is not something a pause holds back: the text stays about the decision.
        Assert.Contains("Waiting for approval", OperationRow.Describe(Op("Blocked", approval: 7), everythingHeld, T0));

        var failed = OperationRow.Describe(Op("Failed", error: "refused", attempts: 5), none, T0);
        Assert.Contains("gave up after 5 attempts", failed);
        Assert.Contains("Retry it, or acknowledge the issue under Errors and Warnings", failed);
        Assert.Contains("gave up after 1 attempt.", OperationRow.Describe(Op("Failed", error: "refused", attempts: 1), none, T0));

        // Cancelled: the reasons are the ones the agent and the engine record.
        var byEngineer = OperationRow.Describe(Op("Cancelled", reason: Store.CancelledByEngineer), none, T0);
        Assert.Contains("Stays cancelled: the message is not copied and is listed as an exception at cutover", byEngineer);
        Assert.Contains("Retry ticked", byEngineer);
        Assert.Equal(byEngineer, OperationRow.Describe(Op("Cancelled", reason: Store.KeptByEngineer), none, T0));
        Assert.Equal("Stays cancelled: the destination copy stays where it is.", OperationRow.Describe(Op("Cancelled", kind: "Move", lane: "Move", reason: Store.CancelledByEngineer), none, T0));
        Assert.Contains("the batch was rejected", OperationRow.Describe(Op("Cancelled", kind: "SoftDelete", reason: Store.RejectedByEngineer), none, T0));
        Assert.Contains("requested again later and has its own operation", OperationRow.Describe(Op("Cancelled", reason: Store.CancelledByEngineer + "; requested again later"), none, T0));
        Assert.Contains("replaced by a newer plan", OperationRow.Describe(Op("Cancelled", reason: "superseded"), none, T0));

        Assert.Contains("Nothing is retried until the outcome is known", OperationRow.Describe(Op("Uncertain"), none, T0));
        Assert.EndsWith("Waits while MailBridge is paused.", OperationRow.Describe(Op("Uncertain"), everythingHeld, T0));
        Assert.Equal("Being written now.", OperationRow.Describe(Op("InFlight"), everythingHeld, T0));
        Assert.Contains("finished and confirmed at the destination", OperationRow.Describe(Op("Verified"), everythingHeld, T0));
    }

    // ---- cutover wizard: the final delta ----

    [Fact]
    public async Task The_cutover_wizard_does_not_call_the_delta_finished_while_a_rescan_or_a_monitoring_gap_is_open()
    {
        var kit = new Kit();
        var status = new EngineStatus();
        var monitoring = new MonitoringView(null, null, false, 0, 2,
            [new PendingRescanView("src", "sales@old.example", "Inbox", null, null), new PendingRescanView("src", "sales@old.example", "Filed", T0.AddHours(-3), "connection reset")], T0);
        var g = new FakeGateway().On(Api.Status, _ => status).On(Api.StatusMonitoring, _ => monitoring);
        var wizard = new CutoverWizardViewModel(kit.Services(g));
        while (!wizard.IsDrain) { wizard.Current.State = StepState.Attention; wizard.StepIndex++; }

        // The queue is empty, but two folders that were asked for a rescan have not been listed again: not done.
        await wizard.RunStepCommand.ExecuteAsync(null);
        Assert.False(wizard.Drained);
        Assert.Equal(StepState.Running, wizard.Current.State);
        Assert.False(wizard.CanNext);
        Assert.Contains("Waiting for the final delta", wizard.Current.Result);
        Assert.Contains("2 mapped folders still have to be rescanned", wizard.DeltaText);
        Assert.Equal(2, wizard.PendingFolders.Count);
        Assert.Contains("sales@old.example / Inbox: last listed completely never", wizard.PendingFolders[0]);
        Assert.Contains("last error: connection reset", wizard.PendingFolders[1]);
        Assert.Contains("No monitoring gap is recorded", wizard.GapText);

        // The engine's own count of outstanding rescans counts as well (the two calls are not made at the same instant).
        monitoring = new MonitoringView(null, null, false, 0, 0, [], T0);
        status = new EngineStatus { PendingRescans = 1 };
        await wizard.RunStepCommand.ExecuteAsync(null);
        Assert.False(wizard.Drained);
        Assert.Contains("1 mapped folder still has to be rescanned", wizard.DeltaText);

        // No rescan waits, but monitoring was interrupted and one folder has not been listed completely since: still not done.
        status = new EngineStatus();
        monitoring = new MonitoringView(T0.AddHours(-9), T0.AddHours(-1), false, 1, 0, [], T0);
        await wizard.RunStepCommand.ExecuteAsync(null);
        Assert.False(wizard.Drained);
        Assert.True(wizard.GapUnresolved);
        Assert.Equal(StepState.Running, wizard.Current.State);
        Assert.Contains("a monitoring gap is not closed yet", wizard.DeltaText);
        Assert.StartsWith("Unresolved monitoring gap", wizard.GapText);
        Assert.Contains("1 monitored folder has not been listed completely since", wizard.GapText);
        Assert.Contains("blocks a clean cutover result", wizard.GapText);

        // The gap is closed: every folder has been listed again. Now the step is done, and the gap is still reported.
        monitoring = new MonitoringView(T0.AddHours(-9), T0.AddHours(-1), true, 0, 0, [], T0);
        await wizard.RunStepCommand.ExecuteAsync(null);
        Assert.True(wizard.Drained);
        Assert.False(wizard.GapUnresolved);
        Assert.Equal(StepState.Passed, wizard.Current.State);
        Assert.True(wizard.CanNext);
        Assert.Equal("Final delta: every requested rescan has finished.", wizard.DeltaText);
        Assert.StartsWith("Monitoring gap, closed", wizard.GapText);
        Assert.Empty(wizard.PendingFolders);

        // What stops the queue is said, and the step does not pass.
        status = new EngineStatus { Paused = true };
        await wizard.RunStepCommand.ExecuteAsync(null);
        Assert.False(wizard.Drained);
        Assert.Equal(StepState.Attention, wizard.Current.State);
        Assert.Contains("MailBridge is paused, so nothing is rescanned", wizard.Current.Result);
        status = new EngineStatus { SafetyStop = true, QueueLive = 3 };
        await wizard.RunStepCommand.ExecuteAsync(null);
        Assert.False(wizard.Drained);
        Assert.Contains("every write to Microsoft 365 is halted, so the queue cannot drain", wizard.Current.Result);
        status = new EngineStatus { Failed = 1, QueueBlocked = 2 };
        await wizard.RunStepCommand.ExecuteAsync(null);
        Assert.True(wizard.Drained);
        Assert.Equal(StepState.Attention, wizard.Current.State);
        Assert.Contains("1 failed operation and 2 blocked operations remain", wizard.Current.Result);
        // Messages without a copy and nothing queued for them yet: about to be planned, so not drained.
        status = new EngineStatus { WithoutDestinationCopy = 4 };
        await wizard.RunStepCommand.ExecuteAsync(null);
        Assert.False(wizard.Drained);

        // Nothing in this step changes anything: it only reads.
        Assert.All(g.Calls, c => Assert.Contains(c.Method, new[] { Api.Status, Api.StatusMonitoring }));
    }

    [Fact]
    public async Task The_decision_shows_an_unresolved_monitoring_gap_and_repeats_it_before_monitoring_is_stopped()
    {
        var kit = new Kit();
        var monitoring = new MonitoringView(T0.AddHours(-9), T0.AddHours(-1), false, 3, 0, [], T0);
        var g = new FakeGateway().On(Api.StatusMonitoring, _ => monitoring).On(Api.SetsList, new List<SetView> { new(new ReplicationSet { Id = "s1", Name = "Main" }, []) }).On(Api.Pause, _ => null)
            .On(Api.Cutover, new CutoverReport("NotReady", ["Monitoring was interrupted and 3 folders have not been rescanned since."], T0, T0, false, 0, new VerificationReport(1, VerifyLevel.Standard, T0, T0, [])));
        var wizard = new CutoverWizardViewModel(kit.Services(g));
        while (!wizard.IsCheck) { wizard.Current.State = StepState.Attention; wizard.StepIndex++; }
        await wizard.RunStepCommand.ExecuteAsync(null);

        // The gap is read after the check and stays with the result on the decision step.
        Assert.True(wizard.GapUnresolved);
        Assert.Contains("3 monitored folders have not been listed completely since", wizard.GapText);
        wizard.NextCommand.Execute(null);
        Assert.True(wizard.IsDecision);
        Assert.True(wizard.GapUnresolved);

        kit.Dialogs.ConfirmAnswer = false;
        await wizard.StopMonitoringCommand.ExecuteAsync(null);
        var prompt = kit.Dialogs.Confirms.Last();
        Assert.Contains("NOT READY", prompt);
        Assert.Contains("Unresolved monitoring gap", prompt);
        Assert.Contains("Changes made at the source in that period may not have been seen yet", prompt);
        Assert.Equal(0, g.Count(Api.Pause));

        // A closed gap is still shown with the decision, but no longer as a warning in the prompt.
        monitoring = monitoring with { GapResolved = true, FoldersNotRescannedSinceGap = 0 };
        wizard.BackCommand.Execute(null);
        await wizard.RunStepCommand.ExecuteAsync(null);
        Assert.False(wizard.GapUnresolved);
        Assert.StartsWith("Monitoring gap, closed", wizard.GapText);
        await wizard.StopMonitoringCommand.ExecuteAsync(null);
        Assert.DoesNotContain("monitoring gap", kit.Dialogs.Confirms.Last(), StringComparison.OrdinalIgnoreCase);
    }

    // ---- passwords ----

    [Fact]
    public async Task A_password_typed_for_one_account_is_never_sent_for_another()
    {
        await using var f = new HostFixture();
        var shell = await Scenario.ShellAsync(f);
        await shell.NavigateAsync("sources");
        var vm = shell.Sources;
        async Task<SourceView> ViewAsync(string name) => (await f.Gateway.CallAsync<List<SourceView>>(Api.SourcesList)).Single(s => s.Account.Name == name);

        // Whatever is in a password box is thrown away whenever the form opens or closes.
        var epoch = vm.PasswordEpoch;
        vm.AddImapCommand.Execute(null);
        Assert.True(vm.PasswordEpoch > epoch);
        var first = vm.Editor!;
        (first.Name, first.Address, first.Host, first.User) = ("First", "first@old.example", "imap.old.example", "first@old.example");
        epoch = vm.PasswordEpoch;
        vm.CancelEditCommand.Execute(null);
        Assert.True(vm.PasswordEpoch > epoch);

        // A second form is open. A password that was typed into the first form is refused: nothing is saved, the boxes are cleared.
        vm.AddImapCommand.Execute(null);
        var second = vm.Editor!;
        (second.Name, second.Address, second.Host, second.User) = ("Second", "second@old.example", "imap.old.example", "second@old.example");
        epoch = vm.PasswordEpoch;
        Assert.False(await vm.SaveAsync("typed for the first form", first));
        Assert.Equal(SourcesViewModel.PasswordForAnotherAccount, second.Error);
        Assert.True(vm.PasswordEpoch > epoch);
        Assert.Empty(await f.Gateway.CallAsync<List<SourceView>>(Api.SourcesList));

        // Typed into this form, it is stored (and only "a password is stored" ever comes back).
        epoch = vm.PasswordEpoch;
        Assert.True(await vm.SaveAsync("second's password", second), second.Error);
        Assert.True(vm.PasswordEpoch > epoch);
        Assert.True((await ViewAsync("Second")).HasSecret);
        var secondId = vm.Selected!.Id;

        // An account without a stored password, as it is after its password was removed with the account's secret.
        await f.Gateway.CallAsync<SourceAccount>(Api.SourcesSave, new SaveSourceArgs(new SourceAccount
        {
            Id = "third", Name = "Third", Kind = SourceKind.Imap, Address = "third@old.example",
            Settings = new Dictionary<string, string> { ["host"] = "imap.old.example", ["port"] = "993", ["security"] = "TLS", ["user"] = "third@old.example" },
        }));
        await vm.RefreshAsync();
        Assert.False((await ViewAsync("Third")).HasSecret);

        // "Replace password" in the list: the password was typed while 'Second' was selected, then 'Third' was selected. Selecting clears; a stale value is refused.
        epoch = vm.PasswordEpoch;
        vm.Selected = vm.Items.Single(i => i.Id == "third");
        Assert.True(vm.PasswordEpoch > epoch);
        Assert.True(vm.ShowPassword);
        epoch = vm.PasswordEpoch;
        Assert.False(await vm.SetPasswordAsync("typed for Second", secondId));
        Assert.Equal(SourcesViewModel.PasswordForAnotherAccount, vm.Error);
        Assert.True(vm.PasswordEpoch > epoch);
        Assert.False((await ViewAsync("Third")).HasSecret);

        // The same in the form: a password typed while editing another account does not reach this one.
        vm.EditCommand.Execute(null);
        var third = vm.Editor!;
        Assert.False(await vm.SaveAsync("typed for the second form", second));
        Assert.Equal(SourcesViewModel.PasswordForAnotherAccount, third.Error);
        Assert.False((await ViewAsync("Third")).HasSecret);
        vm.CancelEditCommand.Execute(null);

        // Typed for the selected account, it is stored.
        Assert.True(await vm.SetPasswordAsync("third's password", "third"), vm.Error);
        Assert.True((await ViewAsync("Third")).HasSecret);
        Assert.Contains("The password for 'Third' was replaced", vm.Notice);
    }
}
