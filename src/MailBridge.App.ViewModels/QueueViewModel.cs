using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using MailBridge.Core;
using MailBridge.Engine;
using MailBridge.Ipc;
using MailBridge.Storage;

namespace MailBridge.App.ViewModels;

public sealed record QueueTab(string Key, string Label, string? State, string? Kind, string? Lane, string Help);

/// <summary>
/// What holds the whole queue, one replication set or one mailbox back at the moment. Taken from the engine status,
/// the sets and the mailbox list. Mailboxes: the mailboxes that cannot be written to now, by id, with the state the
/// agent reports for them ("disabled", "auth-required", "quota", "unavailable").
/// </summary>
public sealed record QueueHolds(bool Paused, bool SafetyStop, IReadOnlySet<string> PausedSets, IReadOnlyDictionary<string, string>? Mailboxes = null)
{
    public static readonly QueueHolds None = new(false, false, new HashSet<string>());

    public string? MailboxState(string mailboxId) => Mailboxes != null && Mailboxes.TryGetValue(mailboxId, out var state) ? state : null;
}

public sealed partial class OperationRow : ObservableObject
{
    private QueueHolds _holds;

    public OperationRow(OperationView view, string sourceName, DateTimeOffset now, QueueHolds? holds = null)
    {
        View = view;
        Signature = Format.Signature(view);
        Source = sourceName;
        _holds = holds ?? QueueHolds.None;
        _age = "";
        _nextAttempt = "";
        _nextAction = "";
        Refresh(now, _holds);
    }

    public OperationView View { get; }
    public string Signature { get; }
    public long Id => View.Id;
    public string Kind => View.Kind switch { nameof(OperationKind.Upload) => "Copy", nameof(OperationKind.Move) => "Move", nameof(OperationKind.SoftDelete) => "Soft delete", nameof(OperationKind.SyncFlags) => "Flags", var k => k };
    public string State => View.State switch
    {
        nameof(OperationState.Planned) => "Queued", nameof(OperationState.InFlight) => "In progress", nameof(OperationState.Uncertain) => "Uncertain — being reconciled",
        nameof(OperationState.Verified) => "Done", nameof(OperationState.Retryable) => "Will retry", nameof(OperationState.Blocked) => "Blocked — needs a decision",
        nameof(OperationState.Failed) => "Failed", nameof(OperationState.Cancelled) => "Cancelled", var s => s,
    };
    public string Lane => View.Lane switch { nameof(Core.Lane.Live) => "Live", nameof(Core.Lane.Move) => "Moves", nameof(Core.Lane.Historical) => "Historical", nameof(Core.Lane.Verification) => "Verification", var l => l };
    public string Source { get; }
    public string SourceFolder => View.SourceFolder;
    public string FromPath => View.FromPath ?? "";
    public string ToPath => View.ToPath ?? "";
    public string Size => Format.Bytes(View.Size);
    public int Attempts => View.Attempts;
    public string Reason => View.Error is { Length: > 0 } e ? (View.ErrorClass is { Length: > 0 } c ? $"{c}: {e}" : e) : View.Reason ?? "";
    public string Subject => View.Subject ?? "";
    public string Created => Format.Date(View.Created);

    [ObservableProperty] private bool _isSelected;
    [ObservableProperty] private string _age;
    [ObservableProperty] private string _nextAttempt;
    /// <summary>What happens to this operation next, and when: retried at a time, held by a pause or the safety stop, waiting for an approval or a decision.</summary>
    [ObservableProperty] private string _nextAction;

    public OperationRow Refresh(DateTimeOffset now, QueueHolds? holds = null)
    {
        if (holds != null) _holds = holds;
        Age = Format.Span(now - View.Created);
        NextAttempt = View.State == nameof(OperationState.Retryable) ? Format.Until(View.NextAttempt, now) : Format.None;
        NextAction = Describe(View, _holds, now);
        return this;
    }

