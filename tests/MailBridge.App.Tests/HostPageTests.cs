using MailBridge.App.ViewModels;
using MailBridge.Core;
using MailBridge.Engine;
using MailBridge.Ipc;
using MailBridge.Testing;

namespace MailBridge.App.Tests;

/// <summary>Pages whose content follows the engine: guide, mappings, queue, activity, verification and the cutover wizard, against the real agent host.</summary>
public class HostPageTests
{
    // ---- the guide and the sidebar ----

    [Fact]
    public async Task While_the_guide_is_on_screen_no_page_is_marked_current_and_choosing_a_page_keeps_the_guide_waiting()
    {
        await using var f = new HostFixture();
        f.Source.Folder("Inbox");
        await f.AddSourceAsync();
        var shell = new ShellViewModel(f.Services);
        await shell.InitialiseAsync();

        // The guide is what the content area shows: its own entry is current, no page is.
        Assert.True(shell.GuideOpen);
        Assert.True(shell.HasGuide);
        Assert.True(shell.GuideNav.IsCurrent);
        Assert.All(shell.Pages, p => Assert.False(p.IsCurrent));
        Assert.Contains("current", shell.GuideNav.AccessibleName);

        // Something is typed into the guide, then a page is chosen in the sidebar.
        var guide = shell.Guide!;
        guide.Customer = "Example Ltd";
        await guide.NextCommand.ExecuteAsync(null);
        Assert.True(guide.IsSources);
        await shell.NavigateToCommand.ExecuteAsync("sources");
        Assert.False(shell.GuideOpen);
        Assert.True(shell.GuideWaiting);
        Assert.Same(guide, shell.Guide);                                               // not closed, nothing lost
        Assert.Same(shell.Sources, shell.CurrentPage);
        Assert.Equal(["sources"], shell.Pages.Where(p => p.IsCurrent).Select(p => p.Key));
        Assert.False(shell.GuideNav.IsCurrent);
        Assert.Contains("waiting at step 2 (Sources)", shell.GuideWaitingText);
        Assert.Single(shell.Sources.Items);                                            // the page really loaded

        // Another page, the same page again, the notification-area route: always the page, exactly one entry current.
        await shell.NavigateAsync("issues");
        await shell.NavigateAsync("issues");
        Assert.Equal(["issues"], shell.Pages.Where(p => p.IsCurrent).Select(p => p.Key));
        Assert.False(shell.GuideNav.IsCurrent);

        // Back to the guide: where it was, and again no page is current.
        Assert.True(shell.ResumeGuideCommand.CanExecute(null));
        shell.ResumeGuideCommand.Execute(null);
        Assert.True(shell.GuideOpen);
        Assert.False(shell.GuideWaiting);
        Assert.True(guide.IsSources);
        Assert.Equal("Example Ltd", guide.Customer);
        Assert.True(shell.GuideNav.IsCurrent);
        Assert.All(shell.Pages, p => Assert.False(p.IsCurrent));

        // "Set-up guide…" on the Dashboard returns to the waiting guide instead of starting a second one.
        await shell.NavigateAsync("dashboard");
        await shell.OpenGuideCommand.ExecuteAsync(null);
        Assert.Same(guide, shell.Guide);
        Assert.True(shell.GuideOpen);

        // Leaving it (from the banner or from the guide itself) ends it: the Dashboard is current, the entry is gone.
        await shell.NavigateAsync("queue");
        await shell.LeaveGuideCommand.ExecuteAsync(null);
        Assert.False(shell.HasGuide);
        Assert.False(shell.GuideWaiting);
        Assert.Equal(["dashboard"], shell.Pages.Where(p => p.IsCurrent).Select(p => p.Key));
        Assert.False(shell.GuideNav.IsCurrent);
        Assert.False(shell.ResumeGuideCommand.CanExecute(null));                       // no guide: its entry and its access key are not offered
    }

    // ---- preflight, dry run and what an edit changes ----

