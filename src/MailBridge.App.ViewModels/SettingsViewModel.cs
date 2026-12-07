using System.ComponentModel;
using System.Text.RegularExpressions;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using MailBridge.Core;
using MailBridge.Ipc;

namespace MailBridge.App.ViewModels;

/// <summary>Settings and About. Nothing here can delete migration state.</summary>
public sealed partial class SettingsViewModel(AppServices services) : PageViewModel(services)
{
    public const string SubjectPrivacyWarning =
        "Subject logging writes message subjects into the local activity log and shows them in Live Activity and the queue. " +
        "Subjects can contain personal or confidential information. Switch this on only with the customer's agreement, and off again when the fault is found.";
    public const string RemoveStateGuidance =
        "MailBridge has no button to remove its local state, on purpose. The state records which messages MailBridge itself created in Microsoft 365 and what has already been migrated. " +
        "Removing it means a later run can no longer tell its own copies from the user's mail and has to rely on duplicate detection alone; ownership of previously migrated items is lost for good. " +
        "If the state really must go, uninstall MailBridge with the documented 'remove user data' option (see docs/installation.md).";

    public override string Title => "Settings and About";
    public override bool AutoRefresh => !IsDirty;

    private EngineSettings _loaded = new();
    private JobDetails _loadedJob = new();
    private string _loadedClientId = "";
    private bool _loading;

    public event Action<EngineSettings>? Saved;

    [ObservableProperty] private bool _isDirty;
    [ObservableProperty] private bool _startAtSignIn = true;
    [ObservableProperty] private bool _notifications;
    [ObservableProperty] private int _incrementalPollSeconds = 60;
    [ObservableProperty] private int _folderDiscoverySeconds = 300;
    [ObservableProperty] private int _lightReconcileSeconds = 900;
    [ObservableProperty] private int _fullReconcileHours = 24;
    [ObservableProperty] private int _maxAttempts = 8;
    [ObservableProperty] private int _backoffBaseSeconds = 15;
    [ObservableProperty] private int _backoffMaxSeconds = 1800;
    [ObservableProperty] private int _activityRetentionDays = 30;
    [ObservableProperty] private string _backfillHours = "";
    [ObservableProperty] private int _bandwidthKilobytesPerSecond;
    [ObservableProperty] private bool _pauseOnBattery;
    [ObservableProperty] private bool _pauseOnMetered;
    [ObservableProperty] private int _perMailboxConcurrency = 2;
    [ObservableProperty] private int _perSourceConcurrency = 2;
    [ObservableProperty] private bool _logSubjects;
    [ObservableProperty] private string _theme = "System";
    [ObservableProperty] private bool _healthSnapshotEnabled = true;
    [ObservableProperty] private bool _safetyStop;
    [ObservableProperty] private string _customer = "";
    [ObservableProperty] private string _engineer = "";
    [ObservableProperty] private string _reference = "";
    [ObservableProperty] private string _notes = "";
    [ObservableProperty] private string _clientId = "";
    [ObservableProperty] private string _dataDirectory = "";
    [ObservableProperty] private string _versionText = "";
    [ObservableProperty] private string _agentText = "";

    public IReadOnlyList<string> Themes { get; } = ["System", "Light", "Dark"];
    public string SubjectPrivacyWarningText => SubjectPrivacyWarning;
    public string RemoveStateGuidanceText => RemoveStateGuidance;
    public string ClientIdStatus => Services.SignIn.HasClientId(ClientId.Trim())
        ? "An Entra application (client) id is available for Microsoft sign-in."
        : "No Entra application (client) id is configured by the installation. Enter the one registered for this customer or your MSP (docs/entra-setup.md).";
    public string StartAtSignInNote => "MailBridge is started for every user at Windows sign-in by the installation. Switching this off makes that start exit straight away for this user; monitoring then only runs after MailBridge is opened by hand.";
    public string SafetyStopNote => "Safety stop halts every write to Microsoft 365 at once, for all sets, until it is switched off again. Sources are still read.";

    protected override void OnPropertyChanged(PropertyChangedEventArgs e)
    {
        base.OnPropertyChanged(e);
        if (_loading || e.PropertyName is nameof(IsDirty) or nameof(IsBusy) or nameof(Error) or nameof(Notice) or nameof(DataDirectory) or nameof(VersionText) or nameof(AgentText) or nameof(ClientIdStatus)) return;
        IsDirty = true;
        if (e.PropertyName == nameof(Theme)) Services.Theme.Apply(Theme);
        if (e.PropertyName == nameof(ClientId)) OnPropertyChanged(nameof(ClientIdStatus));
    }

