using System.Collections.ObjectModel;
using System.ComponentModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using MailBridge.Core;
using MailBridge.Ipc;

namespace MailBridge.App.ViewModels;

/// <summary>
/// First-launch guide, shown while no replication set exists. It walks through the same view models the
/// pages use, so nothing is configured differently here than there.
/// </summary>
public sealed partial class GuideViewModel : PageViewModel
{
    private readonly MappingsViewModel _mappings;
    private readonly Func<bool, Task> _finished;

    public GuideViewModel(AppServices services, SourcesViewModel sources, MailboxesViewModel mailboxes, MappingsViewModel mappings, Func<bool, Task> finished) : base(services)
    {
        Sources = sources; Mailboxes = mailboxes; _mappings = mappings; _finished = finished;
        Steps =
        [
            new(1, "Customer", "Customer details, printed on reports."),
            new(2, "Sources", "The source accounts: where the mail is now."),
            new(3, "Microsoft 365", "Sign in and name the mailbox."),
            new(4, "Map folders", "Which folder goes where."),
            new(5, "Behaviour", "Policy and history."),
            new(6, "Preflight", "Tests, validation, volume and preview."),
            new(7, "Start", "Save and begin."),
        ];
        Steps[0].IsCurrent = true;
        Sources.PropertyChanged += Watch;
        Mailboxes.PropertyChanged += Watch;
        Sources.Items.CollectionChanged += (_, _) => RaiseNext();
        Mailboxes.Items.CollectionChanged += (_, _) => RaiseNext();
    }

