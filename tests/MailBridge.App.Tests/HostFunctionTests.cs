using MailBridge.App.ViewModels;
using MailBridge.Auth;
using MailBridge.Core;
using MailBridge.Engine;
using MailBridge.Ipc;
using MailBridge.Testing;

namespace MailBridge.App.Tests;

/// <summary>One source (Inbox, Filed) mapped to one mailbox through the pages, with one message already copied.</summary>
internal static class Scenario
{
    public const string Tenant = "11111111-1111-1111-1111-111111111111";
    public const string OtherTenant = "22222222-2222-2222-2222-222222222222";

    public static FolderNode Node(SetEditorViewModel e, string path) => e.SourceTree.SelectMany(r => r.Descendants().Prepend(r)).First(n => n.Path == path);

    public static async Task<ShellViewModel> ShellAsync(HostFixture f)
    {
        var shell = new ShellViewModel(f.Services);
        await shell.InitialiseAsync();
        if (shell.Guide != null) await shell.Guide.SkipCommand.ExecuteAsync(null);
        return shell;
    }

    public static async Task<(ShellViewModel Shell, SynItem Item)> ConfiguredAsync(HostFixture f, bool includeChildren = false)
    {
        f.Source.Folder("Inbox"); f.Source.Folder("Filed");
        await f.AddSourceAsync();
        await f.Gateway.CallAsync<TargetMailbox>(Api.MailboxesSave, new TargetMailbox { Id = "dst", Name = "Sales", MailboxAddress = "sales@new.example", SignedInIdentity = "sales@new.example", TenantId = Tenant });
        var shell = await ShellAsync(f);
        await shell.NavigateAsync("mappings");
        await shell.Mappings.NewSetCommand.ExecuteAsync(null);
        var editor = shell.Mappings.Editor!;
        await editor.Pending;
        editor.Name = "Main";
        editor.Defaults.IncludeChildren = includeChildren;
        foreach (var n in editor.SourceTree) n.IsChecked = true;
        editor.MapSameNameCommand.Execute(null);
        editor.Drafts.Single(d => d.SourcePath == "Inbox").TargetPath = "INBOX";
        await editor.ValidateAsync();
        Assert.True(editor.CanSave, editor.SaveBlocker);
        await shell.Mappings.SaveEditorCommand.ExecuteAsync(null);
        Assert.Null(shell.Mappings.Editor);
        var item = f.Source.Deliver("Inbox", Mime.Build("Hello"), notify: true);
        await HostFixture.WaitAsync(() => f.Mailbox.Count("INBOX") == 1, "the first copy");
        return (shell, item);
    }
}

/// <summary>The functions added to the pages, driven through the view models against the real agent host.</summary>
public class HostFunctionTests
{
    // ---- account lists ----

    [Fact]
    public async Task Account_lists_show_sign_in_state_mapped_folders_tracked_items_and_sizes()
    {
        await using var f = new HostFixture();
        var (shell, _) = await Scenario.ConfiguredAsync(f);

        await shell.NavigateAsync("sources");
        var view = (await f.Gateway.CallAsync<List<SourceView>>(Api.SourcesList)).Single();
        var source = shell.Sources.Items.Single();
        Assert.Equal("Not needed", source.SignIn);
        Assert.Equal(("2", "1"), (source.Folders, source.Items));                      // Inbox and Filed are mapped; one message is tracked
        Assert.True(view.BytesTracked > 0 && view.BytesCopied > 0);
        Assert.Equal((Format.Bytes(view.BytesTracked), Format.Bytes(view.BytesCopied)), (source.Size, source.Copied));
        Assert.Equal("Used by 2 mappings", source.UsedBy);

        await shell.NavigateAsync("mailboxes");
        var mailbox = shell.Mailboxes.Items.Single();
        Assert.Equal("sales@new.example", mailbox.SignIn);
        Assert.Equal(("2", "1"), (mailbox.Folders, mailbox.Items));
        Assert.Equal(Format.Bytes(view.BytesCopied), mailbox.Copied);
        Assert.Equal("User", mailbox.MailboxType);
        Assert.Equal(Scenario.Tenant, mailbox.Tenant);

        // Enable / disable from the list, for mailboxes as for sources.
        shell.Mailboxes.Selected = mailbox;
        Assert.Equal("Disable", shell.Mailboxes.EnableText);
        await shell.Mailboxes.ToggleEnabledCommand.ExecuteAsync(null);
        Assert.Null(shell.Mailboxes.Error);
        Assert.False(shell.Mailboxes.Selected!.Enabled);
        Assert.Equal("Disabled", shell.Mailboxes.Selected.State);
        Assert.Equal("Enable", shell.Mailboxes.EnableText);
        await shell.Mailboxes.ToggleEnabledCommand.ExecuteAsync(null);
        Assert.True((await f.Gateway.CallAsync<List<MailboxView>>(Api.MailboxesList)).Single().Mailbox.Enabled);
    }

