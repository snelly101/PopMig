using MailBridge.Core;
using MailBridge.Core.Mappings;
using MailBridge.Engine;
using MailBridge.Outlook.Protocol;

namespace MailBridge.Connectors.Outlook;

/// <summary>
/// Read-only source connector for ONE store of the running Classic Outlook profile. All Outlook access
/// happens in the helper process; this class only translates between the engine's contract and the
/// helper protocol. Nothing here (or in the helper) sends, deletes, moves, saves or marks source mail.
///
/// Settings (<see cref="SourceAccount.Settings"/>):
///   storeId            MAPI StoreID of the store (required unless storeFile is given)
///   storeFile          path of the .pst/.ost; used to find the store again if Outlook assigns a new StoreID
///   profile            the Outlook profile the store was configured in; another running profile is refused
///   deliveryFolderIds  optional, ';'-separated folder ids that POP3 accounts deliver into (annotated in the folder list)
///   changeToken        optional, "off" disables the cheap change token so every poll lists the folder
/// </summary>
public sealed class OutlookSourceConnector : ISourceConnector, IChangeTokenProvider
{
    /// <summary>
    /// A token never proves "unchanged" for longer than this. The underlying MAPI indicator still needs live
    /// validation, so a complete listing is forced at least this often whatever the store reports.
    /// </summary>
    public static readonly TimeSpan ChangeTokenLifetime = TimeSpan.FromMinutes(30);

    private readonly SourceAccount _account;
    private readonly OutlookHelperClient _client;
    private readonly IAsyncDisposable? _lease;
    private readonly string _tempDirectory;
    private readonly TimeProvider _time;
    private readonly string _storeId;
    private readonly string? _storeFile;
    private readonly string? _profile;
    private readonly HashSet<string> _deliveryFolders;
    private readonly bool _tokensEnabled;
    private readonly Lock _gate = new();
    private HashSet<string> _subscribed = new(StringComparer.OrdinalIgnoreCase);
    private IReadOnlyList<string> _warnings = [];
    private int _disposed;

