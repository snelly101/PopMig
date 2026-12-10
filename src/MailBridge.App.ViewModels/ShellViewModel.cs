using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using MailBridge.Core;
using MailBridge.Engine;
using MailBridge.Ipc;

namespace MailBridge.App.ViewModels;

/// <param name="page">The page the entry shows; null for the entry of the set-up guide, which is not a page.</param>
public sealed partial class NavItem(string key, string title, string glyph, string accessKey, PageViewModel? page) : ObservableObject
{
    public string Key { get; } = key;
    public string Title { get; } = title;
    /// <summary>Glyph from the Segoe Fluent Icons / Segoe MDL2 Assets font.</summary>
    public string Glyph { get; } = glyph;
    /// <summary>Title with the access key marked for WPF (underscore).</summary>
    public string AccessText { get; } = accessKey;
    public PageViewModel? Page { get; } = page;
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(HasBadge), nameof(AccessibleName))] private string _badge = "";
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(AccessibleName))] private bool _isCurrent;
    public bool HasBadge => Badge.Length > 0;
    public string AccessibleName => (HasBadge ? $"{Title}, {Badge} need attention" : Title) + (IsCurrent ? ", current" : "");
}

/// <summary>
/// The window's view model: navigation, the connection to the agent, status polling, the notification-area
/// texts and opt-in notifications. All data shown anywhere comes from the agent.
/// </summary>
public sealed partial class ShellViewModel : ObservableObject
{
    public const string ProductName = "SnelsonServer MailBridge";
    public const string ProductSubtitle = "Microsoft 365 Email Migration";
    public const string CloseNotice = "MailBridge keeps running in the notification area so mail keeps being monitored. Use Exit in its menu to stop it.";
    public const string ExitWarning =
        "Exit MailBridge?\n\nMonitoring and migration stop for this Windows user until MailBridge is started again (it starts automatically at the next sign-in unless that is switched off). " +
        "Mail that arrives at the source in the meantime is picked up when MailBridge runs again. Nothing is removed.";

    /// <summary>How the sidebar and the first-launch guide go together (one rule, used everywhere).</summary>
    public const string GuideRule =
        "While the set-up guide is on screen, the sidebar marks 'Set-up guide' as current and no page. Choosing a page shows that page and keeps the guide waiting; " +
        "nothing entered in it is lost until it is finished or left on purpose.";

    private readonly AppServices _services;
    private readonly TimeSpan[] _reconnectDelays = [TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(30)];
    private DateTimeOffset _lastStatus = DateTimeOffset.MinValue, _lastPage = DateTimeOffset.MinValue, _nextReconnect = DateTimeOffset.MinValue;
    private int _reconnectAttempt;
    private bool _ticking, _guideDismissed, _wasConnected, _navigating;
    private EngineStatus? _previous;
    private EngineSettings _settings = new();

    public ShellViewModel(AppServices services)
    {
        _services = services;
        Sources = new SourcesViewModel(services);
        Mailboxes = new MailboxesViewModel(services);
        Mappings = new MappingsViewModel(services);
        Queue = new QueueViewModel(services);
        Activity = new ActivityViewModel(services);
        Issues = new IssuesViewModel(services);
        Verification = new VerificationViewModel(services);
        Settings = new SettingsViewModel(services);
        Dashboard = new DashboardViewModel(services, NavigateAsync, PollStatusAsync);
        Settings.Saved += ApplySettings;
        Settings.StateRemoved += () => ExitRequested?.Invoke();
        GuideNav = new("guide", "Set-up guide", "\uE8FD", "Set-up _guide", null);
        Pages =
        [
            new("dashboard", "Dashboard", "", "_Dashboard", Dashboard),
            new("sources", "Source Accounts", "", "_Source Accounts", Sources),
            new("mailboxes", "Microsoft 365 Accounts", "", "_Microsoft 365 Accounts", Mailboxes),
            new("mappings", "Folder Mappings", "", "_Folder Mappings", Mappings),
            new("queue", "Migration Queue", "", "Migration _Queue", Queue),
            new("activity", "Live Activity", "", "Live _Activity", Activity),
            new("issues", "Errors and Warnings", "", "_Errors and Warnings", Issues),
            new("verification", "Verification and Reports", "", "_Verification and Reports", Verification),
            new("settings", "Settings and About", "", "Se_ttings and About", Settings),
        ];
        _current = Pages[0];
        MarkCurrent();
    }

