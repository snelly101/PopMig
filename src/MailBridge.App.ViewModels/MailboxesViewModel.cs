using System.Collections.ObjectModel;
using System.Text.Json;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using MailBridge.Auth;
using MailBridge.Core;
using MailBridge.Ipc;

namespace MailBridge.App.ViewModels;

/// <summary>Words for the result of the consented write test (<c>mailboxes.probe</c>, also kept in <see cref="MailboxView.WriteProbe"/>).</summary>
public static class ProbeText
{
    public static IReadOnlyList<(string Name, bool? Outcome)> Steps(DestinationProbeResult r) =>
    [
        ("Create a folder", r.FolderCreated),
        ("Store a message", r.Appended),
        ("Server returns the identity of the stored message", r.AppendIdentityReturned),
        ("Read state and flag kept as uploaded", r.FlagsPreserved),
        ("Received date kept as uploaded", r.InternalDatePreserved),
        ("Content stored byte for byte", r.BytesIdentical),
        ("Change a flag afterwards", r.FlagsChangeable),
        ("Move the message on the server", r.ServerSideMove),
    ];

    /// <summary>The same rule the reports use: the message was stored, and no step that was tested failed.</summary>
    public static bool Passed(DestinationProbeResult r) => r.Appended == true && Steps(r).All(s => s.Outcome != false);

    /// <summary>One line: not run, passed, or what did not pass.</summary>
    public static string Summary(MailboxProbeView? probe)
    {
        if (probe == null) return "Not run";
        var where = $"on {Format.Date(probe.At)} in '{probe.Result.TestFolderPath}'";
        if (Passed(probe.Result)) return $"Passed {where}";
        var failed = Steps(probe.Result).Where(s => s.Outcome == false).Select(s => s.Name.ToLowerInvariant()).ToList();
        return $"Not passed {where}" + (failed.Count > 0 ? ": " + string.Join("; ", failed) : ": the test message could not be stored");
    }

    /// <summary>Every step with its outcome, the limits the server reported and the agent's own notes (which say what was left behind).</summary>
    public static IReadOnlyList<string> Lines(MailboxProbeView probe)
    {
        var r = probe.Result;
        var lines = Steps(r).Select(s => $"{s.Name}: {Format.Tested(s.Outcome)}").ToList();
        lines.Add(r.AppendLimitBytes is { } limit ? $"Largest message the server says it accepts: {Format.Bytes(limit)}" : "Largest message the server accepts: not reported by the server");
        if (r.Quota is { Length: > 0 } quota) lines.Add($"Quota: {quota}");
        lines.AddRange(r.Notes);
        return lines;
    }
}