    [Fact]
    public async Task The_preflight_says_what_is_known_and_never_shows_an_unknown_figure_as_zero()
    {
        await using var f = new HostFixture();
        foreach (var p in new[] { "Inbox", "Sent Items", "Archive" }) f.Source.Folder(p);
        for (var i = 0; i < 3; i++) f.Source.Deliver("Inbox", Mime.Build($"History {i}"));
        await f.AddSourceAsync();
        await f.Gateway.CallAsync<TargetMailbox>(Api.MailboxesSave, new TargetMailbox { Id = "dst", Name = "Sales", MailboxAddress = "sales@new.example", SignedInIdentity = "sales@new.example", TenantId = Scenario.Tenant });
        var shell = new ShellViewModel(f.Services);
        await shell.InitialiseAsync();
        var guide = shell.Guide!;
        await guide.NextCommand.ExecuteAsync(null);                                     // customer
        await guide.NextCommand.ExecuteAsync(null);                                     // sources
        await guide.NextCommand.ExecuteAsync(null);                                     // mailboxes
        var editor = guide.Editor!;
        await editor.Pending;
        Scenario.Node(editor, "Inbox").IsChecked = true;
        Scenario.Node(editor, "Sent Items").IsChecked = true;
        editor.MapSelectedCommand.Execute(null);
        await guide.NextCommand.ExecuteAsync(null);                                     // map
        await guide.NextCommand.ExecuteAsync(null);                                     // behaviour
        await guide.RunPreflightCommand.ExecuteAsync(null);
        Assert.Null(guide.Error);

        // Items come from the source's own counts. Sizes are not known before MailBridge has listed the folders:
        // that is said in words, and the total is null, not zero.
        Assert.Equal(2, editor.Estimates.Count);
        var inbox = editor.Estimates.Single(e => e.Source.EndsWith("/ Inbox"));
        Assert.Equal(("1", "3"), (inbox.Folders, inbox.Items));
        Assert.Equal((Format.NotKnown, Format.NotKnown, Format.NotKnown), (inbox.Size, inbox.HeadersOnly, inbox.Oversized));
        Assert.Equal(3, editor.EstimatedItems);
        Assert.Null(editor.EstimatedBytes);
        Assert.Contains("About 3 items in 2 folders; size not known yet", editor.EstimatedVolume);
        Assert.DoesNotContain("0 bytes", editor.EstimatedVolume);
        Assert.Contains(editor.EstimateNotes, n => n.Contains("Sizes are known only after MailBridge has listed these folders once"));
        Assert.Contains(editor.Unsupported, u => u.Contains("headers only") && u.Contains(Format.NotKnown));
        Assert.Contains(editor.Unsupported, u => u.Contains("Oversized messages are not known yet"));
        Assert.Contains(SetEditorViewModel.CategoriesNote, editor.Unsupported);

        // What is known about the mailbox: the connection test just made (state, what the server offers); the write test has not been run.
        var facts = editor.MailboxFacts.Single();
        Assert.Equal(("sales@new.example", "Connected", "Not run"), (facts.Mailbox, facts.State, facts.WriteTest));
        Assert.Contains("server-side move", facts.Abilities);
        Assert.Contains("All 2 accounts connected", guide.PreflightSummary);
        Assert.Contains("Saving never queues a move", editor.OperationPreviewText);
        Assert.Empty(editor.Changes);                                                   // a new set: nothing to compare with
        Assert.True(guide.CanNext, guide.NextBlocker);

        // After the migration has listed the folders, the same preflight knows the sizes.
        await guide.NextCommand.ExecuteAsync(null);
        await guide.StartCommand.ExecuteAsync(null);
        await HostFixture.WaitAsync(() => f.Mailbox.Count("INBOX") == 3, "the history");
        await shell.NavigateAsync("mappings");
        await shell.Mappings.EditSetCommand.ExecuteAsync(null);
        var edit = shell.Mappings.Editor!;
        await edit.Pending;
        var known = edit.Estimates.Single(e => e.Source.EndsWith("/ Inbox"));
        Assert.NotEqual(Format.NotKnown, known.Size);
        Assert.Equal("0", known.HeadersOnly);
        Assert.NotNull(edit.EstimatedBytes);
        Assert.True(edit.IsExisting);
        Assert.Contains("does not change which folders", edit.ChangesSummary);

        // The dry run of an edit: a destination that changes, a folder that is added, a folder that is dropped.
        edit.Drafts.Single(d => d.SourcePath == "Inbox").TargetPath = "Old mail/Inbox";
        edit.SelectedDraft = edit.Drafts.Single(d => d.SourcePath == "Sent Items");
        edit.RemoveMappingCommand.Execute(null);
        Scenario.Node(edit, "Archive").IsChecked = true;
        edit.MapSameNameCommand.Execute(null);
        await edit.ValidateAsync();
        Assert.Equal(3, edit.Changes.Count);
        var moved = edit.Changes.Single(c => c.Change == "Destination changed");
        Assert.Equal(("sales@new.example / INBOX", "sales@new.example / Old mail/Inbox"), (moved.Before, moved.After));
        Assert.Contains("does not reorganise existing copies", moved.Consequence);
        Assert.Contains("stale location", moved.Consequence);
        Assert.Contains(edit.Changes, c => c.Change == "Added" && c.Source.EndsWith("/ Archive"));
        var removed = edit.Changes.Single(c => c.Change == "Removed");
        Assert.EndsWith("/ Sent Items", removed.Source);
        Assert.Contains("nothing is removed anywhere", removed.Consequence);
        Assert.Contains("changes 3 folders", edit.ChangesSummary);
        Assert.Contains("Nothing changes until the set is saved", edit.ChangesSummary);
        Assert.Equal(2, (await f.Gateway.CallAsync<List<SetView>>(Api.SetsList)).Single().Mappings.Count);   // and indeed nothing was saved
    }

