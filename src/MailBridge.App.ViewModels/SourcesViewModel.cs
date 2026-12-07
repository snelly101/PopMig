using System.Collections.ObjectModel;
using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using MailBridge.Core;
using MailBridge.Ipc;

namespace MailBridge.App.ViewModels;

public sealed record SourceRow(SourceView View, string Name, string Kind, string Address, string StateKey, string State, string LastSuccess, string? LastError,
    int MappingCount, string Warnings, bool Enabled, string PasswordState)
{
    public string Id => View.Account.Id;

    public static SourceRow From(SourceView v)
    {
        var network = v.Account.Kind is SourceKind.Imap or SourceKind.Pop3;
        return new(v, v.Account.Name, Format.Kind(v.Account.Kind), v.Account.Address, v.Account.Enabled ? v.State : "disabled",
            Format.AccountState(v.Account.Enabled ? v.State : "disabled"), Format.Date(v.LastSuccess), v.LastError, v.MappingCount,
            string.Join(" ", v.Warnings), v.Account.Enabled, !network ? "Not needed" : v.HasSecret ? "Stored (protected)" : "Not entered");
    }
}

public sealed record DiscoveredRow(DiscoveredSource Source, string Name, string Address, string Detail, string Warnings);

/// <summary>
/// Add/edit form of one source account. The password is never a property of this object: the view hands it
/// to <see cref="SourcesViewModel.SaveAsync"/> at the moment of saving and clears its box.
/// </summary>
public sealed partial class SourceEditorViewModel : ObservableObject
{
    private readonly SourceAccount? _original;

    public SourceEditorViewModel(SourceKind kind, SourceView? existing = null)
    {
        Kind = kind;
        _original = existing?.Account;
        HasSecret = existing?.HasSecret ?? false;
        Warnings = existing == null ? "" : string.Join(" ", existing.Warnings);
        _port = kind == SourceKind.Pop3 ? "995" : "993";
        if (_original is { } a)
        {
            _name = a.Name; _address = a.Address; _enabled = a.Enabled;
            _host = a.Setting("host"); _port = a.Setting("port", _port); _user = a.Setting("user");
            _security = a.Setting("security", "tls").Equals("starttls", StringComparison.OrdinalIgnoreCase) ? "STARTTLS" : "TLS";
            _checkRevocation = !a.Setting("checkRevocation", "true").Equals("false", StringComparison.OrdinalIgnoreCase);
            _pstPath = a.Setting("path");
            OutlookDetail = a.Setting("storeFile") is { Length: > 0 } f ? f : a.Setting("profile");
        }
    }

    public SourceKind Kind { get; }
    public string KindText => Format.Kind(Kind);
    public bool IsNew => _original == null;
    public string Heading => (IsNew ? "Add " : "Edit ") + KindText + " account";
    public bool IsNetwork => Kind is SourceKind.Imap or SourceKind.Pop3;
    public bool IsPst => Kind == SourceKind.Pst;
    public bool IsOutlook => Kind == SourceKind.Outlook;
    public bool ChooseOutlookStore => IsOutlook && IsNew;
    public bool HasSecret { get; }
    public string Warnings { get; }
    public string? OutlookDetail { get; }
    /// <summary>Only encrypted connections exist; there is deliberately no "none".</summary>
    public IReadOnlyList<string> SecurityOptions { get; } = ["TLS", "STARTTLS"];
    public string PasswordHint => HasSecret ? "A password is stored. Leave empty to keep it, or type a new one to replace it." : "Enter the mailbox password or app password. It is stored protected for your Windows account and never shown again.";
    public string Pop3Limitations => Kind == SourceKind.Pop3
        ? "POP3 has one folder (the server's inbox) and no sent mail. A message that disappears from the server says nothing about where it went, so moves cannot be followed and nothing is ever removed at the destination because of it."
        : "";

    [ObservableProperty] private string _name = "";
    [ObservableProperty] private string _address = "";
    [ObservableProperty] private bool _enabled = true;
    [ObservableProperty] private string _host = "";
    [ObservableProperty] private string _port;
    [ObservableProperty] private string _security = "TLS";
    [ObservableProperty] private string _user = "";
    [ObservableProperty] private bool _checkRevocation = true;
    [ObservableProperty] private string _pstPath = "";
    [ObservableProperty] private DiscoveredRow? _selectedStore;
    [ObservableProperty] private string? _error;
    public ObservableCollection<DiscoveredRow> Stores { get; } = [];

