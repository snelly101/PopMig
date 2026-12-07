using System.Collections.ObjectModel;
using System.ComponentModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using MailBridge.Core;
using MailBridge.Core.Mappings;
using MailBridge.Ipc;

namespace MailBridge.App.ViewModels;

public sealed record Choice<T>(T Value, string Label, string Description = "");

/// <summary>One folder in a source or destination tree.</summary>
public sealed partial class FolderNode(string name, string path, string folderId, SpecialFolder special, bool selectable, long? items, string? note, FolderNode? parent) : ObservableObject
{
    public string Name { get; } = name;
    public string Path { get; } = path;
    /// <summary>Provider folder id; empty for a path segment that is not itself a folder.</summary>
    public string FolderId { get; } = folderId;
    public SpecialFolder Special { get; } = special;
    public bool Selectable { get; } = selectable;
    public long? Items { get; } = items;
    public string? Note { get; } = note;
    public FolderNode? Parent { get; } = parent;
    public bool Exists => FolderId.Length > 0;
    public ObservableCollection<FolderNode> Children { get; } = [];
    public string Caption => Items is { } n ? $"{Name} ({Format.Count(n)})" : Name;
    public string AccessibleName => Path + (Special != SpecialFolder.None ? $", {Special} folder" : "") + (Items is { } n ? $", {n} items" : "") + (Note is { Length: > 0 } ? ", " + Note : "");

    [ObservableProperty] private bool _isChecked;
    [ObservableProperty] private bool _isExpanded;
    [ObservableProperty] private bool _isVisible = true;
    [ObservableProperty] private bool _isSelected;

    internal Action<FolderNode>? CheckedChanged;
    internal Action<FolderNode>? SelectedChanged;
    partial void OnIsCheckedChanged(bool value) => CheckedChanged?.Invoke(this);
    partial void OnIsSelectedChanged(bool value) { if (value) SelectedChanged?.Invoke(this); }

    public IEnumerable<FolderNode> Descendants()
    {
        foreach (var c in Children)
        {
            yield return c;
            foreach (var d in c.Descendants()) yield return d;
        }
    }

    /// <summary>Builds a tree from flat '/'-separated paths; missing intermediate folders become non-selectable segments.</summary>
    public static List<FolderNode> Build(IEnumerable<(string Path, string Id, SpecialFolder Special, bool Selectable, long? Items, string? Note)> folders)
    {
        var roots = new List<FolderNode>();
        var byPath = new Dictionary<string, FolderNode>(StringComparer.OrdinalIgnoreCase);
        foreach (var f in folders.OrderBy(f => f.Path.Count(c => c == '/')).ThenBy(f => f.Path, StringComparer.OrdinalIgnoreCase))
        {
            var path = PathUtil.Normalise(f.Path);
            if (path.Length == 0 || byPath.ContainsKey(path)) continue;
            FolderNode? parent = null;
            var segments = path.Split('/');
            for (var i = 0; i < segments.Length - 1; i++)
            {
                var prefix = string.Join('/', segments.Take(i + 1));
                if (!byPath.TryGetValue(prefix, out var node))
                {
                    node = new FolderNode(segments[i], prefix, "", SpecialFolder.None, false, null, null, parent);
                    (parent?.Children ?? null)?.Add(node);
                    if (parent == null) roots.Add(node);
                    byPath[prefix] = node;
                }
                parent = node;
            }
            var leaf = new FolderNode(segments[^1], path, f.Id, f.Special, f.Selectable, f.Items, f.Note, parent);
            if (parent == null) roots.Add(leaf); else parent.Children.Add(leaf);
            byPath[path] = leaf;
        }
        return roots;
    }

    /// <summary>Shows the folders whose name contains <paramref name="text"/>, with their ancestors, and expands to them.</summary>
    public static void Filter(IEnumerable<FolderNode> roots, string text)
    {
        foreach (var r in roots) Apply(r);
        bool Apply(FolderNode n)
        {
            var self = text.Length == 0 || n.Name.Contains(text, StringComparison.CurrentCultureIgnoreCase);
            var child = false;
            foreach (var c in n.Children) child |= Apply(c);
            n.IsVisible = self || child;
            if (text.Length > 0 && child) n.IsExpanded = true;
            return n.IsVisible;
        }
    }
}

/// <summary>One mapping being edited. Everything here is configuration; nothing is saved until the set is saved.</summary>
public sealed partial class MappingDraft : ObservableObject
{
    private readonly Func<DateTime> _today;

    public MappingDraft(Func<DateTime> today) => _today = today;

    public string Id { get; init; } = Guid.NewGuid().ToString("N")[..12];
    public string SourceAccountId { get; init; } = "";
    public string SourceName { get; init; } = "";
    public string SourceFolderId { get; init; } = "";
    public string SourcePath { get; init; } = "";
    public string TargetMailboxId { get; init; } = "";
    public string MailboxAddress { get; init; } = "";
    public List<string> ExcludedFolderIds { get; init; } = [];
    public string ExcludedText { get; init; } = "";
    public string Source => $"{SourceName} / {SourcePath}";