    [Fact]
    public async Task Categories_are_not_offered_and_priority_discovery_and_multi_select_say_what_they_do()
    {
        await using var f = new HostFixture();
        foreach (var p in new[] { "Inbox", "Customers", "Customers/ABC Ltd", "Customers/Old leads", "Sent Items", "Archive" }) f.Source.Folder(p);
        await f.AddSourceAsync();
        await f.Gateway.CallAsync<TargetMailbox>(Api.MailboxesSave, new TargetMailbox { Id = "dst", Name = "Sales", MailboxAddress = "sales@new.example", SignedInIdentity = "sales@new.example", TenantId = Scenario.Tenant });
        // A set saved by an earlier build with the categories switch on.
        var inboxId = (await f.Gateway.CallAsync<List<FolderView>>(Api.SourcesFolders, new FoldersArgs("src", true))).Single(x => x.Path == "Inbox").FolderId;
        var old = new ReplicationSet { Id = "old", Name = "Old", Switches = new ChangeSwitches { Categories = true } };
        await f.Gateway.CallAsync<ReplicationSet>(Api.SetsSave, new SaveSetArgs(old,
            [new Mapping { Id = "m1", SetId = "old", SourceAccountId = "src", SourceFolderId = inboxId, SourcePath = "Inbox", TargetMailboxId = "dst", TargetPath = "INBOX", Priority = 3 }], "seed", true));
        var shell = await Scenario.ShellAsync(f);
        await shell.NavigateAsync("mappings");
        Assert.DoesNotContain("categories", shell.Mappings.Sets.Single().Switches);
        Assert.Equal(3, shell.Mappings.Mappings.Single().Priority);
        Assert.Contains("never starved", shell.Mappings.PriorityHelp);

        await shell.Mappings.EditSetCommand.ExecuteAsync(null);
        var editor = shell.Mappings.Editor!;
        await editor.Pending;
        // There is no categories switch on the view model at all, and the note says why.
        Assert.DoesNotContain(typeof(SetEditorViewModel).GetProperties(), p => p.Name.Contains("Categor", StringComparison.OrdinalIgnoreCase) && p.CanWrite);
        Assert.Contains("Outlook categories are not carried over", editor.CategoriesNoteText);
        Assert.False(editor.BuildSet().Switches.Categories);
        Assert.Contains("higher number is handled first", editor.PriorityHelpText);
        Assert.Contains("never starved", editor.PriorityHelpText);
        Assert.Contains("only the subfolders that exist when the mapping is saved are included", editor.DiscoverHelpText);

        // Multi-select: Ctrl+click toggles, Shift+click ticks the range in the order the tree shows.
        editor.Defaults.IncludeChildren = false;
        var archive = Scenario.Node(editor, "Archive");
        var customers = Scenario.Node(editor, "Customers");
        var sent = Scenario.Node(editor, "Sent Items");
        editor.ToggleTick(archive);
        Assert.True(archive.IsChecked);
        editor.ToggleTick(archive);
        Assert.False(archive.IsChecked);
        editor.ToggleTick(archive);
        customers.IsExpanded = false;
        editor.TickRange(sent);                                                          // Archive, Customers, Inbox, Sent Items
        Assert.Equal(["Archive", "Customers", "Inbox", "Sent Items"], editor.CheckedRoots().Select(r => r.Root.Path).Order());
        Assert.False(Scenario.Node(editor, "Customers/ABC Ltd").IsChecked);            // inside a collapsed folder: not part of the range
        foreach (var n in editor.SourceTree.SelectMany(r => r.Descendants().Prepend(r))) n.IsChecked = false;
        // With "Include subfolders" on, a range ticks subfolders with their folder, like a single tick does.
        editor.Defaults.IncludeChildren = true;
        customers.IsExpanded = true;
        editor.ToggleTick(customers);
        editor.TickRange(Scenario.Node(editor, "Customers/Old leads"));
        Assert.True(Scenario.Node(editor, "Customers/ABC Ltd").IsChecked);
        Assert.Contains("Shift", editor.MultiSelectHelpText);
        foreach (var n in editor.SourceTree.SelectMany(r => r.Descendants().Prepend(r))) n.IsChecked = false;

        // "Discover new subfolders" off: the agent records the subfolders that exist now and says so.
        editor.Defaults.DiscoverNewChildren = false;
        Scenario.Node(editor, "Customers").IsChecked = true;
        editor.MapSameNameCommand.Execute(null);
        await editor.ValidateAsync();
        Assert.Contains(editor.Findings, x => x.Code == "children-fixed");
        Assert.DoesNotContain(editor.Findings, x => x.Code == "categories-unsupported");   // saved as off from now on
        await shell.Mappings.SaveEditorCommand.ExecuteAsync(null);
        Assert.Null(shell.Mappings.Editor);
        var saved = (await f.Gateway.CallAsync<List<SetView>>(Api.SetsList)).Single();
        Assert.False(saved.Set.Switches.Categories);
        Assert.Equal(2, saved.Mappings.Single(m => m.SourcePath == "Customers").KnownChildFolderIds.Count);
        Assert.Contains("no new subfolders", shell.Mappings.Mappings.Single(m => m.Source.EndsWith("/ Customers")).Options);
    }

