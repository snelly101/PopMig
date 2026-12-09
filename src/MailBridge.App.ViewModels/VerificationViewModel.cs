using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using MailBridge.Core;
using MailBridge.Engine;
using MailBridge.Ipc;

namespace MailBridge.App.ViewModels;

public sealed record FolderEvidenceRow(FolderVerification Evidence, string Set, string Source, string Target, string Scope, string Result, bool Clean, string LastScan,
    int SourcePresent, int Migrated, int MatchedExisting, int Missing, int Pending, int Failed, int Excluded, int Unverified, int StaleLocation, int DestinationChanged,
    int ExtraOwned, int AwaitingDecision, int DeepChecked, int DeepMismatch, string Bytes)
{
    public static FolderEvidenceRow From(FolderVerification f) => new(f, f.SetName, $"{f.SourceAccount} / {f.SourcePath}", $"{f.TargetMailbox} / {f.TargetPath}", f.Scope,
        f.Clean ? "No discrepancies" : !f.ScanCurrent ? "Source scan not current" : "Discrepancies", f.Clean, Format.Date(f.LastCompleteScan),
        f.SourcePresent, f.Migrated, f.MatchedExisting, f.Missing, f.Pending, f.Failed, f.Excluded, f.Unverified, f.StaleLocation, f.DestinationChanged,
        f.ExtraOwned, f.AwaitingDecision, f.DeepChecked, f.DeepMismatch, Format.Bytes(f.Bytes));
}

/// <summary>Verification evidence, report export and the cutover wizard.</summary>
public sealed partial class VerificationViewModel(AppServices services) : PageViewModel(services)
{
    public override string Title => "Verification and Reports";
    public override bool AutoRefresh => !IsBusy && Wizard is not { IsBusy: true };

