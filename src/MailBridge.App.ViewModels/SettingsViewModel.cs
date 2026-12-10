using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Text.RegularExpressions;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using MailBridge.Auth;
using MailBridge.Core;
using MailBridge.Ipc;

namespace MailBridge.App.ViewModels;

/// <summary>One thing MailBridge keeps on this computer for this Windows user: what it is, where, and how big.</summary>
public sealed record StorageRow(string What, string Path, string Size)
{
    /// <summary>The folder to open: the item itself when it is a folder, otherwise the folder that holds the file.</summary>
    public string Folder => Format.FolderOf(Path);
}

/// <summary>Settings and About, the storage and sign-in overview, and the confirmed removal of the local migration state.</summary>
public sealed partial class SettingsViewModel(AppServices services) : PageViewModel(services)
{
    public const string SubjectPrivacyWarning =
        "Subject logging writes message subjects into the local activity log and shows them in Live Activity and the queue. " +
        "Subjects can contain personal or confidential information. Switch this on only with the customer's agreement, and off again when the fault is found.";
    public const string SecureStorage =
        "Source passwords are encrypted with Windows data protection (DPAPI) for this Windows user and kept in the 'Stored source passwords' folder listed above. They can be replaced, but never displayed, logged or exported. " +
        "Microsoft sign-ins are kept by Microsoft's sign-in library in a token cache that is encrypted the same way ('Cached Microsoft sign-ins'); this window and the background agent share it, and neither shows or logs a token. " +
        "Neither can be read by another Windows user or on another computer. A certificate used for app-only sign-in stays in the Windows certificate store; MailBridge stores only its thumbprint. " +
        "The state database holds no passwords, tokens or message content.";
    public const string SafetyStopExplanation =
        "The safety stop halts every write to Microsoft 365 at once, for all replication sets: no copy, move, folder creation, flag change or soft delete is carried out until it is switched off again. " +
        "Scanning continues: the sources are still read, so nothing that happens meanwhile is missed, and writes whose outcome was uncertain are still checked against the mailbox (which only reads).";
    public const string SourceConnectionsHelp =
        "IMAP sources download this many messages at once. POP3, Outlook and PST sources read one message at a time whatever is set here.";
    public const string QueueBoundHelp =
        "When this many uploads of one replication set are waiting, further history stays in the inventory and is queued as the queue drains. Nothing is dropped, and new mail is never held back by this limit.";
    public const string TrayExplanation =
        "Closing the window does not stop MailBridge: it keeps running in the notification area, where its icon shows the state and its menu offers Open, Pause, Resume, Delta now, Errors and warnings, and Exit. " +
        "Only Exit stops monitoring. The first time the window is closed a reminder says so.";
    public const string DatabaseLocationNote =
        "The location is set by the installation and cannot be changed here. Everything is on this computer; nothing is stored anywhere else.";

    public override string Title => "Settings and About";
    public override bool AutoRefresh => !IsDirty && !IsRemoving;

    private EngineSettings _loaded = new();
    private JobDetails _loadedJob = new();
    private SignInConfig _signIn = new("", "", "", true);
    private bool _loading;

    public event Action<EngineSettings>? Saved;
    /// <summary>Raised after the local migration state was removed: the agent has stopped for good and the application has to close.</summary>
    public event Action? StateRemoved;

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
    [ObservableProperty] private int _perTenantConcurrency = 4;
    [ObservableProperty] private int _maxQueuedUploadsPerSet = 20000;
    [ObservableProperty] private int _liveBurst = 4;
    [ObservableProperty] private int _circuitBreakerFailures = 5;
    [ObservableProperty] private int _circuitBreakerCooldownSeconds = 120;
    [ObservableProperty] private int _minFreeDiskMegabytes = 512;
    [ObservableProperty] private bool _logSubjects;
    [ObservableProperty] private string _theme = "System";
    [ObservableProperty] private bool _healthSnapshotEnabled = true;
    [ObservableProperty] private bool _safetyStop;
    [ObservableProperty] private string _customer = "";
    [ObservableProperty] private string _engineer = "";
    [ObservableProperty] private string _reference = "";
    [ObservableProperty] private string _notes = "";
    /// <summary>This Windows user's own Entra application (client) id (<c>signin.get</c> / <c>signin.set</c>); empty = the one installed for the computer.</summary>
    [ObservableProperty] private string _clientId = "";
    [ObservableProperty] private string _clientIdStatus = "";
    [ObservableProperty] private string _dataDirectory = "";
    [ObservableProperty] private string _storageNote = "";
    [ObservableProperty] private string _versionText = "";
    [ObservableProperty] private string _agentText = "";
    [ObservableProperty] private string _licencesText = "";

