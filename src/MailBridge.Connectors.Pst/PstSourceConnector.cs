using System.Buffers.Binary;
using MailBridge.Core;
using MailBridge.Core.Mappings;
using MailBridge.Core.MimeBuilding;
using MimeKit;

namespace MailBridge.Connectors.Pst;

/// <summary>The PST file failed its pre-flight checks (missing, empty, not a PST, locked, unsupported variant).</summary>
public sealed class PstFileException(string message, PstFileInfo? info = null, Exception? inner = null) : ProviderUnavailableException(message, inner)
{
    public PstFileInfo? Info { get; } = info;
}

/// <summary>
/// Read-only source connector for ONE closed PST file. The file is opened with <see cref="FileAccess.Read"/> and
/// <see cref="FileShare.Read"/> and is never modified; a PST that Outlook holds open is refused, not read.
/// </summary>
public sealed class PstSourceConnector : ISourceConnector
{
    private const int MaxFolderDepth = 64;

    private static readonly HashSet<string> SystemFolderNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "Search Root", "SPAM Search Folder 2", "IPM_COMMON_VIEWS", "IPM_VIEWS", "ItemProcSearch", "Deferred Action", "Finder",
        "Freebusy Data", "Shortcuts", "Views", "Common Views", "Schedule", "~MAPISP(Internal)", "Drizzle", "Shared Data", "Reminders", "To-Do Search",
    };

    private static readonly Dictionary<string, SpecialFolder> WellKnownNames = new(StringComparer.OrdinalIgnoreCase)
    {
        ["Inbox"] = SpecialFolder.Inbox,
        ["Sent Items"] = SpecialFolder.Sent,
        ["Sent Mail"] = SpecialFolder.Sent,
        ["Deleted Items"] = SpecialFolder.Deleted,
        ["Drafts"] = SpecialFolder.Drafts,
        ["Junk E-mail"] = SpecialFolder.Junk,
        ["Junk Email"] = SpecialFolder.Junk,
        ["Junk E-Mail"] = SpecialFolder.Junk,
        ["Outbox"] = SpecialFolder.Outbox,
        ["Archive"] = SpecialFolder.Archive,
    };

    private sealed class FolderEntry
    {
        public required string Id;
        public required string Path;
        public required IPstFolder Folder;
        public required bool IsMail;
        public string? ContainerClass;
    }

    private readonly string _path;
    private readonly string _tempDirectory;
    private readonly string? _workingCopyDirectory;
    private readonly IPstReaderFactory _factory;
    private readonly SemaphoreSlim _gate = new(1, 1);

    private IPstReader? _reader;
    private FileStream? _pin;
    private string? _workingCopy;
    private PstFileInfo? _info;
    private Dictionary<string, FolderEntry> _folders = new(StringComparer.Ordinal);
    private List<SourceFolderInfo> _folderInfos = [];
    private List<string> _structureWarnings = [];
    private (string FolderId, Dictionary<string, IPstMessage> Items)? _enumerationCache;
    private bool _disposed;

    /// <summary>Free bytes available to the current user on the volume holding a directory. Replaceable in tests.</summary>
    internal Func<string, long> FreeSpaceProbe { get; set; } = directory => new DriveInfo(Path.GetFullPath(directory)).AvailableFreeSpace;

    /// <param name="path">The PST file. Never written to.</param>
    /// <param name="tempDirectory">Protected directory for temporary MIME and attachment spool files (deleted on close).</param>
    /// <param name="readerFactory">The PST reader to use; defaults to the XstReader.Api adapter.</param>
    /// <param name="workingCopyDirectory">
    /// Only used when the reader requires write access: the directory in which a private copy of the PST is made.
    /// The XstReader adapter reads the original in place and ignores it.
    /// </param>
    public PstSourceConnector(string path, string tempDirectory, IPstReaderFactory? readerFactory = null, string? workingCopyDirectory = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        ArgumentException.ThrowIfNullOrWhiteSpace(tempDirectory);
        _path = path;
        _tempDirectory = tempDirectory;
        _workingCopyDirectory = workingCopyDirectory;
        _factory = readerFactory ?? new XstReaderFactory();
    }

    /// <summary>Capability warning shown when the PST reader cannot read Outlook categories.</summary>
    public const string CategoriesNotCarriedWarning =
        "Outlook categories are not carried over from PST files: the PST reader cannot read them, so migrated messages arrive without their categories. " +
        "Which messages had categories cannot be told either. If categories matter, attach the PST in Classic Outlook and migrate it through the Outlook connector.";

    public SourceKind Kind => SourceKind.Pst;

    public SourceCapabilities Capabilities
    {
        get
        {
            var warnings = new List<string>
            {
                "A standalone PST file is a static snapshot: it is read as it is on disk, nothing new will ever arrive in it and no change notifications exist. " +
                "If the file is replaced or modified, every identifier is treated as new.",
                "A PST holds MAPI properties, not the original Internet message: each message is rebuilt as MIME and is not byte-identical to what was received (DKIM signatures will not verify).",
            };
            if (!_factory.ExposesNodeIds)
                warnings.Add("The PST reader does not expose node ids: folders are identified by path and messages by a composite key, so a renamed folder looks like a new one.");
            if (_factory.RequiresWriteAccess)
                warnings.Add("The PST reader needs write access, so MailBridge works on a private copy of the file; the original is never opened for writing.");
            if (!_factory.ReadsCategories)
                warnings.Add(CategoriesNotCarriedWarning);
            return new SourceCapabilities
            {
                StableFolderIds = _factory.ExposesNodeIds,
                PushHints = false,
                DisappearanceIsMeaningful = true,
                HasFolders = true,
                HasSentFolder = true,
                Warnings = warnings,
            };
        }
    }

    /// <summary>Never raised: a closed PST cannot change.</summary>
    public event Action<string?>? ChangeHint { add { } remove { } }

    public Task SubscribeAsync(IReadOnlyCollection<string> folderIds, CancellationToken ct) => Task.CompletedTask;

    public async Task<ConnectionTestResult> TestAsync(CancellationToken ct)
    {
        try
        {
            return await RunAsync(() =>
            {
                var info = _info!;
                var warnings = new List<string>(info.Warnings);
                if (_reader!.GetStoreProperty(PstTag.PstPassword) is int crc && crc != 0)
                    warnings.Add("The PST is password-protected in Outlook. The password only gates Outlook's user interface and is not needed to read the file; make sure you are authorised to migrate its contents.");
                warnings.AddRange(_structureWarnings);
                var mail = _folders.Values.Where(f => f.IsMail).ToList();
                var skipped = _folders.Count - mail.Count;
                if (skipped > 0) warnings.Add($"{skipped} non-mail folder(s) (contacts, calendar, tasks, notes…) are not migrated.");
                long items = mail.Sum(f => (long)Math.Max(0, f.Folder.ContentCount));
                var message = $"{info.FormatDescription} PST, {FormatSize(info.Length)}, encryption: {info.EncryptionDescription}; {mail.Count} mail folder(s), {items:N0} item(s). Read with {_factory.Description}.";
                return new ConnectionTestResult(true, message, warnings);
            }, ct).ConfigureAwait(false);
        }
        catch (PstFileException ex)
        {
            return new ConnectionTestResult(false, ex.Message, ex.Info?.Warnings ?? []);
        }
        catch (ProviderUnavailableException ex)
        {
            return new ConnectionTestResult(false, ex.Message, []);
        }
    }

    public Task<IReadOnlyList<SourceFolderInfo>> ListFoldersAsync(CancellationToken ct) =>
        RunAsync<IReadOnlyList<SourceFolderInfo>>(() => _folderInfos.ToList(), ct);

    public Task<FolderListing> ListItemsAsync(string folderId, CancellationToken ct) => RunAsync(() =>
    {
        var entry = FindFolder(folderId);
        var epoch = _info!.Identity;
        if (!entry.IsMail)
            return new FolderListing { Epoch = epoch, Items = new Dictionary<string, MailFlags>(), Complete = false, IncompleteReason = $"'{entry.Path}' is not a mail folder ({entry.ContainerClass}); its items are not migrated." };

        var items = new Dictionary<string, MailFlags>(StringComparer.Ordinal);
        var byId = _factory.ExposesNodeIds ? null : new Dictionary<string, IPstMessage>(StringComparer.Ordinal);
        string? reason = null;
        IEnumerator<IPstMessage>? enumerator = null;
        try
        {
            try { enumerator = entry.Folder.EnumerateMessages().GetEnumerator(); }
            catch (Exception ex) when (IsItemLevel(ex)) { reason = $"The contents of '{entry.Path}' could not be read: {ex.Message}"; }

            while (enumerator != null)
            {
                ct.ThrowIfCancellationRequested();
                IPstMessage message;
                try
                {
                    if (!enumerator.MoveNext()) break;
                    message = enumerator.Current;
                }
                catch (Exception ex) when (IsItemLevel(ex))
                {
                    reason = $"Reading '{entry.Path}' stopped after {items.Count:N0} item(s) because the PST is damaged at that point: {ex.Message}";
                    break;
                }

                MailFlags flags;
                try { flags = PstMessageMapper.ReadFlags(message); }
                catch (Exception ex) when (IsItemLevel(ex)) { flags = MailFlags.None; } // the item exists; fetching it will report the damage

                var id = ItemId(message, items);
                items[id] = flags;
                byId?.Add(id, message);
            }
        }
        catch (IOException ex) when (IsDeviceError(ex)) { throw Unreachable(ex); }
        finally { enumerator?.Dispose(); }

        if (reason == null && items.Count < entry.Folder.ContentCount)
            reason = $"'{entry.Path}' reports {entry.Folder.ContentCount:N0} item(s) but only {items.Count:N0} could be read from its contents table; the PST is probably damaged (run the Inbox Repair Tool, scanpst.exe, on a copy).";
        if (byId != null) _enumerationCache = (entry.Id, byId);
        return new FolderListing { Epoch = epoch, Items = items, Complete = reason == null, IncompleteReason = reason };
    }, ct);

    public Task<IReadOnlyList<SourceItemMeta>> FetchMetadataAsync(string folderId, IReadOnlyCollection<string> itemIds, CancellationToken ct) => RunAsync<IReadOnlyList<SourceItemMeta>>(() =>
    {
        var entry = FindFolder(folderId);
        var list = new List<SourceItemMeta>(itemIds.Count);
        if (!entry.IsMail) return list;
        foreach (var itemId in itemIds.Distinct(StringComparer.Ordinal))
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                var message = FindMessage(entry, itemId);
                if (message == null) continue;
                list.Add(PstMessageMapper.BuildMeta(itemId, message));
            }
            catch (IOException ex) when (IsDeviceError(ex)) { throw Unreachable(ex); }
            catch (Exception ex) when (IsItemLevel(ex))
            {
                // The item is listed but its properties are damaged. Report it with a weak, unique key so that the
                // engine goes on to fetch it and records the permanent failure against this item.
                var (key, _) = Fingerprints.Correlation(null, null, Fingerprints.Hash($"pst-unreadable\n{_info!.Identity}\n{entry.Id}\n{itemId}"), 0);
                list.Add(new SourceItemMeta { ItemId = itemId, CorrelationKey = key, CorrelationStrong = false });
            }
        }
        return list;
    }, ct);

    public Task<FetchedMessage?> FetchMimeAsync(string folderId, string itemId, CancellationToken ct) => RunAsync<FetchedMessage?>(() =>
    {
        var entry = FindFolder(folderId);
        if (!entry.IsMail) return null;
        FileStream? output = null;
        try
        {
            var message = FindMessage(entry, itemId);
            if (message == null) return null;

            var notes = new List<string>();
            using var spool = new PstSpool(_tempDirectory);
            var data = PstMessageMapper.BuildData(message, spool, notes);
            ct.ThrowIfCancellationRequested();
            using var mime = MapiMimeBuilder.Build(data, notes);
            var format = FormatOptions.Default.Clone();
            format.NewLineFormat = NewLineFormat.Dos;
            output = PstSpool.OpenTempFile(_tempDirectory);
            mime.WriteTo(format, output, ct);
            output.Flush();
            output.Position = 0;
            var fetched = new FetchedMessage { Mime = output, OriginalBytes = false, FidelityNotes = notes };
            output = null;
            return fetched;
        }
        catch (OperationCanceledException) { throw; }
        catch (IOException ex) when (ErrorClass.Classify(ex) == ErrorClass.Disk) { throw; }
        catch (IOException ex) when (IsDeviceError(ex)) { throw Unreachable(ex); }
        catch (Exception ex) when (IsItemLevel(ex))
        {
            throw new PermanentItemException($"Message {itemId} in '{entry.Path}' of '{Path.GetFileName(_path)}' is damaged or cannot be converted and was not migrated: {ex.Message}");
        }
        finally { output?.Dispose(); }
    }, ct);

    public async ValueTask DisposeAsync()
    {
        if (_disposed) return;
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            _disposed = true;
            Close();
        }
        finally { _gate.Release(); }
    }

    // ---------------------------------------------------------------- opening

    private async Task<T> RunAsync<T>(Func<T> work, CancellationToken ct)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            // The reader is synchronous and CPU/IO bound: keep it off the caller's thread, one call at a time.
            return await Task.Run(() =>
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                EnsureOpen();
                return work();
            }, ct).ConfigureAwait(false);
        }
        finally { _gate.Release(); }
    }

    private void EnsureOpen()
    {
        if (_reader != null) return;

        var info = PstInspector.Inspect(_path);
        if (!info.Usable) throw new PstFileException(info.Problem!, info);

        try
        {
            // Hold a shared read handle for as long as the connector lives: other readers are welcome, but nobody
            // (Outlook included) can start writing to the file while it is being migrated.
            _pin = new FileStream(_path, FileMode.Open, FileAccess.Read, FileShare.Read, 1, FileOptions.None);
            var readerPath = _path;
            if (_factory.RequiresWriteAccess) readerPath = _workingCopy = CreateWorkingCopy(info);

            // The file must not have changed between the inspection and the pin.
            var pinned = PstInspector.Inspect(_path);
            if (!pinned.Usable) throw new PstFileException(pinned.Problem!, pinned);
            if (pinned.Identity != info.Identity) info = pinned;

            _reader = _factory.Open(readerPath);
            _info = info;
            BuildFolderIndex();
        }
        catch (Exception ex)
        {
            Close();
            throw ex switch
            {
                ProviderUnavailableException or OperationCanceledException => ex,
                UnauthorizedAccessException => new PstFileException($"Access to the PST file '{_path}' was denied: {ex.Message}", info, ex),
                FileNotFoundException or DirectoryNotFoundException => new PstFileException($"The PST file '{_path}' does not exist or is not reachable.", info, ex),
                IOException => new PstFileException(PstInspector.OutlookHoldsFileMessage, info with { LockState = PstLockState.Locked }, ex),
                _ => new PstFileException($"The PST file '{_path}' could not be opened: {ex.Message} The file may be damaged; run the Inbox Repair Tool (scanpst.exe) on a copy.", info, ex),
            };
        }
    }

    private string CreateWorkingCopy(PstFileInfo info)
    {
        if (string.IsNullOrWhiteSpace(_workingCopyDirectory))
            throw new PstFileException($"The PST reader ({_factory.Description}) needs write access. MailBridge never opens the original for writing, so a working-copy directory must be configured.", info);
        Directory.CreateDirectory(_workingCopyDirectory);
        var free = FreeSpaceProbe(_workingCopyDirectory);
        var needed = checked(info.Length * 2);
        if (free < needed)
            throw new PstFileException($"Not enough free disk space in '{_workingCopyDirectory}' for a working copy of the PST: {FormatSize(needed)} needed (twice the file size), {FormatSize(free)} available.", info);
        var copy = Path.Combine(_workingCopyDirectory, $"mb-pst-copy-{Guid.NewGuid():N}.pst");
        File.Copy(_path, copy, overwrite: false);
        return copy;
    }

    private void Close()
    {
        try { _reader?.Dispose(); } catch (Exception ex) when (ex is not OutOfMemoryException) { /* closing a read-only reader */ }
        _reader = null;
        _pin?.Dispose();
        _pin = null;
        if (_workingCopy != null)
        {
            try { File.Delete(_workingCopy); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* left for temp clean-up */ }
            _workingCopy = null;
        }
        _folders = new(StringComparer.Ordinal);
        _folderInfos = [];
        _structureWarnings = [];
        _enumerationCache = null;
        _info = null;
    }

    // ---------------------------------------------------------------- folders

    private void BuildFolderIndex()
    {
        var reader = _reader!;
        var folders = new Dictionary<string, FolderEntry>(StringComparer.Ordinal);
        var infos = new List<SourceFolderInfo>();
        var warnings = new List<string>();

        var root = reader.RootFolder;
        var top = SafeChildren(root, "the root folder", warnings);

        // The visible tree hangs below the IPM subtree ("Top of Personal Folders" / "Top of Outlook data file").
        var ipmNode = NodeFromEntryId(reader.GetStoreProperty(PstTag.IpmSubtreeEntryId));
        var ipmRoot = ipmNode != null ? top.FirstOrDefault(f => f.NodeId == ipmNode) : null;
        if (ipmRoot == null)
        {
            var candidates = top.Where(f => !SystemFolderNames.Contains(f.DisplayName.Trim())).ToList();
            if (candidates.Count == 1) ipmRoot = candidates[0];
            else if (top.Count > 0) warnings.Add("The top of the mail folder tree could not be identified from the store properties; every non-system folder below the root is listed.");
        }

        // Well-known folders by node id (store / root-folder properties), which survive renaming and localisation.
        var special = new Dictionary<uint, SpecialFolder>();
        void Mark(object? entryId, SpecialFolder kind) { if (NodeFromEntryId(entryId) is { } node) special.TryAdd(node, kind); }
        Mark(reader.GetStoreProperty(PstTag.IpmWastebasketEntryId), SpecialFolder.Deleted);
        Mark(reader.GetStoreProperty(PstTag.IpmSentMailEntryId), SpecialFolder.Sent);
        Mark(reader.GetStoreProperty(PstTag.IpmOutboxEntryId), SpecialFolder.Outbox);
        var firstLevel = ipmRoot != null ? SafeChildren(ipmRoot, ipmRoot.DisplayName, warnings) : top.Where(f => !SystemFolderNames.Contains(f.DisplayName.Trim())).ToList();
        var inbox = firstLevel.FirstOrDefault(f => string.Equals(f.DisplayName.Trim(), "Inbox", StringComparison.OrdinalIgnoreCase));
        foreach (var holder in new[] { root, ipmRoot, inbox })
        {
            if (holder == null) continue;
            try
            {
                Mark(holder.GetProperty(PstTag.IpmDraftsEntryId), SpecialFolder.Drafts);
                if (holder.GetProperty(PstTag.AdditionalRenEntryIds) is IReadOnlyList<byte[]> { Count: > 4 } additional) Mark(additional[4], SpecialFolder.Junk);
            }
            catch (Exception ex) when (IsItemLevel(ex)) { /* special-folder hints are optional */ }
        }

        var assigned = new HashSet<SpecialFolder>();
        var usedPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var visited = new HashSet<uint>();

        void Add(IPstFolder folder, string path, string? note)
        {
            string? containerClass = null;
            long? count = null;
            try { containerClass = folder.Str(PstTag.ContainerClass); count = Math.Max(0, folder.ContentCount); }
            catch (Exception ex) when (IsItemLevel(ex)) { warnings.Add($"Folder '{path}' has damaged properties: {ex.Message}"); }

            var isMail = containerClass == null || containerClass.StartsWith("IPF.Note", StringComparison.OrdinalIgnoreCase) || containerClass.Equals("IPF", StringComparison.OrdinalIgnoreCase);
            var kind = SpecialFolder.None;
            if (isMail)
            {
                if (folder.NodeId is { } node && special.TryGetValue(node, out var byNode) && assigned.Add(byNode)) kind = byNode;
            }
            var id = folder.NodeId is { } nid ? nid.ToString("x") : "p:" + path;
            if (folders.ContainsKey(id)) { warnings.Add($"Folder '{path}' appears more than once in the folder hierarchy; the duplicate was ignored."); return; }
            folders[id] = new FolderEntry { Id = id, Path = path, Folder = folder, IsMail = isMail, ContainerClass = containerClass };
            infos.Add(new SourceFolderInfo
            {
                FolderId = id,
                Path = path,
                Special = kind,
                Selectable = isMail,
                ItemCountHint = count,
                Note = isMail ? note : $"{DescribeContainer(containerClass!)} – not e-mail, not migrated.",
            });
        }

        string UniquePath(string? parent, string name)
        {
            var segment = PathUtil.SafeSegment(name);
            var path = parent == null ? segment : parent + "/" + segment;
            for (var n = 2; !usedPaths.Add(path); n++) path = (parent == null ? segment : parent + "/" + segment) + $" ({n})";
            return path;
        }

        void Walk(IPstFolder folder, string? parentPath, int depth)
        {
            if (folder.NodeId is { } node && !visited.Add(node)) { warnings.Add($"Folder '{folder.DisplayName}' is linked twice in the hierarchy (possible damage); it was listed once."); return; }
            var path = UniquePath(parentPath, folder.DisplayName);
            Add(folder, path, null);
            if (depth >= MaxFolderDepth) { warnings.Add($"Folders below '{path}' are nested too deeply and were not listed."); return; }
            foreach (var child in SafeChildren(folder, path, warnings)) Walk(child, path, depth + 1);
        }

        if (ipmRoot?.NodeId is { } ipmId) visited.Add(ipmId);
        foreach (var folder in firstLevel) Walk(folder, null, 1);

        // Mail filed directly in the top folder is rare but real: expose it as its own leaf.
        if (ipmRoot != null)
        {
            int count;
            try { count = ipmRoot.ContentCount; } catch (Exception ex) when (IsItemLevel(ex)) { count = 0; }
            if (count > 0) Add(ipmRoot, UniquePath(null, ipmRoot.DisplayName), "Items stored directly in the top folder of the data file.");
        }

        // Fall back to English display names for whatever the store properties did not identify (top level only).
        for (var i = 0; i < infos.Count; i++)
        {
            var f = infos[i];
            if (f.Special != SpecialFolder.None || !f.Selectable || f.Path.Contains('/')) continue;
            if (WellKnownNames.TryGetValue(f.Path.Trim(), out var byName) && assigned.Add(byName)) infos[i] = f with { Special = byName };
        }

        _folders = folders;
        _folderInfos = infos;
        _structureWarnings = warnings;
    }

    private static List<IPstFolder> SafeChildren(IPstFolder folder, string description, List<string> warnings)
    {
        try { return folder.GetSubfolders().ToList(); }
        catch (IOException ex) when (IsDeviceError(ex)) { throw new ProviderUnavailableException($"The PST file became unreadable while its folders were listed: {ex.Message}", ex); }
        catch (Exception ex) when (IsItemLevel(ex))
        {
            warnings.Add($"The subfolders of '{description}' could not be read (the PST is damaged there): {ex.Message}");
            return [];
        }
    }

    private static string DescribeContainer(string containerClass) => containerClass.ToUpperInvariant() switch
    {
        var c when c.StartsWith("IPF.CONTACT") => $"Contacts folder ({containerClass})",
        var c when c.StartsWith("IPF.APPOINTMENT") => $"Calendar folder ({containerClass})",
        var c when c.StartsWith("IPF.TASK") => $"Tasks folder ({containerClass})",
        var c when c.StartsWith("IPF.STICKYNOTE") => $"Notes folder ({containerClass})",
        var c when c.StartsWith("IPF.JOURNAL") => $"Journal folder ({containerClass})",
        _ => $"Non-mail folder ({containerClass})",
    };

    /// <summary>A PST entry id is 4 flag bytes, the 16-byte store UID and the 4-byte node id.</summary>
    internal static uint? NodeFromEntryId(object? value) =>
        value is byte[] { Length: 24 } entryId && BinaryPrimitives.ReadUInt32LittleEndian(entryId.AsSpan(20)) is var node and not 0 ? node : null;

    private FolderEntry FindFolder(string folderId) =>
        _folders.TryGetValue(folderId, out var entry) ? entry : throw new ProviderUnavailableException($"Folder '{folderId}' does not exist in the PST file '{Path.GetFileName(_path)}'. The file may have been replaced since the folders were listed.");

    // ---------------------------------------------------------------- items

    private static string ItemId(IPstMessage message, Dictionary<string, MailFlags> taken)
    {
        if (message.NodeId is { } node) return node.ToString("x");

        // No node id: derive a key from properties that never change in a static file. Identical copies in the
        // same folder are told apart by their order in the contents table.
        string basis;
        try
        {
            var searchKey = message.Bytes(PstTag.SearchKey);
            basis = string.Join('\n',
                searchKey != null ? Convert.ToHexStringLower(searchKey) : "",
                message.Str(PstTag.InternetMessageId) ?? "",
                message.Date(PstTag.MessageDeliveryTime)?.UtcTicks.ToString() ?? "",
                message.Date(PstTag.ClientSubmitTime)?.UtcTicks.ToString() ?? "",
                (message.Long(PstTag.MessageSize) ?? 0).ToString(),
                message.Str(PstTag.Subject) ?? "");
        }
        catch (Exception ex) when (IsItemLevel(ex)) { basis = "unreadable"; }
        var id = "k" + Fingerprints.Hash(basis)[..24];
        if (!taken.ContainsKey(id)) return id;
        for (var n = 2; ; n++)
            if (!taken.ContainsKey($"{id}#{n}")) return $"{id}#{n}";
    }

    private IPstMessage? FindMessage(FolderEntry entry, string itemId)
    {
        if (uint.TryParse(itemId, System.Globalization.NumberStyles.AllowHexSpecifier, System.Globalization.CultureInfo.InvariantCulture, out var node)
            && entry.Folder.TryOpenMessage(node, out var direct))
            return direct;

        // The reader cannot open a message directly: enumerate the folder once and keep the map for this folder only.
        if (_enumerationCache?.FolderId != entry.Id)
        {
            var map = new Dictionary<string, IPstMessage>(StringComparer.Ordinal);
            var taken = new Dictionary<string, MailFlags>(StringComparer.Ordinal);
            try
            {
                foreach (var message in entry.Folder.EnumerateMessages())
                {
                    var id = ItemId(message, taken);
                    taken[id] = MailFlags.None;
                    map[id] = message;
                }
            }
            catch (Exception ex) when (IsItemLevel(ex)) { /* whatever was reachable is kept; the rest reads as absent */ }
            _enumerationCache = (entry.Id, map);
        }
        return _enumerationCache.Value.Items.GetValueOrDefault(itemId);
    }

    /// <summary>Anything a reader may throw on damaged data; never cancellation or memory exhaustion.</summary>
    private static bool IsItemLevel(Exception ex) =>
        ex is not (OperationCanceledException or OutOfMemoryException or ProviderUnavailableException or ObjectDisposedException) && !(ex is IOException io && IsDeviceError(io));

    /// <summary>An I/O failure of the file or device, as opposed to damaged content (truncated or invalid data).</summary>
    private static bool IsDeviceError(IOException ex) => ex is not EndOfStreamException;

    private ProviderUnavailableException Unreachable(IOException ex) =>
        new($"The PST file '{_path}' became unreadable ({ex.Message}). Check that the drive or share holding it is still connected.", ex);

    private static string FormatSize(long bytes) => bytes switch
    {
        >= 1L << 30 => $"{bytes / (double)(1L << 30):0.##} GB",
        >= 1L << 20 => $"{bytes / (double)(1L << 20):0.#} MB",
        >= 1L << 10 => $"{bytes / (double)(1L << 10):0.#} KB",
        _ => $"{bytes} bytes",
    };
}

/// <summary>Creates PST connectors for configured accounts (<c>Kind = Pst</c>, <c>Settings["path"]</c>).</summary>
public sealed class PstFactory(string tempDirectory, IPstReaderFactory? readerFactory = null, string? workingCopyDirectory = null) : ISourceConnectorFactory
{
    public ISourceConnector Create(SourceAccount account)
    {
        ArgumentNullException.ThrowIfNull(account);
        if (account.Kind != SourceKind.Pst) throw new ArgumentException($"Account '{account.Name}' is a {account.Kind} account, not a PST file.", nameof(account));
        var path = account.Setting("path");
        if (string.IsNullOrWhiteSpace(path)) throw new ArgumentException($"Account '{account.Name}' has no PST file path (setting \"path\").", nameof(account));
        return new PstSourceConnector(path, tempDirectory, readerFactory, workingCopyDirectory);
    }

    /// <summary>Header-level inspection for the account wizard; see <see cref="PstInspector.Inspect"/>.</summary>
    public static PstFileInfo Inspect(string path) => PstInspector.Inspect(path);
}
