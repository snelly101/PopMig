using System.Collections.ObjectModel;
using System.Text.Json;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using MailBridge.Auth;
using MailBridge.Core;
using MailBridge.Ipc;

namespace MailBridge.App.ViewModels;

public sealed record MailboxRow(MailboxView View, string Name, string Tenant, string SignedIn, string Address, bool IsShared, string MailboxType, string Auth,
    string StateKey, string State, string LastSuccess, string? LastError, string Capabilities, int MappingCount)
{
    public string Id => View.Mailbox.Id;
    public bool IsDelegated => View.Mailbox.AuthMode == TargetAuthMode.Delegated;

    public static MailboxRow From(MailboxView v)
    {
        var m = v.Mailbox;
        var thumb = m.Setting("certThumbprint").Replace(" ", "");
        var auth = m.AuthMode == TargetAuthMode.Certificate
            ? "Certificate" + (thumb.Length > 0 ? $" (thumbprint …{(thumb.Length > 8 ? thumb[^8..] : thumb)})" : " (no thumbprint)")
            : "Delegated";
        var state = m.Enabled ? v.State : "disabled";
        return new(v, m.Name, m.TenantId.Length == 0 ? Format.None : m.TenantId, m.SignedInIdentity.Length == 0 ? Format.None : m.SignedInIdentity, m.MailboxAddress,
            m.IsSharedMailbox, m.IsSharedMailbox ? "Shared mailbox" : "User mailbox", auth, state, Format.AccountState(state), Format.Date(v.LastSuccess), v.LastError,
            DescribeCapabilities(v.Capabilities), v.MappingCount);
    }

    /// <summary>The capabilities the server reported at the last successful connection, in words.</summary>
    public static string DescribeCapabilities(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return "Not yet connected";
        try
        {
            using var doc = JsonDocument.Parse(json);
            bool Flag(string name) => Find(doc.RootElement, name) is { ValueKind: JsonValueKind.True };
            long? Number(string name) => Find(doc.RootElement, name) is { ValueKind: JsonValueKind.Number } e && e.TryGetInt64(out var n) ? n : null;
            var parts = new List<string>
            {
                Flag("move") ? "server-side move" : "no server-side move",
                Flag("uidPlus") ? "confirmed uploads (UIDPLUS)" : "uploads confirmed by lookup",
            };
            if (Number("quotaLimitBytes") is { } limit) parts.Add($"quota {Format.Bytes(Number("quotaUsedBytes") ?? 0)} of {Format.Bytes(limit)} used");
            if (Number("appendLimitBytes") is { } max) parts.Add($"largest message {Format.Bytes(max)}");
            return string.Join("; ", parts);
        }
        catch (JsonException) { return "Unknown"; }

        static JsonElement? Find(JsonElement root, string name)
        {
            if (root.ValueKind != JsonValueKind.Object) return null;
            foreach (var p in root.EnumerateObject()) if (p.Name.Equals(name, StringComparison.OrdinalIgnoreCase)) return p.Value;
            return null;
        }
    }
}

public sealed partial class MailboxEditorViewModel : ObservableObject
{
    private readonly TargetMailbox? _original;

    public MailboxEditorViewModel(MailboxView? existing, string defaultClientId)
    {
        _original = existing?.Mailbox;
        _clientId = defaultClientId;
        if (_original is { } m)
        {
            _name = m.Name; _mailboxAddress = m.MailboxAddress; _tenantId = m.TenantId; _enabled = m.Enabled;
            _certificate = m.AuthMode == TargetAuthMode.Certificate;
            _certThumbprint = m.Setting("certThumbprint");
            _clientId = m.Setting("clientId", defaultClientId);
            SignedInIdentity = m.SignedInIdentity;
            AddressLocked = existing!.MappingCount > 0;
        }
    }

    public bool IsNew => _original == null;
    public string Heading => IsNew ? "Add Microsoft 365 mailbox" : "Edit Microsoft 365 mailbox";
    public string SignedInIdentity { get; } = "";
    public bool HasSignIn => SignedInIdentity.Length > 0;
    /// <summary>Once mail is mapped to a mailbox its address is fixed (the agent refuses a change).</summary>
    public bool AddressLocked { get; }
    public bool AddressEditable => !AddressLocked;
    public string AddressHelp => "Always type the address of the mailbox that receives the mail. It is never taken from the sign-in: for a shared mailbox it differs from the person who signs in.";