    [Fact]
    public async Task A_test_result_and_the_selection_stay_with_the_account_they_belong_to()
    {
        await using var f = new HostFixture();
        f.Source.Folder("Inbox"); f.Accounts.Folder("Inbox");
        await f.AddSourceAsync();
        await f.AddSourceAsync("accounts", "accounts@old.example", "accounts@old.example");
        var shell = await Scenario.ShellAsync(f);
        await shell.NavigateAsync("sources");
        shell.Sources.Selected = shell.Sources.Items.Single(i => i.Id == "src");
        await shell.Sources.TestCommand.ExecuteAsync(null);
        Assert.Contains("sales@old.example: connection succeeded", shell.Sources.TestResult);
        // The row was replaced by the refresh (it now says "Connected"); the selection is the current row, not a stale copy.
        Assert.Same(shell.Sources.Items.Single(i => i.Id == "src"), shell.Sources.Selected);
        Assert.Equal("Connected", shell.Sources.Selected!.State);
        shell.Sources.Selected = shell.Sources.Items.Single(i => i.Id == "accounts");
        Assert.Null(shell.Sources.TestResult);                                          // not shown under another account's name
    }

    // ---- Microsoft sign-in for an IMAP source ----

    private static async Task<ShellViewModel> WithMicrosoftSourceAsync(HostFixture f)
    {
        var shell = await Scenario.ShellAsync(f);
        await shell.NavigateAsync("sources");
        shell.Sources.AddImapCommand.Execute(null);
        var e = shell.Sources.Editor!;
        e.Name = "Old tenant";
        e.Address = "shared@old.example";
        e.UseMicrosoft = true;
        Assert.Equal((SourceEditorViewModel.MicrosoftHost, "TLS", "993"), (e.Host, e.Security, e.Port));
        Assert.False(e.ShowPassword);
        Assert.Equal("Save and sign in", e.SaveText);
        f.Kit.SignIn.Result = new SignInResult(Scenario.Tenant, "alice@old.example", "home-a");
        Assert.True(await shell.Sources.SaveAsync(null), e.Error);
        return shell;
    }