    /// <summary>The next step of an operation in words. Everything it says follows from the operation's own state and from what holds the queue.</summary>
    public static string Describe(OperationView v, QueueHolds holds, DateTimeOffset now)
    {
        var reason = v.Reason ?? "";
        switch (v.State)
        {
            case nameof(OperationState.Verified):
                return "Nothing more: finished and confirmed at the destination.";
            case nameof(OperationState.InFlight):
                return "Being written now.";
            case nameof(OperationState.Uncertain):
                return "Checked against the mailbox next, which only reads it. Nothing is retried until the outcome is known." + (holds.Paused ? " Waits while MailBridge is paused." : "");
            case nameof(OperationState.Failed):
                return $"Nothing more by itself: MailBridge gave up after {Format.Plural(v.Attempts, "attempt")}. Retry it, or acknowledge the issue under Errors and Warnings.";
            case nameof(OperationState.Cancelled):
                if (reason.EndsWith("requested again later", StringComparison.Ordinal)) return "Nothing more: the copy was requested again later and has its own operation.";
                if (reason.StartsWith(Store.RejectedByEngineer, StringComparison.Ordinal)) return "Nothing more: the batch was rejected, so the destination stays as it is.";
                if (reason.StartsWith(Store.CancelledByEngineer, StringComparison.Ordinal) || reason.StartsWith(Store.KeptByEngineer, StringComparison.Ordinal))
                    return v.Kind == nameof(OperationKind.Upload)
                        ? "Stays cancelled: the message is not copied and is listed as an exception at cutover. Tick it and choose Retry ticked to undo."
                        : "Stays cancelled: the destination copy stays where it is.";
                return "Nothing more: replaced by a newer plan for the same message.";
            case nameof(OperationState.Blocked):
                if (v.ApprovalId != null) return "Waiting for approval: approve or reject the batch under Approvals below.";
                if (v.ErrorClass is { } cls && ErrorClass.Fixable.Contains(cls)) return "Waiting for a fix outside MailBridge (see Reason). Choose Retry when it is fixed; saving the mapping releases it too.";
                return "Waiting for an engineer's decision: resolve it under Errors and Warnings, Conflicts.";
        }
        // Queued or waiting for another attempt: what holds it, otherwise when it runs.
        if (holds.Paused) return "Held: MailBridge is paused. Continues after Resume.";
        if (holds.PausedSets.Contains(v.SetId)) return "Held: its replication set is paused or disabled. Continues when the set is active again.";
        var mailbox = holds.MailboxState(v.Mailbox);
        if (mailbox == "disabled") return "Held: its Microsoft 365 mailbox is disabled. Continues when the mailbox is enabled under Microsoft 365 Accounts.";
        if (holds.SafetyStop) return "Held by the safety stop: nothing is written to Microsoft 365 until it is switched off in Settings.";
        if (v.State == nameof(OperationState.Retryable))
        {
            var when = v.NextAttempt is { } at && at > now ? $"{Format.Until(at, now)} (at {at.ToLocalTime():t})" : "now";
            if (reason == "mapping is paused") return $"Held: its mapping is paused. Checked again {when}.";
            return v.Error is { Length: > 0 } ? $"Retried {when}; attempt {Format.Count(v.Attempts + 1)}." : $"Tried again {when}.";
        }
        // The mailbox itself is in the way: that is what has to change before this operation can succeed.
        switch (mailbox)
        {
            case "auth-required": return "Waiting for a sign-in: choose Sign in / Reauthenticate for its mailbox under Microsoft 365 Accounts. MailBridge then continues by itself.";
            case "quota": return "Waiting: its Microsoft 365 mailbox is full. Free space or raise the quota; MailBridge tries again by itself.";
            case "unavailable": return "Waiting: its Microsoft 365 mailbox cannot be reached at the moment. MailBridge tries again by itself.";
        }
        return v.Lane switch
        {
            nameof(Core.Lane.Historical) => "Copied in turn: after new mail and moves, and only inside the working hours and power conditions set in Settings.",
            nameof(Core.Lane.Verification) => "Next in line: queued by a reviewed verification, handled with new mail.",
            nameof(Core.Lane.Move) => "Next in line: moves are handled with new mail, before history.",
            _ => "Next in line: new mail is handled before history.",
        };
    }
}

public sealed record ApprovalRow(ApprovalView View, string Kind, string Set, string Created, string Status, string Summary, int Items, string Decided, bool IsPending)
{
    public static ApprovalRow From(ApprovalView v) => new(v,
        v.Kind switch { "bulk-move" => "Bulk move", "folder-restructure" => "Folder restructure", "soft-delete" => "Soft-delete batch", var k => k },
        v.SetName, Format.Date(v.Created),
        v.Status switch { "pending" => "Waiting for a decision", "approved" => "Approved", "rejected" => "Rejected", var s => s },
        v.Summary ?? "", v.Items, v.Decided == null ? Format.None : $"{Format.Date(v.Decided)} by {v.DecidedBy}", v.Status == "pending");
}

/// <summary>The operation ledger as the engine sees it, plus the approvals that hold work back.</summary>
public sealed partial class QueueViewModel(AppServices services) : PageViewModel(services)
{
    public const int PageSize = 200;
    public const string CancelExplanation =
        "A cancelled copy stays cancelled: MailBridge does not plan it again by itself. The message is then not migrated; it is listed as an exception in the cutover result and on reports. " +
        "It can be undone: open the Cancelled tab, tick the operation and choose Retry ticked.";
    public override string Title => "Migration Queue";

