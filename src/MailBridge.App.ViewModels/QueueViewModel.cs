using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using MailBridge.Core;
using MailBridge.Ipc;

namespace MailBridge.App.ViewModels;

public sealed record QueueTab(string Key, string Label, string? State, string? Kind, string? Lane, string Help);

public sealed partial class OperationRow : ObservableObject
{
    public OperationRow(OperationView view, string sourceName, DateTimeOffset now)
    {
        View = view;
        Signature = Format.Signature(view);
        Source = sourceName;
        _age = "";
        _nextAttempt = "";
        Refresh(now);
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
    public string Lane => View.Lane;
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

    public OperationRow Refresh(DateTimeOffset now)
    {
        Age = Format.Span(now - View.Created);
        NextAttempt = View.State == nameof(OperationState.Retryable) ? Format.Until(View.NextAttempt, now) : Format.None;
        return this;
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
    public override string Title => "Migration Queue";

    public IReadOnlyList<QueueTab> Tabs => AllTabs;
    private static readonly IReadOnlyList<QueueTab> AllTabs =
    [
        new("active", "All waiting", "active", null, null, "Everything that is not finished."),
        new("live", "Live", nameof(OperationState.Planned), null, nameof(Lane.Live), "New mail waiting to be copied. Always handled before history."),
        new("historical", "Historical", nameof(OperationState.Planned), null, nameof(Lane.Historical), "Existing mail waiting to be imported."),
        new("move", "Moves", "active", nameof(OperationKind.Move), null, "Destination copies waiting to follow a move at the source."),
        new("retry", "Retry", nameof(OperationState.Retryable), null, null, "Failed attempts that are retried automatically with back-off."),
        new("uncertain", "Uncertain", nameof(OperationState.Uncertain), null, null, "Writes whose outcome is not known (for example the connection dropped). They are reconciled against the mailbox before anything is retried, and cannot be cancelled."),
        new("blocked", "Blocked", nameof(OperationState.Blocked), null, null, "Waiting for an engineer decision or an external fix: an approval, a permission, a missing server feature."),
        new("failed", "Failed", nameof(OperationState.Failed), null, null, "Gave up after the configured number of attempts. Retry them or acknowledge the issue under Errors and Warnings."),
        new("done", "Completed", nameof(OperationState.Verified), null, null, "Finished and confirmed at the destination."),
    ];

    [ObservableProperty] private QueueTab _tab = AllTabs[0];
    [ObservableProperty] private int _offset;
    [ObservableProperty] private long _total;
    [ObservableProperty] private string _pageText = "";
    [ObservableProperty] private bool _showSubjects;
    [ObservableProperty] private bool _showDecidedApprovals;
    [ObservableProperty] private ApprovalRow? _selectedApproval;
    public ObservableCollection<OperationRow> Items { get; } = [];
    public ObservableCollection<ApprovalRow> Approvals { get; } = [];

    public string ApprovalHelp =>
        "Bulk moves, folder restructures and soft-delete batches are never carried out on MailBridge's own authority. Approve or reject each one; a reason is required and recorded.";

    partial void OnTabChanged(QueueTab value) { Offset = 0; _ = RefreshAsync(); }
    partial void OnShowDecidedApprovalsChanged(bool value) => _ = RefreshAsync(background: true);

    protected override async Task LoadCoreAsync()
    {
        var tab = Tab;
        var now = Services.Clock.Now;
        var settings = await Agent.CallAsync<EngineSettings>(Api.SettingsGet);
        var sources = await Agent.CallAsync<List<SourceView>>(Api.SourcesList);
        var page = await Agent.CallAsync<QueuePage>(Api.QueueList, new QueueArgs(tab.State, null, tab.Kind, PageSize, Offset, tab.Lane));
        if (!ReferenceEquals(tab, Tab)) return;
        ShowSubjects = settings.LogSubjects;
        var names = sources.ToDictionary(s => s.Account.Id, s => s.Account.Name);
        var old = Items.ToDictionary(r => r.Id);
        Items.Sync(page.Items.Select(v =>
        {
            old.TryGetValue(v.Id, out var existing);
            if (existing != null && existing.Signature == Format.Signature(v)) return existing.Refresh(now);
            return new OperationRow(v, names.GetValueOrDefault(v.Source, v.Source), now) { IsSelected = existing?.IsSelected ?? false };
        }).ToList());
        Total = page.Total;
        PageText = page.Total == 0 ? "Nothing here." : $"{Offset + 1:N0}–{Offset + page.Items.Count:N0} of {page.Total:N0}";
        var approvals = await Agent.CallAsync<List<ApprovalView>>(Api.ApprovalsList, new ListArgs(!ShowDecidedApprovals));
        var keep = SelectedApproval?.View.Id;
        Approvals.Sync(approvals.Select(ApprovalRow.From).ToList());
        if (keep != null && SelectedApproval?.View.Id != keep) SelectedApproval = Approvals.FirstOrDefault(a => a.View.Id == keep);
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
            Notice = $"{n.Count} operation(s) queued for another attempt.";
        });
    }

    [RelayCommand]
    private async Task RetryAllAsync()
    {
        if (!await Services.Dialogs.ConfirmAsync("Retry all", "Queue every failed and retrying operation for another attempt now?", "Retry all")) return;
        await RunAsync(async () =>
        {
            var n = await Agent.CallAsync<CountResult>(Api.QueueRetry);
            await LoadAsync();
            Notice = $"{n.Count} operation(s) queued for another attempt.";
        });
    }

    [RelayCommand]
    private async Task CancelSelectedAsync()
    {
        var ids = SelectedIds();
        if (ids.Count == 0) { Error = "Tick the operations to cancel."; return; }
        if (!await Services.Dialogs.ConfirmAsync("Cancel operations",
                $"Cancel {ids.Count} selected operation(s)?\n\nThe affected messages are then not migrated by these operations. In-progress and uncertain writes cannot be cancelled: their outcome must first be checked against the mailbox.", "Cancel operations")) return;
        await RunAsync(async () =>
        {
            var n = await Agent.CallAsync<CountResult>(Api.QueueCancel, new IdsArgs(ids));
            await LoadAsync();
            Notice = n.Count == ids.Count ? $"{n.Count} operation(s) cancelled."
                : $"{n.Count} of {ids.Count} operation(s) cancelled. The others are in progress, uncertain or already finished and were left alone.";
        });
    }

    private async Task DecideAsync(bool approve)
    {
        if (SelectedApproval is not { IsPending: true } row) return;
        var reason = await Services.Dialogs.AskReasonAsync(approve ? "Approve" : "Reject",
            $"{row.Kind} for '{row.Set}': {row.Summary}\n\n{row.Items} item(s).\n\n" +
            (approve ? "Approving lets MailBridge carry out exactly this batch." : "Rejecting leaves the destination as it is; the affected items are reported as exceptions.") +
            " Enter the reason; it is recorded in the audit trail.");
        if (reason == null) return;
        await RunAsync(async () =>
        {
            var n = await Agent.CallAsync<CountResult>(Api.ApprovalsDecide, new DecideArgs(row.View.Id, approve, reason));
            await LoadAsync();
            Notice = approve ? $"Approved: {n.Count} operation(s) released." : $"Rejected: {n.Count} operation(s) will not be carried out.";
        });
    }

    [RelayCommand] private Task ApproveAsync() => DecideAsync(true);
    [RelayCommand] private Task RejectAsync() => DecideAsync(false);
}