    [Fact]
    public async Task An_imap_source_signs_in_with_microsoft_and_no_password_is_stored()
    {
        await using var f = new HostFixture();
        var shell = await WithMicrosoftSourceAsync(f);

        // Saved, then signed in interactively for IMAP only, with the client id the agent reported; the agent recorded who signed in.
        var request = Assert.Single(f.Kit.SignIn.Requests);
        Assert.Equal((HostFixture.TestClientId, "", null), (request.ClientId, request.TenantId, request.LoginHint));
        Assert.Equal([SourceKind.Imap], f.Kit.SignIn.SourceKinds);
        var view = (await f.Gateway.CallAsync<List<SourceView>>(Api.SourcesList)).Single();
        Assert.Equal((SourceAuth.MicrosoftOAuth, Scenario.Tenant, "alice@old.example", "home-a"),
            (view.Account.Setting(SourceAuth.Setting), view.Account.Setting(SourceAuth.TenantSetting), view.Account.Setting(SourceAuth.IdentitySetting), view.Account.Setting(SourceAuth.HomeAccountSetting)));
        Assert.False(view.HasSecret);
        var row = shell.Sources.Selected!;
        Assert.True(row.UsesMicrosoft);
        Assert.False(row.UsesPassword);
        Assert.Contains("alice@old.example", row.SignInDetail);
        Assert.True(shell.Sources.CanSignIn);
        Assert.False(shell.Sources.ShowPassword);
        Assert.Contains("Signed in as alice@old.example", shell.Sources.Notice);

        // A password can never be attached to such an account from the list.
        Assert.False(await shell.Sources.SetPasswordAsync("hunter2", row.Id));
        Assert.False((await f.Gateway.CallAsync<List<SourceView>>(Api.SourcesList)).Single().HasSecret);

        // Signing in again as the same identity (after a password change) needs no confirmation; the hint is the bound identity.
        f.Kit.SignIn.Result = new SignInResult(Scenario.Tenant, "ALICE@old.example", "home-a2");
        await shell.Sources.SignInCommand.ExecuteAsync(null);
        Assert.Null(shell.Sources.Error);
        Assert.Empty(f.Kit.Dialogs.Confirms);
        Assert.Equal((Scenario.Tenant, "alice@old.example"), (f.Kit.SignIn.Requests.Last().TenantId, f.Kit.SignIn.Requests.Last().LoginHint));

        // The form shows who is bound and locks the tenant; switching back to a password drops the sign-in settings.
        shell.Sources.EditCommand.Execute(null);
        var edit = shell.Sources.Editor!;
        Assert.True(edit.UseMicrosoft);
        Assert.Equal("ALICE@old.example", edit.BoundIdentity);
        Assert.False(edit.TenantEditable);
        Assert.Equal("Save", edit.SaveText);
        shell.Sources.CancelEditCommand.Execute(null);

        // Sign out: the cached sign-in is removed in the window's process and the agent is made to drop its connection.
        await shell.Sources.SignOutCommand.ExecuteAsync(null);
        Assert.Null(shell.Sources.Error);
        Assert.Contains(row.Id, f.Kit.SignIn.SignedOut);

        // "Sign out of Microsoft everywhere" under Settings covers sources that sign in with Microsoft as well as mailboxes.
        f.Kit.SignIn.SignedOut.Clear();
        await shell.NavigateAsync("settings");
        await shell.Settings.SignOutEverywhereCommand.ExecuteAsync(null);
        Assert.Null(shell.Settings.Error);
        Assert.Contains("every mailbox and every source account", f.Kit.Dialogs.Confirms.Last());
        Assert.Equal([row.Id], f.Kit.SignIn.SignedOut);
        Assert.Contains("0 mailboxes and 1 source account.", shell.Settings.Notice);
    }