    /// <param name="lease">Disposed with the connector; pass the <see cref="SharedOutlookHelper.Lease"/> when the client is shared.</param>
    /// <param name="tempDirectory">Private directory for converted messages. Created on demand.</param>
    public OutlookSourceConnector(SourceAccount account, OutlookHelperClient client, string? tempDirectory = null, IAsyncDisposable? lease = null, TimeProvider? time = null)
    {
        _account = account;
        _client = client;
        _lease = lease;
        _time = time ?? TimeProvider.System;
        _tempDirectory = tempDirectory ?? Path.Combine(Path.GetTempPath(), "MailBridge", "outlook");
        _storeId = account.Setting("storeId");
        _storeFile = NullIfEmpty(account.Setting("storeFile"));
        _profile = NullIfEmpty(account.Setting("profile"));
        if (_storeId.Length == 0 && _storeFile == null)
            throw new ArgumentException($"Outlook account '{account.Name}' has neither a storeId nor a storeFile setting.", nameof(account));
        _deliveryFolders = account.Setting("deliveryFolderIds").Split([';', ','], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToHashSet(StringComparer.OrdinalIgnoreCase);
        _tokensEnabled = !account.Setting("changeToken").Equals("off", StringComparison.OrdinalIgnoreCase);
        _client.Event += OnHelperEvent;
    }

    public SourceKind Kind => SourceKind.Outlook;

    public SourceCapabilities Capabilities
    {
        get { lock (_gate) return new SourceCapabilities { StableFolderIds = true, PushHints = true, DisappearanceIsMeaningful = true, HasFolders = true, HasSentFolder = true, Warnings = _warnings }; }
    }

    public event Action<string?>? ChangeHint;

    // ---- ISourceConnector ----------------------------------------------------------------------

    public async Task<ConnectionTestResult> TestAsync(CancellationToken ct)
    {
        var warnings = new List<string>();
        try
        {
            var hello = await _client.HelloAsync(ct).ConfigureAwait(false);
            if (!hello.OutlookRunning)
                return new ConnectionTestResult(false, "Classic Outlook is not running. MailBridge never starts Outlook itself: open Outlook with the profile that contains this store.", warnings);
            if (_profile != null && hello.ProfileName != null && !string.Equals(_profile, hello.ProfileName, StringComparison.OrdinalIgnoreCase))
                return new ConnectionTestResult(false, $"Outlook is running with profile '{hello.ProfileName}', but this account belongs to profile '{_profile}'. Outlook can only use one profile at a time.", warnings);
            if (!hello.ConverterAvailable)
                warnings.Add("Outlook's own MIME converter is not available" + (hello.ConverterDetail is { Length: > 0 } d ? $" ({d})" : "") + "; messages will be rebuilt from their properties, which is less faithful.");
            if (hello.OutlookBitness is { } ob && ob != hello.HelperBitness)
                warnings.Add($"The helper is {hello.HelperBitness}-bit but Outlook is {ob}-bit; the matching helper should be used.");

            var stores = await _client.ListProfilesAndStoresAsync(ct).ConfigureAwait(false);
            var store = stores.Stores.FirstOrDefault(s => string.Equals(s.StoreId, _storeId, StringComparison.OrdinalIgnoreCase))
                        ?? stores.Stores.FirstOrDefault(s => _storeFile != null && s.FilePath != null && SameFile(s.FilePath, _storeFile));
            if (store == null)
                return new ConnectionTestResult(false, $"The store of '{_account.Name}' is not open in Outlook profile '{stores.ProfileName}'.", warnings);
            if (store.SharedByMultipleAccounts)
                warnings.Add($"Several accounts ({string.Join(", ", store.DeliveryAccounts)}) deliver into this data file; their mail cannot be told apart and is migrated together.");
            if (store.Kind == StoreKinds.Imap)
                warnings.Add("This is an IMAP account's local cache; messages whose body Outlook has not downloaded cannot be copied until it has.");
            warnings.AddRange(store.Warnings);

            await _client.ListFoldersAsync(StoreRef(), ct).ConfigureAwait(false);
            lock (_gate) _warnings = warnings.ToArray();
            return new ConnectionTestResult(true, $"Connected to '{store.DisplayName}' in Outlook {hello.OutlookVersion} (profile '{stores.ProfileName}').", warnings);
        }
        catch (ProviderUnavailableException ex) { return new ConnectionTestResult(false, ex.Message, warnings); }
        catch (UnauthorizedAccessException ex) { return new ConnectionTestResult(false, ex.Message, warnings); }
        catch (OutlookHelperException ex) { return new ConnectionTestResult(false, ex.Message, warnings); }
    }

    public async Task<IReadOnlyList<SourceFolderInfo>> ListFoldersAsync(CancellationToken ct)
    {
        var result = await _client.ListFoldersAsync(StoreRef(), ct).ConfigureAwait(false);
        return BuildFolderList(result.Folders, _deliveryFolders, _account.Address);
    }

    public async Task<FolderListing> ListItemsAsync(string folderId, CancellationToken ct)
    {
        var result = await _client.ListItemsAsync(FolderRef(folderId), ct).ConfigureAwait(false);
        var items = new Dictionary<string, MailFlags>(result.Items.Count, StringComparer.Ordinal);
        var duplicates = 0;
        foreach (var item in result.Items)
            if (!items.TryAdd(item.Id, ToFlags(item.Flags))) duplicates++;
        var complete = result.Complete;
        var reason = result.IncompleteReason;
        if (duplicates > 0)
        {
            // The same EntryID twice means the folder changed underneath the listing; absence then proves nothing.
            complete = false;
            reason ??= "Outlook returned the same item more than once; the folder changed while it was being listed.";
        }
        return new FolderListing
        {
            // EntryIDs are only meaningful inside one store; a re-created store yields a different epoch.
            Epoch = result.Epoch ?? "outlook:" + Fingerprints.Hash(_storeId.ToUpperInvariant())[..16],
            Items = items,
            Complete = complete,
            IncompleteReason = complete ? null : reason ?? "Outlook interrupted the listing.",
        };
    }

    public async Task<IReadOnlyList<SourceItemMeta>> FetchMetadataAsync(string folderId, IReadOnlyCollection<string> itemIds, CancellationToken ct)
    {
        if (itemIds.Count == 0) return [];
        var args = new FetchMetadataArgs { StoreId = _storeId, StoreFile = _storeFile, Profile = _profile, FolderId = folderId, ItemIds = [.. itemIds] };
        var result = await _client.FetchMetadataAsync(args, ct).ConfigureAwait(false);
        var wanted = itemIds.ToHashSet(StringComparer.Ordinal);
        var list = new List<SourceItemMeta>(result.Items.Count);
        foreach (var m in result.Items)
        {
            if (!wanted.Remove(m.Id)) continue; // not asked for, or repeated
            list.Add(new SourceItemMeta
            {
                ItemId = m.Id,
                CorrelationKey = m.CorrelationKey,
                CorrelationStrong = m.CorrelationStrong,
                HeaderFingerprint = NullIfEmpty(m.HeaderFingerprint),
                MessageId = NullIfEmpty(m.MessageId),
                Size = m.Size,
                ReceivedDate = m.Received,
                HeaderDate = m.HeaderDate,
                Flags = ToFlags(m.Flags),
                BodyAvailable = m.BodyAvailable,
                Subject = m.Subject,
            });
        }
        return list;
    }

    public async Task<FetchedMessage?> FetchMimeAsync(string folderId, string itemId, CancellationToken ct)
    {
        Directory.CreateDirectory(_tempDirectory);
        var path = Path.Combine(_tempDirectory, $"mb-{Guid.NewGuid():N}.eml");
        var args = new FetchMimeArgs { StoreId = _storeId, StoreFile = _storeFile, Profile = _profile, FolderId = folderId, ItemId = itemId, OutFile = path };
        try
        {
            FetchMimeResult? result;
            try { result = await _client.FetchMimeAsync(args, ct).ConfigureAwait(false); }
            catch (OutlookBodyNotAvailableException ex) { throw new ItemNotReadyException(ex.Message, ex); }
            if (result == null)
            {
                TryDelete(path);
                return null;
            }
            // The file removes itself when the engine disposes the message, also after a crash of the upload.
            var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete, 81920, FileOptions.DeleteOnClose | FileOptions.SequentialScan);
            if (stream.Length == 0)
            {
                stream.Dispose();
                throw new OutlookHelperException(ErrorCodes.Internal, "The Outlook helper reported success but produced an empty message.");
            }
            var notes = new List<string>(result.FidelityNotes);
            if (!result.NativeConversion && !notes.Any(n => n.Contains("rebuilt", StringComparison.OrdinalIgnoreCase)))
                notes.Insert(0, "Rebuilt from Outlook item properties (Outlook's own MIME converter was not used); the result is a reconstruction.");
            return new FetchedMessage { Mime = stream, FidelityNotes = notes, OriginalBytes = false };
        }
        catch
        {
            // Includes timeouts and cancellation: the helper may have left a partial file behind.
            TryDelete(path);
            throw;
        }
    }

