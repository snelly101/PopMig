using System.Collections.ObjectModel;
using System.Text;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using MailBridge.Core;
using MailBridge.Ipc;
using MailBridge.Storage;

namespace MailBridge.App.ViewModels;

public sealed record ActivityItem(long Id, string At, string Account, string Folder, string Action, string Outcome, string Duration, string Size, string Subject, string Detail);

/// <summary>What the engine did, newest first. Subjects appear only when subject logging was switched on.</summary>
public sealed partial class ActivityViewModel(AppServices services) : PageViewModel(services)
{
    public const string All = "All";
    public override string Title => "Live Activity";

    public IReadOnlyList<Choice<int>> Ranges { get; } = [new(60, "Last hour"), new(1440, "Last 24 hours"), new(10080, "Last 7 days"), new(0, "Everything kept")];
    [ObservableProperty] private int _rangeMinutes = 1440;
    [ObservableProperty] private string _account = All;
    [ObservableProperty] private string _action = All;
    [ObservableProperty] private string _outcome = All;
    /// <summary>A source or destination folder path. Empty shows every folder.</summary>
    [ObservableProperty] private string _folder = "";
    [ObservableProperty] private bool _showSubjects;
    [ObservableProperty] private string _summary = "";
    public ObservableCollection<string> Accounts { get; } = [All];
    public ObservableCollection<string> Actions { get; } =
        [All, "upload", "move", "soft-delete", "duplicate-skip", "move-detected", "scan", "verify", "folder-created", "folder-discovered", "folder-renamed", "folder-missing", "gap-detected", "recovery"];
    public ObservableCollection<string> Outcomes { get; } = [All, "done", "matched", "observed", "complete", "partial", "clean", "discrepancies"];
    public ObservableCollection<ActivityItem> Items { get; } = [];

    public string SubjectNote => ShowSubjects
        ? "Subject logging is on (Settings). Subjects are shown for entries recorded while it was on."
        : "Message subjects are not recorded. They can be switched on in Settings; consider the privacy of the mailbox owner first.";

    public string FolderHelp =>
        "Type a folder path, for example Customers/ABC Ltd. Entries are shown when they concern that folder or one beneath it, at the source or in Microsoft 365. Letter case is ignored.";

    partial void OnRangeMinutesChanged(int value) => _ = RefreshAsync();

    // A drop-down whose list is being refilled reports "nothing selected" as null. That means "All".
    partial void OnAccountChanged(string value)
    {
        if (value == null) { Account = All; return; }
        _ = RefreshAsync();
    }

    partial void OnActionChanged(string value)
    {
        if (value == null) { Action = All; return; }
        _ = RefreshAsync();
    }

    partial void OnOutcomeChanged(string value)
    {
        if (value == null) { Outcome = All; return; }
        _ = RefreshAsync();
    }

    partial void OnFolderChanged(string value)
    {
        if (value == null) { Folder = ""; return; }
        _ = RefreshAsync();
    }
    partial void OnShowSubjectsChanged(bool value) => OnPropertyChanged(nameof(SubjectNote));

    private static string? Filter(string? value) => string.IsNullOrWhiteSpace(value) || value == All ? null : value;

    protected override async Task LoadCoreAsync()
    {
        var settings = await Agent.CallAsync<EngineSettings>(Api.SettingsGet);
        ShowSubjects = settings.LogSubjects;
        var sources = await Agent.CallAsync<List<SourceView>>(Api.SourcesList);
        var listsChanged = false;
        foreach (var name in sources.Select(s => s.Account.Name)) if (!Accounts.Contains(name)) { Accounts.Add(name); listsChanged = true; }
        DateTimeOffset? since = RangeMinutes > 0 ? Services.Clock.Now.AddMinutes(-RangeMinutes) : null;
        var folder = Folder.Trim();
        var rows = await Agent.CallAsync<List<ActivityRow>>(Api.ActivityList, new ActivityArgs(1000, since, Filter(Account), Filter(Action), Filter(Outcome), folder.Length > 0 ? folder : null));
        foreach (var a in rows.Select(r => r.Action).Distinct()) if (!Actions.Contains(a)) { Actions.Add(a); listsChanged = true; }
        foreach (var o in rows.Select(r => r.Outcome).Distinct()) if (!Outcomes.Contains(o)) { Outcomes.Add(o); listsChanged = true; }
        if (listsChanged)
        {
            // The lists grew: let the drop-downs select their value again.
            OnPropertyChanged(nameof(Account)); OnPropertyChanged(nameof(Action)); OnPropertyChanged(nameof(Outcome));
        }
        Items.Sync(rows.Select(r => new ActivityItem(r.Id, Format.DateSeconds(r.At), r.Account ?? "", r.Folder ?? "", r.Action, r.Outcome, Format.Duration(r.DurationMs),
            Format.Bytes(r.Size), settings.LogSubjects ? r.Subject ?? "" : "", r.Detail ?? "")).ToList());
        Summary = rows.Count == 0 ? "No activity matches these filters." : rows.Count >= 1000 ? "Showing the newest 1,000 entries; narrow the filters to see older ones." : Format.Plural(rows.Count, "entry", "entries") + ".";
    }