    [Fact]
    public async Task Signing_a_source_in_as_someone_else_asks_first_and_only_then_changes_the_binding()
    {
        await using var f = new HostFixture();
        var shell = await WithMicrosoftSourceAsync(f);
        var id = shell.Sources.Selected!.Id;
        SourceAccount Stored() => f.Host!.Store.SourceAccount(id)!;

        // Another identity in another tenant: explicit confirmation, declined => nothing reaches the agent.
        f.Kit.SignIn.Result = new SignInResult(Scenario.OtherTenant, "bob@other.example", "home-b");
        f.Kit.Dialogs.ConfirmAnswer = false;
        await shell.Sources.SignInAsOtherCommand.ExecuteAsync(null);
        var prompt = Assert.Single(f.Kit.Dialogs.Confirms);
        Assert.Contains("alice@old.example", prompt);
        Assert.Contains($"tenant {Scenario.Tenant} → {Scenario.OtherTenant}", prompt);
        Assert.Contains("signed-in identity alice@old.example → bob@other.example", prompt);
        Assert.Contains("nothing is saved", prompt);
        Assert.Equal(("alice@old.example", Scenario.Tenant), (Stored().Setting(SourceAuth.IdentitySetting), Stored().Setting(SourceAuth.TenantSetting)));
        Assert.Contains("Nothing was changed", shell.Sources.Notice);
        // "A different identity" signs in against any tenant and without a hint.
        Assert.Equal(("", null), (f.Kit.SignIn.Requests.Last().TenantId, f.Kit.SignIn.Requests.Last().LoginHint));

        // Confirmed: the agent accepts the change (it refuses it without the explicit permission) and audits it.
        f.Kit.Dialogs.ConfirmAnswer = true;
        await shell.Sources.SignInAsOtherCommand.ExecuteAsync(null);
        Assert.Null(shell.Sources.Error);
        Assert.Equal(("bob@other.example", Scenario.OtherTenant), (Stored().Setting(SourceAuth.IdentitySetting), Stored().Setting(SourceAuth.TenantSetting)));
        Assert.Equal(1, f.Host!.Store.Db.Scalar<long>("SELECT COUNT(*) FROM audit WHERE action='source.identity-change'"));
        Assert.Contains("now bound to bob@other.example", shell.Sources.Notice);
    }

    // ---- identity change of a mailbox ----

    [Fact]
    public async Task Reauthenticating_a_mailbox_as_someone_else_asks_first_and_only_then_sends_the_permission()
    {
        await using var f = new HostFixture();
        var (shell, _) = await Scenario.ConfiguredAsync(f);
        await shell.NavigateAsync("mailboxes");
        shell.Mailboxes.Selected = shell.Mailboxes.Items.Single();
        TargetMailbox Stored() => f.Host!.Store.TargetMailbox("dst")!;

        // The same identity: no question.
        f.Kit.SignIn.Result = new SignInResult(Scenario.Tenant, "sales@new.example", "home-s");
        await shell.Mailboxes.SignInCommand.ExecuteAsync(null);
        Assert.Null(shell.Mailboxes.Error);
        Assert.Empty(f.Kit.Dialogs.Confirms);
        Assert.Equal((Scenario.Tenant, "sales@new.example"), (f.Kit.SignIn.Requests.Last().TenantId, f.Kit.SignIn.Requests.Last().LoginHint));

        // Somebody else: declined => the mailbox keeps its identity and the agent was not asked to save anything.
        f.Kit.SignIn.Result = new SignInResult(Scenario.Tenant, "mallory@new.example", "home-m");
        f.Kit.Dialogs.ConfirmAnswer = false;
        await shell.Mailboxes.SignInCommand.ExecuteAsync(null);
        var prompt = Assert.Single(f.Kit.Dialogs.Confirms);
        Assert.Contains("signed-in identity sales@new.example → mallory@new.example", prompt);
        Assert.Contains("Full Access", prompt);
        Assert.Equal("sales@new.example", Stored().SignedInIdentity);
        Assert.Contains("Nothing was changed", shell.Mailboxes.Notice);
        Assert.Equal(0, f.Host!.Store.Db.Scalar<long>("SELECT COUNT(*) FROM audit WHERE action='target.identity-change'"));

        // Confirmed, in another tenant: saved with the permission, audited, and from then on a shared mailbox.
        f.Kit.SignIn.Result = new SignInResult(Scenario.OtherTenant, "bob@other.example", "home-b");
        f.Kit.Dialogs.ConfirmAnswer = true;
        await shell.Mailboxes.SignInAsOtherCommand.ExecuteAsync(null);
        Assert.Null(shell.Mailboxes.Error);
        Assert.Equal(("bob@other.example", Scenario.OtherTenant), (Stored().SignedInIdentity, Stored().TenantId));
        Assert.Equal(1, f.Host.Store.Db.Scalar<long>("SELECT COUNT(*) FROM audit WHERE action='target.identity-change'"));
        Assert.True(shell.Mailboxes.Selected!.IsShared);
        Assert.Equal("bob@other.example", shell.Mailboxes.Selected.SignIn);

        // In the form the tenant of a signed-in mailbox cannot be typed over; switching to certificate sign-in is an identity change too.
        shell.Mailboxes.EditCommand.Execute(null);
        var e = shell.Mailboxes.Editor!;
        Assert.False(e.TenantEditable);
        Assert.Contains("Sign in as a different identity", e.TenantHelp);
        e.Certificate = true;
        e.CertThumbprint = "AA BB CC DD EE FF 00 11";
        Assert.True(e.TenantEditable);
        f.Kit.Dialogs.ConfirmAnswer = false;
        await shell.Mailboxes.SaveCommand.ExecuteAsync(null);
        Assert.Contains("sign-in mode Delegated → Certificate", f.Kit.Dialogs.Confirms.Last());
        Assert.NotNull(shell.Mailboxes.Editor);
        Assert.Contains("Nothing was saved", shell.Mailboxes.Editor!.Error);
        Assert.Equal(TargetAuthMode.Delegated, Stored().AuthMode);
        f.Kit.Dialogs.ConfirmAnswer = true;
        await shell.Mailboxes.SaveCommand.ExecuteAsync(null);
        Assert.Null(shell.Mailboxes.Editor);
        Assert.Equal(TargetAuthMode.Certificate, Stored().AuthMode);

        // A certificate mailbox: no interactive sign-in or sign-out, and the page says why.
        var row = shell.Mailboxes.Selected!;
        Assert.False(row.IsDelegated);
        Assert.False(shell.Mailboxes.CanSignIn);
        Assert.True(shell.Mailboxes.HasSignInNote);
        Assert.Contains("certificate sign-in", shell.Mailboxes.SignInNote);
        Assert.Contains("Windows certificate store", shell.Mailboxes.SignInNote);
        Assert.StartsWith("Certificate …", row.SignIn);
        var signIns = f.Kit.SignIn.SignIns;
        await shell.Mailboxes.SignInCommand.ExecuteAsync(null);
        await shell.Mailboxes.SignInAsOtherCommand.ExecuteAsync(null);
        await shell.Mailboxes.SignOutCommand.ExecuteAsync(null);
        Assert.Equal(signIns, f.Kit.SignIn.SignIns);
        Assert.DoesNotContain("dst", f.Kit.SignIn.SignedOut);
    }

