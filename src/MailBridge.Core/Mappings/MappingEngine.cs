namespace MailBridge.Core.Mappings;

/// <param name="Selectable">False for a folder that can hold no mail (an IMAP container that cannot be selected, a calendar folder). Such a folder is never in scope itself; its subfolders are.</param>
public sealed record SourceFolderRef(string AccountId, string FolderId, string Path, SpecialFolder Special = SpecialFolder.None, bool Selectable = true);

public sealed record ResolvedTarget(Mapping Mapping, string TargetMailboxId, string TargetPath);

public sealed record MappingFinding(IssueSeverity Severity, string Code, string Message, IReadOnlyList<string> MappingIds)
{
    public bool Blocks => Severity == IssueSeverity.Error;
}

public sealed record PreviewRow(string SetName, string SourceAccount, string SourcePath, string TargetMailbox, string TargetPath, string Scope, string Policy, string MappingId, bool Paused);

/// <summary>
/// Pure mapping logic: which destination folder a source folder resolves to within a replication set,
/// and validation of a proposed configuration before it may be activated.
/// </summary>
public sealed class MappingEngine
{
    private readonly IReadOnlyList<Mapping> _mappings;
    private readonly ILookup<string, Mapping> _bySet;
    private readonly Dictionary<(string Account, string FolderId), string> _pathById;
    private readonly Dictionary<Mapping, HashSet<string>> _knownChildren = new(ReferenceEqualityComparer.Instance);

    /// <param name="mappings">All mappings (any set).</param>
    /// <param name="folders">Current folder catalogue of every source account.</param>
    public MappingEngine(IEnumerable<Mapping> mappings, IEnumerable<SourceFolderRef> folders)
    {
        _mappings = mappings.ToList();
        _bySet = _mappings.ToLookup(m => m.SetId);
        _pathById = new();
        foreach (var f in folders) _pathById[(f.AccountId, f.FolderId)] = PathUtil.Normalise(f.Path);
    }

    /// <summary>Current path of a mapping's root: by folder id when known, otherwise the path recorded at creation.</summary>
    public string RootPath(Mapping m) =>
        _pathById.TryGetValue((m.SourceAccountId, m.SourceFolderId), out var p) ? p : PathUtil.Normalise(m.SourcePath);

    public bool RootKnown(Mapping m) => _pathById.ContainsKey((m.SourceAccountId, m.SourceFolderId));

    /// <summary>The single target a source folder resolves to in a set, or null when it is out of scope.</summary>
    public ResolvedTarget? Resolve(string setId, SourceFolderRef folder)
    {
        if (!folder.Selectable) return null;
        var path = PathUtil.Normalise(folder.Path);
        Mapping? best = null;
        var bestLen = -1;
        foreach (var m in _bySet[setId])
        {
            if (m.SourceAccountId != folder.AccountId) continue;
            var root = RootPath(m);
            var exact = m.SourceFolderId == folder.FolderId || PathUtil.Equal(root, path);
            var child = !exact && m.IncludeChildren && PathUtil.IsDescendant(path, root);
            if (!exact && !child) continue;
            if (child && IsExcluded(m, folder, path)) continue;
            // Automatic discovery off: only the subfolders that existed when the mapping was saved are in scope.
            if (child && !m.DiscoverNewChildren && !KnownChildren(m).Contains(folder.FolderId)) continue;
            // An exact mapping always beats an inherited one; otherwise the deepest root wins.
            var rank = exact ? int.MaxValue : root.Length;
            if (rank > bestLen) { best = m; bestLen = rank; }
        }
        if (best == null) return null;
        return new ResolvedTarget(best, best.TargetMailboxId, TargetPathFor(best, path));
    }

    /// <summary>
    /// The subfolders of a mapping's root that exist in the current catalogue, by provider id. Stored in
    /// <see cref="Mapping.KnownChildFolderIds"/> when a mapping with <see cref="Mapping.DiscoverNewChildren"/>
    /// switched off is saved, so that only those subfolders are included and later ones are left out.
    /// </summary>
    public List<string> ChildFolderIds(Mapping m)
    {
        var root = RootPath(m);
        return _pathById.Where(kv => kv.Key.Account == m.SourceAccountId && PathUtil.IsDescendant(kv.Value, root))
            .OrderBy(kv => kv.Value, StringComparer.OrdinalIgnoreCase).Select(kv => kv.Key.FolderId).ToList();
    }