    protected override async Task LoadCoreAsync()
    {
        var settings = await Agent.CallAsync<EngineSettings>(Api.SettingsGet);
        var job = await Agent.CallAsync<JobDetails>(Api.JobGet);
        Show(settings, job, Services.UiState.Load().ClientId);
        _loaded = settings; _loadedJob = job; _loadedClientId = ClientId;
        var hello = Agent.Hello;
        DataDirectory = hello?.DataDirectory ?? "";
        VersionText = $"SnelsonServer MailBridge {Services.Shell.ApplicationVersion}";
        AgentText = hello == null ? "" : $"Background agent {hello.Version}, running as {hello.User} since {Format.Date(hello.Started)} (process {hello.ProcessId}).";
        OnPropertyChanged(nameof(ClientIdStatus));
    }

    private void Show(EngineSettings s, JobDetails job, string clientId)
    {
        _loading = true;
        try
        {
            StartAtSignIn = s.StartAtSignIn; Notifications = s.Notifications;
            IncrementalPollSeconds = s.IncrementalPollSeconds; FolderDiscoverySeconds = s.FolderDiscoverySeconds; LightReconcileSeconds = s.LightReconcileSeconds;
            FullReconcileHours = Math.Max(1, s.FullReconcileSeconds / 3600);
            MaxAttempts = s.MaxAttempts; BackoffBaseSeconds = s.BackoffBaseSeconds; BackoffMaxSeconds = s.BackoffMaxSeconds;
            ActivityRetentionDays = s.ActivityRetentionDays; BackfillHours = s.BackfillHours;
            BandwidthKilobytesPerSecond = (int)Math.Min(int.MaxValue, s.BandwidthBytesPerSecond / 1024);
            PauseOnBattery = s.PauseOnBattery; PauseOnMetered = s.PauseOnMetered;
            PerMailboxConcurrency = s.PerMailboxConcurrency; PerSourceConcurrency = s.PerSourceConcurrency;
            LogSubjects = s.LogSubjects; Theme = Themes.Contains(s.Theme) ? s.Theme : "System";
            HealthSnapshotEnabled = s.HealthSnapshotEnabled; SafetyStop = s.SafetyStop;
            Customer = job.Customer; Engineer = job.Engineer; Reference = job.Reference; Notes = job.Notes;
            ClientId = clientId;
        }
        finally { _loading = false; }
        IsDirty = false;
    }

    public string? Validate()
    {
        if (IncrementalPollSeconds is < 15 or > 3600) return "Check for new mail: between 15 and 3,600 seconds.";
        if (FolderDiscoverySeconds is < 60 or > 86400) return "Look for new folders: between 60 and 86,400 seconds.";
        if (LightReconcileSeconds is < 60 or > 86400) return "Light reconciliation: between 60 and 86,400 seconds.";
        if (FullReconcileHours is < 1 or > 168) return "Full reconciliation: between 1 and 168 hours.";
        if (MaxAttempts is < 1 or > 50) return "Attempts before giving up: between 1 and 50.";
        if (BackoffBaseSeconds is < 1 or > 3600) return "First retry delay: between 1 and 3,600 seconds.";
        if (BackoffMaxSeconds < BackoffBaseSeconds || BackoffMaxSeconds > 86400) return "Longest retry delay: not shorter than the first delay and at most 86,400 seconds.";
        if (ActivityRetentionDays is < 1 or > 3650) return "Activity retention: between 1 and 3,650 days.";
        if (BandwidthKilobytesPerSecond < 0) return "Bandwidth limit: 0 for unlimited, otherwise kilobytes per second.";
        if (PerMailboxConcurrency is < 1 or > 8) return "Connections per Microsoft 365 mailbox: between 1 and 8.";
        if (PerSourceConcurrency is < 1 or > 8) return "Connections per source account: between 1 and 8.";
        var hours = BackfillHours.Trim();
        if (hours.Length > 0 && !Regex.IsMatch(hours, @"^([01]\d|2[0-3]):[0-5]\d-([01]\d|2[0-3]):[0-5]\d$")) return "Backfill working hours: leave empty for always, or use HH:mm-HH:mm, for example 18:00-07:00.";
        if (ClientId.Trim().Length > 0 && !Guid.TryParse(ClientId.Trim(), out _)) return "The Entra application (client) id must be a GUID, or empty to use the installation default.";
        return null;
    }

    public EngineSettings ToSettings() => _loaded with
    {
        StartAtSignIn = StartAtSignIn, Notifications = Notifications,
        IncrementalPollSeconds = IncrementalPollSeconds, FolderDiscoverySeconds = FolderDiscoverySeconds, LightReconcileSeconds = LightReconcileSeconds,
        FullReconcileSeconds = FullReconcileHours * 3600, MaxAttempts = MaxAttempts, BackoffBaseSeconds = BackoffBaseSeconds, BackoffMaxSeconds = BackoffMaxSeconds,
        ActivityRetentionDays = ActivityRetentionDays, BackfillHours = BackfillHours.Trim(), BandwidthBytesPerSecond = BandwidthKilobytesPerSecond * 1024L,
        PauseOnBattery = PauseOnBattery, PauseOnMetered = PauseOnMetered, PerMailboxConcurrency = PerMailboxConcurrency, PerSourceConcurrency = PerSourceConcurrency,
        LogSubjects = LogSubjects, Theme = Theme, HealthSnapshotEnabled = HealthSnapshotEnabled, SafetyStop = SafetyStop,
    };