    // ---- write test ----

    [Fact]
    public async Task The_write_test_runs_only_with_consent_and_its_result_is_shown_and_kept()
    {
        await using var f = new HostFixture();
        var probed = new List<string>();
        f.WrapDestination = inner => new ProbingDestination(inner, probed, moveWorks: false);
        var (shell, _) = await Scenario.ConfiguredAsync(f);
        await shell.NavigateAsync("mailboxes");
        shell.Mailboxes.Selected = shell.Mailboxes.Items.Single();
        Assert.Equal("Not run", shell.Mailboxes.Selected!.WriteTest);
        Assert.Contains("has not been run", shell.Mailboxes.ProbeSummary);
        Assert.Equal(ProbeArgs.DefaultTestFolder, shell.Mailboxes.ProbeFolder);

        // The prompt says exactly what will be written and that the test messages stay; declining writes nothing.
        f.Kit.Dialogs.ConfirmAnswer = false;
        await shell.Mailboxes.RunProbeCommand.ExecuteAsync(null);
        var prompt = Assert.Single(f.Kit.Dialogs.Confirms);
        Assert.Contains("sales@new.example", prompt);
        Assert.Contains("create the folder 'MailBridge Test' if it does not exist", prompt);
        Assert.Contains("store one small test message", prompt);
        Assert.Contains("move the test message", prompt);
        Assert.Contains("Nothing is deleted: the test message stays in the test folder", prompt);
        Assert.Contains("only time MailBridge writes to a mailbox outside the migration", prompt);
        Assert.Empty(probed);
        Assert.False(f.Mailbox.Folders.ContainsKey("MailBridge Test"));
        Assert.Contains("Nothing was written", shell.Mailboxes.Notice);

        // A folder that mappings write to is refused by the agent, and its message is shown.
        f.Kit.Dialogs.ConfirmAnswer = true;
        shell.Mailboxes.ProbeFolder = "Filed";
        await shell.Mailboxes.RunProbeCommand.ExecuteAsync(null);
        Assert.Contains("mappings write to", shell.Mailboxes.Error);
        Assert.Empty(probed);

        // With consent, in a folder of its own.
        shell.Mailboxes.ProbeFolder = "MailBridge Test";
        await shell.Mailboxes.RunProbeCommand.ExecuteAsync(null);
        Assert.Null(shell.Mailboxes.Error);
        Assert.Equal(["MailBridge Test"], probed);
        Assert.Equal(1, f.Mailbox.Count("INBOX"));                                      // nothing outside the test folder
        Assert.Contains(shell.Mailboxes.ProbeLines, l => l == "Store a message: yes");
        Assert.Contains(shell.Mailboxes.ProbeLines, l => l == "Move the message on the server: NO");
        Assert.Contains(shell.Mailboxes.ProbeLines, l => l.StartsWith("Largest message the server says it accepts: 35"));
        Assert.Contains(shell.Mailboxes.ProbeLines, l => l.Contains("moves cannot be mirrored"));
        Assert.Contains("Not passed", shell.Mailboxes.ProbeSummary);
        Assert.Contains("move the message on the server", shell.Mailboxes.ProbeSummary);
        Assert.Contains("not everything passed", shell.Mailboxes.Notice);

        // Later, from what the agent kept: in the list, in a fresh view model and in the preflight facts.
        var again = new MailboxesViewModel(f.Services);
        await again.RefreshAsync();
        again.Selected = again.Items.Single();
        Assert.StartsWith("Not passed on ", again.Selected!.WriteTest);
        Assert.Contains(again.ProbeLines, l => l == "Store a message: yes");
        await shell.NavigateAsync("mappings");
        await shell.Mappings.EditSetCommand.ExecuteAsync(null);
        await shell.Mappings.Editor!.Pending;
        Assert.StartsWith("Not passed on ", shell.Mappings.Editor.MailboxFacts.Single().WriteTest);
    }