    /// <summary>
    /// The mapping as it should be stored: with automatic discovery off, <see cref="Mapping.KnownChildFolderIds"/>
    /// becomes the list of subfolders that exist now; otherwise the list is emptied, because it is not consulted.
    /// </summary>
    public Mapping WithKnownChildren(Mapping m) =>
        m with { KnownChildFolderIds = m.IncludeChildren && !m.DiscoverNewChildren ? ChildFolderIds(m) : [] };

    private HashSet<string> KnownChildren(Mapping m)
    {
        lock (_knownChildren)
            return _knownChildren.TryGetValue(m, out var set) ? set : _knownChildren[m] = m.KnownChildFolderIds.ToHashSet(StringComparer.Ordinal);
    }

    private bool IsExcluded(Mapping m, SourceFolderRef folder, string path)
    {
        foreach (var ex in m.ExcludedFolderIds)
        {
            if (ex == folder.FolderId) return true;
            if (_pathById.TryGetValue((m.SourceAccountId, ex), out var exPath) && (PathUtil.Equal(exPath, path) || PathUtil.IsDescendant(path, exPath))) return true;
        }
        return false;
    }

    public string TargetPathFor(Mapping m, string sourcePath)
    {
        var root = RootPath(m);
        var target = PathUtil.Normalise(m.TargetPath);
        if (m.Flatten || PathUtil.Equal(root, sourcePath)) return target;
        var relative = sourcePath[(root.Length + 1)..];
        return target + "/" + relative;
    }

    /// <summary>All source folders a set currently covers with their resolved targets.</summary>
    public IEnumerable<(SourceFolderRef Folder, ResolvedTarget Target)> Coverage(string setId, IEnumerable<SourceFolderRef> folders)
    {
        foreach (var f in folders)
        {
            var r = Resolve(setId, f);
            if (r != null) yield return (f, r);
        }
    }

