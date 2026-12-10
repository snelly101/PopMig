using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using MailBridge.Engine;
using MailBridge.Ipc;

namespace MailBridge.App.ViewModels;

public sealed record AccountHealthRow(string Id, string Name, string Kind, string Address, string StateKey, string State, string LastSuccess, string? LastError, string Volume);

public sealed record MappingProgressRow(string MappingId, string Set, string Source, string Target, string Scope, string Policy, bool Paused, string State,
    long InScope, long Done, long Pending, long Failed, long Excluded, double Percent, string PercentText, string Bytes)
{
    /// <summary>Second line under the source: which replication set, and which part of the history.</summary>
    public string Detail => $"{Set} · {Scope}";
    public string ProgressText => $"{Format.Count(Done)} of {Format.Count(InScope)} ({PercentText})";
}

public sealed record Tile(string Label, string Value, string Hint);

/// <summary>The overview. Every figure comes from the engine status; nothing is estimated here.</summary>
public sealed partial class DashboardViewModel(AppServices services, Func<string, Task> navigate, Func<Task> refreshStatus) : PageViewModel(services)
{
    public override string Title => "Dashboard";

    [ObservableProperty] private StatusSummary _summary = StatusSummary.From(null, AgentConnection.Connecting, null);
    [ObservableProperty] private bool _hasStatus;
    [ObservableProperty] private bool _isPaused;
    [ObservableProperty] private string _lastScan = Format.None;
    [ObservableProperty] private string _oldestScan = Format.None;
    [ObservableProperty] private string _lastVerification = Format.None;
    [ObservableProperty] private string _readiness = "Not ready";
    [ObservableProperty] private string _readinessKey = "NotReady";
    [ObservableProperty] private string _readinessCaption = "";

    public ObservableCollection<AccountHealthRow> Sources { get; } = [];
    public ObservableCollection<AccountHealthRow> Targets { get; } = [];
    public ObservableCollection<MappingProgressRow> Mappings { get; } = [];
    public ObservableCollection<Tile> Tiles { get; } = [];
    public ObservableCollection<string> ReadinessReasons { get; } = [];

    public string MonitoringExplanation => StatusSummary.UnavailableExplanation;

    protected override Task LoadCoreAsync() => refreshStatus();