    partial void OnSecurityChanged(string? oldValue, string newValue)
    {
        // Follow the conventional port unless the engineer typed a different one.
        if (oldValue == null || Port != DefaultPort(Kind, oldValue)) return;
        Port = DefaultPort(Kind, newValue);
    }

    partial void OnSelectedStoreChanged(DiscoveredRow? value)
    {
        if (value == null) return;
        if (Name.Length == 0) Name = value.Name;
        if (Address.Length == 0) Address = value.Address;
    }

    partial void OnAddressChanged(string value)
    {
        if (IsNetwork && IsNew && (User.Length == 0 || value.StartsWith(User, StringComparison.OrdinalIgnoreCase))) User = value;
    }

    public static string DefaultPort(SourceKind kind, string security) =>
        (kind, security.ToUpperInvariant()) switch { (SourceKind.Pop3, "STARTTLS") => "110", (SourceKind.Pop3, _) => "995", (_, "STARTTLS") => "143", _ => "993" };

    public string? Validate(bool passwordGiven)
    {
        if (string.IsNullOrWhiteSpace(Name)) return "Give the account a friendly name.";
        if (IsNetwork)
        {
            if (string.IsNullOrWhiteSpace(Host)) return "Enter the mail server name.";
            if (!int.TryParse(Port, NumberStyles.None, CultureInfo.InvariantCulture, out var p) || p is < 1 or > 65535) return "The port must be a number between 1 and 65535.";
            if (string.IsNullOrWhiteSpace(User)) return "Enter the user name used to sign in to the mail server.";
            if (!HasSecret && !passwordGiven) return "Enter the password.";
        }
        if (IsPst && string.IsNullOrWhiteSpace(PstPath)) return "Choose the PST file.";
        if (ChooseOutlookStore && SelectedStore == null) return "Choose the Outlook store to add.";
        return null;
    }

    public SourceAccount ToAccount()
    {
        var settings = new Dictionary<string, string>(_original?.Settings ?? [], StringComparer.OrdinalIgnoreCase);
        if (ChooseOutlookStore && SelectedStore != null)
            foreach (var kv in SelectedStore.Source.Settings) settings[kv.Key] = kv.Value;
        if (IsNetwork)
        {
            settings["host"] = Host.Trim();
            settings["port"] = Port.Trim();
            settings["security"] = Security.ToLowerInvariant();
            settings["user"] = User.Trim();
            settings["checkRevocation"] = CheckRevocation ? "true" : "false";
        }
        if (IsPst) settings["path"] = PstPath.Trim();
        return new SourceAccount { Id = _original?.Id ?? "", Name = Name.Trim(), Kind = Kind, Address = Address.Trim(), Settings = settings, Enabled = Enabled };
    }
}

public sealed partial class SourcesViewModel(AppServices services) : PageViewModel(services)
{
    public override string Title => "Source Accounts";
    public override bool AutoRefresh => Editor == null;