    public override string Title => "Set up MailBridge";
    public override bool AutoRefresh => false;
    public IReadOnlyList<WizardStep> Steps { get; }
    public SourcesViewModel Sources { get; }
    public MailboxesViewModel Mailboxes { get; }
    [ObservableProperty] private SetEditorViewModel? _editor;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Current), nameof(IsCustomer), nameof(IsSources), nameof(IsMailboxes), nameof(IsMap), nameof(IsBehaviour), nameof(IsPreflight), nameof(IsStart), nameof(CanBack), nameof(CanNext), nameof(NextBlocker), nameof(ShowNext))]
    private int _stepIndex;
    [ObservableProperty] private string _customer = "";
    [ObservableProperty] private string _engineer = "";
    [ObservableProperty] private string _reference = "";
    [ObservableProperty] private string _notes = "";
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(CanNext), nameof(NextBlocker))] private bool _preflightRun;
    [ObservableProperty] private string _preflightSummary = "Preflight has not been run yet.";
    public ObservableCollection<TestRow> Tests { get; } = [];

    public WizardStep Current => Steps[StepIndex];
    public bool IsCustomer => StepIndex == 0;
    public bool IsSources => StepIndex == 1;
    public bool IsMailboxes => StepIndex == 2;
    public bool IsMap => StepIndex == 3;
    public bool IsBehaviour => StepIndex == 4;
    public bool IsPreflight => StepIndex == 5;
    public bool IsStart => StepIndex == 6;
    public bool CanBack => StepIndex > 0;
    public bool ShowNext => StepIndex < Steps.Count - 1;
    public bool CanNext => ShowNext && NextBlocker == null;
    public string PreflightHelp =>
        "Tests every account now, validates the mappings and shows what is known about volume, unsupported items and write access. Nothing is copied yet, and no mail is read for the estimate.";
    public string Welcome =>
        "MailBridge copies mail one way, from the accounts you add here into Microsoft 365. The source is only ever read, and nothing is deleted automatically anywhere. " + StatusSummary.UnavailableExplanation;

    public string? NextBlocker => StepIndex switch
    {
        1 when Sources.Items.Count == 0 => "Add at least one source account to continue.",
        1 when Sources.IsEditing => "Save or cancel the account form first.",
        2 when Mailboxes.Items.Count == 0 => "Add at least one Microsoft 365 mailbox to continue.",
        2 when Mailboxes.IsEditing => "Save or cancel the mailbox form first.",
        3 when Editor is not { HasDrafts: true } => "Map at least one folder to continue.",
        4 when string.IsNullOrWhiteSpace(Editor?.Name) => "Give the replication set a name.",
        5 when !PreflightRun => "Run the preflight to continue.",
        5 when Editor?.SaveBlocker is { } blocker => blocker,
        _ => null,
    };

    private void RaiseNext() { OnPropertyChanged(nameof(NextBlocker)); OnPropertyChanged(nameof(CanNext)); }

    protected override async Task LoadCoreAsync()
    {
        var job = await Agent.CallAsync<JobDetails>(Api.JobGet);
        if (Customer.Length == 0 && Engineer.Length == 0 && Reference.Length == 0 && Notes.Length == 0)
        {
            Customer = job.Customer; Engineer = job.Engineer; Reference = job.Reference; Notes = job.Notes;
        }
    }

    private void Watch(object? sender, PropertyChangedEventArgs e) => RaiseNext();

    [RelayCommand]
    private async Task NextAsync()
    {
        RaiseNext();
        if (!CanNext) { Error = NextBlocker; return; }
        var ok = await RunAsync(async () =>
        {
            switch (StepIndex)
            {
                case 0:
                    await Agent.CallAsync(Api.JobSet, new JobDetails { Customer = Customer.Trim(), Engineer = Engineer.Trim(), Reference = Reference.Trim(), Notes = Notes.Trim() });
                    await Sources.RefreshAsync();
                    break;
                case 1:
                    await Mailboxes.RefreshAsync();
                    break;
                case 2:
                    if (Editor == null)
                    {
                        Editor = await _mappings.CreateEditorAsync();
                        Editor.Name = Customer.Trim().Length > 0 ? Customer.Trim() : "Main";
                        Editor.PropertyChanged += Watch;
                        Editor.Drafts.CollectionChanged += (_, _) => RaiseNext();
                    }
                    else await Editor.RefreshAsync();
                    break;
                case 3:
                    await Editor!.ValidateAsync();
                    break;
                case 4:
                    Editor!.ApplyHistoryToAll();
                    PreflightRun = false;
                    break;
            }
        });
        if (!ok) return;
        Go(StepIndex + 1);
    }

    [RelayCommand]
    private void Back() { if (CanBack) Go(StepIndex - 1); }

    private void Go(int index)
    {
        Steps[StepIndex].IsCurrent = false;
        Steps[StepIndex].State = index > StepIndex ? StepState.Passed : Steps[StepIndex].State;
        StepIndex = index;
        Steps[StepIndex].IsCurrent = true;
        Error = null; Notice = null;
    }

    /// <summary>
    /// Preflight: live connection tests, validation of the mappings, the preview of destination folders, and what
    /// the agent knows about volume, unsupported items and write access (<c>sets.preflight</c>). Nothing is copied.
    /// </summary>
    [RelayCommand]
    private Task RunPreflightAsync() => RunAsync(async () =>
    {
        Tests.Clear();
        var failed = 0;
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
        await Editor!.ValidateAsync();
        PreflightRun = true;
        PreflightSummary = (failed == 0 ? $"All {Format.Plural(Tests.Count, "account")} connected. "
                               : $"{failed} of {Format.Plural(Tests.Count, "account")} failed the connection test; migration for those accounts waits until they work. ")
            + Editor.ValidationSummary;
        RaiseNext();
    });

    /// <summary>Saves the replication set and starts migrating.</summary>
    [RelayCommand]
    private async Task StartAsync()
    {
        if (Editor is not { } editor) return;
        if (string.IsNullOrWhiteSpace(editor.Reason) && !editor.IsFullMirror) editor.Reason = "Initial set-up in the first-launch guide";
        if (!await editor.SaveAsync()) { Error = editor.Error; return; }
        var ok = await RunAsync(() => Agent.CallAsync(Api.Resume, new ScopeArgs()));
        if (!ok) return;
        Steps[StepIndex].State = StepState.Passed;
        await _finished(true);
    }

    /// <summary>Leaves the guide; everything can be done from the pages instead.</summary>
    [RelayCommand]
    private Task SkipAsync() => _finished(false);
}