    /// <summary>
    /// Raised when the application has to close without asking: the local migration state was removed and the
    /// agent has stopped for good. The window does not offer anything afterwards.
    /// </summary>
    public event Action? ExitRequested;

    public DashboardViewModel Dashboard { get; }
    public SourcesViewModel Sources { get; }
    public MailboxesViewModel Mailboxes { get; }
    public MappingsViewModel Mappings { get; }
    public QueueViewModel Queue { get; }
    public ActivityViewModel Activity { get; }
    public IssuesViewModel Issues { get; }
    public VerificationViewModel Verification { get; }
    public SettingsViewModel Settings { get; }
    public IReadOnlyList<NavItem> Pages { get; }
    /// <summary>Sidebar entry of the set-up guide. Shown only while a guide exists; current only while it is on screen.</summary>
    public NavItem GuideNav { get; }

    public string Product => ProductName;
    public string Subtitle => ProductSubtitle;
    public string MonitoringExplanation => StatusSummary.UnavailableExplanation;

    [ObservableProperty] [NotifyPropertyChangedFor(nameof(CurrentPage))] private NavItem _current;
    public PageViewModel CurrentPage => Current.Page!;

    [ObservableProperty] [NotifyPropertyChangedFor(nameof(IsConnected), nameof(IsUnavailable), nameof(IsConnecting))] [NotifyCanExecuteChangedFor(nameof(ResumeGuideCommand))]
    private AgentConnection _connection = AgentConnection.Connecting;
    [ObservableProperty] private string? _connectionError;
    public bool IsConnected => Connection == AgentConnection.Connected;
    public bool IsUnavailable => Connection == AgentConnection.Unavailable;
    public bool IsConnecting => Connection == AgentConnection.Connecting;