    // ---- local state removal ----

    [Fact]
    public async Task Local_state_is_removed_only_after_the_typed_confirmation_and_then_the_application_is_told_to_close()
    {
        await using var f = new HostFixture();
        var (shell, _) = await Scenario.ConfiguredAsync(f);
        var exits = 0;
        shell.ExitRequested += () => exits++;
        await shell.NavigateAsync("settings");
        var s = shell.Settings;

        // Where the data is: the database and the logs, with their real paths, and a folder to open for each.
        Assert.Equal(f.Paths.UserData, s.DataDirectory);
        Assert.Contains(s.Storage, r => r.Path == f.Paths.Database);
        var logs = s.Storage.Single(r => r.Path == f.Paths.Logs);
        s.OpenStorageCommand.Execute(logs);
        Assert.Equal(f.Paths.Logs, f.Kit.Shell.Opened.Last());
        s.OpenStorageCommand.Execute(s.Storage.Single(r => r.Path == f.Paths.Database));
        Assert.Equal(f.Paths.UserData, f.Kit.Shell.Opened.Last());                     // a file: the folder that holds it
        Assert.Contains("DPAPI", s.SecureStorageText);
        Assert.Contains("/app/licences", s.LicencesText);

        await s.PreviewRemovalCommand.ExecuteAsync(null);
        Assert.True(s.IsRemoving);
        Assert.Equal(LocalState.Warning, s.RemovalWarning);
        Assert.Contains(s.RemovalItems, r => r.Path == f.Paths.Database);
        Assert.Contains(s.RemovalKept, k => k.Contains(f.Paths.Reports));
        Assert.False(s.AutoRefresh);                                                    // a timer never replaces what is being confirmed

        // The agent itself refuses anything but the exact text; the page does not even send it.
        s.RemovalConfirmation = "delete migration state";
        await s.ConfirmRemovalCommand.ExecuteAsync(null);
        Assert.True(File.Exists(f.Paths.Database));
        Assert.Equal(0, exits);

        s.RemovalConfirmation = LocalState.ConfirmationText;
        await s.ConfirmRemovalCommand.ExecuteAsync(null);
        Assert.Null(s.Error);
        Assert.False(File.Exists(f.Paths.Database));
        Assert.False(Directory.Exists(f.Paths.Secrets));
        Assert.True(Directory.Exists(f.Paths.Reports));                                 // exported reports are kept
        Assert.Contains("No mailbox content was touched", f.Kit.Dialogs.Messages.Single());
        Assert.Equal(1, exits);
        Assert.Equal(1, f.Mailbox.Count("INBOX"));                                      // the migrated message is still in the mailbox
        await f.Host!.Service.ShutdownRequested.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.True(f.Gateway.StopRequested);                                           // and the agent is not started again
    }