    public IReadOnlyList<MappingFinding> Validate(
        IReadOnlyList<ReplicationSet> sets,
        IReadOnlyList<SourceAccount> accounts,
        IReadOnlyList<TargetMailbox> mailboxes,
        IReadOnlyList<SourceFolderRef> folders)
    {
        var findings = new List<MappingFinding>();
        var accountById = accounts.ToDictionary(a => a.Id);
        var mailboxById = mailboxes.ToDictionary(a => a.Id);
        var setById = sets.ToDictionary(s => s.Id);

        foreach (var m in _mappings)
        {
            if (!setById.ContainsKey(m.SetId)) findings.Add(Err("set-missing", $"Mapping '{m.SourcePath}' refers to a replication set that no longer exists.", m));
            if (!accountById.ContainsKey(m.SourceAccountId)) findings.Add(Err("source-missing", $"Mapping '{m.SourcePath}' refers to a source account that no longer exists.", m));
            if (!mailboxById.ContainsKey(m.TargetMailboxId)) findings.Add(Err("target-missing", $"Mapping '{m.SourcePath}' refers to a Microsoft 365 mailbox that no longer exists.", m));
            var pathError = PathUtil.ValidateTargetPath(m.TargetPath);
            if (pathError != null) findings.Add(Err("target-path", $"Target path '{m.TargetPath}' is not valid: {pathError}", m));
            if (!RootKnown(m)) findings.Add(Warn("source-folder-unknown", $"Source folder '{m.SourcePath}' was not found in the latest folder discovery. It may have been renamed, deleted or be temporarily unavailable.", m));
            if (m.History == HistoryMode.DateRange && m.RangeFrom == null && m.RangeTo == null)
                findings.Add(Err("range-empty", $"Mapping '{m.SourcePath}' uses a date range but neither a start nor an end date is set.", m));
            if (m.RangeFrom is { } from && m.RangeTo is { } to && from > to)
                findings.Add(Err("range-inverted", $"Mapping '{m.SourcePath}' has a date range that ends before it starts.", m));
            if (m.Flatten && m.IncludeChildren)
                findings.Add(Info("flatten", $"'{m.SourcePath}' and all its subfolders are flattened into '{m.TargetPath}'. Moves between those subfolders will not change the destination.", m));
            if (m.IncludeChildren && !m.DiscoverNewChildren)
            {
                var known = m.KnownChildFolderIds.ToHashSet();
                var current = ChildFolderIds(m);
                var included = current.Count(known.Contains);
                var leftOut = current.Count(id => !known.Contains(id) && !m.ExcludedFolderIds.Contains(id));
                findings.Add(Info("children-fixed", leftOut == 0
                    ? $"'{m.SourcePath}' includes its {included} existing subfolder(s). Subfolders created later will not be included, because automatic discovery is switched off for this mapping."
                    : $"'{m.SourcePath}' includes {included} subfolder(s). {leftOut} other subfolder(s) are left out, because automatic discovery is switched off for this mapping and they were not there when it was saved.", m));
            }
        }

        foreach (var s in sets.Where(s => s.Switches.Categories))
            findings.Add(new MappingFinding(IssueSeverity.Info, "categories-unsupported",
                $"Replication set '{s.Name}' has the categories switch on. Categories are not synchronised: IMAP, which carries the mail into Exchange Online, cannot represent them. The switch has no effect.",
                _bySet[s.Id].Select(m => m.Id).ToList()));

        // Same source folder mapped twice inside one set: a set must be a function folder → one target.
        foreach (var g in _mappings.GroupBy(m => (m.SetId, m.SourceAccountId, Root: RootPath(m).ToLowerInvariant())).Where(g => g.Count() > 1))
            findings.Add(new MappingFinding(IssueSeverity.Error, "duplicate-in-set",
                $"'{g.First().SourcePath}' is mapped more than once in the same replication set. To copy one folder to several targets, put each target in its own replication set.",
                g.Select(m => m.Id).ToList()));

        // Overlap inside a set (parent with children + explicit child): allowed, the more specific mapping wins.
        foreach (var setGroup in _bySet)
        {
            var list = setGroup.ToList();
            foreach (var parent in list.Where(m => m.IncludeChildren))
                foreach (var child in list.Where(c => c != parent && c.SourceAccountId == parent.SourceAccountId && PathUtil.IsDescendant(RootPath(c), RootPath(parent))))
                    findings.Add(new MappingFinding(IssueSeverity.Info, "override",
                        $"'{child.SourcePath}' has its own mapping and overrides the inherited mapping from '{parent.SourcePath}'.", [parent.Id, child.Id]));
        }

        // The same underlying store configured twice and used in the same set → every message would be seen twice.
        foreach (var setGroup in _bySet)
        {
            var used = setGroup.Select(m => m.SourceAccountId).Distinct().Where(accountById.ContainsKey).Select(id => accountById[id]).ToList();
            foreach (var dup in used.GroupBy(a => a.StoreIdentity).Where(g => g.Count() > 1))
                findings.Add(new MappingFinding(IssueSeverity.Error, "duplicate-store",
                    $"Source accounts {string.Join(" and ", dup.Select(a => $"'{a.Name}'"))} are the same underlying store. Mapping both in one replication set would import everything twice.",
                    setGroup.Where(m => dup.Any(a => a.Id == m.SourceAccountId)).Select(m => m.Id).ToList()));
        }
        foreach (var dup in accounts.GroupBy(a => a.StoreIdentity).Where(g => g.Count() > 1))
            findings.Add(new MappingFinding(IssueSeverity.Warning, "alias-store",
                $"Source accounts {string.Join(" and ", dup.Select(a => $"'{a.Name}'"))} point at the same store. Make sure they are not both mapped to the same destination.", []));

        // Self-copy and loops: the source is the very mailbox we write to.
        foreach (var m in _mappings)
        {
            if (!accountById.TryGetValue(m.SourceAccountId, out var acc) || !mailboxById.TryGetValue(m.TargetMailboxId, out var mb)) continue;
            if (acc.Address.Length == 0 || !string.Equals(acc.Address, mb.MailboxAddress, StringComparison.OrdinalIgnoreCase)) continue;
            var sameService = acc.Kind is SourceKind.Imap or SourceKind.Pop3
                ? acc.Setting("host").Contains("office365", StringComparison.OrdinalIgnoreCase) || acc.Setting("host").Contains("outlook.", StringComparison.OrdinalIgnoreCase)
                : acc.Setting("isExchangeOnline") == "true";
            if (!sameService) continue;
            var root = RootPath(m);
            var target = PathUtil.Normalise(m.TargetPath);
            if (PathUtil.Equal(root, target))
                findings.Add(Err("self-copy", $"'{m.SourcePath}' in {acc.Address} is mapped onto itself. Nothing would be migrated and every message would be duplicated.", m));
            else if (m.IncludeChildren && PathUtil.IsDescendant(target, root))
                findings.Add(Err("loop", $"Target '{m.TargetPath}' lies inside the monitored source folder '{m.SourcePath}' of the same mailbox. Uploaded copies would be re-imported endlessly.", m));
            else
                findings.Add(Warn("same-mailbox", $"Source and destination are both {acc.Address}. Check that the target folder is never itself selected as a source.", m));
        }

        // Fan-in and case-insensitive path collisions on the destination.
        var resolved = new List<(Mapping M, SourceFolderRef F, string Target)>();
        foreach (var s in sets)
            foreach (var (f, t) in Coverage(s.Id, folders))
                resolved.Add((t.Mapping, f, t.TargetPath));
        foreach (var g in resolved.GroupBy(r => (r.M.TargetMailboxId, Path: r.Target.ToLowerInvariant())))
        {
            var sources = g.Select(r => (r.F.AccountId, r.F.FolderId)).Distinct().Count();
            var spellings = g.Select(r => r.Target).Distinct(StringComparer.Ordinal).ToList();
            if (spellings.Count > 1)
                findings.Add(new MappingFinding(IssueSeverity.Warning, "case-collision",
                    $"Targets {string.Join(", ", spellings.Select(s => $"'{s}'"))} differ only by letter case and resolve to the same Exchange Online folder.", g.Select(r => r.M.Id).Distinct().ToList()));
            if (sources > 1 && g.Any(r => !r.M.Flatten))
                findings.Add(new MappingFinding(IssueSeverity.Info, "fan-in",
                    $"{sources} source folders are combined into '{g.First().Target}'. This is allowed; each message is tracked separately.", g.Select(r => r.M.Id).Distinct().ToList()));
        }

        // The same source folder arriving in the same destination folder through two replication sets: each set
        // tracks its own copies, so every message would be uploaded once per set.
        foreach (var g in resolved.GroupBy(r => (r.M.TargetMailboxId, Path: r.Target.ToLowerInvariant(), r.F.AccountId, r.F.FolderId)))
        {
            var viaSets = g.Select(r => r.M.SetId).Distinct().ToList();
            if (viaSets.Count < 2) continue;
            var names = viaSets.Select(id => setById.TryGetValue(id, out var s) ? $"'{s.Name}'" : $"'{id}'");
            findings.Add(new MappingFinding(IssueSeverity.Error, "duplicate-target",
                $"'{g.First().F.Path}' is copied to '{g.First().Target}' in the same mailbox by replication sets {string.Join(" and ", names)}. Every message would be uploaded once per set. Remove one of the mappings, or give each set its own target folder.",
                g.Select(r => r.M.Id).Distinct().ToList()));
        }

        // Fan-in with conflicting policies: the same target folder fed by sets that disagree about moves.
        foreach (var g in resolved.GroupBy(r => (r.M.TargetMailboxId, Path: r.Target.ToLowerInvariant())))
        {
            var policies = g.Select(r => setById.TryGetValue(r.M.SetId, out var s) ? s.Policy : ReplicationPolicy.MirrorMoves).Distinct().ToList();
            if (policies.Count > 1)
                findings.Add(new MappingFinding(IssueSeverity.Warning, "conflicting-fan-in",
                    $"'{g.First().Target}' receives mail from replication sets with different policies ({string.Join(", ", policies)}). Each message follows the policy of the set that imported it.", g.Select(r => r.M.Id).Distinct().ToList()));
        }

        foreach (var s in sets.Where(s => s.Policy == ReplicationPolicy.FullMirror))
            findings.Add(new MappingFinding(IssueSeverity.Warning, "full-mirror",
                $"Replication set '{s.Name}' uses Full Mirror. Items deleted at the source will be proposed for moving to Deleted Items in Microsoft 365 after a {s.SoftDeleteGraceHours}-hour grace period, and only after you approve each batch.", []));

        return findings;

        static MappingFinding Err(string code, string msg, Mapping m) => new(IssueSeverity.Error, code, msg, [m.Id]);
        static MappingFinding Warn(string code, string msg, Mapping m) => new(IssueSeverity.Warning, code, msg, [m.Id]);
        static MappingFinding Info(string code, string msg, Mapping m) => new(IssueSeverity.Info, code, msg, [m.Id]);
    }