    [Fact]
    public async Task The_mapping_list_shows_where_a_renamed_source_folder_is_now_and_how_far_each_mapping_is()
    {
        await using var f = new HostFixture();
        var (shell, _) = await Scenario.ConfiguredAsync(f);
        await shell.Mappings.RefreshAsync();
        var inbox = shell.Mappings.Mappings.Single(m => m.Source.EndsWith("/ Inbox"));
        Assert.Equal(("Inbox", false, "1 of 1 copied"), (inbox.Location, inbox.Relocated, inbox.Progress));

        // The folder is renamed at the source; the mapping follows it by its identity and the list says where it is now.
        f.Source.Rename("Filed", "Filed 2026");
        await shell.DeltaNowCommand.ExecuteAsync(null);
        await HostFixture.WaitAsync(async () =>
        {
            await shell.Mappings.RefreshAsync();
            return shell.Mappings.Mappings.Any(m => m.Relocated);
        }, "the rename to be seen");
        var filed = shell.Mappings.Mappings.Single(m => m.Relocated);
        Assert.EndsWith("/ Filed", filed.Source);
        Assert.Equal("Filed 2026 (mapped as Filed)", filed.Location);
    }

    // ---- queue ----

    [Fact]
    public async Task The_queue_says_what_happens_next_and_a_cancelled_copy_stays_cancelled_until_it_is_retried()
    {
        await using var f = new HostFixture();
        var (shell, _) = await Scenario.ConfiguredAsync(f);

        // The safety stop holds every write while scanning goes on: new mail is still seen and planned, its copy waits,
        // and the queue and the headline say why.
        await f.Gateway.CallAsync(Api.SafetyStop, new SafetyArgs(true));
        f.Source.Deliver("Inbox", Mime.Build("Second"), notify: true);
        await shell.DeltaNowCommand.ExecuteAsync(null);
        await shell.NavigateAsync("queue");
        await HostFixture.WaitAsync(async () => { await shell.Queue.RefreshAsync(); return shell.Queue.Items.Count == 1; }, "the copy held by the safety stop");
        var held = shell.Queue.Items.Single();
        Assert.Equal(("Copy", "Queued", "Live"), (held.Kind, held.State, held.Lane));
        Assert.Contains("Held by the safety stop", held.NextAction);
        Assert.Contains("every write to Microsoft 365 is halted", shell.Queue.HoldText);
        Assert.Contains("Scanning continues", shell.Queue.HoldText);
        await shell.PollStatusAsync();
        Assert.Equal(StatusCategory.SafetyStop, shell.Summary.Category);
        Assert.Contains("halts every write to Microsoft 365", shell.Summary.Detail);
        Assert.Contains("Scanning continues", shell.Summary.Detail);
        Assert.Equal(1, f.Mailbox.Count("INBOX"));

        // Cancelled by the engineer: the confirmation says what that means.
        held.IsSelected = true;
        await shell.Queue.CancelSelectedCommand.ExecuteAsync(null);
        var prompt = f.Kit.Dialogs.Confirms.Last();
        Assert.Contains("stays cancelled", prompt);
        Assert.Contains("listed as an exception in the cutover result", prompt);
        Assert.Contains("Retry ticked", prompt);
        Assert.Contains("1 operation cancelled", shell.Queue.Notice);
        Assert.Empty(shell.Queue.Items);

        // It stays cancelled when writing is allowed again, and the Cancelled tab says so.
        await f.Gateway.CallAsync(Api.SafetyStop, new SafetyArgs(false));
        await shell.DeltaNowCommand.ExecuteAsync(null);
        shell.Queue.Tab = shell.Queue.Tabs.Single(t => t.Key == "cancelled");
        await HostFixture.WaitAsync(async () => { await shell.Queue.RefreshAsync(); return shell.Queue.Items.Count == 1; }, "the cancelled copy");
        var cancelled = shell.Queue.Items.Single();
        Assert.Equal("Cancelled", cancelled.State);
        Assert.Contains("Stays cancelled", cancelled.NextAction);
        Assert.Contains("exception at cutover", cancelled.NextAction);
        Assert.Contains("Retry ticked", cancelled.NextAction);
        Assert.Equal("", shell.Queue.HoldText);
        // The engine counts it as left out on purpose: once verified, the result can only be "ready with exceptions".
        await HostFixture.WaitAsync(async () =>
        {
            var check = await f.Gateway.CallAsync<CutoverReport>(Api.Cutover, new CutoverArgs());
            return check.Reasons.Any(r => r.Contains("left out by an engineer's decision"));
        }, "the cancelled copy to be reported as an exception");
        Assert.Equal(1, f.Mailbox.Count("INBOX"));

        // Retry on the Cancelled tab undoes it: the message is copied after all.
        cancelled.IsSelected = true;
        await shell.Queue.RetrySelectedCommand.ExecuteAsync(null);
        Assert.Null(shell.Queue.Error);
        Assert.Contains("requested again", shell.Queue.Notice);
        await HostFixture.WaitAsync(() => f.Mailbox.Count("INBOX") == 2, "the copy that was requested again");

        // The Verification tab asks the agent for the verification lane.
        shell.Queue.Tab = shell.Queue.Tabs.Single(t => t.Key == "verification");
        await shell.Queue.RefreshAsync();
        Assert.Null(shell.Queue.Error);
        Assert.Empty(shell.Queue.Items);
    }