    public async Task SubscribeAsync(IReadOnlyCollection<string> folderIds, CancellationToken ct)
    {
        var set = folderIds.ToHashSet(StringComparer.OrdinalIgnoreCase);
        lock (_gate) _subscribed = set; // remembered first, so a helper restart re-subscribes even if this call fails
        await _client.SubscribeAsync(new SubscribeArgs { StoreId = _storeId, StoreFile = _storeFile, Profile = _profile, FolderIds = [.. set] }, ct).ConfigureAwait(false);
    }

    // ---- IChangeTokenProvider ------------------------------------------------------------------

    public async Task<string?> GetChangeTokenAsync(string folderId, CancellationToken ct)
    {
        if (!_tokensEnabled) return null;
        var result = await _client.GetChangeTokenAsync(FolderRef(folderId), ct).ConfigureAwait(false);
        if (string.IsNullOrEmpty(result.Token)) return null;
        var window = _time.GetUtcNow().ToUnixTimeSeconds() / (long)ChangeTokenLifetime.TotalSeconds;
        return $"{result.Token}|{window}";
    }

    // ---- events --------------------------------------------------------------------------------

    private void OnHelperEvent(HelperEvent e)
    {
        if (Volatile.Read(ref _disposed) != 0) return;
        switch (e.Name)
        {
            case Events.ChangeHint:
                var data = OutlookProtocol.FromElement<ChangeHintData>(e.Data);
                if (data?.StoreId == null || string.Equals(data.StoreId, _storeId, StringComparison.OrdinalIgnoreCase)) RaiseHint(data?.FolderId);
                break;
            case Events.OutlookAvailable:
                // The helper has re-attached and re-subscribed; anything may have changed while Outlook was closed.
                RaiseHint(null);
                break;
            case HelperEvent.HelperRestarted:
                _ = Task.Run(ResubscribeAsync);
                break;
        }
    }