    public IReadOnlyList<QueueTab> Tabs => AllTabs;
    private static readonly IReadOnlyList<QueueTab> AllTabs =
    [
        new("active", "All waiting", "active", null, null, "Everything that is not finished."),
        new("live", "Live", nameof(OperationState.Planned), null, nameof(Lane.Live), "New mail waiting to be copied. Always handled before history."),
        new("historical", "Historical", nameof(OperationState.Planned), null, nameof(Lane.Historical), "Existing mail waiting to be imported."),
        new("move", "Moves", "active", nameof(OperationKind.Move), null, "Destination copies waiting to follow a move at the source."),
        new("retry", "Retry", nameof(OperationState.Retryable), null, null, "Attempts that are tried again automatically: after a failure with a growing delay, or after a short wait for something to settle."),
        new("verification", "Verification", "active", null, nameof(Lane.Verification), "Copies queued by 'Queue confirmed missing' after a reviewed verification. They are handled with new mail."),
        new("uncertain", "Uncertain", nameof(OperationState.Uncertain), null, null, "Writes whose outcome is not known (for example the connection dropped). They are reconciled against the mailbox before anything is retried, and cannot be cancelled."),
        new("blocked", "Blocked", nameof(OperationState.Blocked), null, null, "Waiting for an approval, for an engineer's decision or for a fix outside MailBridge: a permission, a missing folder, a missing server feature."),
        new("failed", "Failed", nameof(OperationState.Failed), null, null, "Gave up after the configured number of attempts. Retry them or acknowledge the issue under Errors and Warnings."),
        new("cancelled", "Cancelled", nameof(OperationState.Cancelled), null, null, "Cancelled by an engineer, rejected with a batch, or replaced by a newer plan. " + CancelExplanation),
        new("done", "Completed", nameof(OperationState.Verified), null, null, "Finished and confirmed at the destination."),
    ];

    [ObservableProperty] private QueueTab _tab = AllTabs[0];
    [ObservableProperty] private int _offset;
    [ObservableProperty] private long _total;
    [ObservableProperty] private string _pageText = "";
    [ObservableProperty] private bool _showSubjects;
    [ObservableProperty] private bool _showDecidedApprovals;
    [ObservableProperty] private ApprovalRow? _selectedApproval;
    /// <summary>Said above the list while everything in it is held: paused, or the safety stop.</summary>
    [ObservableProperty] private string _holdText = "";
    public ObservableCollection<OperationRow> Items { get; } = [];
    public ObservableCollection<ApprovalRow> Approvals { get; } = [];

    public string ApprovalHelp =>
        "Bulk moves, folder restructures and soft-delete batches are never carried out on MailBridge's own authority. Approve or reject each one; a reason is required and recorded.";

    partial void OnTabChanged(QueueTab value)
    {
        // A list reports "nothing selected" as null: that means the first tab.
        if (value == null) { Tab = AllTabs[0]; return; }
        Offset = 0;
        _ = RefreshAsync();
    }

    partial void OnShowDecidedApprovalsChanged(bool value) => _ = RefreshAsync(background: true);

    protected override async Task LoadCoreAsync()
    {
        var tab = Tab;
        var now = Services.Clock.Now;
        var settings = await Agent.CallAsync<EngineSettings>(Api.SettingsGet);
        var sources = await Agent.CallAsync<List<SourceView>>(Api.SourcesList);
        var status = await Agent.CallAsync<EngineStatus>(Api.Status);
        var sets = await Agent.CallAsync<List<SetView>>(Api.SetsList);
        var mailboxes = await Agent.CallAsync<List<MailboxView>>(Api.MailboxesList);
        var page = await Agent.CallAsync<QueuePage>(Api.QueueList, new QueueArgs(tab.State, null, tab.Kind, PageSize, Offset, tab.Lane));
        if (!ReferenceEquals(tab, Tab)) return;
        ShowSubjects = settings.LogSubjects;
        var holds = new QueueHolds(status.Paused, status.SafetyStop, sets.Where(s => s.Set.Paused || !s.Set.Enabled).Select(s => s.Set.Id).ToHashSet(),
            mailboxes.Where(m => !m.Mailbox.Enabled || m.State is "auth-required" or "quota" or "unavailable").ToDictionary(m => m.Mailbox.Id, m => m.Mailbox.Enabled ? m.State : "disabled"));
        HoldText = status.Paused ? "MailBridge is paused: nothing in the queue is carried out until Resume."
            : status.SafetyStop ? "The safety stop is on: every write to Microsoft 365 is halted, so queued operations wait. Scanning continues and uncertain writes are still checked."
            : "";
        var names = sources.ToDictionary(s => s.Account.Id, s => s.Account.Name);
        var old = Items.ToDictionary(r => r.Id);
        Items.Sync(page.Items.Select(v =>
        {
            old.TryGetValue(v.Id, out var existing);
            if (existing != null && existing.Signature == Format.Signature(v)) return existing.Refresh(now, holds);
            return new OperationRow(v, names.GetValueOrDefault(v.Source, v.Source), now, holds) { IsSelected = existing?.IsSelected ?? false };
        }).ToList());
        Total = page.Total;
        PageText = page.Total == 0 ? "Nothing here." : $"{Offset + 1:N0}–{Offset + page.Items.Count:N0} of {page.Total:N0}";
        var approvals = await Agent.CallAsync<List<ApprovalView>>(Api.ApprovalsList, new ListArgs(!ShowDecidedApprovals));
        var keep = SelectedApproval?.View.Id;
        Approvals.Sync(approvals.Select(ApprovalRow.From).ToList());
        if (keep != null) SelectedApproval = Approvals.FirstOrDefault(a => a.View.Id == keep);
    }