    public static IReadOnlyList<Choice<VerifyLevel>> LevelChoices { get; } =
    [
        new(VerifyLevel.Quick, "Quick", "Checks MailBridge's own ledger only. Fast, but not enough for cutover."),
        new(VerifyLevel.Standard, "Standard", "Checks every migrated item against the destination folder index."),
        new(VerifyLevel.Deep, "Deep", "Standard, plus a comparison of decoded content and attachment fingerprints. Slowest."),
    ];
    public IReadOnlyList<Choice<VerifyLevel>> Levels => LevelChoices;
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(LevelDescription))] private VerifyLevel _level = VerifyLevel.Standard;
    public string LevelDescription => LevelChoices.First(l => l.Value == Level).Description;

    private List<SetView> _sets = [];
    public ObservableCollection<Choice<string>> ScopeSets { get; } = [new("", "All replication sets")];
    public ObservableCollection<Choice<string>> ScopeMappings { get; } = [new("", "All mappings of the set")];
    [ObservableProperty] private string _scopeSetId = "";
    [ObservableProperty] private string _scopeMappingId = "";

    [ObservableProperty] [NotifyPropertyChangedFor(nameof(HasReport))] private VerificationReport? _report;
    [ObservableProperty] private string _reportSummary = "No verification has been run in this window yet.";
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(CanQueueMissing))] private int _totalMissing;
    [ObservableProperty] private FolderEvidenceRow? _selectedFolder;
    public bool HasReport => Report != null;
    public bool CanQueueMissing => TotalMissing > 0;
    public ObservableCollection<FolderEvidenceRow> Folders { get; } = [];
    public ObservableCollection<string> Discrepancies { get; } = [];

    public IReadOnlyList<Choice<string>> Formats { get; } = [new("pdf", "PDF"), new("csv", "CSV"), new("json", "JSON"), new("all", "All three")];
    public IReadOnlyList<Choice<string>> Kinds { get; } =
    [
        new("summary", "Summary"), new("verification", "Verification (runs a standard verification)"), new("exceptions", "Exceptions"),
        new("audit", "Audit trail"), new("cutover", "Cutover (runs a cutover check)"),
    ];
    [ObservableProperty] private string _exportFormat = "pdf";
    [ObservableProperty] private string _exportKind = "summary";
    [ObservableProperty] private bool _exportFull;
    [ObservableProperty] private string _exportFolder = "";
    [ObservableProperty] private string? _lastExport;
    public string RedactionNote => "Reports are redacted by default: addresses and folder names are masked so the report can be shared. Tick 'Full report' only when the recipient may see them.";

    [ObservableProperty] [NotifyPropertyChangedFor(nameof(WizardOpen))] private CutoverWizardViewModel? _wizard;
    public bool WizardOpen => Wizard != null;

    partial void OnScopeSetIdChanged(string value)
    {
        // A drop-down whose list is being refilled reports "nothing selected" as null. That means "all".
        if (value == null) { ScopeSetId = ""; return; }
        var mappings = _sets.FirstOrDefault(s => s.Set.Id == value)?.Mappings ?? [];
        ScopeMappings.Sync([new("", "All mappings of the set"), .. mappings.Select(m => new Choice<string>(m.Id, $"{m.SourcePath} → {m.TargetPath}"))]);
        ScopeMappingId = "";
        OnPropertyChanged(nameof(ScopeMappingId));   // the list was refilled: let the drop-down select again
    }

    partial void OnScopeMappingIdChanged(string value)
    {
        if (value == null) ScopeMappingId = "";
    }

    partial void OnSelectedFolderChanged(FolderEvidenceRow? value) =>
        Discrepancies.Sync(value == null ? [] : value.Evidence.Discrepancies.Count > 0 ? value.Evidence.Discrepancies : [value.Clean ? "No discrepancies in this folder." : "No individual discrepancies were listed for this folder."]);

    protected override async Task LoadCoreAsync()
    {
        _sets = await Agent.CallAsync<List<SetView>>(Api.SetsList);
        ScopeSets.Sync([new("", "All replication sets"), .. _sets.Select(s => new Choice<string>(s.Set.Id, s.Set.Name))]);
        if (ScopeSetId.Length > 0 && _sets.All(s => s.Set.Id != ScopeSetId)) ScopeSetId = "";
        OnPropertyChanged(nameof(ScopeSetId));        // the list was refilled: let the drop-down select again
        if (Wizard != null) await Wizard.TickAsync();
    }

    private void Show(VerificationReport report)
    {
        Report = report;
        Folders.Sync(report.Folders.Select(FolderEvidenceRow.From).ToList(), r => Format.Signature(r.Evidence));
        SelectedFolder = Folders.FirstOrDefault(f => !f.Clean) ?? Folders.FirstOrDefault();
        TotalMissing = report.Folders.Sum(f => f.Missing);
        var dirty = report.Folders.Count(f => !f.Clean);
        ReportSummary = $"{report.Level} verification finished {Format.Date(report.Finished)} ({Format.Span(report.Finished - report.Started)}): {report.Folders.Count} folder(s) checked, "
            + (dirty == 0 ? "no discrepancies." : $"{dirty} with discrepancies.")
            + (report.Folders.Count == 0 ? " Nothing is mapped in this scope." : "");
    }

    private VerifyArgs Args(bool queueMissing) =>
        new(Level, ScopeSetId.Length > 0 ? ScopeSetId : null, ScopeMappingId.Length > 0 ? ScopeMappingId : null, queueMissing);

    /// <summary>Runs a verification. It compares and reports; it never repairs anything by itself.</summary>
    [RelayCommand]
    public Task RunVerificationAsync() => RunAsync(async () => Show(await Agent.CallAsync<VerificationReport>(Api.Verify, Args(false))));

    /// <summary>The one explicit repair action: after review, queue the items a verification confirmed as missing.</summary>
    [RelayCommand]
    private async Task QueueMissingAsync()
    {
        if (TotalMissing == 0) return;
        if (!await Services.Dialogs.ConfirmAsync("Queue confirmed missing items",
                $"The last verification found {TotalMissing} item(s) that are in scope at the source but have no copy in Microsoft 365 and no operation in progress.\n\n" +
                "MailBridge will verify again in the same scope and queue the items that are still confirmed missing for copying. Nothing is deleted or overwritten.\n\nHave you reviewed the discrepancies?",
                "Verify again and queue")) return;
        await RunAsync(async () =>
        {
            var report = await Agent.CallAsync<VerificationReport>(Api.Verify, Args(true));
            Show(report);
            Notice = $"{report.Folders.Sum(f => f.Missing)} confirmed missing item(s) were queued for copying. Run a verification again when the queue has drained.";
        });
    }

    [RelayCommand]
    private void BrowseExportFolder()
    {
        if (Services.Files.PickFolder("Choose where to save reports") is { } folder) ExportFolder = folder;
    }

    [RelayCommand]
    private async Task ExportAsync()
    {
        if (ExportFull && !await Services.Dialogs.ConfirmAsync("Full report",
                "A full report shows mail addresses and folder names without masking. Only export it for people who are allowed to see them.\n\nExport the full report?", "Export full report")) return;
        await RunAsync(async () =>
        {
            var result = await Agent.CallAsync<PathResult>(Api.ReportExport, new ReportArgs(ExportFormat, ExportFolder.Trim(), ExportKind, !ExportFull));
            LastExport = result.Path;
            Notice = (ExportFull ? "Full (unredacted) report saved to " : "Redacted report saved to ") + result.Path;
        });
    }

    [RelayCommand]
    private void OpenReportFolder()
    {
        var folder = LastExport != null ? Format.FolderOf(LastExport)
            : ExportFolder.Trim().Length > 0 ? ExportFolder.Trim()
            : Agent.Hello is { } hello ? Path.Combine(hello.DataDirectory, "reports") : null;
        if (folder == null) { Error = "The report folder is not known until MailBridge is connected."; return; }
        Services.Shell.Open(folder);
    }

    [RelayCommand]
    private async Task StartWizardAsync()
    {
        Error = null; Notice = null;
        Wizard = new CutoverWizardViewModel(Services);
        await Wizard.TickAsync();
    }

    [RelayCommand] private void CloseWizard() => Wizard = null;
}