    public IReadOnlyList<PreviewRow> Preview(
        IReadOnlyList<ReplicationSet> sets, IReadOnlyList<SourceAccount> accounts, IReadOnlyList<TargetMailbox> mailboxes, IReadOnlyList<SourceFolderRef> folders)
    {
        var rows = new List<PreviewRow>();
        var acc = accounts.ToDictionary(a => a.Id, a => a.Name);
        var mb = mailboxes.ToDictionary(a => a.Id, a => a.MailboxAddress);
        foreach (var s in sets)
            foreach (var (f, t) in Coverage(s.Id, folders).OrderBy(x => x.Folder.AccountId).ThenBy(x => x.Folder.Path, StringComparer.OrdinalIgnoreCase))
                rows.Add(new PreviewRow(s.Name, acc.GetValueOrDefault(f.AccountId, f.AccountId), f.Path, mb.GetValueOrDefault(t.TargetMailboxId, t.TargetMailboxId), t.TargetPath,
                    DescribeScope(t.Mapping), s.Policy.ToString(), t.Mapping.Id, s.Paused || t.Mapping.Paused));
        return rows;
    }

    public static string DescribeScope(Mapping m) => m.History switch
    {
        HistoryMode.FullHistory => m.Monitor ? "Full history + monitoring" : "Full history",
        HistoryMode.NewMailOnly => "New mail only",
        HistoryMode.HistoricalOnly => "Historical snapshot",
        HistoryMode.DateRange => $"{m.RangeFrom?.ToString("yyyy-MM-dd") ?? "…"} to {m.RangeTo?.ToString("yyyy-MM-dd") ?? "…"}" + (m.Monitor ? " + monitoring" : ""),
        _ => m.History.ToString(),
    };