    private async Task ResubscribeAsync()
    {
        string[] folders;
        lock (_gate) folders = [.. _subscribed];
        if (folders.Length > 0)
        {
            try
            {
                using var cts = new CancellationTokenSource(TimeSpan.FromMinutes(2));
                await _client.SubscribeAsync(new SubscribeArgs { StoreId = _storeId, StoreFile = _storeFile, Profile = _profile, FolderIds = [.. folders] }, cts.Token).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is ProviderUnavailableException or OutlookHelperException or UnauthorizedAccessException or OperationCanceledException or ObjectDisposedException)
            {
                // Hints are an optimisation; periodic reconciliation still finds every change.
            }
        }
        if (Volatile.Read(ref _disposed) == 0) RaiseHint(null); // hints were lost while the helper was down
    }

    private void RaiseHint(string? folderId)
    {
        try { ChangeHint?.Invoke(folderId); }
        catch { /* a failing listener must not break the helper's read loop */ }
    }

    // ---- mapping helpers (public and static so they can be tested without a helper) ---------------

    /// <summary>
    /// Turns the helper's folder tree into canonical paths. '/' is the separator; a '/' (or '\', or a control
    /// character) inside a folder name becomes '_'. Two siblings that collide after that are told apart by a suffix.
    /// </summary>
    public static IReadOnlyList<SourceFolderInfo> BuildFolderList(IReadOnlyList<FolderDto> folders, IReadOnlySet<string>? deliveryFolderIds = null, string? accountAddress = null)
    {
        var byId = new Dictionary<string, FolderDto>(StringComparer.OrdinalIgnoreCase);
        foreach (var f in folders) byId.TryAdd(f.FolderId, f);
        var paths = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        string PathOf(FolderDto f, int depth)
        {
            if (paths.TryGetValue(f.FolderId, out var known)) return known;
            var segment = PathUtil.SafeSegment(f.Name);
            string path;
            if (depth < 128 && f.ParentFolderId is { Length: > 0 } parentId && byId.TryGetValue(parentId, out var parent) && !ReferenceEquals(parent, f))
                path = PathOf(parent, depth + 1) + "/" + segment;
            else
                path = segment;
            var unique = path;
            for (var n = 2; !used.Add(unique); n++) unique = $"{path} ({n})";
            paths[f.FolderId] = unique;
            return unique;
        }

        var list = new List<SourceFolderInfo>(folders.Count);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var f in folders)
        {
            if (f.FolderId.Length == 0 || !seen.Add(f.FolderId)) continue;
            var note = f.Note;
            if (deliveryFolderIds != null && deliveryFolderIds.Contains(f.FolderId))
                note = Join(string.IsNullOrEmpty(accountAddress) ? "POP3 delivery folder" : $"POP3 delivery folder for {accountAddress}", note);
            if (!f.MailFolder) note = Join(note, "Not a mail folder");
            list.Add(new SourceFolderInfo
            {
                FolderId = f.FolderId,
                Path = PathOf(f, 0),
                Special = ToSpecial(f.DefaultFolder),
                Selectable = f.MailFolder,
                ItemCountHint = f.ItemCount,
                Note = note,
            });
        }
        return list;
    }

    public static SpecialFolder ToSpecial(string? defaultFolder) => defaultFolder switch
    {
        DefaultFolders.Inbox => SpecialFolder.Inbox,
        DefaultFolders.Sent => SpecialFolder.Sent,
        DefaultFolders.Drafts => SpecialFolder.Drafts,
        DefaultFolders.Deleted => SpecialFolder.Deleted,
        DefaultFolders.Junk => SpecialFolder.Junk,
        DefaultFolders.Outbox => SpecialFolder.Outbox,
        DefaultFolders.Archive => SpecialFolder.Archive,
        _ => SpecialFolder.None,
    };

    public static MailFlags ToFlags(int wire) => (MailFlags)(wire & (WireFlags.Seen | WireFlags.Flagged | WireFlags.Answered | WireFlags.Draft | WireFlags.Forwarded));

    private StoreArgs StoreRef() => new() { StoreId = _storeId, StoreFile = _storeFile, Profile = _profile };
    private FolderArgs FolderRef(string folderId) => new() { StoreId = _storeId, StoreFile = _storeFile, Profile = _profile, FolderId = folderId };

    private static string? Join(string? a, string? b) => string.IsNullOrEmpty(a) ? b : string.IsNullOrEmpty(b) ? a : $"{a}; {b}";
    private static string? NullIfEmpty(string? s) => string.IsNullOrEmpty(s) ? null : s;
    private static bool SameFile(string a, string b) => string.Equals(a.Replace('/', '\\').TrimEnd('\\'), b.Replace('/', '\\').TrimEnd('\\'), StringComparison.OrdinalIgnoreCase);

    private static void TryDelete(string path)
    {
        try { File.Delete(path); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    /// <summary>Removes converted messages a crashed agent left behind. Safe to call at start-up; ignores files in use.</summary>
    public static void SweepTempDirectory(string tempDirectory, TimeSpan olderThan)
    {
        try
        {
            if (!Directory.Exists(tempDirectory)) return;
            var cutoff = DateTime.UtcNow - olderThan;
            foreach (var file in Directory.EnumerateFiles(tempDirectory, "mb-*.eml"))
                if (File.GetLastWriteTimeUtc(file) < cutoff) TryDelete(file);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        _client.Event -= OnHelperEvent;
        if (_lease != null) await _lease.DisposeAsync().ConfigureAwait(false);
    }
}

/// <summary>Creates connectors that all share one helper process per helper executable.</summary>
public sealed class OutlookSourceConnectorFactory(string helperPath, string? tempDirectory = null, OutlookHelperOptions? options = null) : ISourceConnectorFactory
{
    public ISourceConnector Create(SourceAccount account)
    {
        if (account.Kind != SourceKind.Outlook) throw new ArgumentException($"Account '{account.Name}' is not an Outlook account.", nameof(account));
        var lease = SharedOutlookHelper.Acquire(helperPath, options);
        try { return new OutlookSourceConnector(account, lease.Client, tempDirectory, lease); }
        catch
        {
            _ = lease.DisposeAsync().AsTask();
            throw;
        }
    }
}
