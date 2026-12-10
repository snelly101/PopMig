using System.Collections.ObjectModel;
using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using MailBridge.Auth;
using MailBridge.Core;
using MailBridge.Ipc;

namespace MailBridge.App.ViewModels;

public sealed record SourceRow(SourceView View, string Name, string Kind, string Address, string StateKey, string State, string LastSuccess, string? LastError,
    int MappingCount, string Warnings, bool Enabled, string PasswordState,
    string SignIn, string SignInDetail, bool UsesPassword, bool UsesMicrosoft, string Folders, string Items, string Size, string Copied, string UsedBy)
{
    public string Id => View.Account.Id;
    public string EnableText => Enabled ? "Disable" : "Enable";

    public static SourceRow From(SourceView v)
    {
        var a = v.Account;
        var network = a.Kind is SourceKind.Imap or SourceKind.Pop3;
        var microsoft = network && SourceAuth.IsMicrosoftOAuth(a);
        var identity = a.Setting(SourceAuth.IdentitySetting);
        var state = a.Enabled ? v.State : "disabled";
        var signIn = !network ? "Not needed"
            : microsoft ? identity.Length == 0 ? "Not signed in" : state == "auth-required" ? "Sign-in required" : "Microsoft sign-in"
            : v.HasSecret ? "Password stored" : "Password missing";
        var detail = !network
            ? a.Kind switch
            {
                SourceKind.Outlook => "No sign-in is needed here: MailBridge reads this store through Classic Outlook, which holds its own sign-in.",
                SourceKind.Pst => "No sign-in is needed: the PST file is read directly from this computer.",
                _ => "No sign-in is needed for this kind of source.",
            }
            : microsoft
                ? identity.Length == 0
                    ? "This account signs in with Microsoft, and nobody has signed in for it yet."
                    : $"Signs in with Microsoft as {identity} (tenant {a.Setting(SourceAuth.TenantSetting)}). The sign-in is kept in the protected cache of this Windows user; no password is stored."
                : v.HasSecret ? "A password is stored, protected for this Windows user. It can be replaced, but never shown." : "No password is stored yet.";
        return new(v, a.Name, Format.Kind(a.Kind), a.Address, state, Format.AccountState(state), Format.Date(v.LastSuccess), v.LastError, v.MappingCount,
            string.Join(" ", v.Warnings), a.Enabled, !network ? "Not needed" : microsoft ? "Not used (Microsoft sign-in)" : v.HasSecret ? "Stored (protected)" : "Not entered",
            signIn, detail, network && !microsoft, microsoft,
            Format.Count(v.MappedFolders), Format.Count(v.TrackedItems), Format.Bytes(v.BytesTracked), Format.Bytes(v.BytesCopied),
            v.MappingCount == 0 ? "Not used by any mapping" : $"Used by {Format.Plural(v.MappingCount, "mapping")}");
    }
}

public sealed record DiscoveredRow(DiscoveredSource Source, string Name, string Address, string Detail, string Warnings);