    // ---- reports: what the redaction note promises ----

    [Fact]
    public async Task The_redaction_note_says_what_a_redacted_report_really_hides_and_what_it_keeps()
    {
        await using var f = new HostFixture();
        f.Source.Folder("Filed/Zebra crossing");
        await f.Gateway.CallAsync(Api.JobSet, new JobDetails { Customer = "Example Ltd", Engineer = "R. Jones", Reference = "MIG-1042" });
        var (shell, _) = await Scenario.ConfiguredAsync(f, includeChildren: true);
        f.Source.Deliver("Filed/Zebra crossing", Mime.Build("Zanzibar invoice 4471"), notify: true);
        await shell.DeltaNowCommand.ExecuteAsync(null);
        await HostFixture.WaitAsync(() => f.Mailbox.Count("Filed/Zebra crossing") == 1, "the copy in the folder below the top level");

        await shell.NavigateAsync("verification");
        var v = shell.Verification;
        v.ExportKind = "verification";
        v.ExportFormat = "json";
        await v.ExportCommand.ExecuteAsync(null);
        Assert.Null(v.Error);
        Assert.StartsWith("Redacted report", v.Notice);
        var redacted = File.ReadAllText(v.LastExport!);

        // Hidden: the part of an address before the @, and every folder name below the top level.
        var note = VerificationViewModel.RedactionNoteText;
        Assert.Contains("the part of every mail address before the @", note);
        Assert.DoesNotContain("sales@old.example", redacted);
        Assert.DoesNotContain("sales@new.example", redacted);
        Assert.Contains("every folder name below the top level", note);
        Assert.DoesNotContain("Zebra crossing", redacted);
        // Kept: mail domains, top-level folder names, the customer, engineer, reference and set names.
        Assert.Contains("Mail domains, top-level folder names, the customer, engineer, reference and replication set names", note);
        Assert.Contains("@old.example", redacted);
        Assert.Contains("@new.example", redacted);
        Assert.Contains("Filed/Folder-", redacted);
        Assert.Contains("Example Ltd", redacted);
        Assert.Contains("R. Jones", redacted);
        Assert.Contains("MIG-1042", redacted);
        Assert.Contains("Main", redacted);
        // The device and the Windows user are tokens too.
        Assert.Contains("the device name and the Windows user", note);
        Assert.Contains("Device-", redacted);
        Assert.Contains("User-", redacted);
        // Subjects are in no report at all.
        Assert.Contains("Message subjects and message identifiers are left out of every report", note);
        Assert.DoesNotContain("Zanzibar", redacted);
        // The note does not promise secrecy it cannot give.
        Assert.Contains("pseudonymisation for sharing, not encryption", note);

        // The full report is only written after the confirmation, and shows what the redacted one hides (still no subjects).
        v.ExportFull = true;
        f.Kit.Dialogs.ConfirmAnswer = false;
        var before = v.LastExport;
        await v.ExportCommand.ExecuteAsync(null);
        Assert.Equal(before, v.LastExport);
        f.Kit.Dialogs.ConfirmAnswer = true;
        await v.ExportCommand.ExecuteAsync(null);
        Assert.StartsWith("Full (unredacted) report", v.Notice);
        var full = File.ReadAllText(v.LastExport!);
        Assert.Contains("sales@old.example", full);
        Assert.Contains("Zebra crossing", full);
        Assert.DoesNotContain("Zanzibar", full);
    }