    public void Apply(EngineStatus? s, StatusSummary summary, DateTimeOffset now)
    {
        Summary = summary;
        HasStatus = s != null;
        if (s == null) return;
        IsPaused = s.Paused;
        LastScan = s.LastSuccessfulScan == null ? "No complete scan yet" : $"{Format.Date(s.LastSuccessfulScan)} ({Format.Age(s.LastSuccessfulScan, now)})";
        OldestScan = s.OldestFolderScan == null ? Format.None : $"{Format.Date(s.OldestFolderScan)} ({Format.Age(s.OldestFolderScan, now)})";
        LastVerification = s.LastVerification == null ? "Never run"
            : Format.Date(s.LastVerification) + (s.LastVerificationClean == true ? " — no discrepancies" : " — discrepancies reported");
        Readiness = Format.Readiness(s.CutoverReadiness);
        ReadinessKey = s.CutoverReadiness;
        ReadinessCaption = s.CutoverReadiness switch
        {
            "Ready" => "Nothing is unresolved and the last full verification is clean and current.",
            "ReadyWithAcknowledgedExceptions" => "Everything else is complete; these exceptions were accepted by an engineer and are not migrated:",
            _ => "Cutover is not safe yet because:",
        };
        ReadinessReasons.Sync(s.CutoverReasons);

        Sources.Sync(s.Sources.Select(a => Row(a, $"{Format.Plural(a.Folders, "folder")}, {Format.Plural(a.Items, "item")}")).ToList());
        Targets.Sync(s.Targets.Select(a => Row(a, $"{Format.Plural(a.Items, "migrated item")} in {Format.Plural(a.Folders, "folder")}")).ToList());
        Mappings.Sync(s.Mappings.Select(m =>
        {
            var pct = m.InScope == 0 ? (m.Pending == 0 ? 100.0 : 0) : Math.Min(100, m.Done * 100.0 / m.InScope);
            var state = m.Paused ? "Paused" : m.Failed > 0 ? "Has failures" : m.Pending > 0 ? "In progress" : "Done so far";
            return new MappingProgressRow(m.MappingId, m.SetName, $"{m.Source} / {m.SourcePath}", $"{m.Target} / {m.TargetPath}", m.Scope, Format.Policy(m.Policy), m.Paused, state,
                m.InScope, m.Done, m.Pending, m.Failed, m.Excluded, pct, $"{pct:0}%", Format.Bytes(m.Bytes));
        }).ToList());

        var queued = s.QueueLive + s.QueueHistorical + s.QueueMoves + s.QueueRetry;
        Tiles.Sync(
        [
            new("Active mappings", Format.Count(s.ActiveMappings), $"of {Format.Count(s.Mappings.Count)} mapped"),
            new("Items tracked", Format.Count(s.ItemsTracked), "source occurrences in scope"),
            new("Copied", Format.Count(s.Copied), Format.Bytes(s.BytesCopied) + (s.WithoutDestinationCopy > 0 ? $"; {Format.Count(s.WithoutDestinationCopy)} in scope not copied yet" : "")),
            new("Moves followed", Format.Count(s.Moved), $"{Format.Count(s.QueueMoves)} pending"),
            new("Duplicates skipped", Format.Count(s.DuplicatesSkipped), $"{Format.Count(s.IntentionalCopies)} intentional copies kept"),
            new("Queue", Format.Count(queued), $"{Format.Count(s.QueueLive)} live, {Format.Count(s.QueueHistorical)} history, {Format.Count(s.QueueRetry)} retrying"
                + (s.AwaitingQueueSpace > 0 ? $"; {Format.Count(s.AwaitingQueueSpace)} more waiting for room in the queue" : "")),
            new("Speed", s.ItemsPerMinute <= 0 ? Format.None : $"{s.ItemsPerMinute:0.#} items/min", Format.Rate(s.BytesPerSecond)),
            new("Estimated time left", Format.Eta(s.EtaMinutes), s.EtaMinutes == null ? "no estimate while nothing is queued or moving" : "at the current speed"),
            new("Failures", Format.Count(s.Failed), $"{Format.Count(s.OpenErrors)} errors, {Format.Count(s.OpenWarnings)} warnings open"),
            new("Conflicts", Format.Count(s.OpenConflicts), $"{Format.Count(s.QueueBlocked)} blocked, {Format.Count(s.QueueUncertain)} uncertain"),
            new("Being correlated", Format.Count(s.AwaitingCorrelation), $"{Format.Count(s.Ambiguous)} ambiguous"),
            new("Oldest queued", s.OldestQueued == null ? Format.None : Format.Age(s.OldestQueued, now), "age of the oldest waiting operation"),
        ]);
    }

    private static AccountHealthRow Row(AccountHealth a, string volume) =>
        new(a.Id, a.Name, Format.Kind(a.Kind), a.Address, a.State, Format.AccountState(a.State), Format.Date(a.LastSuccess), a.LastError, volume);

    [RelayCommand]
    private Task StartAsync() => RunAsync(async () =>
    {
        await Agent.CallAsync(Api.Resume, new ScopeArgs());
        await refreshStatus();
        Notice = "Migration is running. MailBridge keeps monitoring while this computer is on and you are signed in.";
    });

    [RelayCommand]
    private Task PauseAsync() => RunAsync(async () =>
    {
        await Agent.CallAsync(Api.Pause, new ScopeArgs());
        await refreshStatus();
        Notice = "Paused. Nothing is scanned, copied or moved until you choose Start / Resume.";
    });

    [RelayCommand]
    private Task DeltaAsync() => RunAsync(async () =>
    {
        var n = await Agent.CallAsync<CountResult>(Api.Delta, new ScopeArgs());
        Notice = $"Delta requested: {Format.Plural(n.Count, "folder")} will be rescanned now.";
    });

    public const string VerifyToolTip = "Runs a standard verification of all mappings of all replication sets, whatever level or scope was last chosen on the Verification page, and shows the result there.";
    public string VerifyToolTipText => VerifyToolTip;

    /// <summary>Opens Verification and Reports and runs a standard verification of everything, as the button's tooltip says.</summary>
    [RelayCommand]
    private Task VerifyAsync() => navigate("verification:run");

    [RelayCommand]
    private Task ExportReportAsync() => RunAsync(async () =>
    {
        var result = await Agent.CallAsync<PathResult>(Api.ReportExport, new ReportArgs("pdf", "", "summary", true));
        Notice = $"Redacted summary report saved to {result.Path}";
        Services.Shell.Open(Format.FolderOf(result.Path));
    });

    [RelayCommand]
    private Task OpenAsync(string page) => navigate(page);
}