    [RelayCommand]
    private void ClearFilters() { Account = All; Action = All; Outcome = All; Folder = ""; }
}

public sealed partial class IssueItem : ObservableObject
{
    public const string AcceptedText = "Accepted exception — not migrated";

    public IssueItem(IssueRow row)
    {
        Row = row;
        Signature = Format.Signature(row);
    }

    public IssueRow Row { get; }
    public string Signature { get; }
    public long Id => Row.Id;
    public string Code => Row.Code;
    public string Severity => Format.Severity(Row.Severity);
    public string SeverityKey => Row.Severity.ToString();
    /// <summary>An acknowledged issue is an accepted exception; it is never presented as a success.</summary>
    public string Status => Row.Resolved ? "Resolved" : Row.Acknowledged ? AcceptedText : "Open";
    public bool IsOpen => !Row.Resolved && !Row.Acknowledged;
    public bool CanRetry => Row.OperationId != null && !Row.Resolved;
    public string Scope => Row.Scope;
    public string Message => Row.Message;
    public string Remediation => Row.Remediation ?? "";
    public int Occurrences => Row.Occurrences;
    public string FirstSeen => Format.Date(Row.At);
    public string LastSeen => Format.Date(Row.LastAt);
    public string AckReason => Row.AckReason ?? "";
    [ObservableProperty] private bool _isSelected;
}

public sealed record IssueGroup(string Code, IssueSeverity Severity, string SeverityText, int Issues, int Open, int Accepted, long Occurrences, string Message, string Remediation);

public sealed record ConflictItem(ConflictRow Row, string Kind, string Summary, string Detail, string Created, string Status, bool IsOpen, bool IsApproval)
{
    public bool CanResolve => IsOpen && !IsApproval;

    public static ConflictItem From(ConflictRow c)
    {
        var approval = c.Kind is ConflictKind.BulkChangeApproval or ConflictKind.SoftDeleteApproval or ConflictKind.FolderRestructure;
        var kind = c.Kind switch
        {
            ConflictKind.AmbiguousMove => "Ambiguous move", ConflictKind.UncertainMatch => "Uncertain duplicate match", ConflictKind.DestinationChanged => "Destination changed by someone else",
            ConflictKind.CrossMailboxMove => "Move between mailboxes", ConflictKind.UncertainWrite => "Uncertain write", ConflictKind.BulkChangeApproval => "Bulk change approval",
            ConflictKind.SoftDeleteApproval => "Soft-delete approval", ConflictKind.FolderRestructure => "Folder restructure approval", _ => c.Kind.ToString(),
        };
        var status = c.Status switch
        {
            ConflictStatus.Open => approval ? "Open — decide under Migration Queue, Approvals" : "Open",
            ConflictStatus.Acknowledged => "Accepted exception" + (c.Reason is { Length: > 0 } r ? $" — {r}" : ""),
            _ => "Resolved" + (c.Resolution is { Length: > 0 } r ? $" ({r})" : ""),
        };
        return new(c, kind, c.Summary, c.Detail ?? "", Format.Date(c.Created), status, c.Status == ConflictStatus.Open, approval);
    }
}