    [ObservableProperty] private string _targetPath = "";
    [ObservableProperty] private bool _includeChildren = true;
    [ObservableProperty] private bool _discoverNewChildren = true;
    [ObservableProperty] private bool _flatten;
    [ObservableProperty] private bool _autoCreateFolders = true;
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(IsDateRange), nameof(ScopeText), nameof(MonitorApplies))] private HistoryMode _history = HistoryMode.FullHistory;
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(ScopeText))] private DateTime? _rangeFrom;
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(ScopeText))] private DateTime? _rangeTo;
    [ObservableProperty] private string _timeZoneId = "";
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(ScopeText))] private bool _monitor = true;
    [ObservableProperty] private DuplicatePolicy _duplicates = DuplicatePolicy.SkipExisting;
    [ObservableProperty] private int _priority;
    [ObservableProperty] private bool _paused;

    public bool IsDateRange => History == HistoryMode.DateRange;
    /// <summary>"Historical only" stops after its snapshot and "New mail only" always monitors, so the tick box only matters for the other two.</summary>
    public bool MonitorApplies => History is HistoryMode.FullHistory or HistoryMode.DateRange;
    public string ScopeText => MappingEngine.DescribeScope(ToMapping(""));

    /// <summary>Date-range presets: from N days (or 12 months) ago, open-ended so newer mail stays in range.</summary>
    [RelayCommand]
    private void Preset(string what)
    {
        var today = _today().Date;
        History = HistoryMode.DateRange;
        RangeFrom = what == "12m" ? today.AddMonths(-12) : today.AddDays(-int.Parse(what, System.Globalization.CultureInfo.InvariantCulture));
        RangeTo = null;
    }

    public void CopyOptionsFrom(MappingDraft o)
    {
        IncludeChildren = o.IncludeChildren; DiscoverNewChildren = o.DiscoverNewChildren; Flatten = o.Flatten; AutoCreateFolders = o.AutoCreateFolders;
        History = o.History; RangeFrom = o.RangeFrom; RangeTo = o.RangeTo; TimeZoneId = o.TimeZoneId; Monitor = o.Monitor; Duplicates = o.Duplicates; Priority = o.Priority;
    }

    public Mapping ToMapping(string setId) => new()
    {
        Id = Id, SetId = setId, SourceAccountId = SourceAccountId, SourceFolderId = SourceFolderId, SourcePath = SourcePath,
        IncludeChildren = IncludeChildren, DiscoverNewChildren = DiscoverNewChildren, ExcludedFolderIds = IncludeChildren ? [.. ExcludedFolderIds] : [],
        TargetMailboxId = TargetMailboxId, TargetPath = (TargetPath ?? "").Trim(), Flatten = Flatten, AutoCreateFolders = AutoCreateFolders, History = History,
        RangeFrom = IsDateRange && RangeFrom is { } f ? DateOnly.FromDateTime(f) : null,
        RangeTo = IsDateRange && RangeTo is { } t ? DateOnly.FromDateTime(t) : null,
        TimeZoneId = TimeZoneId ?? "", Monitor = Monitor, Duplicates = Duplicates, Priority = Priority, Paused = Paused,
    };

    public static MappingDraft From(Mapping m, string sourceName, string mailboxAddress, Func<DateTime> today) => new(today)
    {
        Id = m.Id, SourceAccountId = m.SourceAccountId, SourceName = sourceName, SourceFolderId = m.SourceFolderId, SourcePath = m.SourcePath,
        TargetMailboxId = m.TargetMailboxId, MailboxAddress = mailboxAddress, ExcludedFolderIds = [.. m.ExcludedFolderIds],
        ExcludedText = m.ExcludedFolderIds.Count == 0 ? "" : $"{m.ExcludedFolderIds.Count} subfolder(s) excluded",
        TargetPath = m.TargetPath, IncludeChildren = m.IncludeChildren, DiscoverNewChildren = m.DiscoverNewChildren, Flatten = m.Flatten, AutoCreateFolders = m.AutoCreateFolders,
        History = m.History, RangeFrom = m.RangeFrom?.ToDateTime(TimeOnly.MinValue), RangeTo = m.RangeTo?.ToDateTime(TimeOnly.MinValue), TimeZoneId = m.TimeZoneId,
        Monitor = m.Monitor, Duplicates = m.Duplicates, Priority = m.Priority, Paused = m.Paused,
    };
}

public sealed record FindingRow(IssueSeverity Severity, string SeverityText, string Code, string Message);