public sealed record MailboxRow(MailboxView View, string Name, string Tenant, string SignedIn, string Address, bool IsShared, string MailboxType, string Auth,
    string StateKey, string State, string LastSuccess, string? LastError, string Capabilities, int MappingCount,
    string SignIn, string Folders, string Items, string Size, string Copied, string UsedBy, string WriteTest, bool Enabled)
{
    public string Id => View.Mailbox.Id;
    public bool IsDelegated => View.Mailbox.AuthMode == TargetAuthMode.Delegated;

    public static MailboxRow From(MailboxView v)
    {
        var m = v.Mailbox;
        var thumb = m.Setting("certThumbprint").Replace(" ", "");
        var certificate = "Certificate" + (thumb.Length > 0 ? $" …{(thumb.Length > 8 ? thumb[^8..] : thumb)}" : " (no thumbprint)");
        var auth = m.AuthMode == TargetAuthMode.Certificate ? certificate : "Delegated";
        var state = m.Enabled ? v.State : "disabled";
        return new(v, m.Name, m.TenantId.Length == 0 ? Format.None : m.TenantId, m.SignedInIdentity.Length == 0 ? Format.None : m.SignedInIdentity, m.MailboxAddress,
            m.IsSharedMailbox, m.IsSharedMailbox ? "Shared" : "User", auth, state, Format.AccountState(state), Format.Date(v.LastSuccess), v.LastError,
            DescribeCapabilities(v.Capabilities), v.MappingCount,
            m.AuthMode == TargetAuthMode.Certificate ? certificate : m.SignedInIdentity.Length == 0 ? "Not signed in" : m.SignedInIdentity,
            Format.Count(v.MappedFolders), Format.Count(v.TrackedItems), Format.Bytes(v.BytesTracked), Format.Bytes(v.BytesCopied),
            v.MappingCount == 0 ? "Not used by any mapping" : $"Used by {Format.Plural(v.MappingCount, "mapping")}", ProbeText.Summary(v.WriteProbe), m.Enabled);
    }

    private static readonly JsonSerializerOptions Lenient = new() { PropertyNameCaseInsensitive = true };

    /// <summary>The capabilities the server reported at the last successful connection, in words.</summary>
    public static string DescribeCapabilities(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return "Not yet connected";
        try { return DescribeCapabilities(JsonSerializer.Deserialize<DestinationCapabilities>(json, Lenient)); }
        catch (JsonException) { return "Unknown"; }
    }

    public static string DescribeCapabilities(DestinationCapabilities? caps)
    {
        if (caps == null) return "Not yet connected";
        var parts = new List<string>
        {
            caps.Move ? "server-side move" : "no server-side move",
            caps.UidPlus ? "confirmed uploads (UIDPLUS)" : "uploads confirmed by lookup",
        };
        if (caps.QuotaLimitBytes is { } limit) parts.Add($"quota {Format.Bytes(caps.QuotaUsedBytes ?? 0)} of {Format.Bytes(limit)} used");
        if (caps.AppendLimitBytes is { } max) parts.Add($"largest message {Format.Bytes(max)}");
        return string.Join("; ", parts);
    }
}

public sealed partial class MailboxEditorViewModel : ObservableObject
{
    public MailboxEditorViewModel(MailboxView? existing)
    {
        Original = existing?.Mailbox;
        if (Original is { } m)
        {
            _name = m.Name; _mailboxAddress = m.MailboxAddress; _tenantId = m.TenantId; _enabled = m.Enabled;
            _certificate = m.AuthMode == TargetAuthMode.Certificate;
            _certThumbprint = m.Setting("certThumbprint");
            _clientId = m.Setting("clientId");
            SignedInIdentity = m.SignedInIdentity;
            AddressLocked = existing!.MappingCount > 0;
        }
    }

    /// <summary>The mailbox as it is saved now; null for a new one.</summary>
    public TargetMailbox? Original { get; }
    public bool IsNew => Original == null;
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
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(IsDelegated), nameof(SaveText), nameof(TenantEditable), nameof(TenantHelp))] private bool _certificate;
    [ObservableProperty] private string _certThumbprint = "";
    [ObservableProperty] private string _clientId = "";
    [ObservableProperty] private string? _error;

    public bool IsDelegated => !Certificate;
    public string SaveText => Certificate ? "Save" : HasSignIn ? "Save" : "Sign in and save";
    /// <summary>
    /// A delegated mailbox that someone has signed in to is bound to that sign-in's tenant. The tenant then only
    /// changes together with the identity, through "Sign in as a different identity", never by typing.
    /// </summary>
    public bool TenantEditable => Certificate || !HasSignIn;
    public string TenantHelp => TenantEditable
        ? "Optional for delegated sign-in: when given, a sign-in to any other tenant is refused; when empty, the tenant of the first sign-in is recorded. Required for certificate sign-in."
        : "Recorded by the sign-in. To bind this mailbox to another tenant or identity, save or cancel this form and choose 'Sign in as a different identity…'.";

    public string? Validate()
    {
        if (string.IsNullOrWhiteSpace(Name)) return "Give the mailbox a friendly name.";
        var address = MailboxAddress.Trim();
        if (address.Length < 3 || !address.Contains('@') || address.StartsWith('@') || address.EndsWith('@')) return "Enter the mailbox's e-mail address, for example sales@new.example.";
        if (ClientId.Trim().Length > 0 && !Guid.TryParse(ClientId.Trim(), out _)) return "The Entra application (client) id must be a GUID, or empty to use the one configured under Settings.";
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
        var settings = new Dictionary<string, string>(Original?.Settings ?? [], StringComparer.OrdinalIgnoreCase);
        if (ClientId.Trim().Length > 0) settings["clientId"] = ClientId.Trim(); else settings.Remove("clientId");
        if (Certificate) settings["certThumbprint"] = CertThumbprint.Replace(" ", "").ToUpperInvariant(); else settings.Remove("certThumbprint");
        if (signIn != null) settings["homeAccountId"] = signIn.HomeAccountId;
        return new TargetMailbox
        {
            Id = Original?.Id ?? "", Name = Name.Trim(), MailboxAddress = MailboxAddress.Trim(), Enabled = Enabled,
            TenantId = signIn?.TenantId ?? TenantId.Trim(),
            SignedInIdentity = Certificate ? "" : signIn?.Username ?? Original?.SignedInIdentity ?? "",
            AuthMode = Certificate ? TargetAuthMode.Certificate : TargetAuthMode.Delegated,
            Settings = settings,
        };
    }
}