/// <summary>Issues grouped by cause, and conflicts. Acknowledging accepts an exception; it never turns it into a success.</summary>
public sealed partial class IssuesViewModel(AppServices services) : PageViewModel(services)
{
    public override string Title => "Errors and Warnings";

    private List<IssueItem> _all = [];
    public ObservableCollection<IssueGroup> Groups { get; } = [];
    public ObservableCollection<IssueItem> Items { get; } = [];
    public ObservableCollection<ConflictItem> Conflicts { get; } = [];
    [ObservableProperty] private IssueGroup? _selectedGroup;
    [ObservableProperty] private ConflictItem? _selectedConflict;
    [ObservableProperty] private bool _showResolved;
    [ObservableProperty] private string _summary = "";

    public string AcknowledgeHelp =>
        "Acknowledge records that an engineer accepts the exception, with a reason. The item stays listed as '" + IssueItem.AcceptedText +
        "' and counts as an acknowledged exception in the cutover result. It is never shown as migrated.";
    public string ConflictHelp =>
        "Resolve as copy: treat the held message as an independent copy and upload it. Keep both: change nothing at the destination and record the exception. Neither removes anything.";

    partial void OnSelectedGroupChanged(IssueGroup? value) => ShowItems();
    partial void OnShowResolvedChanged(bool value) => _ = RefreshAsync(background: true);

    protected override async Task LoadCoreAsync()
    {
        // Everything is fetched so that accepted exceptions stay visible; resolved ones are hidden unless asked for.
        var issues = await Agent.CallAsync<List<IssueRow>>(Api.IssuesList, new ListArgs(!ShowResolved, 5000));
        var old = _all.ToDictionary(i => i.Id);
        _all = issues.Select(r =>
        {
            old.TryGetValue(r.Id, out var existing);
            return existing != null && existing.Signature == Format.Signature(r) ? existing : new IssueItem(r) { IsSelected = existing?.IsSelected ?? false };
        }).ToList();
        var keep = SelectedGroup?.Code;
        Groups.Sync(_all.GroupBy(i => i.Code).Select(g =>
        {
            var worst = g.MaxBy(i => i.Row.Severity)!;
            return new IssueGroup(g.Key, worst.Row.Severity, Format.Severity(worst.Row.Severity), g.Count(), g.Count(i => i.IsOpen), g.Count(i => i.Row.Acknowledged && !i.Row.Resolved),
                g.Sum(i => (long)i.Occurrences), worst.Message, worst.Remediation);
        }).OrderByDescending(g => g.Severity).ThenByDescending(g => g.Open).ThenBy(g => g.Code, StringComparer.Ordinal).ToList());
        if (keep != null && SelectedGroup?.Code != keep) SelectedGroup = Groups.FirstOrDefault(g => g.Code == keep);
        ShowItems();
        var conflicts = await Agent.CallAsync<List<ConflictRow>>(Api.ConflictsList, new ListArgs(false, 2000));
        var keepConflict = SelectedConflict?.Row.Id;
        Conflicts.Sync(conflicts.Where(c => ShowResolved || c.Status != ConflictStatus.Resolved).Select(ConflictItem.From).ToList());
        if (keepConflict != null && SelectedConflict?.Row.Id != keepConflict) SelectedConflict = Conflicts.FirstOrDefault(c => c.Row.Id == keepConflict);
        var open = _all.Count(i => i.IsOpen);
        var accepted = _all.Count(i => i.Row.Acknowledged && !i.Row.Resolved);
        var openConflicts = Conflicts.Count(c => c.IsOpen);
        Summary = $"{open} open, {Format.Plural(accepted, "accepted exception")} (not migrated), {Format.Plural(openConflicts, "open conflict")}.";
    }

    private void ShowItems() => Items.Sync(_all.Where(i => SelectedGroup == null || i.Code == SelectedGroup.Code).ToList());

    [RelayCommand] private void ShowAllGroups() => SelectedGroup = null;

    private List<IssueItem> Ticked() => Items.Where(i => i.IsSelected).ToList();