    [ObservableProperty] private string _name = "";
    [ObservableProperty] private string _mailboxAddress = "";
    [ObservableProperty] private string _tenantId = "";
    [ObservableProperty] private bool _enabled = true;
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(IsDelegated), nameof(SaveText))] private bool _certificate;
    [ObservableProperty] private string _certThumbprint = "";
    [ObservableProperty] private string _clientId;
    [ObservableProperty] private string? _error;

    public bool IsDelegated => !Certificate;
    public string SaveText => Certificate ? "Save" : HasSignIn ? "Save" : "Sign in and save";

    public string? Validate()
    {
        if (string.IsNullOrWhiteSpace(Name)) return "Give the mailbox a friendly name.";
        var address = MailboxAddress.Trim();
        if (address.Length < 3 || !address.Contains('@') || address.StartsWith('@') || address.EndsWith('@')) return "Enter the mailbox's e-mail address, for example sales@new.example.";
        if (ClientId.Trim().Length > 0 && !Guid.TryParse(ClientId.Trim(), out _)) return "The Entra application (client) id must be a GUID, or empty to use the installation default.";
        if (TenantId.Trim().Length > 0 && !Guid.TryParse(TenantId.Trim(), out _)) return "The tenant id must be a GUID. Leave it empty to accept the tenant of the first sign-in.";
        if (Certificate)
        {
            if (TenantId.Trim().Length == 0) return "Certificate sign-in needs the tenant id (a GUID).";
            if (CertThumbprint.Replace(" ", "").Length == 0) return "Enter the thumbprint of the certificate in the Windows certificate store.";
        }
        return null;
    }

    public TargetMailbox ToMailbox(SignInResult? signIn = null)
    {
        var settings = new Dictionary<string, string>(_original?.Settings ?? [], StringComparer.OrdinalIgnoreCase);
        if (ClientId.Trim().Length > 0) settings["clientId"] = ClientId.Trim(); else settings.Remove("clientId");
        if (Certificate) settings["certThumbprint"] = CertThumbprint.Replace(" ", "").ToUpperInvariant(); else settings.Remove("certThumbprint");
        if (signIn != null) settings["homeAccountId"] = signIn.HomeAccountId;
        return new TargetMailbox
        {
            Id = _original?.Id ?? "", Name = Name.Trim(), MailboxAddress = MailboxAddress.Trim(), Enabled = Enabled,
            TenantId = signIn?.TenantId ?? TenantId.Trim(),
            SignedInIdentity = Certificate ? "" : signIn?.Username ?? _original?.SignedInIdentity ?? "",
            AuthMode = Certificate ? TargetAuthMode.Certificate : TargetAuthMode.Delegated,
            Settings = settings,
        };
    }
}

public sealed partial class MailboxesViewModel(AppServices services) : PageViewModel(services)
{
    public override string Title => "Microsoft 365 Accounts";
    public override bool AutoRefresh => Editor == null;