    // ---- settings against the real agent ----

    [Fact]
    public async Task New_engine_settings_and_the_users_client_id_are_stored_by_the_agent()
    {
        await using var f = new HostFixture();
        var (shell, _) = await Scenario.ConfiguredAsync(f);
        await shell.NavigateAsync("settings");
        var s = shell.Settings;
        Assert.Equal(HostFixture.TestClientId, s.ClientId);
        Assert.Contains("this Windows user's own id", s.ClientIdStatus);
        Assert.Equal((4, 20000), (s.PerTenantConcurrency, s.MaxQueuedUploadsPerSet));

        s.PerTenantConcurrency = 2;
        s.MaxQueuedUploadsPerSet = 1000;
        s.ClientId = "55555555-5555-5555-5555-555555555555";
        await s.SaveCommand.ExecuteAsync(null);
        Assert.Null(s.Error);
        var stored = await f.Gateway.CallAsync<EngineSettings>(Api.SettingsGet);
        Assert.Equal((2, 1000), (stored.PerTenantConcurrency, stored.MaxQueuedUploadsPerSet));
        var signIn = await f.Gateway.CallAsync<SignInConfig>(Api.SignInGet);
        Assert.Equal(("55555555-5555-5555-5555-555555555555", "55555555-5555-5555-5555-555555555555"), (signIn.EntraClientId, signIn.EffectiveClientId));
        Assert.Equal(1, f.Host!.Store.Db.Scalar<long>("SELECT COUNT(*) FROM audit WHERE action='signin.change'"));

        // The mailbox page uses what the agent now reports for the next sign-in.
        await shell.NavigateAsync("mailboxes");
        Assert.Contains("55555555-5555-5555-5555-555555555555", shell.Mailboxes.ClientIdStatus);
        shell.Mailboxes.Selected = shell.Mailboxes.Items.Single();
        f.Kit.SignIn.Result = new SignInResult(Scenario.Tenant, "sales@new.example", "home-s");
        await shell.Mailboxes.SignInCommand.ExecuteAsync(null);
        Assert.Equal("55555555-5555-5555-5555-555555555555", f.Kit.SignIn.Requests.Last().ClientId);

        // Sign out of Microsoft everywhere: every delegated mailbox, after a confirmation.
        await shell.NavigateAsync("settings");
        f.Kit.Dialogs.ConfirmAnswer = false;
        await s.SignOutEverywhereCommand.ExecuteAsync(null);
        Assert.Empty(f.Kit.SignIn.SignedOut);
        f.Kit.Dialogs.ConfirmAnswer = true;
        await s.SignOutEverywhereCommand.ExecuteAsync(null);
        Assert.Null(s.Error);
        Assert.Equal(["dst"], f.Kit.SignIn.SignedOut);
        Assert.Contains("1 mailbox and 0 source accounts", s.Notice);

        // The bulk-change window is a setting of the replication set.
        await shell.NavigateAsync("mappings");
        await shell.Mappings.EditSetCommand.ExecuteAsync(null);
        var editor = shell.Mappings.Editor!;
        await editor.Pending;
        Assert.Equal(900, editor.BulkChangeWindowSeconds);
        editor.BulkChangeWindowSeconds = 300;
        await shell.Mappings.SaveEditorCommand.ExecuteAsync(null);
        Assert.Null(shell.Mappings.Editor);
        Assert.Equal(300, (await f.Gateway.CallAsync<List<SetView>>(Api.SetsList)).Single().Set.BulkChangeWindowSeconds);
    }
}