/// <summary>
/// Add/edit form of one source account. The password is never a property of this object: the view hands it
/// to <see cref="SourcesViewModel.SaveAsync"/> at the moment of saving and clears its box.
/// </summary>
public sealed partial class SourceEditorViewModel : ObservableObject
{
    public const string MicrosoftHost = "outlook.office365.com";
    public const string MicrosoftHelpText =
        "Use this for a mailbox hosted by Microsoft 365, for example the old tenant in a tenant-to-tenant move. No password is stored: a person signs in interactively and the sign-in is kept " +
        "in the protected cache of this Windows user. Only Microsoft's own mail servers are accepted (normally outlook.office365.com), with TLS on port 993 for IMAP or 995 for POP3. " +
        "'User name' is the address of the mailbox to read; for a shared mailbox it differs from the person who signs in.";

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
            _useMicrosoft = IsNetwork && SourceAuth.IsMicrosoftOAuth(a);
            _tenantId = a.Setting(SourceAuth.TenantSetting);
            _clientId = a.Setting(SourceAuth.ClientIdSetting);
            BoundIdentity = _useMicrosoft ? a.Setting(SourceAuth.IdentitySetting) : "";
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
    /// <summary>The identity a Microsoft sign-in bound this account to; empty when nobody has signed in.</summary>
    public string BoundIdentity { get; } = "";
    public bool HasBoundIdentity => BoundIdentity.Length > 0;
    public string BoundIdentityText => HasBoundIdentity ? BoundIdentity : "Nobody has signed in yet. Saving opens the Microsoft sign-in window.";
    /// <summary>Only encrypted connections exist; there is deliberately no "none".</summary>
    public IReadOnlyList<string> SecurityOptions { get; } = ["TLS", "STARTTLS"];
    public string PasswordHint => HasSecret ? "A password is stored. Leave empty to keep it, or type a new one to replace it." : "Enter the mailbox password or app password. It is stored protected for your Windows account and never shown again.";
    public string Pop3Limitations => Kind == SourceKind.Pop3
        ? "POP3 has one folder (the server's inbox) and no sent mail. A message that disappears from the server says nothing about where it went, so moves cannot be followed and nothing is ever removed at the destination because of it."
        : "";
    public string MicrosoftHelp => MicrosoftHelpText;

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
    /// <summary>Sign in with Microsoft (OAuth) instead of a stored password. IMAP and POP3 only.</summary>
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(UsesPassword), nameof(ShowPassword), nameof(ShowMicrosoft), nameof(SaveText), nameof(SecurityEditable), nameof(TenantEditable))] private bool _useMicrosoft;
    [ObservableProperty] private string _tenantId = "";
    [ObservableProperty] private string _clientId = "";
    public ObservableCollection<DiscoveredRow> Stores { get; } = [];

    public bool UsesPassword => !UseMicrosoft;
    public bool ShowPassword => IsNetwork && !UseMicrosoft;
    public bool ShowMicrosoft => IsNetwork && UseMicrosoft;
    /// <summary>Microsoft's servers are reached with TLS from the first byte; STARTTLS is not offered for them.</summary>
    public bool SecurityEditable => !UseMicrosoft;
    /// <summary>Once a sign-in bound the account, the tenant changes only together with the identity, by signing in as a different one.</summary>
    public bool TenantEditable => !HasBoundIdentity;
    public string SaveText => IsNetwork && UseMicrosoft && !HasBoundIdentity ? "Save and sign in" : "Save";

    partial void OnSecurityChanged(string? oldValue, string newValue)
    {
        // A drop-down reports "nothing selected" as null: keep the safe default.
        if (newValue == null) { Security = "TLS"; return; }
        // Follow the conventional port unless the engineer typed a different one.
        if (oldValue == null || Port != DefaultPort(Kind, oldValue)) return;
        Port = DefaultPort(Kind, newValue);
    }

    partial void OnUseMicrosoftChanged(bool value)
    {
        if (!value || !IsNetwork) return;
        if (Host.Trim().Length == 0) Host = MicrosoftHost;
        Security = "TLS";
        Port = DefaultPort(Kind, "TLS");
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
            if (string.IsNullOrWhiteSpace(User)) return UseMicrosoft ? "Enter the address of the mailbox to read as the user name." : "Enter the user name used to sign in to the mail server.";
            if (UseMicrosoft)
            {
                if (Security != "TLS" || Port.Trim() != DefaultPort(Kind, "TLS")) return $"Microsoft 365 mail servers are reached with TLS on port {DefaultPort(Kind, "TLS")}.";
                if (TenantId.Trim().Length > 0 && !Guid.TryParse(TenantId.Trim(), out _)) return "The tenant id must be a GUID, or empty to accept the tenant of the first sign-in.";
                if (ClientId.Trim().Length > 0 && !Guid.TryParse(ClientId.Trim(), out _)) return "The Entra application (client) id must be a GUID, or empty to use the one configured under Settings.";
            }
            else if (!HasSecret && !passwordGiven) return "Enter the password.";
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
            if (UseMicrosoft)
            {
                settings[SourceAuth.Setting] = SourceAuth.MicrosoftOAuth;
                // The identity itself is recorded by a completed sign-in only; the agent keeps what it has.
                if (TenantId.Trim().Length > 0) settings[SourceAuth.TenantSetting] = TenantId.Trim(); else settings.Remove(SourceAuth.TenantSetting);
                if (ClientId.Trim().Length > 0) settings[SourceAuth.ClientIdSetting] = ClientId.Trim(); else settings.Remove(SourceAuth.ClientIdSetting);
            }
            else
            {
                foreach (var key in new[] { SourceAuth.Setting, SourceAuth.TenantSetting, SourceAuth.IdentitySetting, SourceAuth.HomeAccountSetting, SourceAuth.ClientIdSetting }) settings.Remove(key);
            }
        }
        if (IsPst) settings["path"] = PstPath.Trim();
        return new SourceAccount { Id = _original?.Id ?? "", Name = Name.Trim(), Kind = Kind, Address = Address.Trim(), Settings = settings, Enabled = Enabled };
    }
}