/// <summary>
/// Editor of one replication set: two folder trees, the mapping grid, live validation and the preview of
/// effective destination paths. Nothing reaches the engine until <see cref="SaveAsync"/> succeeds.
/// </summary>
public sealed partial class SetEditorViewModel : PageViewModel
{
    public const string DefaultReason = "Folder mappings configured in the MailBridge application";
    public const string NewMailOnlyHelp =
        "New mail only: MailBridge first records what is already in the folder (the baseline) and copies none of it. Only messages that appear afterwards are copied. " +
        "An older message that is later moved or copied into a mapped folder from outside the mapped folders is a new arrival there and is copied; " +
        "a baseline message that merely moves between mapped folders stays excluded.";
    public const string FullMirrorWarning =
        "Full Mirror is the only policy that can remove mail from Microsoft 365. Deletion propagation stays off unless 'Deletion handling' is switched on, " +
        "and even then MailBridge only ever proposes moving its own copies to Deleted Items (a recoverable soft delete), after the grace period, and only after you approve each batch. " +
        "A reason is required and is recorded in the audit trail.";
    public const string MappingRuleHelp =
        "One ticked folder is mapped onto the chosen destination folder. Several ticked folders each become a subfolder of it. " +
        "With nothing chosen on the right, folders keep their name and special folders go to their Microsoft 365 equivalent (Inbox to Inbox, Sent to Sent Items). " +
        "With 'Include subfolders' on, ticking a folder ticks its subfolders; untick a subfolder to exclude it.";

    private readonly ReplicationSet? _original;
    private readonly Dictionary<string, List<FolderView>> _sourceFolders = [];
    private readonly Dictionary<string, List<DestFolderView>> _destFolders = [];
    private readonly Func<DateTime> _today;
    private int _validationVersion;
    private string _warningSignature = "";
    private bool _suppressChecks;

    public SetEditorViewModel(AppServices services, SetView? existing = null) : base(services)
    {
        _today = () => services.Clock.Now.LocalDateTime;
        _original = existing?.Set;
        SetId = _original?.Id ?? Guid.NewGuid().ToString("N")[..12];
        Defaults = new MappingDraft(_today);
        Defaults.PropertyChanged += (_, _) => OnPropertyChanged(nameof(OptionsTarget));
        _existingMappings = existing?.Mappings ?? [];
        if (_original is { } s)
        {
            _name = s.Name; _policy = s.Policy;
            _itemMoves = s.Switches.ItemMoves; _folderRenames = s.Switches.FolderRenames; _readState = s.Switches.ReadState;
            _flags = s.Switches.Flags; _categories = s.Switches.Categories; _deletionHandling = s.Switches.DeletionHandling;
            _settlementSeconds = s.SettlementSeconds; _bulkChangeThreshold = s.BulkChangeThreshold; _softDeleteGraceHours = s.SoftDeleteGraceHours;
        }
        Drafts.CollectionChanged += (_, _) => { OnPropertyChanged(nameof(HasDrafts)); RaiseSaveState(); };
    }

    private readonly IReadOnlyList<Mapping> _existingMappings;

    public override string Title => IsNew ? "New replication set" : $"Edit replication set '{_original!.Name}'";
    public override bool AutoRefresh => false;
    public bool IsNew => _original == null;
    public string SetId { get; }
    public Task Pending { get; private set; } = Task.CompletedTask;

    public string NewMailOnlyHelpText => NewMailOnlyHelp;
    public string FullMirrorWarningText => FullMirrorWarning;
    public string MappingRuleHelpText => MappingRuleHelp;

