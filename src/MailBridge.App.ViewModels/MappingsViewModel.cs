using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using MailBridge.Core;
using MailBridge.Core.Mappings;
using MailBridge.Engine;
using MailBridge.Ipc;

namespace MailBridge.App.ViewModels;

/// <param name="Location">Where the mapped source folder is now, as the engine resolves it by folder identity; says so when that differs from the path saved with the mapping.</param>
/// <param name="Progress">Destination copies made against source messages in scope, from the engine status; "not known yet" before the first status.</param>
public sealed record MappingRow(string SetId, string MappingId, string Source, string Target, string Scope, string Options, int Priority, bool Paused, string State,
    string Location, bool Relocated, string Progress);

public sealed record SetRow(SetView View, string Name, string Policy, string Switches, bool Paused, string State, int MappingCount, int Revision)
{
    public string Id => View.Set.Id;
}

/// <summary>Replication sets and their folder mappings.</summary>
public sealed partial class MappingsViewModel(AppServices services) : PageViewModel(services)
{
    public override string Title => "Folder Mappings";
    public override bool AutoRefresh => Editor == null;

    public ObservableCollection<SetRow> Sets { get; } = [];
    public ObservableCollection<MappingRow> Mappings { get; } = [];
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(HasSelection))] private SetRow? _selected;
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(HasMappingSelection))] private MappingRow? _selectedMapping;
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(IsEditing))] private SetEditorViewModel? _editor;
    public bool HasSelection => Selected != null;
    public bool HasMappingSelection => SelectedMapping != null;
    public bool IsEditing => Editor != null;

    private List<SourceView> _sources = [];
    private List<MailboxView> _mailboxes = [];
    private Dictionary<string, MappingProgress> _progress = [];

    public string PriorityHelp => SetEditorViewModel.PriorityHelp;

    public string Explanation =>
        "A replication set is one independent copy job with one policy. Inside a set each source folder goes to exactly one destination folder, which is what lets MailBridge recognise a move. " +
        "To send the same folder to two mailboxes, use two sets.";

    protected override async Task LoadCoreAsync()
    {
        var keep = Selected?.Id;
        _sources = await Agent.CallAsync<List<SourceView>>(Api.SourcesList);
        _mailboxes = await Agent.CallAsync<List<MailboxView>>(Api.MailboxesList);
        var sets = await Agent.CallAsync<List<SetView>>(Api.SetsList);
        // The engine's own view of every mapping: where its source folder is now, and how far it is.
        _progress = (await Agent.CallAsync<EngineStatus>(Api.Status)).Mappings.GroupBy(m => m.MappingId).ToDictionary(g => g.Key, g => g.First());
        Sets.Sync(sets.Select(v => new SetRow(v, v.Set.Name, Format.Policy(v.Set.Policy), Format.Switches(v.Set.Switches), v.Set.Paused,
            !v.Set.Enabled ? "Disabled" : v.Set.Paused ? "Paused" : "Active", v.Mappings.Count, v.Set.Revision)).ToList(), r => Format.Signature(r.View));
        Selected = Sets.FirstOrDefault(s => s.Id == keep) ?? Sets.FirstOrDefault();
        ShowMappings();
    }

    partial void OnSelectedChanged(SetRow? value) => ShowMappings();

    private void ShowMappings()
    {
        var keep = SelectedMapping?.MappingId;
        var rows = new List<MappingRow>();
        if (Selected is { } set)
            foreach (var m in set.View.Mappings.OrderByDescending(m => m.Priority).ThenBy(m => m.SourcePath, StringComparer.OrdinalIgnoreCase))
            {
                var source = _sources.FirstOrDefault(s => s.Account.Id == m.SourceAccountId)?.Account.Name ?? m.SourceAccountId;
                var mailbox = _mailboxes.FirstOrDefault(b => b.Mailbox.Id == m.TargetMailboxId)?.Mailbox.MailboxAddress ?? m.TargetMailboxId;
                var options = new List<string>();
                if (m.IncludeChildren) options.Add(m.ExcludedFolderIds.Count > 0 ? $"with subfolders ({m.ExcludedFolderIds.Count} excluded)" : "with subfolders");
                if (m.Flatten) options.Add("flattened");
                if (!m.AutoCreateFolders) options.Add("no folder creation");
                options.Add(Format.Duplicates(m.Duplicates).ToLowerInvariant());
                if (!m.IncludeChildren) options.Add("this folder only");
                else if (!m.DiscoverNewChildren) options.Add("no new subfolders");
                _progress.TryGetValue(m.Id, out var progress);
                var saved = PathUtil.Normalise(m.SourcePath);
                var relocated = progress != null && !PathUtil.Equal(PathUtil.Normalise(progress.SourcePath), saved);
                rows.Add(new MappingRow(set.Id, m.Id, $"{source} / {m.SourcePath}", $"{mailbox} / {m.TargetPath}", MappingEngine.DescribeScope(m), string.Join(", ", options), m.Priority,
                    m.Paused, set.Paused ? "Paused (set)" : m.Paused ? "Paused" : "Active",
                    progress == null ? Format.NotKnown : relocated ? $"{progress.SourcePath} (mapped as {m.SourcePath})" : progress.SourcePath, relocated,
                    progress == null ? Format.NotKnown : $"{Format.Count(progress.Done)} of {Format.Count(progress.InScope)} copied" + (progress.Failed > 0 ? $", {Format.Count(progress.Failed)} failed" : "")));
            }
        Mappings.Sync(rows);
        if (keep != null) SelectedMapping = Mappings.FirstOrDefault(m => m.MappingId == keep);
    }

    private async Task OpenEditorAsync(SetView? existing)
    {
        Error = null; Notice = null;
        var editor = new SetEditorViewModel(Services, existing);
        Editor = editor;
        await editor.InitialiseAsync();
    }

    /// <summary>Creates an editor for a new set without showing it on this page (used by the first-launch guide).</summary>
    public async Task<SetEditorViewModel> CreateEditorAsync()
    {
        var editor = new SetEditorViewModel(Services);
        await editor.InitialiseAsync();
        return editor;
    }

    [RelayCommand] private Task NewSetAsync() => OpenEditorAsync(null);

    [RelayCommand]
    private Task EditSetAsync() => Selected == null ? Task.CompletedTask : OpenEditorAsync(Selected.View);

    [RelayCommand]
    private void CancelEdit() => Editor = null;

    [RelayCommand]
    private async Task SaveEditorAsync()
    {
        if (Editor is not { } e) return;
        if (!await e.SaveAsync()) return;
        Editor = null;
        await RefreshAsync(background: true);
        Selected = Sets.FirstOrDefault(s => s.Id == e.SavedSet!.Id) ?? Selected;
        Notice = $"Replication set '{e.SavedSet!.Name}' saved (revision {e.SavedSet.Revision}).";
    }

    [RelayCommand]
    private async Task DeleteSetAsync()
    {
        if (Selected is not { } set) return;
        if (!await Services.Dialogs.ConfirmAsync("Delete replication set",
                $"Delete the replication set '{set.Name}' and its {Format.Plural(set.MappingCount, "mapping")}?\n\nMailBridge stops migrating these folders. No mail is removed from the source or from Microsoft 365.", "Delete set")) return;
        await RunAsync(async () =>
        {
            await Agent.CallAsync(Api.SetsDelete, new IdArgs(set.Id));
            await LoadAsync();
            Notice = $"Replication set '{set.Name}' was deleted. Mail already migrated stays where it is.";
        });
    }

    private Task ControlAsync(string method, ScopeArgs scope, string notice) => RunAsync(async () =>
    {
        await Agent.CallAsync(method, scope);
        await LoadAsync();
        Notice = notice;
    });

    [RelayCommand]
    private Task PauseSetAsync() => Selected is { } s ? ControlAsync(Api.Pause, new ScopeArgs(s.Id), $"'{s.Name}' is paused.") : Task.CompletedTask;

    [RelayCommand]
    private Task ResumeSetAsync() => Selected is { } s ? ControlAsync(Api.Resume, new ScopeArgs(s.Id), $"'{s.Name}' is running again.") : Task.CompletedTask;

    [RelayCommand]
    private Task PauseMappingAsync() => SelectedMapping is { } m ? ControlAsync(Api.Pause, new ScopeArgs(m.SetId, m.MappingId), "The mapping is paused.") : Task.CompletedTask;

    [RelayCommand]
    private Task ResumeMappingAsync() => SelectedMapping is { } m ? ControlAsync(Api.Resume, new ScopeArgs(m.SetId, m.MappingId), "The mapping is running again.") : Task.CompletedTask;
}
