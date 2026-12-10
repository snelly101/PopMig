using MailBridge.App.ViewModels;
using MailBridge.Ipc;
using MailBridge.Testing;

namespace MailBridge.App.Tests;

/// <summary>
/// The rendering test (Windows only) draws the new screens along <see cref="NewScreens.WalkAsync"/>. This walks
/// the same path through the view models against the real agent host, from the same opening scenario, and checks
/// at every stop that the state the picture is meant to show is really there.
/// </summary>
public class NewScreensTests
{
    /// <summary>The opening scenario of the rendering test, step for step, without a window.</summary>
    private static async Task<ShellViewModel> OpeningScenarioAsync(HostFixture f)
    {
        foreach (var p in new[] { "Inbox", "Sent Items", "Customers", "Customers/ABC Ltd", "Customers/Old leads", "Deleted Items", "Projects" }) f.Source.Folder(p);
        f.Accounts.Folder("Inbox");
        for (var i = 0; i < 12; i++) f.Source.Deliver("Inbox", Mime.Build($"History {i}"));
        var shell = new ShellViewModel(f.Services);
        await shell.InitialiseAsync();
        Assert.True(shell.GuideOpen);
        var guide = shell.Guide!;
        guide.Customer = "Example Ltd"; guide.Engineer = "R. Jones"; guide.Reference = "MIG-1042";
        await guide.NextCommand.ExecuteAsync(null);
        await f.AddSourceAsync();
        await f.AddSourceAsync("accounts", "accounts@old.example", "accounts@old.example");
        await guide.Sources.RefreshAsync();
        await guide.NextCommand.ExecuteAsync(null);
        foreach (var (name, address) in new[] { ("Sales", "sales@new.example"), ("Finance", "finance@new.example") })
        {
            guide.Mailboxes.AddCommand.Execute(null);
            guide.Mailboxes.Editor!.Name = name;
            guide.Mailboxes.Editor.MailboxAddress = address;
            await guide.Mailboxes.SaveCommand.ExecuteAsync(null);
            Assert.Null(guide.Mailboxes.Error);
        }
        await guide.NextCommand.ExecuteAsync(null);
        var editor = guide.Editor!;
        await editor.Pending;
        FolderNode Node(string path) => editor.SourceTree.SelectMany(r => r.Descendants().Prepend(r)).First(n => n.Path == path);
        editor.SelectedSource = editor.SourceAccounts.Single(s => s.Id == "src");
        editor.SelectedMailbox = editor.Mailboxes.Single(m => m.Address == "sales@new.example");
        await editor.Pending;
        Node("Inbox").IsChecked = true;
        Node("Sent Items").IsChecked = true;
        Node("Customers").IsChecked = true;
        Node("Customers/Old leads").IsChecked = false;
        editor.MapSelectedCommand.Execute(null);
        editor.SelectedSource = editor.SourceAccounts.Single(s => s.Id == "accounts");
        editor.SelectedMailbox = editor.Mailboxes.Single(m => m.Address == "finance@new.example");
        await editor.Pending;
        editor.DropOnDestination(Node("Inbox"), editor.DestTree.Single(n => n.Path == "INBOX"));
        await editor.Pending;
        await guide.NextCommand.ExecuteAsync(null);
        await guide.NextCommand.ExecuteAsync(null);
        await guide.RunPreflightCommand.ExecuteAsync(null);
        Assert.True(guide.CanNext, guide.NextBlocker);
        await guide.NextCommand.ExecuteAsync(null);
        await guide.StartCommand.ExecuteAsync(null);
        Assert.False(shell.GuideOpen);

        var item = f.Source.Deliver("Inbox", Mime.Build("Order 77"), notify: true);
        f.Accounts.Deliver("Inbox", Mime.Build("Invoice 12", to: "accounts@old.example"), notify: true);
        await HostFixture.WaitAsync(() => f.Mailbox.Count("INBOX") == 13 && f.Finance.Count("INBOX") == 1, "the first copies");
        f.Source.Move("Inbox", item, "Customers/ABC Ltd");
        await shell.DeltaNowCommand.ExecuteAsync(null);
        await HostFixture.WaitAsync(() => f.Mailbox.Count("Customers/ABC Ltd") == 1, "the move");
        await HostFixture.WaitAsync(async () => { await shell.PollStatusAsync(); return shell.Status!.UpToDate; }, "up to date");
        return shell;
    }