    public ObservableCollection<MailboxRow> Items { get; } = [];
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(HasSelection))] private MailboxRow? _selected;
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(IsEditing))] private MailboxEditorViewModel? _editor;
    [ObservableProperty] private string? _testResult;
    public bool HasSelection => Selected != null;
    public bool IsEditing => Editor != null;

    public string ClientIdStatus => Services.SignIn.HasClientId(Services.UiState.Load().ClientId)
        ? "An Entra application (client) id is configured for sign-in."
        : "No Entra application (client) id is configured. Enter it in Settings (or per mailbox) before signing in; see docs/entra-setup.md.";
    public string NoProfileNote => "MailBridge signs in to Exchange Online itself. No Outlook profile for the destination mailbox is needed or used.";

    protected override async Task LoadCoreAsync()
    {
        var keep = Selected?.Id;
        var list = await Agent.CallAsync<List<MailboxView>>(Api.MailboxesList);
        Items.Sync(list.Select(MailboxRow.From).ToList(), r => Format.Signature(r.View));
        if (keep != null && Selected?.Id != keep) Selected = Items.FirstOrDefault(i => i.Id == keep);
        OnPropertyChanged(nameof(ClientIdStatus));
    }

    [RelayCommand]
    private void Add() { Error = null; Notice = null; TestResult = null; Editor = new MailboxEditorViewModel(null, Services.UiState.Load().ClientId); }

    [RelayCommand]
    private void Edit()
    {
        if (Selected == null) return;
        Error = null; Notice = null; TestResult = null;
        Editor = new MailboxEditorViewModel(Selected.View, Services.UiState.Load().ClientId);
    }

    [RelayCommand] private void CancelEdit() => Editor = null;

    /// <summary>
    /// Saves the form. A delegated mailbox that nobody has signed in to yet is signed in first (interactive, in
    /// this process); afterwards the agent is told so it picks up the shared, protected token cache.
    /// </summary>
    [RelayCommand]
    private async Task SaveAsync()
    {
        if (Editor is not { } e) return;
        e.Error = e.Validate();
        if (e.Error != null) return;
        TargetMailbox? saved = null;
        var ok = await RunAsync(async () =>
        {
            SignInResult? signIn = null;
            if (e.IsDelegated && !e.HasSignIn) signIn = await SignInCheckedAsync(e.ClientId.Trim(), e.TenantId.Trim(), null);
            saved = await Agent.CallAsync<TargetMailbox>(Api.MailboxesSave, e.ToMailbox(signIn));
            if (signIn != null) await Agent.CallAsync(Api.MailboxesSignedIn, new IdArgs(saved.Id));
        });
        if (!ok) { e.Error = Error; return; }
        Editor = null;
        await RefreshAsync(background: true);
        Selected = Items.FirstOrDefault(i => i.Id == saved!.Id);
        Notice = saved!.IsSharedMailbox
            ? $"'{saved.Name}' saved: shared mailbox {saved.MailboxAddress}, accessed as {saved.SignedInIdentity}. Use Test connection to confirm Full Access."
            : $"'{saved.Name}' saved. Use Test connection to check it.";
    }

    private async Task<SignInResult> SignInCheckedAsync(string clientId, string expectedTenant, string? loginHint)
    {
        if (!Services.SignIn.HasClientId(clientId))
            throw new IpcException("No Entra application (client) id is configured. Enter it in Settings → Microsoft 365 sign-in or in this mailbox's form. See docs/entra-setup.md.", IpcErrors.Auth);
        var result = await Services.SignIn.SignInAsync(clientId, expectedTenant, loginHint);
        if (expectedTenant.Length > 0 && !string.Equals(result.TenantId, expectedTenant, StringComparison.OrdinalIgnoreCase))
            throw new IpcException($"The sign-in was for tenant {result.TenantId}, but this mailbox belongs to tenant {expectedTenant}. Nothing was saved. Sign in with an account of the right organisation.", IpcErrors.Auth);
        return result;
    }

    /// <summary>Sign in for the first time, or again after a password change, expiry or revoked session.</summary>
    [RelayCommand]
    private async Task SignInAsync()
    {
        if (Selected is not { IsDelegated: true } row) return;
        var m = row.View.Mailbox;
        await RunAsync(async () =>
        {
            var signIn = await SignInCheckedAsync(m.Setting("clientId"), m.TenantId, m.SignedInIdentity.Length > 0 ? m.SignedInIdentity : null);
            var settings = new Dictionary<string, string>(m.Settings, StringComparer.OrdinalIgnoreCase) { ["homeAccountId"] = signIn.HomeAccountId };
            var saved = await Agent.CallAsync<TargetMailbox>(Api.MailboxesSave, m with { TenantId = signIn.TenantId, SignedInIdentity = signIn.Username, Settings = settings });
            await Agent.CallAsync(Api.MailboxesSignedIn, new IdArgs(saved.Id));
            await LoadAsync();
            Notice = $"Signed in as {signIn.Username} for mailbox {m.MailboxAddress}." + (saved.IsSharedMailbox ? " This is treated as a shared mailbox: the signed-in user needs Full Access to it." : "");
        });
    }

    [RelayCommand]
    private async Task SignOutAsync()
    {
        if (Selected is not { IsDelegated: true } row) return;
        if (!await Services.Dialogs.ConfirmAsync("Sign out",
                $"Sign out {row.SignedIn} for '{row.Name}'?\n\nMigration to this mailbox stops until someone signs in again. Nothing already migrated is changed.", "Sign out")) return;
        await RunAsync(async () =>
        {
            await Services.SignIn.SignOutAsync(row.View.Mailbox);
            await Agent.CallAsync(Api.MailboxesSignedIn, new IdArgs(row.Id));
            await LoadAsync();
            Notice = $"Signed out of '{row.Name}'. Choose Sign in / Reauthenticate to continue migrating to it.";
        });
    }

    [RelayCommand]
    private async Task TestAsync()
    {
        if (Selected is not { } row) return;
        TestResult = null;
        await RunAsync(async () =>
        {
            var r = await Agent.CallAsync<ConnectionTestResult>(Api.MailboxesTest, new IdArgs(row.Id));
            TestResult = SourcesViewModel.Describe(row.Name, r);
            await LoadAsync();
        });
    }

    [RelayCommand]
    private async Task RemoveAsync()
    {
        if (Selected is not { } row) return;
        if (!await Services.Dialogs.ConfirmAsync("Remove Microsoft 365 mailbox",
                $"Remove '{row.Name}' from MailBridge?\n\nOnly MailBridge's entry is removed. The mailbox and all mail in it stay untouched.", "Remove")) return;
        await RunAsync(async () =>
        {
            await Agent.CallAsync(Api.MailboxesDelete, new IdArgs(row.Id));
            await LoadAsync();
            Notice = $"'{row.Name}' was removed from MailBridge.";
        });
    }
}