    [ObservableProperty] private EngineStatus? _status;
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(TrayTooltip), nameof(TrayStatusLine), nameof(WindowTitle))] private StatusSummary _summary = StatusSummary.From(null, AgentConnection.Connecting, null);
    [ObservableProperty] private bool _isPaused;
    [ObservableProperty] private string? _closeNoticeText;
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(GuideOpen), nameof(GuideWaiting), nameof(HasGuide), nameof(GuideWaitingText))] [NotifyCanExecuteChangedFor(nameof(ResumeGuideCommand))]
    private GuideViewModel? _guide;
    /// <summary>True while a page is shown although the guide has not been finished or left.</summary>
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(GuideOpen), nameof(GuideWaiting), nameof(GuideWaitingText))] private bool _guideHidden;
    public bool HasGuide => Guide != null;
    /// <summary>The guide is what the content area shows.</summary>
    public bool GuideOpen => Guide != null && !GuideHidden;
    /// <summary>The guide exists but a page is shown instead; the window offers to return to it.</summary>
    public bool GuideWaiting => Guide != null && GuideHidden;
    public string GuideWaitingText => Guide == null ? ""
        : $"The set-up guide is waiting at step {Guide.Current.Number} ({Guide.Current.Title}). Nothing entered in it is lost.";
    [ObservableProperty] private long _attentionCount;

    public string WindowTitle => $"{ProductName} — {Summary.Headline}";
    public string TrayStatusLine => Summary.Headline;
    /// <summary>Notification-area tooltips are limited in length by Windows.</summary>
    public string TrayTooltip
    {
        get
        {
            var text = "MailBridge — " + Summary.Headline;
            return text.Length <= 63 ? text : text[..62] + "…";
        }
    }

    private void ApplySettings(EngineSettings settings)
    {
        _settings = settings;
        _services.Theme.Apply(settings.Theme);
        var ui = _services.UiState.Load();
        if (ui.StartAtSignIn != settings.StartAtSignIn) _services.UiState.Save(ui with { StartAtSignIn = settings.StartAtSignIn });
    }

    /// <summary>Connects to the agent (starting it when necessary) and loads what the window needs first.</summary>
    public async Task InitialiseAsync()
    {
        Connection = AgentConnection.Connecting;
        ConnectionError = null;
        Summary = StatusSummary.From(null, AgentConnection.Connecting, null);
        var ok = await _services.Agent.EnsureConnectedAsync();
        Connection = _services.Agent.Connection;
        ConnectionError = _services.Agent.ConnectionError;
        if (!ok)
        {
            Status = null;
            Summary = StatusSummary.From(null, Connection, ConnectionError);
            Dashboard.Apply(null, Summary, _services.Clock.Now);
            _nextReconnect = _services.Clock.Now + _reconnectDelays[Math.Min(_reconnectAttempt++, _reconnectDelays.Length - 1)];
            return;
        }
        _reconnectAttempt = 0;
        try
        {
            ApplySettings(await _services.Agent.CallAsync<EngineSettings>(Api.SettingsGet));
            await HandOverLegacyClientIdAsync();
            await PollStatusAsync();
            if (!_guideDismissed && Guide == null && (await _services.Agent.CallAsync<List<SetView>>(Api.SetsList)).Count == 0)
            {
                GuideHidden = false;
                Guide = new GuideViewModel(_services, Sources, Mailboxes, Mappings, GuideFinishedAsync);
                await Guide.RefreshAsync();
            }
            await CurrentPage.RefreshAsync(background: _wasConnected);
            _wasConnected = true;
        }
        catch (Exception ex) when (PageViewModel.Describe(ex) != null) { Lost(); }
    }

    [RelayCommand] private Task RetryConnectionAsync() => InitialiseAsync();

    private void Lost()
    {
        Connection = _services.Agent.Connection == AgentConnection.Connected ? AgentConnection.Unavailable : _services.Agent.Connection;
        ConnectionError = _services.Agent.ConnectionError ?? "The connection to the MailBridge background agent was lost.";
        Status = null;
        Summary = StatusSummary.From(null, AgentConnection.Unavailable, ConnectionError);
        Dashboard.Apply(null, Summary, _services.Clock.Now);
        _nextReconnect = _services.Clock.Now + _reconnectDelays[0];
    }

    /// <summary>
    /// Earlier builds kept this user's Entra application (client) id in the window's own preferences. It is handed
    /// to the agent once (unless the agent already has one) and removed from the preferences.
    /// </summary>
    private async Task HandOverLegacyClientIdAsync()
    {
        var ui = _services.UiState.Load();
        if (ui.ClientId.Length == 0) return;
        if (Guid.TryParse(ui.ClientId, out _) && (await _services.Agent.CallAsync<SignInConfig>(Api.SignInGet)).EntraClientId.Length == 0)
            await _services.Agent.CallAsync<SignInConfig>(Api.SignInSet, new SignInConfigArgs(ui.ClientId.Trim()));
        _services.UiState.Save(_services.UiState.Load() with { ClientId = "" });
    }

    private async Task GuideFinishedAsync(bool started)
    {
        _guideDismissed = true;
        Guide = null;
        GuideHidden = false;
        await NavigateAsync("dashboard");
        if (started) Dashboard.Notice = "Set-up is complete and migration has started. New mail is handled first; existing mail follows.";
    }

    /// <summary>Opens the set-up guide from the Dashboard, or returns to the one that is waiting.</summary>
    [RelayCommand]
    private async Task OpenGuideAsync()
    {
        if (Guide != null) { GuideHidden = false; return; }
        GuideHidden = false;
        Guide = new GuideViewModel(_services, Sources, Mailboxes, Mappings, GuideFinishedAsync);
        await Guide.RefreshAsync();
    }

    /// <summary>
    /// Back to the guide that is waiting behind a page. Not offered without a guide or while the agent cannot be
    /// reached: the guide can do nothing then, and its access key (Alt+G) is the one of "Try again".
    /// </summary>
    [RelayCommand(CanExecute = nameof(CanResumeGuide))]
    private void ResumeGuide() { if (Guide != null) GuideHidden = false; }
    private bool CanResumeGuide => Guide != null && IsConnected;

    /// <summary>Leaves the guide for good (the same as its own "Leave the guide" button).</summary>
    [RelayCommand]
    private Task LeaveGuideAsync() => Guide == null ? Task.CompletedTask : GuideFinishedAsync(false);

    /// <summary>Exactly one sidebar entry is current: the guide while it is on screen, otherwise the page shown.</summary>
    private void MarkCurrent()
    {
        foreach (var p in Pages) p.IsCurrent = !GuideOpen && ReferenceEquals(p, Current);
        GuideNav.IsCurrent = GuideOpen;
    }

    partial void OnGuideChanged(GuideViewModel? value) => MarkCurrent();
    partial void OnGuideHiddenChanged(bool value) => MarkCurrent();

    /// <summary>Navigates to a page by key. "verification:run" also starts a verification.</summary>
    public async Task NavigateAsync(string key)
    {
        var run = key.EndsWith(":run", StringComparison.Ordinal);
        if (run) key = key[..^4];
        var item = Pages.FirstOrDefault(p => p.Key == key);
        if (item == null) return;
        // A page was asked for: it is shown. A guide that is open waits behind it; it is not closed.
        if (Guide != null) GuideHidden = true;
        _navigating = true;
        try { Current = item; } finally { _navigating = false; }
        MarkCurrent();
        _lastPage = _services.Clock.Now;
        if (!IsConnected) return;
        await item.Page!.RefreshAsync();
        // The Dashboard's Verify button: a standard verification of everything, whatever was last chosen on the page.
        if (run && item.Page is VerificationViewModel v) await v.RunStandardForAllAsync();
    }

    [RelayCommand] private Task NavigateToAsync(string key) => NavigateAsync(key);

    partial void OnCurrentChanged(NavItem? oldValue, NavItem newValue)
    {
        MarkCurrent();
        if (IsConnected && !_navigating) _ = newValue.Page!.RefreshAsync();
    }

    /// <summary>
    /// Called by the window's timer about once a second. Polls status every second while the window is
    /// visible and every ten seconds while it is hidden; refreshes the open page every five seconds.
    /// </summary>
    public async Task TickAsync(bool windowVisible)
    {
        if (_ticking) return;
        _ticking = true;
        try
        {
            var now = _services.Clock.Now;
            if (!IsConnected)
            {
                if (now >= _nextReconnect) await InitialiseAsync();
                return;
            }
            if (now - _lastStatus >= (windowVisible ? TimeSpan.FromSeconds(1) : TimeSpan.FromSeconds(10)))
            {
                try { await PollStatusAsync(); }
                catch (Exception ex) when (PageViewModel.Describe(ex) != null) { Lost(); return; }
            }
            if (windowVisible && !GuideOpen && now - _lastPage >= TimeSpan.FromSeconds(5) && CurrentPage.AutoRefresh && !CurrentPage.IsBusy)
            {
                _lastPage = now;
                if (!ReferenceEquals(CurrentPage, Dashboard)) await CurrentPage.RefreshAsync(background: true);
            }
        }
        finally { _ticking = false; }
    }

    public async Task PollStatusAsync()
    {
        var status = await _services.Agent.CallAsync<EngineStatus>(Api.Status);
        _lastStatus = _services.Clock.Now;
        Connection = AgentConnection.Connected;
        Status = status;
        IsPaused = status.Paused;
        Summary = StatusSummary.From(status, AgentConnection.Connected, null);
        Dashboard.Apply(status, Summary, _services.Clock.Now);
        AttentionCount = status.OpenErrors + status.OpenWarnings + status.OpenConflicts + status.Failed;
        Badge("issues", status.OpenErrors + status.OpenWarnings + status.OpenConflicts);
        Badge("queue", status.QueueBlocked + status.Failed);
        Badge("sources", status.Sources.Count(a => a.Enabled && a.State is "auth-required" or "unavailable"));
        Badge("mailboxes", status.Targets.Count(a => a.Enabled && a.State is "auth-required" or "unavailable" or "quota"));
        if (_previous != null && _settings.Notifications) Notify(_previous, status);
        _previous = status;
    }

    private void Badge(string key, long count) => Pages.First(p => p.Key == key).Badge = count <= 0 ? "" : count > 999 ? "999+" : count.ToString();

    /// <summary>Opt-in notifications: sign-in needed, failures, recovery, quota and completion. Each fires on the change, not repeatedly.</summary>
    private void Notify(EngineStatus before, EngineStatus now)
    {
        var n = _services.Notifier;
        if (now.AuthRequired && !before.AuthRequired)
            n.Notify("Sign-in required", "An account needs you to sign in again before MailBridge can continue with it.", NotificationKind.Warning);
        bool Quota(EngineStatus s) => s.Targets.Any(t => t.State == "quota");
        if (Quota(now) && !Quota(before))
            n.Notify("Mailbox full", "A Microsoft 365 mailbox has reached its quota. Copying to it waits until space is available.", NotificationKind.Error);
        if (now.Failed > before.Failed)
            n.Notify("Items failed", $"{now.Failed - before.Failed} more item(s) could not be migrated. Open Errors and Warnings for the cause.", NotificationKind.Error);
        bool Troubled(EngineStatus s) => s.State is "offline" or "auth-required";
        if (Troubled(before) && !Troubled(now) && !now.Paused)
            n.Notify("Connection restored", "All accounts are reachable again. MailBridge is catching up.", NotificationKind.Info);
        if (now.UpToDate && !before.UpToDate && before.State is "backfilling" or "reconciling")
            n.Notify("Up to date", "Everything in scope has been migrated. MailBridge keeps monitoring for new mail.", NotificationKind.Info);
    }

    private async Task ControlAsync(string method, object args)
    {
        try
        {
            await _services.Agent.CallAsync(method, args);
            await PollStatusAsync();
        }
        catch (Exception ex) when (PageViewModel.Describe(ex) is { } text)
        {
            _services.Notifier.Notify("MailBridge", text, NotificationKind.Error);
            if (_services.Agent.Connection != AgentConnection.Connected) Lost();
        }
    }

    [RelayCommand] private Task PauseAllAsync() => ControlAsync(Api.Pause, new ScopeArgs());
    [RelayCommand] private Task ResumeAllAsync() => ControlAsync(Api.Resume, new ScopeArgs());
    [RelayCommand] private Task DeltaNowAsync() => ControlAsync(Api.Delta, new ScopeArgs());

    /// <summary>True the first time the window is closed to the notification area, so the engineer is told once.</summary>
    public bool ShouldShowCloseNotice()
    {
        var ui = _services.UiState.Load();
        if (ui.CloseNoticeShown) return false;
        _services.UiState.Save(ui with { CloseNoticeShown = true });
        CloseNoticeText = CloseNotice;
        return true;
    }

    [RelayCommand] private void DismissCloseNotice() => CloseNoticeText = null;

    /// <summary>Exit from the notification-area menu: confirm, then ask the agent to stop. Returns true when the application should exit.</summary>
    public async Task<bool> ConfirmExitAsync()
    {
        if (!await _services.Dialogs.ConfirmAsync("Exit MailBridge", ExitWarning, "Exit and stop monitoring")) return false;
        if (_services.Agent.Connection == AgentConnection.Connected)
        {
            try { await _services.Agent.CallAsync(Api.Shutdown); }
            catch (Exception ex) when (PageViewModel.Describe(ex) != null) { /* already gone */ }
        }
        return true;
    }
}