    /// <summary>Does the item's received date fall inside the mapping's inclusive local date range?</summary>
    public static bool InDateRange(Mapping m, DateTimeOffset? received)
    {
        if (m.History != HistoryMode.DateRange) return true;
        if (received == null) return false;
        var tz = ResolveZone(m.TimeZoneId);
        var local = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(received.Value, tz).DateTime);
        if (m.RangeFrom is { } from && local < from) return false;
        if (m.RangeTo is { } to && local > to) return false;
        return true;
    }

    public static TimeZoneInfo ResolveZone(string id)
    {
        if (string.IsNullOrWhiteSpace(id)) return TimeZoneInfo.Local;
        try { return TimeZoneInfo.FindSystemTimeZoneById(id); } catch { return TimeZoneInfo.Local; }
    }
}

public static class PathUtil
{
    public static string Normalise(string path)
    {
        var segments = path.Replace('\\', '/').Split('/', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        return string.Join('/', segments);
    }

    public static bool Equal(string a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

    public static bool IsDescendant(string path, string ancestor) =>
        path.Length > ancestor.Length + 1 && path[ancestor.Length] == '/' && path.StartsWith(ancestor, StringComparison.OrdinalIgnoreCase);

    public static string? ValidateTargetPath(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) return "the path is empty.";
        var raw = path.Replace('\\', '/');
        if (raw.Contains("//") || raw.StartsWith('/') || raw.EndsWith('/')) return "it contains an empty folder name.";
        foreach (var segment in raw.Split('/'))
        {
            if (segment.Trim().Length == 0) return "it contains an empty folder name.";
            if (segment.Length > 255) return $"folder name '{segment[..20]}…' is longer than 255 characters.";
            if (segment.Any(char.IsControl)) return "it contains control characters.";
        }
        return null;
    }

    /// <summary>Make a source folder name safe to use as one destination path segment.</summary>
    public static string SafeSegment(string name)
    {
        var s = new string(name.Select(c => c is '/' or '\\' || char.IsControl(c) ? '_' : c).ToArray()).Trim();
        return s.Length == 0 ? "_" : s;
    }

    public static string Leaf(string path) => path[(path.LastIndexOf('/') + 1)..];
    public static string? Parent(string path) => path.LastIndexOf('/') is var i and > 0 ? path[..i] : null;
}