public sealed partial class MailboxesViewModel(AppServices services) : PageViewModel(services)
{
    public const string IdentityChangeConfirm = "Change the bound identity";
    public const string ProbeConsentConfirm = "I consent: run the write test";

    public override string Title => "Microsoft 365 Accounts";
    public override bool AutoRefresh => Editor == null;

    public ObservableCollection<MailboxRow> Items { get; } = [];
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasSelection), nameof(CanSignIn), nameof(SignInNote), nameof(HasSignInNote), nameof(EnableText), nameof(ProbeHeading))]
    private MailboxRow? _selected;
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(IsEditing))] private MailboxEditorViewModel? _editor;
    [ObservableProperty] private string? _testResult;
    [ObservableProperty] private string _clientIdStatus = "";
    [ObservableProperty] private string _probeFolder = ProbeArgs.DefaultTestFolder;
    [ObservableProperty] private string _probeSummary = "";
    public ObservableCollection<string> ProbeLines { get; } = [];
    public bool HasSelection => Selected != null;
    public bool IsEditing => Editor != null;

    private SignInConfig _signIn = new("", "", "", true);

    /// <summary>Interactive sign-in and sign-out exist for delegated mailboxes only.</summary>
    public bool CanSignIn => Selected is { IsDelegated: true };
    public bool HasSignInNote => SignInNote.Length > 0;
    public string SignInNote => Selected is { IsDelegated: false } row
        ? $"Sign in and Sign out are not available for '{row.Name}': it uses certificate sign-in. The background agent signs in by itself with the certificate from the Windows certificate store " +
          $"({row.Auth}), so nobody signs in interactively and there is no cached sign-in to remove. To change the certificate use Edit; to stop using the mailbox, disable or remove it."
        : "";
    public string EnableText => Selected is { Enabled: false } ? "Enable" : "Disable";
    public string ProbeHeading => Selected == null ? "Write test" : $"Write test for {Selected.Address}";

    public string NoProfileNote => "MailBridge signs in to Exchange Online itself. No Outlook profile for the destination mailbox is needed or used.";
    public string ProbeNote =>
        "The write test proves that MailBridge may create a folder, store a message with its date and flags, change a flag and move a message in this mailbox. " +
        "It writes only in the test folder named here, only with your consent, and never deletes anything.";

    partial void OnSelectedChanged(MailboxRow? oldValue, MailboxRow? newValue)
    {
        if (oldValue?.Id != newValue?.Id) TestResult = null;
        ShowProbe(newValue?.View.WriteProbe);
    }

    partial void OnProbeFolderChanged(string value)
    {
        if (value == null) ProbeFolder = ProbeArgs.DefaultTestFolder;
    }

    private void ShowProbe(MailboxProbeView? probe)
    {
        ProbeSummary = probe == null ? "The write test has not been run for this mailbox." : "Last write test: " + ProbeText.Summary(probe) + ".";
        ProbeLines.Sync(probe == null ? [] : ProbeText.Lines(probe));
    }

    protected override async Task LoadCoreAsync()
    {
        var keep = Selected?.Id;
        var list = await Agent.CallAsync<List<MailboxView>>(Api.MailboxesList);
        Items.Sync(list.Select(MailboxRow.From).ToList(), r => Format.Signature(r.View));
        // Always the row as it is now: a row that changed was replaced in the list.
        if (keep != null) Selected = Items.FirstOrDefault(i => i.Id == keep);
        try
        {
            _signIn = await Agent.CallAsync<SignInConfig>(Api.SignInGet);
            ClientIdStatus = Guid.TryParse(_signIn.EffectiveClientId, out _)
                ? _signIn.EntraClientId.Length > 0
                    ? $"Microsoft sign-in uses this Windows user's own Entra application (client) id {_signIn.EffectiveClientId} (Settings → Microsoft 365 sign-in)."
                    : $"Microsoft sign-in uses the Entra application (client) id installed for this computer, {_signIn.EffectiveClientId}."
                : EntraOptions.NoClientIdMessage;
        }
        catch (IpcException ex) { ClientIdStatus = ex.Message; }
    }

    /// <summary>The Entra application (client) id in force for a mailbox: its own setting, otherwise what the agent uses.</summary>
    private string ClientIdFor(string ownSetting) => ownSetting.Trim().Length > 0 ? ownSetting.Trim() : _signIn.EffectiveClientId;

    [RelayCommand]
    private void Add() { Error = null; Notice = null; TestResult = null; Editor = new MailboxEditorViewModel(null); }

    [RelayCommand]
    private void Edit()
    {
        if (Selected == null) return;
        Error = null; Notice = null; TestResult = null;
        Editor = new MailboxEditorViewModel(Selected.View);
    }

    [RelayCommand] private void CancelEdit() => Editor = null;

    private static bool SameTenant(string a, string b) =>
        Guid.TryParse(a, out var x) && Guid.TryParse(b, out var y) ? x == y : string.Equals(a.Trim(), b.Trim(), StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// What a save would change about the identity a mailbox is bound to. The rules are the agent's: it refuses
    /// such a save unless the change is confirmed explicitly.
    /// </summary>
    public static IReadOnlyList<string> IdentityChanges(TargetMailbox before, TargetMailbox after)
    {
        var changes = new List<string>();
        if (before.TenantId.Length > 0 && !SameTenant(before.TenantId, after.TenantId)) changes.Add($"tenant {before.TenantId} → {(after.TenantId.Length > 0 ? after.TenantId : "(none)")}");
        if (before.SignedInIdentity.Length > 0 && !string.Equals(before.SignedInIdentity, after.SignedInIdentity, StringComparison.OrdinalIgnoreCase))
            changes.Add($"signed-in identity {before.SignedInIdentity} → {(after.SignedInIdentity.Length > 0 ? after.SignedInIdentity : "(none)")}");
        if (before.AuthMode != after.AuthMode) changes.Add($"sign-in mode {before.AuthMode} → {after.AuthMode}");
        return changes;
    }

    private Task<bool> ConfirmIdentityChangeAsync(TargetMailbox before, IReadOnlyList<string> changes) => Services.Dialogs.ConfirmAsync($"Change the identity of '{before.Name}'",
        $"'{before.Name}' ({before.MailboxAddress}) is bound to {(before.SignedInIdentity.Length > 0 ? before.SignedInIdentity + " in " : "")}tenant {before.TenantId} ({before.AuthMode} sign-in).\n\n" +
        "Continuing changes:\n" + string.Join("\n", changes.Select(c => "•  " + c)) + "\n\n" +
        $"From then on MailBridge reaches the mailbox {before.MailboxAddress} with the new identity, which needs access to it (Full Access when it is a shared mailbox). " +
        "Mail that was already copied is not touched. The change is recorded in the audit trail.\n\n" +
        "If you did not mean to change the identity, choose Cancel: nothing is saved.", IdentityChangeConfirm);

    private async Task<SignInResult> SignInCheckedAsync(string clientId, string tenantId, string? loginHint)
    {
        if (!Guid.TryParse(clientId, out _)) throw new IpcException(EntraOptions.NoClientIdMessage, IpcErrors.Auth);
        return await Services.SignIn.SignInAsync(new SignInRequest(clientId, _signIn.UseBroker, tenantId, loginHint));
    }

    /// <summary>
    /// Saves the form. A delegated mailbox that nobody has signed in to yet is signed in first (interactive, in
    /// this process); afterwards the agent is told so it picks up the shared, protected token cache. A save that
    /// would change the tenant, the identity or the sign-in mode of an existing mailbox asks first.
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
            if (e.IsDelegated && !e.HasSignIn)
            {
                var expected = e.TenantId.Trim();
                signIn = await SignInCheckedAsync(ClientIdFor(e.ClientId), expected, null);
                if (expected.Length > 0 && !SameTenant(signIn.TenantId, expected))
                    throw new IpcException($"The sign-in was for tenant {signIn.TenantId}, but this mailbox belongs to tenant {expected}. Nothing was saved. Sign in with an account of the right organisation.", IpcErrors.Auth);
            }
            var mailbox = e.ToMailbox(signIn);
            var allow = false;
            if (e.Original is { } before && IdentityChanges(before, mailbox) is { Count: > 0 } changes)
            {
                if (!await ConfirmIdentityChangeAsync(before, changes)) return;
                allow = true;
            }
            saved = await Agent.CallAsync<TargetMailbox>(Api.MailboxesSave, new SaveMailboxArgs(mailbox, allow));
            if (signIn != null) await Agent.CallAsync(Api.MailboxesSignedIn, new IdArgs(saved.Id));
        });
        if (!ok) { e.Error = Error; return; }
        if (saved == null) { e.Error = "Nothing was saved: the change of identity was not confirmed."; return; }
        Editor = null;
        await RefreshAsync(background: true);
        Selected = Items.FirstOrDefault(i => i.Id == saved.Id);
        Notice = saved.IsSharedMailbox
            ? $"'{saved.Name}' saved: shared mailbox {saved.MailboxAddress}, accessed as {saved.SignedInIdentity}. Use Test connection to confirm Full Access."
            : $"'{saved.Name}' saved. Use Test connection to check it.";
    }

    /// <summary>Records a completed sign-in. A different identity or tenant than the mailbox is bound to is only accepted after an explicit confirmation.</summary>
    private async Task ApplySignInAsync(TargetMailbox m, SignInResult signIn)
    {
        var settings = new Dictionary<string, string>(m.Settings, StringComparer.OrdinalIgnoreCase) { ["homeAccountId"] = signIn.HomeAccountId };
        var updated = m with { TenantId = signIn.TenantId, SignedInIdentity = signIn.Username, Settings = settings };
        var allow = false;
        if (IdentityChanges(m, updated) is { Count: > 0 } changes)
        {
            if (!await ConfirmIdentityChangeAsync(m, changes))
            {
                Notice = $"Nothing was changed. '{m.Name}' is still bound to {m.SignedInIdentity} in tenant {m.TenantId}.";
                return;
            }
            allow = true;
        }
        var saved = await Agent.CallAsync<TargetMailbox>(Api.MailboxesSave, new SaveMailboxArgs(updated, allow));
        await Agent.CallAsync(Api.MailboxesSignedIn, new IdArgs(saved.Id));
        await LoadAsync();
        Notice = (allow ? $"'{m.Name}' is now bound to {signIn.Username} in tenant {signIn.TenantId}; the change was recorded." : $"Signed in as {signIn.Username} for mailbox {m.MailboxAddress}.")
                 + (saved.IsSharedMailbox ? " This is treated as a shared mailbox: the signed-in user needs Full Access to it." : "");
    }

    /// <summary>Sign in again as the identity the mailbox is bound to: after a password change, expiry or a revoked session.</summary>
    [RelayCommand]
    private async Task SignInAsync()
    {
        if (Selected is not { IsDelegated: true } row) return;
        var m = row.View.Mailbox;
        await RunAsync(async () => await ApplySignInAsync(m, await SignInCheckedAsync(ClientIdFor(m.Setting("clientId")), m.TenantId, m.SignedInIdentity.Length > 0 ? m.SignedInIdentity : null)));
    }

    /// <summary>Sign in with any work account, in any tenant, in order to bind the mailbox to it. Always ends in the confirmation when it differs.</summary>
    [RelayCommand]
    private async Task SignInAsOtherAsync()
    {
        if (Selected is not { IsDelegated: true } row) return;
        var m = row.View.Mailbox;
        await RunAsync(async () => await ApplySignInAsync(m, await SignInCheckedAsync(ClientIdFor(m.Setting("clientId")), "", null)));
    }

    [RelayCommand]
    private async Task SignOutAsync()
    {
        if (Selected is not { IsDelegated: true } row) return;
        if (!await Services.Dialogs.ConfirmAsync("Sign out",
                $"Sign out {row.SignedIn} for '{row.Name}'?\n\nThe cached sign-in is removed from this computer. Migration to this mailbox stops until someone signs in again. Nothing already migrated is changed.", "Sign out")) return;
        await RunAsync(async () =>
        {
            await Services.SignIn.SignOutAsync(row.View.Mailbox, _signIn);
            await Agent.CallAsync(Api.MailboxesSignedIn, new IdArgs(row.Id));
            await LoadAsync();
            Notice = $"Signed out of '{row.Name}'. Choose Sign in / Reauthenticate to continue migrating to it.";
        });
    }

    [RelayCommand]
    private async Task ToggleEnabledAsync()
    {
        if (Selected is not { } row) return;
        await RunAsync(async () =>
        {
            await Agent.CallAsync<TargetMailbox>(Api.MailboxesSave, new SaveMailboxArgs(row.View.Mailbox with { Enabled = !row.Enabled }));
            await LoadAsync();
            Notice = row.Enabled ? $"'{row.Name}' is disabled; nothing is written to it until it is enabled again." : $"'{row.Name}' is enabled.";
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
            await LoadAsync();
            TestResult = SourcesViewModel.Describe(row.Name, r);
        });
    }

    /// <summary>Exactly what the engineer consents to before anything is written.</summary>
    public static string ProbeConsentText(string name, string address, string folder) =>
        $"Run the write test in the mailbox {address} ('{name}')?\n\n" +
        $"This is the only time MailBridge writes to a mailbox outside the migration itself. With your consent it will, in the folder '{folder}' and nowhere else:\n" +
        $"•  create the folder '{folder}' if it does not exist;\n" +
        "•  store one small test message in it, marked as read and flagged, with a received date in the past; its subject says that it is a MailBridge write test;\n" +
        "•  read that message back and compare it with what was sent;\n" +
        "•  remove the flag from it again;\n" +
        $"•  create a subfolder of '{folder}' and move the test message into it on the server.\n\n" +
        "Nothing else in the mailbox is read or changed. Nothing is deleted: the test message stays in the test folder, and every further test adds one more. " +
        "MailBridge never removes them; you can delete the folder by hand afterwards.\n\n" +
        "The result is kept with the mailbox, shown here and in reports, and the test is recorded in the audit trail.";

    /// <summary>The consented write test (<c>mailboxes.probe</c>). Without the explicit consent nothing is sent to the agent.</summary>
    [RelayCommand]
    private async Task RunProbeAsync()
    {
        if (Selected is not { } row) return;
        var folder = ProbeFolder.Trim().Length > 0 ? ProbeFolder.Trim() : ProbeArgs.DefaultTestFolder;
        Error = null;
        if (!await Services.Dialogs.ConfirmAsync("Write test: your consent", ProbeConsentText(row.Name, row.Address, folder), ProbeConsentConfirm))
        {
            Notice = "The write test was not run. Nothing was written to the mailbox.";
            return;
        }
        await RunAsync(async () =>
        {
            var result = await Agent.CallAsync<MailboxProbeView>(Api.MailboxesProbe, new ProbeArgs(row.Id, folder, Consent: true));
            await LoadAsync();
            ShowProbe(result);
            Notice = ProbeText.Passed(result.Result)
                ? $"Write test passed for {row.Address}. The test message was left in '{result.Result.TestFolderPath}'."
                : $"Write test for {row.Address}: not everything passed. The details are listed below.";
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