    // ---- the set ----
    [ObservableProperty] private string _name = "";
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(IsFullMirror), nameof(PolicyDescription), nameof(ReasonLabel))] private ReplicationPolicy _policy = ReplicationPolicy.MirrorMoves;
    [ObservableProperty] private bool _itemMoves = true;
    [ObservableProperty] private bool _folderRenames;
    [ObservableProperty] private bool _readState;
    [ObservableProperty] private bool _flags;
    [ObservableProperty] private bool _categories;
    [ObservableProperty] private bool _deletionHandling;
    [ObservableProperty] private int _settlementSeconds = 120;
    [ObservableProperty] private int _bulkChangeThreshold = 500;
    [ObservableProperty] private int _softDeleteGraceHours = 72;
    [ObservableProperty] private string _reason = "";
    [ObservableProperty] private bool _acknowledgeWarnings;

    public bool IsFullMirror => Policy == ReplicationPolicy.FullMirror;
    public string ReasonLabel => IsFullMirror ? "Reason (required for Full Mirror)" : "Reason for this change (recorded in the audit trail)";
    public IReadOnlyList<Choice<ReplicationPolicy>> PolicyOptions { get; } =
    [
        new(ReplicationPolicy.CopyOnly, "Copy Only", "Copies stay where they were first put. A message filed elsewhere at the source gets a fresh copy in the new folder; the old copy stays. Nothing is ever moved or removed in Microsoft 365."),
        new(ReplicationPolicy.MirrorMoves, "Mirror Moves (default)", "A message that is proven to have moved between mapped folders is moved in Microsoft 365 as well, server-side, without uploading it again. A copy stays a copy in both folders. Deletions at the source are never propagated."),
        new(ReplicationPolicy.FullMirror, "Full Mirror", "Mirror Moves, plus separately approved soft deletion of MailBridge's own copies when 'Deletion handling' is on."),
    ];
    public string PolicyDescription => PolicyOptions.First(p => p.Value == Policy).Description;
    public IReadOnlyList<Choice<HistoryMode>> HistoryOptions { get; } =
        [new(HistoryMode.FullHistory, "Full history"), new(HistoryMode.NewMailOnly, "New mail only"), new(HistoryMode.HistoricalOnly, "Historical only"), new(HistoryMode.DateRange, "Date range")];
    public IReadOnlyList<Choice<DuplicatePolicy>> DuplicateOptions { get; } =
        Enum.GetValues<DuplicatePolicy>().Select(d => new Choice<DuplicatePolicy>(d, Format.Duplicates(d))).ToList();
    public IReadOnlyList<Choice<string>> TimeZones { get; } =
        [new("", "This computer's time zone"), .. TimeZoneInfo.GetSystemTimeZones().Select(z => new Choice<string>(z.Id, z.DisplayName))];

    // ---- trees ----
    public ObservableCollection<SourceRow> SourceAccounts { get; } = [];
    public ObservableCollection<MailboxRow> Mailboxes { get; } = [];
    [ObservableProperty] private SourceRow? _selectedSource;
    [ObservableProperty] private MailboxRow? _selectedMailbox;
    public ObservableCollection<FolderNode> SourceTree { get; } = [];
    public ObservableCollection<FolderNode> DestTree { get; } = [];
    [ObservableProperty] private string _sourceSearch = "";
    [ObservableProperty] private string _destSearch = "";
    [ObservableProperty] private FolderNode? _selectedDestNode;
    [ObservableProperty] private string _customTargetPath = "";
    [ObservableProperty] private string? _sourceTreeNote;
    [ObservableProperty] private string? _destTreeNote;

    // ---- mappings ----
    public ObservableCollection<MappingDraft> Drafts { get; } = [];
    public bool HasDrafts => Drafts.Count > 0;
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(OptionsTarget), nameof(OptionsHeading), nameof(HasSelectedDraft))] private MappingDraft? _selectedDraft;
    /// <summary>Template for mappings created next; the options panel edits this when no mapping is selected.</summary>
    public MappingDraft Defaults { get; }
    public MappingDraft OptionsTarget => SelectedDraft ?? Defaults;
    public bool HasSelectedDraft => SelectedDraft != null;
    public string OptionsHeading => SelectedDraft == null ? "Options for the next mappings you create" : $"Options for the selected mapping ({SelectedDraft.SourcePath})";

    // ---- validation ----
    public ObservableCollection<FindingRow> Findings { get; } = [];
    public ObservableCollection<PreviewRow> Preview { get; } = [];
    [ObservableProperty] private bool _validated;
    [ObservableProperty] private bool _hasErrors;
    [ObservableProperty] private bool _hasWarnings;
    [ObservableProperty] private string _validationSummary = "Not validated yet.";
    [ObservableProperty] private string _estimatedVolume = "";
    [ObservableProperty] private long _estimatedItems;
    [ObservableProperty] private bool _saved;
    public ReplicationSet? SavedSet { get; private set; }

    public string? SaveBlocker =>
        string.IsNullOrWhiteSpace(Name) ? "Give the replication set a name."
        : Drafts.Count == 0 ? "Map at least one folder."
        : !Validated ? "Validation has not finished yet."
        : HasErrors ? "Resolve the errors listed under Validation; they block saving."
        : HasWarnings && !AcknowledgeWarnings ? "Read the warnings and tick the acknowledgement to accept them."
        : IsFullMirror && string.IsNullOrWhiteSpace(Reason) ? "Full Mirror needs a reason."
        : null;
    public bool CanSave => SaveBlocker == null;

    private void RaiseSaveState() { OnPropertyChanged(nameof(SaveBlocker)); OnPropertyChanged(nameof(CanSave)); }

    protected override void OnPropertyChanged(PropertyChangedEventArgs e)
    {
        base.OnPropertyChanged(e);
        switch (e.PropertyName)
        {
            case nameof(Name) or nameof(Policy) or nameof(SoftDeleteGraceHours):
                QueueValidation(); RaiseSaveState(); break;
            case nameof(Reason) or nameof(AcknowledgeWarnings) or nameof(Validated) or nameof(HasErrors) or nameof(HasWarnings):
                RaiseSaveState(); break;
            case nameof(SelectedSource): Enqueue(() => LoadSourceFoldersAsync(false)); break;
            case nameof(SelectedMailbox): Enqueue(() => LoadDestFoldersAsync()); break;
            case nameof(SourceSearch): FolderNode.Filter(SourceTree, SourceSearch.Trim()); break;
            case nameof(DestSearch): FolderNode.Filter(DestTree, DestSearch.Trim()); break;
        }
    }

    /// <summary>Work started by a property change runs one after another; tests and Save await <see cref="Pending"/>.</summary>
    private void Enqueue(Func<Task> work)
    {
        var previous = Pending;
        Pending = Run();
        async Task Run()
        {
            try { await previous; } catch (Exception ex) when (Describe(ex) != null) { }
            await RunAsync(work, background: true);
        }
    }

    protected override async Task LoadCoreAsync()
    {
        var sources = await Agent.CallAsync<List<SourceView>>(Api.SourcesList);
        var mailboxes = await Agent.CallAsync<List<MailboxView>>(Api.MailboxesList);
        SourceAccounts.Sync(sources.Select(SourceRow.From).ToList(), r => Format.Signature(r.View));
        Mailboxes.Sync(mailboxes.Select(MailboxRow.From).ToList(), r => Format.Signature(r.View));
        if (Drafts.Count == 0 && _existingMappings.Count > 0)
            foreach (var m in _existingMappings)
                Track(MappingDraft.From(m, sources.FirstOrDefault(s => s.Account.Id == m.SourceAccountId)?.Account.Name ?? m.SourceAccountId,
                    mailboxes.FirstOrDefault(b => b.Mailbox.Id == m.TargetMailboxId)?.Mailbox.MailboxAddress ?? m.TargetMailboxId, _today));
        SelectedSource ??= SourceAccounts.FirstOrDefault(s => Drafts.Any(d => d.SourceAccountId == s.Id)) ?? SourceAccounts.FirstOrDefault();
        SelectedMailbox ??= Mailboxes.FirstOrDefault(s => Drafts.Any(d => d.TargetMailboxId == s.Id)) ?? Mailboxes.FirstOrDefault();
        await Pending;
        if (Drafts.Count > 0) await ValidateAsync();
    }

    /// <summary>Loads everything the editor needs. Call once after construction.</summary>
    public Task InitialiseAsync() => RefreshAsync();

    private async Task LoadSourceFoldersAsync(bool refresh)
    {
        SourceTree.Clear();
        SourceTreeNote = null;
        if (SelectedSource is not { } source) return;
        try
        {
            if (refresh || !_sourceFolders.TryGetValue(source.Id, out var folders))
                _sourceFolders[source.Id] = folders = await Agent.CallAsync<List<FolderView>>(Api.SourcesFolders, new FoldersArgs(source.Id, refresh));
            if (SelectedSource?.Id != source.Id) return;
            foreach (var n in FolderNode.Build(folders.Select(f => (f.Path, f.FolderId, f.Special, f.Selectable, f.Items, f.Note))))
            {
                Hook(n);
                SourceTree.Add(n);
            }
            FolderNode.Filter(SourceTree, SourceSearch.Trim());
            SourceTreeNote = folders.Count == 0 ? "This account reported no folders." : $"{folders.Count} folders. Counts are as last listed.";
        }
        catch (Exception ex) when (Describe(ex) is { } text)
        {
            SourceTreeNote = "The folders could not be listed: " + text;
        }

        void Hook(FolderNode n)
        {
            n.CheckedChanged = OnSourceChecked;
            foreach (var c in n.Children) Hook(c);
        }
    }

    private async Task LoadDestFoldersAsync(bool refresh = false)
    {
        DestTree.Clear();
        SelectedDestNode = null;
        DestTreeNote = null;
        if (SelectedMailbox is not { } mailbox) return;
        try
        {
            if (refresh || !_destFolders.TryGetValue(mailbox.Id, out var folders))
                _destFolders[mailbox.Id] = folders = await Agent.CallAsync<List<DestFolderView>>(Api.MailboxesFolders, new IdArgs(mailbox.Id));
            if (SelectedMailbox?.Id != mailbox.Id) return;
            foreach (var n in FolderNode.Build(folders.Select(f => (f.Path, f.Path, f.Special, f.Selectable, (long?)null, (string?)null))))
            {
                Hook(n);
                DestTree.Add(n);
            }
            FolderNode.Filter(DestTree, DestSearch.Trim());
            DestTreeNote = $"{folders.Count} existing folders in {mailbox.Address}. Folders that do not exist yet are created when 'Create missing folders' is on.";
        }
        catch (Exception ex) when (Describe(ex) is { } text)
        {
            DestTreeNote = "The mailbox's folders could not be listed (you can still type a target path): " + text;
        }

        void Hook(FolderNode n)
        {
            n.SelectedChanged = node => SelectedDestNode = node;
            foreach (var c in n.Children) Hook(c);
        }
    }

    [RelayCommand] private Task RefreshSourceFoldersAsync() => RunAsync(() => LoadSourceFoldersAsync(true));
    [RelayCommand] private Task RefreshDestFoldersAsync() => RunAsync(() => LoadDestFoldersAsync(true));

    private void OnSourceChecked(FolderNode node)
    {
        if (_suppressChecks || !Defaults.IncludeChildren) return;
        _suppressChecks = true;
        try { foreach (var d in node.Descendants()) d.IsChecked = node.IsChecked; }
        finally { _suppressChecks = false; }
    }

    private IEnumerable<FolderNode> AllSourceNodes() => SourceTree.SelectMany(r => r.Descendants().Prepend(r));

    /// <summary>Ticked folders that become mappings, each with the unticked subfolders it excludes.</summary>
    public List<(FolderNode Root, List<FolderNode> Excluded)> CheckedRoots()
    {
        var result = new List<(FolderNode, List<FolderNode>)>();
        foreach (var r in SourceTree) Walk(r);
        return result;

        void Walk(FolderNode n)
        {
            if (n.IsChecked && n.Exists)
            {
                if (!Defaults.IncludeChildren)
                {
                    result.Add((n, []));
                    foreach (var c in n.Children) Walk(c);
                    return;
                }
                var excluded = new List<FolderNode>();
                foreach (var c in n.Children) Excluded(c, excluded);
                result.Add((n, excluded));
                return;
            }
            foreach (var c in n.Children) Walk(c);
        }

        static void Excluded(FolderNode n, List<FolderNode> into)
        {
            if (!n.IsChecked) { if (n.Exists) into.Add(n); else foreach (var c in n.Children) Excluded(c, into); return; }
            foreach (var c in n.Children) Excluded(c, into);
        }
    }

    private string? ChosenTarget() =>
        CustomTargetPath.Trim().Length > 0 ? PathUtil.Normalise(CustomTargetPath) : SelectedDestNode?.Path;

    /// <summary>Where a source folder goes when no destination was chosen: its special-folder equivalent, otherwise the same path.</summary>
    public string SuggestTarget(FolderNode source)
    {
        for (var n = source; n != null; n = n.Parent)
        {
            if (n.Special == SpecialFolder.None || DestinationFor(n.Special) is not { } dest) continue;
            return dest + source.Path[n.Path.Length..];
        }
        return source.Path;
    }

    private string? DestinationFor(SpecialFolder special)
    {
        if (SelectedMailbox != null && _destFolders.TryGetValue(SelectedMailbox.Id, out var folders) && folders.FirstOrDefault(f => f.Special == special) is { } match)
            return match.Path;
        return special switch
        {
            SpecialFolder.Inbox => "INBOX", SpecialFolder.Sent => "Sent Items", SpecialFolder.Drafts => "Drafts", SpecialFolder.Deleted => "Deleted Items",
            SpecialFolder.Junk => "Junk Email", SpecialFolder.Archive => "Archive", _ => null,
        };
    }

    private bool ReadyToMap()
    {
        Error = null; Notice = null;
        if (SelectedSource == null) { Error = "Choose the source account first."; return false; }
        if (SelectedMailbox == null) { Error = "Choose the Microsoft 365 mailbox first."; return false; }
        return true;
    }

    private void AddDraft(FolderNode root, IReadOnlyList<FolderNode> excluded, string target, bool? includeChildren = null)
    {
        var existing = Drafts.FirstOrDefault(d => d.SourceAccountId == SelectedSource!.Id && d.SourceFolderId == root.FolderId);
        if (existing != null) Drafts.Remove(existing);
        var draft = new MappingDraft(_today)
        {
            SourceAccountId = SelectedSource!.Id, SourceName = SelectedSource.Name, SourceFolderId = root.FolderId, SourcePath = root.Path,
            TargetMailboxId = SelectedMailbox!.Id, MailboxAddress = SelectedMailbox.Address,
            ExcludedFolderIds = excluded.Select(e => e.FolderId).ToList(),
            ExcludedText = excluded.Count == 0 ? "" : "Excludes " + string.Join(", ", excluded.Select(e => e.Path[(root.Path.Length + 1)..])),
        };
        draft.CopyOptionsFrom(Defaults);
        if (includeChildren is { } ic) draft.IncludeChildren = ic;
        draft.TargetPath = target;
        Track(draft);
    }

    private void Track(MappingDraft draft)
    {
        draft.PropertyChanged += (_, e) => { if (e.PropertyName is not (nameof(MappingDraft.ScopeText) or nameof(MappingDraft.IsDateRange) or nameof(MappingDraft.MonitorApplies))) QueueValidation(); };
        Drafts.Add(draft);
    }

    private void FinishMapping(int count)
    {
        _suppressChecks = true;
        try { foreach (var n in AllSourceNodes()) n.IsChecked = false; }
        finally { _suppressChecks = false; }
        Notice = count == 1 ? "1 mapping added. Check the preview before saving." : $"{count} mappings added. Check the preview before saving.";
        QueueValidation();
    }

    /// <summary>Maps the ticked source folders to the chosen destination (same action as dragging them onto it).</summary>
    [RelayCommand]
    private void MapSelected()
    {
        if (!ReadyToMap()) return;
        var roots = CheckedRoots();
        if (roots.Count == 0) { Error = "Tick at least one source folder to map."; return; }
        var chosen = ChosenTarget();
        foreach (var (root, excluded) in roots)
            AddDraft(root, excluded, chosen == null ? SuggestTarget(root) : roots.Count == 1 ? chosen : chosen + "/" + PathUtil.SafeSegment(root.Name));
        FinishMapping(roots.Count);
    }

    /// <summary>Drag-and-drop: the dragged folder (or, when it is ticked, all ticked folders) is mapped to <paramref name="destination"/>.</summary>
    public void DropOnDestination(FolderNode dragged, FolderNode destination)
    {
        CustomTargetPath = "";
        SelectedDestNode = destination;
        if (dragged.IsChecked) { MapSelected(); return; }
        if (!ReadyToMap()) return;
        if (!dragged.Exists) { Error = $"'{dragged.Path}' is not a folder that holds mail; drag one of its subfolders."; return; }
        AddDraft(dragged, [], destination.Path);
        FinishMapping(1);
    }

    /// <summary>Whole mailbox: every top-level folder with its subfolders, except Deleted Items, Junk and Outbox.</summary>
    [RelayCommand]
    private void MapWholeMailbox()
    {
        if (!ReadyToMap()) return;
        var count = 0;
        foreach (var top in SourceTree) Add(top);
        if (count == 0) { Error = "This account has no folders to map."; return; }
        FinishMapping(count);
        Notice += " Deleted Items, Junk and Outbox were left out; add them by hand if they are wanted.";

        void Add(FolderNode n)
        {
            if (n.Special is SpecialFolder.Deleted or SpecialFolder.Junk or SpecialFolder.Outbox) return;
            if (n.Exists) { AddDraft(n, [], SuggestTarget(n), includeChildren: true); count++; }
            else foreach (var c in n.Children) Add(c);
        }
    }

    /// <summary>By special folder: Inbox to Inbox, Sent to Sent Items, Drafts to Drafts, Archive to Archive.</summary>
    [RelayCommand]
    private void MapSpecialFolders()
    {
        if (!ReadyToMap()) return;
        var special = AllSourceNodes().Where(n => n.Exists && n.Special is SpecialFolder.Inbox or SpecialFolder.Sent or SpecialFolder.Drafts or SpecialFolder.Archive).ToList();
        if (special.Count == 0) { Error = "This account does not identify any special folders (Inbox, Sent, Drafts, Archive). Map by name instead."; return; }
        foreach (var n in special) AddDraft(n, [], SuggestTarget(n));
        FinishMapping(special.Count);
    }

    /// <summary>By same name: each ticked folder goes to a destination folder with exactly the same path.</summary>
    [RelayCommand]
    private void MapSameName()
    {
        if (!ReadyToMap()) return;
        var roots = CheckedRoots();
        if (roots.Count == 0) { Error = "Tick the source folders to map by the same name."; return; }
        foreach (var (root, excluded) in roots) AddDraft(root, excluded, root.Path);
        FinishMapping(roots.Count);
    }

    [RelayCommand]
    private void RemoveMapping()
    {
        if (SelectedDraft is not { } d) return;
        Drafts.Remove(d);
        SelectedDraft = null;
        QueueValidation();
    }

    [RelayCommand]
    private void ClearSelection() => SelectedDraft = null;

    /// <summary>Copies the history, date range, monitoring and duplicate options of the template to every mapping in the set.</summary>
    [RelayCommand]
    public void ApplyHistoryToAll()
    {
        foreach (var d in Drafts)
        {
            d.History = Defaults.History; d.RangeFrom = Defaults.RangeFrom; d.RangeTo = Defaults.RangeTo; d.TimeZoneId = Defaults.TimeZoneId;
            d.Monitor = Defaults.Monitor; d.Duplicates = Defaults.Duplicates;
        }
        Notice = $"History and duplicate options applied to {Drafts.Count} mapping(s).";
    }

    public ReplicationSet BuildSet()
    {
        var switches = new ChangeSwitches { ItemMoves = ItemMoves, FolderRenames = FolderRenames, ReadState = ReadState, Flags = Flags, Categories = Categories, DeletionHandling = DeletionHandling };
        var basis = _original ?? new ReplicationSet { Id = SetId, Name = "" };
        return basis with
        {
            Name = Name.Trim(), Policy = Policy, Switches = switches,
            SettlementSeconds = Math.Max(0, SettlementSeconds), BulkChangeThreshold = Math.Max(1, BulkChangeThreshold), SoftDeleteGraceHours = Math.Max(0, SoftDeleteGraceHours),
        };
    }

    private void QueueValidation()
    {
        Validated = false;
        var version = ++_validationVersion;
        Enqueue(() => version == _validationVersion ? ValidateCoreAsync() : Task.CompletedTask);
    }

    /// <summary>Asks the agent to validate the proposed set and to preview where every covered folder would go.</summary>
    [RelayCommand]
    public async Task ValidateAsync()
    {
        QueueValidation();
        await Pending;
    }

    private async Task ValidateCoreAsync()
    {
        var set = BuildSet();
        var mappings = Drafts.Select(d => d.ToMapping(set.Id)).ToList();
        if (mappings.Count == 0)
        {
            Findings.Clear(); Preview.Clear();
            HasErrors = HasWarnings = false; Validated = false;
            ValidationSummary = "Nothing is mapped yet."; EstimatedVolume = ""; EstimatedItems = 0;
            return;
        }
        var result = await Agent.CallAsync<ValidateResult>(Api.SetsValidate, new ValidateArgs(set, mappings));
        var ids = mappings.Select(m => m.Id).ToHashSet();
        var mine = result.Findings
            .Where(f => f.MappingIds.Count > 0 ? f.MappingIds.Any(ids.Contains) : f.Code != "full-mirror" || f.Message.Contains($"'{set.Name}'", StringComparison.Ordinal))
            .OrderByDescending(f => f.Severity)
            .Select(f => new FindingRow(f.Severity, Format.Severity(f.Severity), f.Code, f.Message)).ToList();
        Findings.Sync(mine);
        Preview.Sync(result.Preview.ToList());
        HasErrors = mine.Any(f => f.Severity == IssueSeverity.Error);
        HasWarnings = mine.Any(f => f.Severity == IssueSeverity.Warning);
        var signature = string.Join("|", mine.Where(f => f.Severity == IssueSeverity.Warning).Select(f => f.Code + f.Message));
        if (signature != _warningSignature) { _warningSignature = signature; AcknowledgeWarnings = false; }
        var errors = mine.Count(f => f.Severity == IssueSeverity.Error);
        var warnings = mine.Count(f => f.Severity == IssueSeverity.Warning);
        ValidationSummary = errors > 0 ? $"{errors} error(s) block saving; {warnings} warning(s)."
            : warnings > 0 ? $"No errors. {warnings} warning(s) must be acknowledged before saving."
            : "No errors or warnings.";
        await EstimateAsync(result.Preview);
        Validated = true;
    }

    /// <summary>Estimated volume from the folder item counts the sources last reported; an indication, not a promise.</summary>
    private async Task EstimateAsync(IReadOnlyList<PreviewRow> preview)
    {
        long items = 0;
        var unknown = 0;
        foreach (var group in preview.GroupBy(p => p.SourceAccount))
        {
            var account = SourceAccounts.FirstOrDefault(a => a.Name == group.Key);
            List<FolderView>? folders = null;
            if (account != null && !_sourceFolders.TryGetValue(account.Id, out folders))
            {
                try { _sourceFolders[account.Id] = folders = await Agent.CallAsync<List<FolderView>>(Api.SourcesFolders, new FoldersArgs(account.Id)); }
                catch (Exception ex) when (Describe(ex) != null) { folders = null; }
            }
            foreach (var row in group)
            {
                var count = folders?.FirstOrDefault(f => PathUtil.Equal(PathUtil.Normalise(f.Path), PathUtil.Normalise(row.SourcePath)))?.Items;
                if (count == null) unknown++; else items += count.Value;
            }
        }
        EstimatedItems = items;
        EstimatedVolume = preview.Count == 0 ? "No folder is covered by these mappings."
            : $"{(unknown > 0 ? "At least " : "About ")}{Format.Count(items)} items in {Format.Count(preview.Count)} folders"
              + (unknown > 0 ? $" ({unknown} folder(s) did not report a count)." : ".")
              + " Based on the sources' last folder listing; date ranges, baselines and items already in Microsoft 365 reduce what is actually copied.";
    }

    /// <summary>Saves the set and its mappings. Errors block; warnings need the acknowledgement; Full Mirror needs a reason.</summary>
    [RelayCommand]
    public async Task<bool> SaveAsync()
    {
        await ValidateAsync();
        if (SaveBlocker is { } blocker) { Error = blocker; return false; }
        var set = BuildSet();
        var mappings = Drafts.Select(d => d.ToMapping(set.Id)).ToList();
        var reason = string.IsNullOrWhiteSpace(Reason) ? DefaultReason : Reason.Trim();
        var ok = await RunAsync(async () => SavedSet = await Agent.CallAsync<ReplicationSet>(Api.SetsSave, new SaveSetArgs(set, mappings, reason, AcknowledgeWarnings)));
        if (ok) Saved = true;
        return ok;
    }
}