    [Fact]
    public async Task Every_new_screen_the_rendering_test_draws_is_reached_and_shows_what_it_is_meant_to_show()
    {
        await using var f = new HostFixture();
        var probed = new List<string>();
        f.WrapDestination = inner => new ProbingDestination(inner, probed, moveWorks: true);
        var shell = await OpeningScenarioAsync(f);
        var seen = new List<string>();
        var mappingsBefore = (await f.Gateway.CallAsync<List<SetView>>(Api.SetsList)).Single().Mappings.Count;
        Assert.Equal(4, mappingsBefore);                                                // Inbox, Sent Items, Customers; and the accounts Inbox

        await foreach (var state in NewScreens.WalkAsync(f, shell))
        {
            seen.Add(state.Name);
            // The same rule as the rendering test: outside the guide, a page that shows an error is a failure.
            if (!shell.GuideOpen) Assert.True(string.IsNullOrEmpty(shell.CurrentPage.Error), $"{state.Name}: {shell.CurrentPage.Error}");
            switch (state.Name)
            {
                case "queue-held-by-the-safety-stop":
                    Assert.Contains("Held by the safety stop", shell.Queue.Items.Single().NextAction);
                    Assert.Contains("every write to Microsoft 365 is halted", shell.Queue.HoldText);
                    Assert.Equal(StatusCategory.SafetyStop, shell.Summary.Category);
                    break;
                case "dashboard-safety-stop":
                    Assert.Same(shell.Dashboard, shell.CurrentPage);
                    Assert.Contains("halts every write to Microsoft 365", shell.Summary.Detail);
                    break;
                case "queue-completed":
                    Assert.All(shell.Queue.Items, r => Assert.Equal("Done", r.State));
                    Assert.All(shell.Queue.Items, r => Assert.Contains("finished and confirmed", r.NextAction));
                    break;
                case "queue-verification-tab":
                    Assert.Equal("verification", shell.Queue.Tab.Key);
                    Assert.Equal("Nothing here.", shell.Queue.PageText);
                    break;
                case "activity-folder-filter":
                    Assert.NotEmpty(shell.Activity.Items);
                    Assert.All(shell.Activity.Items, a => Assert.Contains("Customers", a.Folder + " " + a.Detail, StringComparison.OrdinalIgnoreCase));
                    break;
                case "sources-editor-microsoft-sign-in":
                    Assert.True(shell.Sources.Editor!.ShowMicrosoft);
                    Assert.False(shell.Sources.Editor.ShowPassword);
                    Assert.Equal("Save and sign in", shell.Sources.Editor.SaveText);
                    break;
                case "mailboxes-write-test":
                    Assert.Equal([ProbeArgs.DefaultTestFolder], probed);
                    Assert.Contains(shell.Mailboxes.ProbeLines, l => l == "Store a message: yes");
                    Assert.Contains("Write test passed", shell.Mailboxes.Notice);
                    Assert.NotEqual("Not run", shell.Mailboxes.Selected!.WriteTest);
                    break;
                case "mappings-editor-what-the-edit-changes":
                    var change = Assert.Single(shell.Mappings.Editor!.Changes);
                    Assert.Equal("Added", change.Change);
                    Assert.Contains("Projects", change.Source);
                    Assert.Contains("1 added", shell.Mappings.Editor.ChangesSummary);
                    break;
                case "cutover-1-connections-scope-permissions":
                    var wizard = shell.Verification.Wizard!;
                    Assert.Equal(4, wizard.Tests.Count);
                    Assert.NotEmpty(wizard.Scope);
                    Assert.Equal(2, wizard.Permissions.Count);
                    Assert.Contains(wizard.Permissions, p => p.WriteTest.StartsWith("Passed", StringComparison.Ordinal));
                    break;
                case "cutover-3-delta-and-queue":
                    Assert.True(shell.Verification.Wizard!.IsDrain);
                    Assert.Contains("every requested rescan has finished", shell.Verification.Wizard.DeltaText);
                    break;
                case "cutover-4-verified":
                    Assert.True(shell.Verification.Wizard!.IsVerify);
                    Assert.NotEmpty(shell.Verification.Wizard.Folders);
                    Assert.Null(shell.Verification.Wizard.Error);
                    break;
                case "cutover-5-check":
                    Assert.True(shell.Verification.Wizard!.HasResult);
                    Assert.Null(shell.Verification.Wizard.Error);
                    break;
                case "cutover-6-decision":
                    Assert.True(shell.Verification.Wizard!.IsDecision);
                    Assert.False(shell.Verification.Wizard.MonitoringStopped);
                    Assert.NotEqual("", shell.Verification.Wizard.GapText);
                    break;
                case "settings-remove-local-state":
                    Assert.True(shell.Settings.IsRemoving);
                    Assert.Equal(LocalState.Warning, shell.Settings.RemovalWarning);
                    Assert.False(shell.Settings.CanConfirmRemoval);
                    break;
                case "guide-waiting-behind-a-page":
                    Assert.True(shell.GuideWaiting);
                    Assert.False(shell.GuideNav.IsCurrent);
                    Assert.Equal("queue", shell.Pages.Single(p => p.IsCurrent).Key);
                    Assert.Contains("waiting at step 2 (Sources)", shell.GuideWaitingText);
                    break;
                case var name when name.StartsWith("guide-again-", StringComparison.Ordinal):
                    Assert.True(shell.GuideOpen);
                    Assert.True(shell.GuideNav.IsCurrent);
                    Assert.DoesNotContain(shell.Pages, p => p.IsCurrent);
                    Assert.Equal(int.Parse(name.Split('-')[2]), shell.Guide!.Current.Number);
                    Assert.Null(shell.Guide.Error);
                    if (name.EndsWith("6-preflight", StringComparison.Ordinal)) Assert.True(shell.Guide.CanNext, shell.Guide.NextBlocker);
                    break;
                default:
                    Assert.Fail($"The state '{state.Name}' is drawn but not checked here.");
                    break;
            }
        }

        Assert.Equal(22, seen.Count);
        Assert.Equal(seen.Count, seen.Distinct().Count());
        // The walk leaves things as it found them: one set, nothing paused, the safety stop off, the guide closed, no state removed.
        Assert.Null(shell.Guide);
        var set = Assert.Single(await f.Gateway.CallAsync<List<SetView>>(Api.SetsList));
        Assert.False(set.Set.Paused);
        Assert.Equal(mappingsBefore, set.Mappings.Count);                               // the edit and the second guide were not saved
        Assert.False(shell.Status!.SafetyStop);
        Assert.Equal(2, (await f.Gateway.CallAsync<List<SourceView>>(Api.SourcesList)).Count);
        Assert.True(File.Exists(Path.Combine(f.Paths.UserData, "state.db")) || Directory.EnumerateFiles(f.Paths.UserData, "*.db", SearchOption.AllDirectories).Any());
    }
}