    [RelayCommand]
    private async Task RetrySelectedAsync()
    {
        var ticked = Ticked();
        var ids = ticked.Where(i => i.CanRetry).Select(i => i.Row.OperationId!.Value).Distinct().ToList();
        if (ticked.Count == 0) { Error = "Tick the issues to retry."; return; }
        if (ids.Count == 0) { Error = "The ticked issues are not tied to a failed operation, so there is nothing to retry. Fix the cause described under Remediation; MailBridge then continues by itself."; return; }
        await RunAsync(async () =>
        {
            var n = await Agent.CallAsync<CountResult>(Api.QueueRetry, new IdsArgs(ids));
            await LoadAsync();
            Notice = $"{Format.Plural(n.Count, "operation")} queued for another attempt.";
        });
    }

    [RelayCommand]
    private Task RetryAllAsync() => RunAsync(async () =>
    {
        var n = await Agent.CallAsync<CountResult>(Api.QueueRetry);
        await LoadAsync();
        Notice = $"{Format.Plural(n.Count, "failed or retrying operation")} queued for another attempt.";
    });

    [RelayCommand]
    private async Task AcknowledgeAsync()
    {
        var ticked = Ticked().Where(i => i.IsOpen).ToList();
        if (ticked.Count == 0) { Error = "Tick the open issues to acknowledge."; return; }
        var reason = await Services.Dialogs.AskReasonAsync("Acknowledge as accepted exception",
            $"{Format.Plural(ticked.Count, "issue")} will be recorded as {Format.Word(ticked.Count, "an accepted exception", "accepted exceptions")}. The affected mail is NOT migrated and stays reported as such.\n\nEnter the reason; it is recorded in the audit trail and printed on reports.");
        if (reason == null) return;
        await RunAsync(async () =>
        {
            foreach (var i in ticked) await Agent.CallAsync(Api.IssuesAcknowledge, new AcknowledgeArgs(i.Id, reason));
            await LoadAsync();
            Notice = $"{Format.Plural(ticked.Count, "issue")} recorded as {Format.Word(ticked.Count, "an accepted exception", "accepted exceptions")} — not migrated.";
        });
    }

    /// <summary>
    /// The CSV text of what is listed, written with the same formula-safe CSV code as the reports
    /// (<see cref="CsvText"/>): a cell that a spreadsheet would treat as a formula is neutralised.
    /// </summary>
    public string BuildCsv() => CsvText.Document(
        new[] { new string?[] { "Code", "Severity", "Status", "First seen", "Last seen", "Occurrences", "Scope", "Message", "Remediation", "Acknowledgement reason" } }
            .Concat(_all.Select(i => new string?[] { i.Code, i.Severity, i.Status, i.FirstSeen, i.LastSeen, i.Occurrences.ToString(System.Globalization.CultureInfo.InvariantCulture), i.Scope, i.Message, i.Remediation, i.AckReason })));

    [RelayCommand]
    private async Task ExportCsvAsync()
    {
        var path = Services.Files.SaveFile("Export errors and warnings", "CSV files (*.csv)|*.csv", $"MailBridge-issues-{Services.Clock.Now:yyyyMMdd-HHmm}.csv");
        if (path == null) return;
        await RunAsync(async () =>
        {
            await File.WriteAllTextAsync(path, BuildCsv(), new UTF8Encoding(true));
            Notice = $"{Format.Plural(_all.Count, "issue")} exported to {path}";
        });
    }

    private async Task ResolveAsync(string resolution, string title, string explanation)
    {
        if (SelectedConflict is not { CanResolve: true } c) return;
        var reason = await Services.Dialogs.AskReasonAsync(title, $"{c.Kind}: {c.Summary}\n\n{explanation}\n\nEnter the reason; it is recorded in the audit trail.");
        if (reason == null) return;
        await RunAsync(async () =>
        {
            await Agent.CallAsync(Api.ConflictsResolve, new ResolveArgs(c.Row.Id, resolution, reason));
            await LoadAsync();
            Notice = "The conflict was closed and the decision recorded.";
        });
    }

    [RelayCommand]
    private Task ResolveAsCopyAsync() => ResolveAsync("copy", "Resolve as copy", "The held message is treated as an independent copy and is uploaded to its mapped folder. Nothing is moved or removed.");

    [RelayCommand]
    private Task KeepBothAsync() => ResolveAsync("dismiss", "Keep both", "Nothing is changed in Microsoft 365: both copies stay where they are and the exception is recorded.");
}