    [RelayCommand]
    private async Task SaveAsync()
    {
        Error = Validate();
        if (Error != null) return;
        if (LogSubjects && !_loaded.LogSubjects &&
            !await Services.Dialogs.ConfirmAsync("Switch on subject logging", SubjectPrivacyWarning + "\n\nSwitch subject logging on?", "Switch on")) { LogSubjects = false; return; }
        var settings = ToSettings();
        var job = new JobDetails { Customer = Customer.Trim(), Engineer = Engineer.Trim(), Reference = Reference.Trim(), Notes = Notes.Trim() };
        var clientId = ClientId.Trim();
        var ok = await RunAsync(async () =>
        {
            if (settings.SafetyStop != _loaded.SafetyStop) await Agent.CallAsync(Api.SafetyStop, new SafetyArgs(settings.SafetyStop));
            await Agent.CallAsync(Api.SettingsSet, settings);
            if (job != _loadedJob) await Agent.CallAsync(Api.JobSet, job);
            Services.UiState.Save(Services.UiState.Load() with { StartAtSignIn = settings.StartAtSignIn, ClientId = clientId });
            if (clientId != _loadedClientId)
            {
                // The per-user client id override lives on each mailbox, where the agent reads it.
                foreach (var m in await Agent.CallAsync<List<MailboxView>>(Api.MailboxesList))
                {
                    if (m.Mailbox.Setting("clientId") == clientId) continue;
                    var s = new Dictionary<string, string>(m.Mailbox.Settings, StringComparer.OrdinalIgnoreCase);
                    if (clientId.Length > 0) s["clientId"] = clientId; else s.Remove("clientId");
                    await Agent.CallAsync<TargetMailbox>(Api.MailboxesSave, m.Mailbox with { Settings = s });
                }
            }
            await LoadAsync();
        });
        if (!ok) return;
        Notice = "Settings saved.";
        Saved?.Invoke(settings);
    }

    [RelayCommand]
    private Task DiscardAsync() => RefreshAsync();

    /// <summary>Puts the engine defaults into the form. Nothing changes until Save; job details and accounts are untouched.</summary>
    [RelayCommand]
    private async Task RestoreDefaultsAsync()
    {
        if (!await Services.Dialogs.ConfirmAsync("Restore defaults",
                "Put the default values into this form?\n\nIntervals, retry, limits, notifications and theme return to their defaults. Job details, accounts, mappings and migration state are not affected. Nothing is changed until you choose Save.", "Restore defaults")) return;
        var defaults = new EngineSettings();
        Show(defaults, new JobDetails { Customer = Customer, Engineer = Engineer, Reference = Reference, Notes = Notes }, ClientId);
        Services.Theme.Apply(Theme);
        IsDirty = true;
        Notice = "Default values are shown. Choose Save to apply them.";
    }

    [RelayCommand]
    private async Task ExportConfigurationAsync()
    {
        var path = Services.Files.SaveFile("Export redacted configuration", "JSON files (*.json)|*.json", $"MailBridge-configuration-{Services.Clock.Now:yyyyMMdd-HHmm}.json");
        if (path == null) return;
        await RunAsync(async () =>
        {
            var r = await Agent.CallAsync<PathResult>(Api.ConfigExport, new PathArgs(path));
            Notice = $"Configuration exported to {r.Path}. It contains no passwords or tokens; passwords must be entered again wherever it is used.";
        });
    }

    [RelayCommand]
    private async Task ExportDiagnosticsAsync()
    {
        var path = Services.Files.SaveFile("Export diagnostics", "Zip archives (*.zip)|*.zip", $"MailBridge-diagnostics-{Services.Clock.Now:yyyyMMdd-HHmm}.zip");
        if (path == null) return;
        await RunAsync(async () =>
        {
            var r = await Agent.CallAsync<PathResult>(Api.DiagnosticsExport, new PathArgs(path));
            Notice = $"Diagnostics exported to {r.Path}. The bundle holds status, issues, activity without subjects, configuration without secrets and scrubbed logs.";
        });
    }

    [RelayCommand]
    private void OpenLicences()
    {
        if (Services.Shell.LicencesPath is { } path) Services.Shell.Open(path);
        else Error = "The licence texts were not found next to the application. They are in docs/third-party-licences.md of the product documentation.";
    }

    [RelayCommand]
    private void OpenDataFolder()
    {
        if (DataDirectory.Length > 0) Services.Shell.Open(DataDirectory);
    }
}