    // ---- activity ----

    [Fact]
    public async Task Activity_can_be_filtered_by_folder()
    {
        await using var f = new HostFixture();
        var (shell, _) = await Scenario.ConfiguredAsync(f);
        f.Source.Deliver("Filed", Mime.Build("Filed one"), notify: true);
        await HostFixture.WaitAsync(() => f.Mailbox.Count("Filed") == 1, "the copy in Filed");
        await shell.NavigateAsync("activity");
        Assert.Contains(shell.Activity.Items, a => a.Folder == "Inbox");
        Assert.Contains(shell.Activity.Items, a => a.Folder == "Filed");

        shell.Activity.Folder = "filed";                                                // letter case is ignored
        await shell.Activity.RefreshAsync();
        Assert.NotEmpty(shell.Activity.Items);
        Assert.All(shell.Activity.Items, a => Assert.True(a.Folder.Equals("Filed", StringComparison.OrdinalIgnoreCase) || a.Detail.Contains("Filed", StringComparison.OrdinalIgnoreCase), $"{a.Action} {a.Folder} {a.Detail}"));
        Assert.Contains(shell.Activity.Items, a => a.Action == "upload");
        Assert.DoesNotContain(shell.Activity.Items, a => a.Folder == "Inbox");

        shell.Activity.ClearFiltersCommand.Execute(null);
        await shell.Activity.RefreshAsync();
        Assert.Equal("", shell.Activity.Folder);
        Assert.Contains(shell.Activity.Items, a => a.Folder == "Inbox");
    }