    [RelayCommand]
    private Task NextPageAsync() { if (Offset + PageSize < Total) Offset += PageSize; return RefreshAsync(); }

    [RelayCommand]
    private Task PreviousPageAsync() { Offset = Math.Max(0, Offset - PageSize); return RefreshAsync(); }

    [RelayCommand] private void SelectAll() { foreach (var r in Items) r.IsSelected = true; }
    [RelayCommand] private void SelectNone() { foreach (var r in Items) r.IsSelected = false; }

    private List<long> SelectedIds() => Items.Where(r => r.IsSelected).Select(r => r.Id).ToList();

    [RelayCommand]
    private async Task RetrySelectedAsync()
    {
        var ids = SelectedIds();
        if (ids.Count == 0) { Error = "Tick the operations to retry."; return; }
        await RunAsync(async () =>
        {
            var n = await Agent.CallAsync<CountResult>(Api.QueueRetry, new IdsArgs(ids));
            await LoadAsync();
            Notice = $"{Format.Plural(n.Count, "operation")} queued for another attempt. A copy that an engineer had cancelled is requested again.";
        });
    }

    [RelayCommand]
    private async Task RetryAllAsync()
    {
        if (!await Services.Dialogs.ConfirmAsync("Retry all", "Queue every failed and retrying operation for another attempt now?\n\nCancelled operations are not included: tick those on the Cancelled tab and choose Retry ticked.", "Retry all")) return;
        await RunAsync(async () =>
        {
            var n = await Agent.CallAsync<CountResult>(Api.QueueRetry);
            await LoadAsync();
            Notice = $"{Format.Plural(n.Count, "operation")} queued for another attempt.";
        });
    }

    [RelayCommand]
    private async Task CancelSelectedAsync()
    {
        var ids = SelectedIds();
        if (ids.Count == 0) { Error = "Tick the operations to cancel."; return; }
        if (!await Services.Dialogs.ConfirmAsync("Cancel operations",
                $"Cancel {Format.Plural(ids.Count, "ticked operation")}?\n\n{CancelExplanation}\n\n" +
                "In-progress and uncertain writes cannot be cancelled: their outcome must first be checked against the mailbox.", "Cancel operations")) return;
        await RunAsync(async () =>
        {
            var n = await Agent.CallAsync<CountResult>(Api.QueueCancel, new IdsArgs(ids));
            await LoadAsync();
            Notice = (n.Count == ids.Count ? $"{Format.Plural(n.Count, "operation")} cancelled."
                : $"{n.Count} of {Format.Plural(ids.Count, "operation")} cancelled. The others are in progress, uncertain or already finished and were left alone.")
                + " Cancelled copies stay cancelled and count as exceptions at cutover; Retry ticked on the Cancelled tab undoes it.";
        });
    }

    private async Task DecideAsync(bool approve)
    {
        if (SelectedApproval is not { IsPending: true } row) return;
        var reason = await Services.Dialogs.AskReasonAsync(approve ? "Approve" : "Reject",
            $"{row.Kind} for '{row.Set}': {row.Summary}\n\n{Format.Plural(row.Items, "item")}.\n\n" +
            (approve ? "Approving lets MailBridge carry out exactly this batch." : "Rejecting leaves the destination as it is; the affected items are reported as exceptions.") +
            " Enter the reason; it is recorded in the audit trail.");
        if (reason == null) return;
        await RunAsync(async () =>
        {
            var n = await Agent.CallAsync<CountResult>(Api.ApprovalsDecide, new DecideArgs(row.View.Id, approve, reason));
            await LoadAsync();
            Notice = approve ? $"Approved: {Format.Plural(n.Count, "operation")} released." : $"Rejected: {Format.Plural(n.Count, "operation")} will not be carried out.";
        });
    }

    [RelayCommand] private Task ApproveAsync() => DecideAsync(true);
    [RelayCommand] private Task RejectAsync() => DecideAsync(false);
}