public sealed partial class SourcesViewModel(AppServices services) : PageViewModel(services)
{
    public const string IdentityChangeConfirm = "Change the bound identity";
    public const string PasswordForAnotherAccount =
        "The password box still held text that was typed for another account. It has been cleared and nothing was sent: type the password for this account again.";

    public override string Title => "Source Accounts";
    public override bool AutoRefresh => Editor == null;

    public ObservableCollection<SourceRow> Items { get; } = [];
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(HasSelection), nameof(CanSignIn), nameof(ShowPassword), nameof(EnableText))] private SourceRow? _selected;
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(IsEditing))] private SourceEditorViewModel? _editor;
    [ObservableProperty] private string? _testResult;
    /// <summary>
    /// Changes whenever whatever is typed in a password box must be thrown away: a form is opened or cancelled,
    /// an account was saved, another account is selected. The view clears its boxes when it changes, so a
    /// password typed for one account can never be sent for another.
    /// </summary>
    [ObservableProperty] private int _passwordEpoch;
    public bool HasSelection => Selected != null;
    public bool IsEditing => Editor != null;
    public bool CanSignIn => Selected is { UsesMicrosoft: true };
    public bool ShowPassword => Selected is { UsesPassword: true };
    public string EnableText => Selected?.EnableText ?? "Enable / disable";

    public string ReadOnlyNote => "Sources are only ever read. MailBridge never changes, moves or deletes anything in a source account.";

    private void DiscardPasswords() => PasswordEpoch++;

    partial void OnSelectedChanged(SourceRow? oldValue, SourceRow? newValue)
    {
        if (oldValue?.Id == newValue?.Id) return;
        TestResult = null;
        DiscardPasswords();
    }

    partial void OnEditorChanged(SourceEditorViewModel? value) => DiscardPasswords();

    protected override async Task LoadCoreAsync()
    {
        var keep = Selected?.Id;
        var list = await Agent.CallAsync<List<SourceView>>(Api.SourcesList);
        Items.Sync(list.Select(SourceRow.From).ToList(), r => Format.Signature(r.View));
        // Always the row as it is now: a row that changed was replaced in the list.
        if (keep != null) Selected = Items.FirstOrDefault(i => i.Id == keep);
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

    /// <summary>
    /// Saves the form. <paramref name="password"/> comes straight from the password box and is passed on once; it
    /// is never kept. <paramref name="typedFor"/> is the form the password was typed into: a password that was
    /// typed for another form is refused, not sent. An account that signs in with Microsoft is signed in right
    /// after it was saved when nobody has signed in for it yet.
    /// </summary>
    public async Task<bool> SaveAsync(string? password, SourceEditorViewModel? typedFor = null)
    {
        if (Editor is not { } e) return false;
        var given = !string.IsNullOrEmpty(password);
        if (given && typedFor != null && !ReferenceEquals(typedFor, e))
        {
            DiscardPasswords();
            e.Error = PasswordForAnotherAccount;
            return false;
        }
        e.Error = e.Validate(given);
        if (e.Error != null) return false;
        var sendPassword = given && e.ShowPassword;
        SourceAccount? saved = null;
        var ok = await RunAsync(async () => saved = await Agent.CallAsync<SourceAccount>(Api.SourcesSave, new SaveSourceArgs(e.ToAccount(), sendPassword ? password : null)));
        if (!ok) { e.Error = Error; return false; }
        Editor = null;   // also discards whatever is still in the password boxes
        await RefreshAsync(background: true);
        Selected = Items.FirstOrDefault(i => i.Id == saved!.Id);
        Notice = $"'{saved!.Name}' saved. Use Test connection to check it.";
        if (SourceAuth.IsMicrosoftOAuth(saved) && saved.Setting(SourceAuth.IdentitySetting).Length == 0)
        {
            var signedIn = await RunAsync(() => SignInSourceAsync(saved, asOther: false));
            if (!signedIn) Notice = $"'{saved.Name}' was saved, but nobody is signed in for it yet. Choose Sign in with Microsoft to try again.";
        }
        return true;
    }

    /// <summary>
    /// Replaces the stored password of the selected account. The old one cannot be read back.
    /// <paramref name="typedForAccountId"/> is the account that was selected while the password was typed.
    /// </summary>
    public async Task<bool> SetPasswordAsync(string password, string? typedForAccountId = null)
    {
        if (Selected is not { } row || string.IsNullOrEmpty(password)) return false;
        if (typedForAccountId != null && typedForAccountId != row.Id)
        {
            DiscardPasswords();
            Error = PasswordForAnotherAccount;
            return false;
        }
        if (!row.UsesPassword) { Error = $"'{row.Name}' does not sign in with a password."; return false; }
        var ok = await RunAsync(() => Agent.CallAsync<SourceAccount>(Api.SourcesSave, new SaveSourceArgs(row.View.Account, password)));
        DiscardPasswords();
        if (ok) { await RefreshAsync(background: true); Notice = $"The password for '{row.Name}' was replaced."; }
        return ok;
    }

    private static bool SameTenant(string a, string b) =>
        Guid.TryParse(a, out var x) && Guid.TryParse(b, out var y) ? x == y : string.Equals(a.Trim(), b.Trim(), StringComparison.OrdinalIgnoreCase);

    /// <summary>What a completed sign-in would change about the tenant and identity a source is bound to (the agent's rules).</summary>
    public static IReadOnlyList<string> IdentityChanges(SourceAccount account, SignInResult signIn)
    {
        var tenant = account.Setting(SourceAuth.TenantSetting);
        var identity = account.Setting(SourceAuth.IdentitySetting);
        var changes = new List<string>();
        if (tenant.Length > 0 && !SameTenant(tenant, signIn.TenantId)) changes.Add($"tenant {tenant} → {signIn.TenantId}");
        if (identity.Length > 0 && !string.Equals(identity, signIn.Username, StringComparison.OrdinalIgnoreCase)) changes.Add($"signed-in identity {identity} → {signIn.Username}");
        return changes;
    }

    /// <summary>
    /// Interactive Microsoft sign-in for an IMAP or POP3 source, then <c>sources.signedIn</c>. A sign-in as another
    /// identity or in another tenant than the account is bound to is only recorded after an explicit confirmation.
    /// </summary>
    private async Task SignInSourceAsync(SourceAccount account, bool asOther)
    {
        var config = await Agent.CallAsync<SignInConfig>(Api.SignInGet);
        var clientId = account.Setting(SourceAuth.ClientIdSetting).Trim() is { Length: > 0 } own ? own : config.EffectiveClientId;
        if (!Guid.TryParse(clientId, out _)) throw new IpcException(EntraOptions.NoClientIdMessage, IpcErrors.Auth);
        var boundTenant = account.Setting(SourceAuth.TenantSetting);
        var boundIdentity = account.Setting(SourceAuth.IdentitySetting);
        var request = new SignInRequest(clientId, config.UseBroker, asOther ? "" : boundTenant, asOther || boundIdentity.Length == 0 ? null : boundIdentity);
        var signIn = await Services.SignIn.SignInForSourceAsync(request, account.Kind);
        var allow = false;
        if (IdentityChanges(account, signIn) is { Count: > 0 } changes)
        {
            var confirmed = await Services.Dialogs.ConfirmAsync($"Change the identity of '{account.Name}'",
                $"The source account '{account.Name}' is set up for {(boundIdentity.Length > 0 ? boundIdentity + " in " : "")}tenant {boundTenant}.\n\n" +
                "Continuing changes:\n" + string.Join("\n", changes.Select(c => "•  " + c)) + "\n\n" +
                $"From then on MailBridge reads the mailbox {account.Setting("user", account.Address)} with the new identity, which needs access to it. " +
                "The source is still only read; mail that was already copied is not touched. The change is recorded in the audit trail.\n\n" +
                "If you did not mean to change the identity, choose Cancel: nothing is saved.", IdentityChangeConfirm);
            if (!confirmed)
            {
                Notice = $"Nothing was changed. '{account.Name}' is still set up for {(boundIdentity.Length > 0 ? boundIdentity + " in " : "")}tenant {boundTenant}.";
                return;
            }
            allow = true;
        }
        await Agent.CallAsync<SourceAccount>(Api.SourcesSignedIn, new SourceSignedInArgs(account.Id, signIn.TenantId, signIn.Username, signIn.HomeAccountId, allow));
        await LoadAsync();
        Notice = allow ? $"'{account.Name}' is now bound to {signIn.Username} in tenant {signIn.TenantId}; the change was recorded."
            : $"Signed in as {signIn.Username} for '{account.Name}'. Use Test connection to check that this identity may read the mailbox.";
    }

    /// <summary>Sign in (again) as the identity the account is bound to, or for the first time.</summary>
    [RelayCommand]
    private Task SignInAsync() => Selected is { UsesMicrosoft: true } row ? RunAsync(() => SignInSourceAsync(row.View.Account, asOther: false)) : Task.CompletedTask;

    /// <summary>Sign in with any work account in any tenant in order to bind the account to it; ends in the confirmation when it differs.</summary>
    [RelayCommand]
    private Task SignInAsOtherAsync() => Selected is { UsesMicrosoft: true } row ? RunAsync(() => SignInSourceAsync(row.View.Account, asOther: true)) : Task.CompletedTask;

    [RelayCommand]
    private async Task SignOutAsync()
    {
        if (Selected is not { UsesMicrosoft: true } row) return;
        var identity = row.View.Account.Setting(SourceAuth.IdentitySetting);
        if (!await Services.Dialogs.ConfirmAsync("Sign out",
                $"Sign out {(identity.Length > 0 ? identity : "the Microsoft sign-in")} for '{row.Name}'?\n\nThe cached sign-in is removed from this computer. This source is not read until someone signs in again. Nothing already migrated is changed.", "Sign out")) return;
        await RunAsync(async () =>
        {
            await Services.SignIn.SignOutAsync(row.View.Account, await Agent.CallAsync<SignInConfig>(Api.SignInGet));
            // Saving the unchanged account makes the agent drop its open connection, which still holds the old sign-in.
            await Agent.CallAsync<SourceAccount>(Api.SourcesSave, new SaveSourceArgs(row.View.Account));
            await LoadAsync();
            Notice = $"Signed out of '{row.Name}'. Choose Sign in with Microsoft to read it again.";
        });
    }

    [RelayCommand]
    private async Task TestAsync()
    {
        if (Selected is not { } row) return;
        TestResult = null;
        await RunAsync(async () =>
        {
            var r = await Agent.CallAsync<ConnectionTestResult>(Api.SourcesTest, new IdArgs(row.Id));
            await LoadAsync();
            TestResult = Describe(row.Name, r);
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