public enum StepState { NotRun, Running, Passed, Attention }

public sealed partial class WizardStep(int number, string title, string description) : ObservableObject
{
    public int Number { get; } = number;
    public string Title { get; } = title;
    public string Description { get; } = description;
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(StateText))] private StepState _state;
    [ObservableProperty] private string _result = "";
    [ObservableProperty] private bool _isCurrent;
    public string StateText => State switch { StepState.Running => "Running…", StepState.Passed => "Done", StepState.Attention => "Needs attention", _ => "Not run" };
    public string Caption => $"{Number}. {Title}";
}

public sealed record TestRow(string Account, string Kind, bool Ok, string Result, string Message);

/// <summary>
/// Cutover wizard. It checks and reports, and at the end offers one explicit decision: stop monitoring.
/// It never changes DNS, removes accounts or mail, or uninstalls anything.
/// </summary>
public sealed partial class CutoverWizardViewModel : PageViewModel
{
    public const string Boundaries =
        "This wizard only checks and reports. It never changes DNS or MX records, never removes accounts or mail, and never uninstalls MailBridge. Those remain your decisions, outside this tool.";

    public CutoverWizardViewModel(AppServices services) : base(services)
    {
        Steps =
        [
            new(1, "Test connections and sign-ins", "Every enabled source and Microsoft 365 mailbox is tested now."),
            new(2, "Final delta", "All mapped folders are rescanned so the last changes at the source are picked up."),
            new(3, "Wait for the queue to drain", "Everything found must be copied or moved before verifying. Failures can be retried here."),
            new(4, "Verify every mapping", "A standard or deep verification of all mappings."),
            new(5, "Cutover check", "The engine's own readiness decision, with reasons."),
            new(6, "Decision", "Review the result and decide whether to stop monitoring."),
        ];
        Steps[0].IsCurrent = true;
    }