    public ObservableCollection<StorageRow> Storage { get; } = [];
    public IReadOnlyList<string> Themes { get; } = ["System", "Light", "Dark"];
    public string SubjectPrivacyWarningText => SubjectPrivacyWarning;
    public string SecureStorageText => SecureStorage;
    public string SourceConnectionsHelpText => SourceConnectionsHelp;
    public string QueueBoundHelpText => QueueBoundHelp;
    public string TrayExplanationText => TrayExplanation;
    public string DatabaseLocationNoteText => DatabaseLocationNote;
    public string StartAtSignInNote => "MailBridge is started for every user at Windows sign-in by the installation. Switching this off makes that start exit straight away for this user; monitoring then only runs after MailBridge is opened by hand.";
    public string SafetyStopNote => SafetyStopExplanation;
    public string BackfillHoursNote => "One daily window, in this computer's local time; it may run past midnight (18:00-07:00). New mail and moves are not limited by it. MailBridge has no weekday schedule.";

    // ---- confirmed removal of the local migration state ----
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(IsRemoving), nameof(CanConfirmRemoval), nameof(RemovalWarning), nameof(RemovalConfirmationText), nameof(RemovalPrompt))] private LocalStatePreview? _removalPreview;
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(CanConfirmRemoval))] private string _removalConfirmation = "";
    public ObservableCollection<StorageRow> RemovalItems { get; } = [];
    public ObservableCollection<string> RemovalKept { get; } = [];
    /// <summary>True while the page shows what would be removed and asks for the typed confirmation.</summary>
    public bool IsRemoving => RemovalPreview != null;
    /// <summary>The agent's warning, in full and unchanged.</summary>
    public string RemovalWarning => RemovalPreview?.Warning ?? "";
    public string RemovalConfirmationText => RemovalPreview?.ConfirmationText ?? "";
    public string RemovalPrompt => RemovalPreview == null ? "" : $"To confirm, type {RemovalPreview.ConfirmationText} exactly as shown, in capitals:";
    /// <summary>Only the exact confirmation text (case-sensitive) enables the removal.</summary>
    public bool CanConfirmRemoval => RemovalPreview != null && string.Equals(RemovalConfirmation.Trim(), RemovalPreview.ConfirmationText, StringComparison.Ordinal);
    public string RemovalAfterwards =>
        "Afterwards the background agent stops and this window closes. MailBridge is not started again for this Windows user until it is opened by hand; it then starts as on a new computer, with the set-up guide.";

    partial void OnThemeChanged(string value)
    {
        // A drop-down reports "nothing selected" as null: that means the system setting.
        if (value == null) Theme = "System";
    }

    partial void OnRemovalConfirmationChanged(string value)
    {
        if (value == null) RemovalConfirmation = "";
    }

    private static readonly HashSet<string> NotASetting =
    [
        nameof(IsDirty), nameof(IsBusy), nameof(Error), nameof(Notice), nameof(DataDirectory), nameof(VersionText), nameof(AgentText), nameof(ClientIdStatus), nameof(StorageNote), nameof(LicencesText),
        nameof(RemovalPreview), nameof(RemovalConfirmation), nameof(IsRemoving), nameof(CanConfirmRemoval), nameof(RemovalWarning), nameof(RemovalConfirmationText), nameof(RemovalPrompt),
    ];

    protected override void OnPropertyChanged(PropertyChangedEventArgs e)
    {
        base.OnPropertyChanged(e);
        if (_loading || e.PropertyName == null || NotASetting.Contains(e.PropertyName)) return;
        IsDirty = true;
        if (e.PropertyName == nameof(Theme) && Theme != null) Services.Theme.Apply(Theme);
    }

    protected override async Task LoadCoreAsync()
    {
        var settings = await Agent.CallAsync<EngineSettings>(Api.SettingsGet);
        var job = await Agent.CallAsync<JobDetails>(Api.JobGet);
        try { _signIn = await Agent.CallAsync<SignInConfig>(Api.SignInGet); ClientIdStatus = DescribeSignIn(_signIn); }
        catch (IpcException ex) { ClientIdStatus = ex.Message; }
        Show(settings, job, _signIn.EntraClientId);
        _loaded = settings; _loadedJob = job;
        var hello = Agent.Hello;
        DataDirectory = hello?.DataDirectory ?? "";
        VersionText = $"SnelsonServer MailBridge {Services.Shell.ApplicationVersion}";
        AgentText = hello == null ? "" : $"Background agent {hello.Version}, running as {hello.User} since {Format.Date(hello.Started)} (process {hello.ProcessId}).";
        LicencesText = Services.Shell.LicencesPath is { } licences
            ? $"The licence texts of the third-party components are installed in {licences}"
            : "The licence texts were not found next to the application. They are in docs/third-party-licences.md of the product documentation.";
        try
        {
            // The same list the removal would use, so what is shown here is exactly what exists.
            var preview = await Agent.CallAsync<LocalStatePreview>(Api.LocalStatePreview);
            if (preview.DataDirectory.Length > 0) DataDirectory = preview.DataDirectory;
            Storage.Sync(preview.Items.Select(Row).ToList());
            StorageNote = Storage.Count == 0 ? "Nothing has been written to the data folder yet." : "";
        }
        catch (IpcException ex) { Storage.Clear(); StorageNote = ex.Message; }
    }

    private static StorageRow Row(LocalStateItem i) => new(i.What, i.Path, i.Files == 1 ? Format.Bytes(i.Bytes) : $"{Format.Bytes(i.Bytes)} in {Format.Plural(i.Files, "file")}");

    /// <summary>Which Entra application (client) id is in force, and where it comes from.</summary>
    public static string DescribeSignIn(SignInConfig c)
    {
        var how = c.UseBroker ? "Sign-in uses the Windows account broker, or the system browser where the broker is not available." : "Sign-in uses the system browser.";
        if (!Guid.TryParse(c.EffectiveClientId, out _)) return EntraOptions.NoClientIdMessage;
        var machine = c.MachineClientId.Length > 0 ? $"Installed for this computer: {c.MachineClientId}." : "None is installed for this computer.";
        return (c.EntraClientId.Length > 0 ? $"In use: this Windows user's own id {c.EffectiveClientId}. {machine}" : $"In use: the id installed for this computer, {c.EffectiveClientId}.")
               + " A mailbox or source account with its own id uses that instead. " + how;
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
            PerMailboxConcurrency = s.PerMailboxConcurrency; PerSourceConcurrency = s.PerSourceConcurrency; PerTenantConcurrency = s.PerTenantConcurrency;
            MaxQueuedUploadsPerSet = s.MaxQueuedUploadsPerSet; LiveBurst = s.LiveBurst;
            CircuitBreakerFailures = s.CircuitBreakerFailures; CircuitBreakerCooldownSeconds = s.CircuitBreakerCooldownSeconds;
            MinFreeDiskMegabytes = (int)Math.Min(int.MaxValue, s.MinFreeDiskBytes / (1024 * 1024));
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
        if (PerTenantConcurrency is < 1 or > 16) return "Writes at once per Microsoft 365 tenant: between 1 and 16.";
        if (MaxQueuedUploadsPerSet is < 100 or > 1_000_000) return "Uploads waiting per replication set: between 100 and 1,000,000 messages.";
        if (LiveBurst is < 1 or > 100) return "New-mail operations before one history operation: between 1 and 100.";
        if (CircuitBreakerFailures is < 1 or > 100) return "Failures in a row before an account is rested: between 1 and 100.";
        if (CircuitBreakerCooldownSeconds is < 5 or > 3600) return "Rest after repeated failures: between 5 and 3,600 seconds.";
        if (MinFreeDiskMegabytes is < 50 or > 1_000_000) return "Free disk space to keep: between 50 and 1,000,000 MB.";
        var hours = BackfillHours.Trim();
        if (hours.Length > 0 && !Regex.IsMatch(hours, @"^([01]\d|2[0-3]):[0-5]\d-([01]\d|2[0-3]):[0-5]\d$")) return "Backfill working hours: leave empty for always, or use HH:mm-HH:mm, for example 18:00-07:00.";
        if (ClientId.Trim().Length > 0 && !Guid.TryParse(ClientId.Trim(), out _)) return "The Entra application (client) id must be a GUID, or empty to use the one installed for this computer.";
        return null;
    }

    public EngineSettings ToSettings() => _loaded with
    {
        StartAtSignIn = StartAtSignIn, Notifications = Notifications,
        IncrementalPollSeconds = IncrementalPollSeconds, FolderDiscoverySeconds = FolderDiscoverySeconds, LightReconcileSeconds = LightReconcileSeconds,
        FullReconcileSeconds = FullReconcileHours * 3600, MaxAttempts = MaxAttempts, BackoffBaseSeconds = BackoffBaseSeconds, BackoffMaxSeconds = BackoffMaxSeconds,
        ActivityRetentionDays = ActivityRetentionDays, BackfillHours = BackfillHours.Trim(), BandwidthBytesPerSecond = BandwidthKilobytesPerSecond * 1024L,
        PauseOnBattery = PauseOnBattery, PauseOnMetered = PauseOnMetered, PerMailboxConcurrency = PerMailboxConcurrency, PerSourceConcurrency = PerSourceConcurrency,
        PerTenantConcurrency = PerTenantConcurrency, MaxQueuedUploadsPerSet = MaxQueuedUploadsPerSet, LiveBurst = LiveBurst,
        CircuitBreakerFailures = CircuitBreakerFailures, CircuitBreakerCooldownSeconds = CircuitBreakerCooldownSeconds, MinFreeDiskBytes = MinFreeDiskMegabytes * 1024L * 1024L,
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
            // This user's own Entra application (client) id is kept by the agent, which is the one that uses it.
            if (!string.Equals(clientId, _signIn.EntraClientId, StringComparison.OrdinalIgnoreCase)) await Agent.CallAsync<SignInConfig>(Api.SignInSet, new SignInConfigArgs(clientId));
            Services.UiState.Save(Services.UiState.Load() with { StartAtSignIn = settings.StartAtSignIn });
            await LoadAsync();
        });
        if (!ok) return;
        Notice = "Settings saved.";
        Saved?.Invoke(settings);
    }

    [RelayCommand]
    private Task DiscardAsync() => RefreshAsync();

    /// <summary>Puts the engine defaults into the form. Nothing changes until Save; job details, accounts and the client id are untouched.</summary>
    [RelayCommand]
    private async Task RestoreDefaultsAsync()
    {
        if (!await Services.Dialogs.ConfirmAsync("Restore defaults",
                "Put the default values into this form?\n\nIntervals, retry, limits, notifications and theme return to their defaults. Job details, the Entra application id, accounts, mappings and migration state are not affected. Nothing is changed until you choose Save.", "Restore defaults")) return;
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

    /// <summary>Opens the folder of one stored item (the folder itself, or the one that holds the file).</summary>
    [RelayCommand]
    private void OpenStorage(StorageRow? row)
    {
        if (row != null) Services.Shell.Open(row.Folder);
    }

    /// <summary>The reminder that closing the window keeps MailBridge running is shown again at the next close.</summary>
    [RelayCommand]
    private void ShowCloseReminderAgain()
    {
        Services.UiState.Save(Services.UiState.Load() with { CloseNoticeShown = false });
        Notice = "The reminder will be shown again the next time the window is closed.";
    }

    /// <summary>
    /// Removes the cached Microsoft sign-in of every delegated mailbox and of every source that signs in with
    /// Microsoft. Stored passwords and the configuration stay; nothing in any mailbox is touched.
    /// </summary>
    [RelayCommand]
    private async Task SignOutEverywhereAsync()
    {
        if (!await Services.Dialogs.ConfirmAsync("Sign out of Microsoft everywhere",
                "Remove the cached Microsoft sign-in of every mailbox and every source account from this computer?\n\n" +
                "Migration to and from those accounts stops until someone signs in again on the account pages. The accounts, mappings, stored source passwords and everything already migrated stay as they are.",
                "Sign out everywhere")) return;
        await RunAsync(async () =>
        {
            var config = await Agent.CallAsync<SignInConfig>(Api.SignInGet);
            int mailboxes = 0, sources = 0;
            foreach (var m in (await Agent.CallAsync<List<MailboxView>>(Api.MailboxesList)).Where(m => m.Mailbox.AuthMode == TargetAuthMode.Delegated && m.Mailbox.SignedInIdentity.Length > 0))
            {
                await Services.SignIn.SignOutAsync(m.Mailbox, config);
                await Agent.CallAsync(Api.MailboxesSignedIn, new IdArgs(m.Mailbox.Id));
                mailboxes++;
            }
            foreach (var s in (await Agent.CallAsync<List<SourceView>>(Api.SourcesList)).Where(s => SourceAuth.IsMicrosoftOAuth(s.Account) && s.Account.Setting(SourceAuth.IdentitySetting).Length > 0))
            {
                await Services.SignIn.SignOutAsync(s.Account, config);
                // Saving the unchanged account makes the agent drop its open connection, which still holds the old sign-in.
                await Agent.CallAsync<SourceAccount>(Api.SourcesSave, new SaveSourceArgs(s.Account));
                sources++;
            }
            Notice = mailboxes + sources == 0 ? "Nobody was signed in with Microsoft, so there was nothing to sign out."
                : $"Signed out of {Format.Plural(mailboxes, "mailbox", "mailboxes")} and {Format.Plural(sources, "source account")}. Sign in again on the account pages to continue migrating.";
        });
    }

    // ---- confirmed removal of the local migration state ----------------------------------------------------

    /// <summary>First step: ask the agent what would be removed and show its warning in full. Nothing is removed.</summary>
    [RelayCommand]
    private Task PreviewRemovalAsync() => RunAsync(async () =>
    {
        var preview = await Agent.CallAsync<LocalStatePreview>(Api.LocalStatePreview);
        RemovalItems.Sync(preview.Items.Select(Row).ToList());
        RemovalKept.Sync(preview.Kept.ToList());
        RemovalConfirmation = "";
        RemovalPreview = preview;
    });

    [RelayCommand]
    private void CancelRemoval()
    {
        RemovalPreview = null;
        RemovalConfirmation = "";
        Notice = "Nothing was removed.";
    }

    /// <summary>
    /// Second step: only with the exact confirmation text typed by the engineer. The agent removes its state and
    /// stops; the result is shown and the application then closes.
    /// </summary>
    [RelayCommand]
    private async Task ConfirmRemovalAsync()
    {
        if (RemovalPreview is not { } preview) return;
        if (!CanConfirmRemoval)
        {
            Error = $"Nothing was removed. Type {preview.ConfirmationText} exactly as shown, in capitals, to confirm.";
            return;
        }
        LocalStateRemoved? result = null;
        var ok = await RunAsync(async () => result = await Agent.CallAsync<LocalStateRemoved>(Api.LocalStateRemove, new RemoveLocalStateArgs(RemovalConfirmation.Trim())));
        if (!ok || result == null) return;
        RemovalPreview = null;
        RemovalConfirmation = "";
        await Services.Dialogs.ShowMessageAsync("Local migration state removed",
            result.Note
            + (result.Removed.Count > 0 ? "\n\nRemoved:\n" + string.Join("\n", result.Removed.Select(r => "•  " + r)) : "")
            + (result.Remaining.Count > 0 ? "\n\nCould not be removed:\n" + string.Join("\n", result.Remaining.Select(r => "•  " + r)) : "")
            + "\n\nThe background agent has stopped. MailBridge closes now.");
        StateRemoved?.Invoke();
    }
}