    public ObservableCollection<SourceRow> Items { get; } = [];
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(HasSelection))] private SourceRow? _selected;
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(IsEditing))] private SourceEditorViewModel? _editor;
    [ObservableProperty] private string? _testResult;
    public bool HasSelection => Selected != null;
    public bool IsEditing => Editor != null;

    public string ReadOnlyNote => "Sources are only ever read. MailBridge never changes, moves or deletes anything in a source account.";

    protected override async Task LoadCoreAsync()
    {
        var keep = Selected?.Id;
        var list = await Agent.CallAsync<List<SourceView>>(Api.SourcesList);
        Items.Sync(list.Select(SourceRow.From).ToList(), r => Format.Signature(r.View));
        if (keep != null && Selected?.Id != keep) Selected = Items.FirstOrDefault(i => i.Id == keep);
    }

    [RelayCommand]
    private Task AddOutlookAsync() => RunAsync(async () =>
    {
        var editor = new SourceEditorViewModel(SourceKind.Outlook);
        var found = await Agent.CallAsync<List<DiscoveredSource>>(Api.SourcesDiscover, new DiscoverArgs(SourceKind.Outlook));
        foreach (var d in found) editor.Stores.Add(new DiscoveredRow(d, d.Name, d.Address, d.Detail, string.Join(" ", d.Warnings)));
        if (found.Count == 0) editor.Error = "No Outlook stores were found. Classic Outlook must be installed with a profile for this Windows user.";
        Editor = editor;
    });

    [RelayCommand] private void AddImap() => Begin(new SourceEditorViewModel(SourceKind.Imap));
    [RelayCommand] private void AddPop3() => Begin(new SourceEditorViewModel(SourceKind.Pop3));
    [RelayCommand] private void AddPst() { Begin(new SourceEditorViewModel(SourceKind.Pst)); BrowsePst(); }

    private void Begin(SourceEditorViewModel editor) { Error = null; Notice = null; TestResult = null; Editor = editor; }

    [RelayCommand]
    private void BrowsePst()
    {
        if (Editor is not { IsPst: true } e) return;
        var file = Services.Files.OpenFile("Choose the Outlook data file to import", "Outlook data files (*.pst)|*.pst|All files (*.*)|*.*");
        if (file == null) return;
        e.PstPath = file;
        if (e.Name.Length == 0) e.Name = Path.GetFileNameWithoutExtension(file);
    }

    [RelayCommand]
    private void Edit()
    {
        if (Selected != null) Begin(new SourceEditorViewModel(Selected.View.Account.Kind, Selected.View));
    }

    [RelayCommand] private void CancelEdit() => Editor = null;

    /// <summary>Saves the form. <paramref name="password"/> comes straight from the password box and is passed on once; it is never kept.</summary>
    public async Task<bool> SaveAsync(string? password)
    {
        if (Editor is not { } e) return false;
        var given = !string.IsNullOrEmpty(password);
        e.Error = e.Validate(given);
        if (e.Error != null) return false;
        SourceAccount? saved = null;
        var ok = await RunAsync(async () => saved = await Agent.CallAsync<SourceAccount>(Api.SourcesSave, new SaveSourceArgs(e.ToAccount(), given && e.IsNetwork ? password : null)));
        if (!ok) { e.Error = Error; return false; }
        Editor = null;
        await RefreshAsync(background: true);
        Selected = Items.FirstOrDefault(i => i.Id == saved!.Id);
        Notice = $"'{saved!.Name}' saved. Use Test connection to check it.";
        return true;
    }

    /// <summary>Replaces the stored password of the selected account. The old one cannot be read back.</summary>
    public async Task<bool> SetPasswordAsync(string password)
    {
        if (Selected is not { } row || string.IsNullOrEmpty(password)) return false;
        var ok = await RunAsync(() => Agent.CallAsync<SourceAccount>(Api.SourcesSave, new SaveSourceArgs(row.View.Account, password)));
        if (ok) { await RefreshAsync(background: true); Notice = $"The password for '{row.Name}' was replaced."; }
        return ok;
    }

    [RelayCommand]
    private async Task TestAsync()
    {
        if (Selected is not { } row) return;
        TestResult = null;
        await RunAsync(async () =>
        {
            var r = await Agent.CallAsync<ConnectionTestResult>(Api.SourcesTest, new IdArgs(row.Id));
            TestResult = Describe(row.Name, r);
            await LoadAsync();
        });
    }

    public static string Describe(string name, ConnectionTestResult r) =>
        $"{name}: {(r.Ok ? "connection succeeded" : "connection failed")}. {r.Message}" + (r.Warnings.Count > 0 ? " " + string.Join(" ", r.Warnings) : "");

    [RelayCommand]
    private async Task ToggleEnabledAsync()
    {
        if (Selected is not { } row) return;
        await RunAsync(async () =>
        {
            await Agent.CallAsync<SourceAccount>(Api.SourcesSave, new SaveSourceArgs(row.View.Account with { Enabled = !row.Enabled }));
            await LoadAsync();
            Notice = row.Enabled ? $"'{row.Name}' is disabled; it is not read until it is enabled again." : $"'{row.Name}' is enabled.";
        });
    }

    [RelayCommand]
    private async Task RemoveAsync()
    {
        if (Selected is not { } row) return;
        if (!await Services.Dialogs.ConfirmAsync("Remove source account",
                $"Remove '{row.Name}' from MailBridge?\n\nOnly MailBridge's entry and its stored password are removed. The source mailbox itself and everything already migrated stay untouched.", "Remove")) return;
        await RunAsync(async () =>
        {
            await Agent.CallAsync(Api.SourcesDelete, new IdArgs(row.Id));
            await LoadAsync();
            Notice = $"'{row.Name}' was removed from MailBridge.";
        });
    }
}