    // ---- verification ----

    [Fact]
    public async Task The_dashboard_verify_button_runs_a_standard_verification_of_everything_whatever_was_chosen_before()
    {
        await using var f = new HostFixture();
        var (shell, _) = await Scenario.ConfiguredAsync(f);
        await shell.NavigateAsync("verification");
        var set = (await f.Gateway.CallAsync<List<SetView>>(Api.SetsList)).Single();
        shell.Verification.Level = VerifyLevel.Deep;
        shell.Verification.ScopeSetId = set.Set.Id;
        shell.Verification.ScopeMappingId = set.Mappings.Single(m => m.SourcePath == "Filed").Id;
        await shell.Verification.RunVerificationCommand.ExecuteAsync(null);
        Assert.Single(shell.Verification.Folders);                                      // one mapping, deep

        await shell.NavigateAsync("dashboard");
        Assert.Contains("standard verification of all mappings", shell.Dashboard.VerifyToolTipText);
        await shell.Dashboard.VerifyCommand.ExecuteAsync(null);
        Assert.Same(shell.Verification, shell.CurrentPage);
        Assert.Equal((VerifyLevel.Standard, "", ""), (shell.Verification.Level, shell.Verification.ScopeSetId, shell.Verification.ScopeMappingId));
        Assert.Equal(VerifyLevel.Standard, shell.Verification.Report!.Level);
        Assert.Equal(2, shell.Verification.Folders.Count);                              // every mapping
        Assert.Contains("Standard verification finished", shell.Verification.ReportSummary);
        Assert.Contains("2 folders checked", shell.Verification.ReportSummary);
    }

    [Fact]
    public async Task The_cutover_wizard_checks_scope_and_permissions_and_waits_for_the_final_delta()
    {
        await using var f = new HostFixture();
        var (shell, _) = await Scenario.ConfiguredAsync(f);
        await shell.NavigateAsync("verification");
        await shell.Verification.StartWizardCommand.ExecuteAsync(null);
        var w = shell.Verification.Wizard!;

        // Step 1: connections, the scope of the saved mappings with what is known about their volume, and write access.
        await w.RunStepCommand.ExecuteAsync(null);
        Assert.Equal(StepState.Passed, w.Current.State);
        Assert.Equal(2, w.Tests.Count);
        Assert.Equal(2, w.Scope.Count);
        var inbox = w.Scope.Single(s => s.Source.EndsWith("/ Inbox"));
        Assert.Equal(("1", "1"), (inbox.Folders, inbox.Items));
        Assert.NotEqual(Format.NotKnown, inbox.Size);                                   // listed before, so the size is known
        Assert.Empty(w.ScopeFindings);
        var permission = w.Permissions.Single();
        Assert.Equal(("sales@new.example", "Not run"), (permission.Mailbox, permission.WriteTest));
        Assert.Contains("already copied by MailBridge", permission.Copied);
        Assert.Contains("2 mappings covering 2 folders; no validation errors", w.ScopeText);
        Assert.Contains("Write access is shown for 1 of 1 mailbox", w.ScopeText);
        Assert.Contains("All 2 accounts connected", w.Current.Result);

        // Step 3 right after the delta: whatever the queue says, the step is only done once every rescan has finished.
        w.NextCommand.Execute(null);
        await w.RunStepCommand.ExecuteAsync(null);
        Assert.Contains("next step waits", w.Current.Result);
        w.NextCommand.Execute(null);
        Assert.True(w.IsDrain);
        await HostFixture.WaitAsync(async () => { await w.RunStepCommand.ExecuteAsync(null); return w.Drained; }, "the delta and the queue");
        Assert.Equal(StepState.Passed, w.Current.State);
        Assert.Equal("The final delta has finished and the queue is empty.", w.Current.Result);
        Assert.Contains("every requested rescan has finished", w.DeltaText);
        Assert.Empty(w.PendingFolders);
        Assert.Contains("No monitoring gap is recorded", w.GapText);
        Assert.False(w.GapUnresolved);
    }
}