    public override string Title => "Cutover wizard";
    public string BoundariesText => Boundaries;
    public IReadOnlyList<WizardStep> Steps { get; }
    public IReadOnlyList<Choice<VerifyLevel>> Levels { get; } = VerificationViewModel.LevelChoices.Where(l => l.Value != VerifyLevel.Quick).ToList();

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Current), nameof(IsTests), nameof(IsDelta), nameof(IsDrain), nameof(IsVerify), nameof(IsCheck), nameof(IsDecision), nameof(CanBack), nameof(CanNext))]
    private int _stepIndex;
    [ObservableProperty] private VerifyLevel _level = VerifyLevel.Standard;
    [ObservableProperty] private string _drainText = "";
    [ObservableProperty] private bool _drained;
    [ObservableProperty] private long _drainFailed;
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(HasResult), nameof(ResultHeadline), nameof(ResultKey), nameof(VerifiedText), nameof(LateArrivalsText), nameof(SourceActiveText))] private CutoverReport? _result;
    [ObservableProperty] private bool _monitoringStopped;
    public ObservableCollection<TestRow> Tests { get; } = [];
    public ObservableCollection<FolderEvidenceRow> Folders { get; } = [];
    public ObservableCollection<string> Reasons { get; } = [];

    public WizardStep Current => Steps[StepIndex];
    public bool IsTests => StepIndex == 0;
    public bool IsDelta => StepIndex == 1;
    public bool IsDrain => StepIndex == 2;
    public bool IsVerify => StepIndex == 3;
    public bool IsCheck => StepIndex == 4;
    public bool IsDecision => StepIndex == 5;
    public bool CanBack => StepIndex > 0;
    /// <summary>A step must have been run before moving on; the cutover check at the end is the authority either way.</summary>
    public bool CanNext => StepIndex < Steps.Count - 1 && Current.State is StepState.Passed or StepState.Attention;

    public bool HasResult => Result != null;
    public string ResultKey => Result?.Readiness ?? "NotReady";
    public string ResultHeadline => Result == null ? "The cutover check has not been run." : Format.Readiness(Result.Readiness);
    public string VerifiedText => Result == null ? "" : $"Verified {Format.Date(Result.VerifiedAt)}; source checkpoint taken {Format.Date(Result.CheckpointAt)}.";
    public string LateArrivalsText => Result == null ? "" : Result.LateArrivals == 0
        ? "No late arrivals: nothing reached the source after the checkpoint."
        : $"{Result.LateArrivals} late arrival(s): message(s) reached the source after the checkpoint and are not covered by this verification.";
    public string SourceActiveText => Result == null ? "" : Result.SourceStillActive
        ? "The source is still active: mail is still arriving or changing there. Keep monitoring until mail flow has been switched to Microsoft 365."
        : "The source showed no activity since the checkpoint.";

    protected override Task LoadCoreAsync() => TickAsync();

    private void Set(StepState state, string result)
    {
        Current.State = state;
        Current.Result = result;
        OnPropertyChanged(nameof(CanNext));
    }

    [RelayCommand]
    private void Next()
    {
        if (!CanNext) return;
        Steps[StepIndex].IsCurrent = false;
        StepIndex++;
        Steps[StepIndex].IsCurrent = true;
        Error = null; Notice = null;
        if (IsDrain) _ = TickAsync();
    }

    [RelayCommand]
    private void Back()
    {
        if (!CanBack) return;
        Steps[StepIndex].IsCurrent = false;
        StepIndex--;
        Steps[StepIndex].IsCurrent = true;
        Error = null; Notice = null;
    }

    /// <summary>Keeps the drain step current; called by the page's refresh timer.</summary>
    public async Task TickAsync()
    {
        if (!IsDrain || IsBusy) return;
        await RunAsync(RefreshDrainAsync, background: true);
    }

    private async Task RefreshDrainAsync()
    {
        var s = await Agent.CallAsync<EngineStatus>(Api.Status);
        var queued = s.QueueLive + s.QueueHistorical + s.QueueMoves + s.QueueRetry + s.QueueUncertain;
        DrainFailed = s.Failed;
        Drained = queued == 0 && s.AwaitingCorrelation == 0;
        DrainText = $"{Format.Count(queued)} queued or in progress, {Format.Count(s.AwaitingCorrelation)} being correlated, {Format.Count(s.QueueBlocked)} blocked, {Format.Count(s.Failed)} failed."
            + (s.Paused ? " MailBridge is paused, so the queue cannot drain; resume it on the Dashboard." : "")
            + (s.EtaMinutes is { } eta ? $" About {Format.Eta(eta)} left at the current speed." : "");
        if (Drained)
            Set(s.Failed + s.QueueBlocked > 0 ? StepState.Attention : StepState.Passed,
                s.Failed + s.QueueBlocked > 0 ? $"The queue is empty, but {s.Failed} failed and {s.QueueBlocked} blocked operation(s) remain. Retry them, or deal with them under Errors and Warnings / Migration Queue." : "The queue is empty.");
        else Set(StepState.Running, "Waiting for the queue to drain…");
    }

    [RelayCommand]
    private Task RetryFailuresAsync() => RunAsync(async () =>
    {
        var n = await Agent.CallAsync<CountResult>(Api.QueueRetry);
        await RefreshDrainAsync();
        Notice = $"{n.Count} failed or retrying operation(s) queued for another attempt.";
    });

    /// <summary>Runs the action of the current step.</summary>
    [RelayCommand]
    public Task RunStepAsync() => StepIndex switch
    {
        0 => RunAsync(TestsAsync),
        1 => RunAsync(DeltaAsync),
        2 => RunAsync(RefreshDrainAsync),
        3 => RunAsync(VerifyAsync),
        4 => RunAsync(CheckAsync),
        _ => Task.CompletedTask,
    };

    private async Task TestsAsync()
    {
        Set(StepState.Running, "Testing…");
        Tests.Clear();
        var failed = 0;
        try
        {
            foreach (var s in (await Agent.CallAsync<List<SourceView>>(Api.SourcesList)).Where(s => s.Account.Enabled))
            {
                var r = await Agent.CallAsync<ConnectionTestResult>(Api.SourcesTest, new IdArgs(s.Account.Id));
                Tests.Add(new TestRow(s.Account.Name, Format.Kind(s.Account.Kind), r.Ok, r.Ok ? "Connected" : "Failed", r.Message + (r.Warnings.Count > 0 ? " " + string.Join(" ", r.Warnings) : "")));
                if (!r.Ok) failed++;
            }
            foreach (var m in (await Agent.CallAsync<List<MailboxView>>(Api.MailboxesList)).Where(m => m.Mailbox.Enabled))
            {
                var r = await Agent.CallAsync<ConnectionTestResult>(Api.MailboxesTest, new IdArgs(m.Mailbox.Id));
                Tests.Add(new TestRow(m.Mailbox.Name, "Microsoft 365", r.Ok, r.Ok ? "Connected" : "Failed", r.Message + (r.Warnings.Count > 0 ? " " + string.Join(" ", r.Warnings) : "")));
                if (!r.Ok) failed++;
            }
        }
        catch { Set(StepState.Attention, "The tests could not be completed."); throw; }
        Set(failed == 0 && Tests.Count > 0 ? StepState.Passed : StepState.Attention,
            Tests.Count == 0 ? "No enabled accounts to test." : failed == 0 ? $"All {Tests.Count} account(s) connected." : $"{failed} of {Tests.Count} account(s) failed. Fix them before cutover.");
    }

    private async Task DeltaAsync()
    {
        var n = await Agent.CallAsync<CountResult>(Api.Delta, new ScopeArgs());
        Set(n.Count > 0 ? StepState.Passed : StepState.Attention, n.Count > 0 ? $"{n.Count} mapped folder(s) are being rescanned." : "No mapped folders were found to rescan.");
    }

    private async Task VerifyAsync()
    {
        Set(StepState.Running, "Verifying…");
        VerificationReport report;
        try { report = await Agent.CallAsync<VerificationReport>(Api.Verify, new VerifyArgs(Level)); }
        catch { Set(StepState.Attention, "The verification could not be completed."); throw; }
        Folders.Sync(report.Folders.Select(FolderEvidenceRow.From).ToList(), r => Format.Signature(r.Evidence));
        var dirty = report.Folders.Count(f => !f.Clean);
        Set(dirty == 0 && report.Folders.Count > 0 ? StepState.Passed : StepState.Attention,
            report.Folders.Count == 0 ? "Nothing is mapped, so nothing was verified."
            : dirty == 0 ? $"{report.Level} verification of {report.Folders.Count} folder(s): no discrepancies."
            : $"{report.Level} verification: {dirty} of {report.Folders.Count} folder(s) have discrepancies. Details are on the Verification page.");
    }

    private async Task CheckAsync()
    {
        Set(StepState.Running, "Checking…");
        try { Result = await Agent.CallAsync<CutoverReport>(Api.Cutover, new CutoverArgs(Level)); }
        catch { Set(StepState.Attention, "The cutover check could not be completed."); throw; }
        Reasons.Sync(Result.Reasons.ToList());
        Set(Result.Readiness == "NotReady" ? StepState.Attention : StepState.Passed, Format.Readiness(Result.Readiness));
    }

    /// <summary>The engineer's explicit decision. Pauses every replication set; nothing else is changed.</summary>
    [RelayCommand]
    private async Task StopMonitoringAsync()
    {
        if (Result == null) { Error = "Run the cutover check first."; return; }
        var warning = Result.Readiness == "NotReady"
            ? "The cutover check says NOT READY. If you stop monitoring now, mail that has not been migrated stays only at the source.\n\n"
            : Result.SourceStillActive ? "The source is still active. Mail that arrives there after you stop monitoring is not migrated.\n\n" : "";
        if (!await Services.Dialogs.ConfirmAsync("Stop monitoring",
                warning + "Stop monitoring pauses every replication set. Nothing is removed, the configuration is kept and monitoring can be resumed at any time.\n\nStop monitoring now?", "Stop monitoring")) return;
        await RunAsync(async () =>
        {
            var sets = await Agent.CallAsync<List<SetView>>(Api.SetsList);
            foreach (var s in sets) await Agent.CallAsync(Api.Pause, new ScopeArgs(s.Set.Id));
            MonitoringStopped = true;
            Set(StepState.Passed, $"Monitoring stopped: {sets.Count} replication set(s) paused.");
            Notice = $"Monitoring stopped: {sets.Count} replication set(s) paused. Resume them under Folder Mappings if needed. DNS, accounts and the installation were not touched.";
        });
    }
}
