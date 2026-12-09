using MailBridge.Core;
using MailBridge.Core.Mappings;
using MailBridge.Engine;
using MailKit;
using MailKit.Net.Imap;
using MimeKit;

namespace MailBridge.Connectors.Imap;

/// <summary>
/// Direct, read-only IMAP source. Folders are only ever opened with EXAMINE (FolderAccess.ReadOnly) and
/// content is fetched with BODY.PEEK, so nothing is marked as read and no flag can change.
///
/// Connections per account:
///   * one for folder discovery, listings and metadata (and, with <c>fetchConnections</c> = 1, for downloads);
///   * one that idles on the most important folder for change hints, when the server supports IDLE;
///   * with <c>fetchConnections</c> ≥ 2, up to that many more, opened on demand and used for downloads only.
/// </summary>
public sealed class ImapSourceConnector : ISourceConnector, IChangeTokenProvider, IEpochAwareSource
{
    /// <summary>Most download connections one account may use, whatever is configured.</summary>
    public const int MaxFetchConnections = 8;

    private readonly MailEndpoint _endpoint;
    private readonly IMailAuthenticator _auth;
    private readonly string _tempDir;
    private readonly int _fetchConnections;

    private readonly SemaphoreSlim _gate = new(1, 1);
    private ImapClient? _client;

    // Change hints (IDLE).
    private readonly Lock _state = new();
    private CancellationTokenSource? _idleCts;
    private Task? _idleTask;
    private string? _watch;
    private volatile bool _idleSupported = true;
    private bool _idleStoppedBySignIn;

    // A sign-in that the server rejected on a secondary connection (IDLE or download). While it is set those
    // connections are not attempted again; only a successful sign-in on the main connection clears it.
    private AuthenticationRequiredException? _signInRejected;

    // Download connections.
    private readonly SemaphoreSlim _fetchSlots;
    private readonly SemaphoreSlim _fetchOpenGate = new(1, 1);
    private readonly Stack<(ImapClient Client, long ReturnedAt)> _fetchIdle = new();
    private Timer? _fetchReaper;
    private int _fetchOpen;
    private volatile bool _disposed;

    /// <param name="fetchConnections">
    /// How many downloads may run at the same time (1–8). With 1, the default, downloads share the listing
    /// connection one after another, exactly as before. With more, that many read-only connections are opened on
    /// demand for downloads only, closed again after <see cref="FetchConnectionIdle"/> without use.
    /// </param>
    public ImapSourceConnector(MailEndpoint endpoint, IMailAuthenticator auth, string tempDir, int fetchConnections = 1)
    {
        _endpoint = endpoint;
        _auth = auth;
        _tempDir = tempDir;
        _fetchConnections = Math.Clamp(fetchConnections, 1, MaxFetchConnections);
        _fetchSlots = new SemaphoreSlim(_fetchConnections, _fetchConnections);
    }

    /// <summary>The number of simultaneous downloads this connector allows (after clamping).</summary>
    public int FetchConnections => _fetchConnections;

    /// <summary>How long an unused download connection is kept before it is closed.</summary>
    public TimeSpan FetchConnectionIdle { get; init; } = TimeSpan.FromMinutes(1);

    /// <summary>Download connections currently open (in use or waiting to be used again). For diagnostics.</summary>
    public int OpenFetchConnections => Volatile.Read(ref _fetchOpen);

    /// <summary>True while a connection is idling on the server for change hints. For diagnostics.</summary>
    public bool PushActive { get { lock (_state) return _idleTask is { IsCompleted: false }; } }

    public SourceKind Kind => SourceKind.Imap;
    public SourceCapabilities Capabilities { get; } = new()
    {
        StableFolderIds = false,
        PushHints = true,
        Warnings = ["IMAP folders are identified by name: renaming a folder on the server looks like a new folder plus a removed one."],
    };
    public event Action<string?>? ChangeHint;

    // ---- the main connection ---------------------------------------------------------------------

    private async Task<T> RunAsync<T>(string what, Func<ImapClient, Task<T>> work, CancellationToken ct)
    {
        await _gate.WaitAsync(ct);
        try
        {
            if (_client is not { IsConnected: true, IsAuthenticated: true })
            {
                await ImapSessions.CloseAsync(_client);
                _client = null;
                try { _client = await ImapSessions.OpenAsync(_endpoint, _auth, ct); }
                catch (AuthenticationRequiredException ex) { lock (_state) _signInRejected = ex; throw; }
                SignedInAgain();
            }
            try { return await work(_client); }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                var translated = MailErrors.Translate(ex, what);
                if (translated is ProviderUnavailableException or IOException) { await ImapSessions.CloseAsync(_client); _client = null; }
                throw translated;
            }
        }
        finally { _gate.Release(); }
    }

    /// <summary>A fresh sign-in on the main connection worked: secondary connections may be used again.</summary>
    private void SignedInAgain()
    {
        string? resume = null;
        lock (_state)
        {
            _signInRejected = null;
            if (_idleStoppedBySignIn) { _idleStoppedBySignIn = false; resume = _watch; }
        }
        if (resume != null) StartIdle(resume);
    }

    private static async Task<IMailFolder> ExamineAsync(ImapClient client, string folderId, CancellationToken ct)
    {
        IMailFolder folder;
        try { folder = await client.GetFolderAsync(folderId, ct); }
        catch (FolderNotFoundException ex) { throw new ProviderUnavailableException($"Folder '{folderId}' can no longer be opened on the server.", ex); }
        if (!folder.IsOpen || folder.Access != FolderAccess.ReadOnly)
        {
            if (folder.IsOpen) await folder.CloseAsync(false, ct);
            await folder.OpenAsync(FolderAccess.ReadOnly, ct);
        }
        return folder;
    }

    public Task<ConnectionTestResult> TestAsync(CancellationToken ct) => RunAsync("Testing the connection", async client =>
    {
        var warnings = new List<string>();
        if (!client.Capabilities.Contains(ImapCapability.Idle)) warnings.Add("The server does not support IDLE; new mail is found by polling only.");
        if (!client.Capabilities.Contains(ImapCapability.SpecialUse)) warnings.Add("The server does not label special folders; Sent, Drafts and Deleted are recognised by name.");
        await client.NoOpAsync(ct);
        return new ConnectionTestResult(true, $"Connected to {_endpoint.Host} over TLS.", warnings);
    }, ct);

    public Task<IReadOnlyList<SourceFolderInfo>> ListFoldersAsync(CancellationToken ct) => RunAsync<IReadOnlyList<SourceFolderInfo>>("Listing folders", async client =>
    {
        var result = new List<SourceFolderInfo>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        void Add(IMailFolder f)
        {
            if (!seen.Add(f.FullName)) return;
            var segments = f.DirectorySeparator == '\0' ? [f.FullName] : f.FullName.Split(f.DirectorySeparator);
            var selectable = !f.Attributes.HasFlag(FolderAttributes.NoSelect) && !f.Attributes.HasFlag(FolderAttributes.NonExistent);
            result.Add(new SourceFolderInfo
            {
                FolderId = f.FullName,
                Path = string.Join('/', segments.Select(PathUtil.SafeSegment)),
                Special = ImapSessions.Special(f, client),
                Selectable = selectable,
            });
        }
        Add(client.Inbox);
        foreach (var ns in client.PersonalNamespaces)
            foreach (var f in await client.GetFoldersAsync(ns, StatusItems.None, false, ct)) Add(f);
        return result;
    }, ct);

    public Task<string?> GetChangeTokenAsync(string folderId, CancellationToken ct) => RunAsync<string?>("Checking for changes", async client =>
    {
        var folder = await client.GetFolderAsync(folderId, ct);
        // STATUS on a selected mailbox is not reliable on every server; make sure it is closed first.
        if (folder.IsOpen) await folder.CloseAsync(false, ct);
        var items = StatusItems.UidNext | StatusItems.Count | StatusItems.UidValidity;
        var modSeq = client.Capabilities.Contains(ImapCapability.CondStore);
        if (modSeq) items |= StatusItems.HighestModSeq;
        await folder.StatusAsync(items, ct);
        // Without CONDSTORE a pure flag change is invisible to STATUS; that is acceptable because the
        // periodic reconciliation lists flags again. Adds and removals always change UIDNEXT or the count.
        return $"{folder.UidValidity}:{folder.UidNext?.Id}:{folder.Count}:{(modSeq ? folder.HighestModSeq : 0)}";
    }, ct);

    public Task<FolderListing> ListItemsAsync(string folderId, CancellationToken ct) => RunAsync("Listing messages", async client =>
    {
        var folder = await ExamineAsync(client, folderId, ct);
        var items = new Dictionary<string, MailFlags>(folder.Count);
        if (folder.Count > 0)
            foreach (var s in await folder.FetchAsync(0, -1, MessageSummaryItems.UniqueId | MessageSummaryItems.Flags, ct))
                items[s.UniqueId.Id.ToString()] = ImapSessions.ToFlags(s.Flags);
        return new FolderListing { Epoch = folder.UidValidity.ToString(), Items = items, Complete = true };
    }, ct);

    /// <summary>
    /// What is asked of the server for each message's metadata. EMAILID (RFC 8474) is an identifier that stays the
    /// same when a message is moved between folders; it may only be requested from a server that announces OBJECTID.
    /// </summary>
    public static MessageSummaryItems MetadataItems(bool serverOffersObjectId)
    {
        var items = MessageSummaryItems.UniqueId | MessageSummaryItems.Flags | MessageSummaryItems.InternalDate | MessageSummaryItems.Size;
        return serverOffersObjectId ? items | MessageSummaryItems.EmailId : items;
    }

    public Task<IReadOnlyList<SourceItemMeta>> FetchMetadataAsync(string folderId, IReadOnlyCollection<string> itemIds, CancellationToken ct) => RunAsync<IReadOnlyList<SourceItemMeta>>("Reading message headers", async client =>
    {
        var folder = await ExamineAsync(client, folderId, ct);
        var uids = itemIds.Select(i => new UniqueId(folder.UidValidity, uint.Parse(i))).OrderBy(u => u.Id).ToList();
        var request = new FetchRequest(MetadataItems(client.Capabilities.Contains(ImapCapability.ObjectID)))
        {
            Headers = new HeaderSet(Fingerprints.IndexHeaderFields),
        };
        var list = new List<SourceItemMeta>(uids.Count);
        if (uids.Count == 0) return list;
        foreach (var s in await folder.FetchAsync(uids, request, ct))
        {
            var (fp, mid, date, subject) = Fingerprints.HeaderFromList(s.Headers ?? new HeaderList());
            var size = (long)(s.Size ?? 0);
            // The server's own message identity, where it has one, makes the key strong even without a Message-ID.
            var (key, strong) = Fingerprints.Correlation(string.IsNullOrEmpty(s.EmailId) ? null : s.EmailId, mid, fp, size);
            list.Add(new SourceItemMeta
            {
                ItemId = s.UniqueId.Id.ToString(), CorrelationKey = key, CorrelationStrong = strong, HeaderFingerprint = fp, MessageId = mid,
                Size = size, ReceivedDate = s.InternalDate, HeaderDate = date, Flags = ImapSessions.ToFlags(s.Flags), Subject = subject,
            });
        }
        return list;
    }, ct);

    // ---- downloads -------------------------------------------------------------------------------

    public Task<FetchedMessage?> FetchMimeAsync(string folderId, string itemId, CancellationToken ct) => FetchMimeAsync(folderId, itemId, null, ct);

    public Task<FetchedMessage?> FetchMimeAsync(string folderId, string itemId, string? expectedEpoch, CancellationToken ct)
    {
        Task<FetchedMessage?> Download(ImapClient client) => DownloadAsync(client, folderId, itemId, expectedEpoch, ct);
        return _fetchConnections == 1 ? RunAsync("Downloading a message", Download, ct) : OnFetchConnectionAsync(Download, ct);
    }

    private async Task<FetchedMessage?> DownloadAsync(ImapClient client, string folderId, string itemId, string? expectedEpoch, CancellationToken ct)
    {
        var folder = await ExamineAsync(client, folderId, ct);
        // A UID only names a message within one UIDVALIDITY. If the folder was rebuilt since it was listed,
        // the same number may now be a different message: report "not there" and let the next scan re-identify.
        if (expectedEpoch != null && folder.UidValidity.ToString() != expectedEpoch) return null;
        var file = await ImapSessions.DownloadToTempFileAsync(folder, new UniqueId(folder.UidValidity, uint.Parse(itemId)), _tempDir, ct);
        return file == null ? null : new FetchedMessage { Mime = file, OriginalBytes = true };
    }

    /// <summary>
    /// Runs one download on a connection of its own. A connection that fails in any way is closed and never used
    /// again. A rejected sign-in is reported to the caller once and is not repeated: later downloads fail at once
    /// with the same error until the main connection has signed in successfully again.
    /// </summary>
    private async Task<T> OnFetchConnectionAsync<T>(Func<ImapClient, Task<T>> work, CancellationToken ct)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        await _fetchSlots.WaitAsync(ct);
        ImapClient? client = null;
        var healthy = false;
        try
        {
            client = await RentAsync(ct);
            var result = await work(client);
            healthy = true;
            return result;
        }
        catch (Exception ex) when (ex is not OperationCanceledException) { throw MailErrors.Translate(ex, "Downloading a message"); }
        finally
        {
            if (client != null)
            {
                if (healthy && !_disposed && client is { IsConnected: true, IsAuthenticated: true }) Return(client);
                else await DiscardAsync(client);
            }
            _fetchSlots.Release();
        }
    }

    private async Task<ImapClient> RentAsync(CancellationToken ct)
    {
        while (true)
        {
            ImapClient? pooled = null;
            lock (_fetchIdle) { if (_fetchIdle.Count > 0) pooled = _fetchIdle.Pop().Client; }
            if (pooled == null) break;
            if (pooled is { IsConnected: true, IsAuthenticated: true }) return pooled;
            await DiscardAsync(pooled); // the server closed it while it was waiting
        }

        // One sign-in at a time, so that several downloads starting together cannot each present credentials
        // the server is about to reject.
        await _fetchOpenGate.WaitAsync(ct);
        try
        {
            AuthenticationRequiredException? rejected;
            lock (_state) rejected = _signInRejected;
            if (rejected != null) throw rejected;
            try
            {
                var client = await ImapSessions.OpenAsync(_endpoint, _auth, ct);
                Interlocked.Increment(ref _fetchOpen);
                return client;
            }
            catch (AuthenticationRequiredException ex)
            {
                lock (_state) _signInRejected = ex;
                throw;
            }
        }
        finally { _fetchOpenGate.Release(); }
    }

    private void Return(ImapClient client)
    {
        lock (_fetchIdle)
        {
            _fetchIdle.Push((client, Environment.TickCount64));
            if (_fetchReaper == null)
            {
                var period = TimeSpan.FromMilliseconds(Math.Clamp(FetchConnectionIdle.TotalMilliseconds / 4, 250, 15_000));
                _fetchReaper = new Timer(_ => _ = ReapAsync(), null, period, period);
            }
        }
        if (_disposed) _ = ReapAsync(); // disposed while this download was finishing: do not leave it open
    }

    private async Task DiscardAsync(ImapClient client)
    {
        Interlocked.Decrement(ref _fetchOpen);
        await ImapSessions.CloseAsync(client);
    }

    /// <summary>Closes download connections that have not been used for <see cref="FetchConnectionIdle"/> (all of them once disposed).</summary>
    private async Task ReapAsync()
    {
        var stale = new List<ImapClient>();
        lock (_fetchIdle)
        {
            var now = Environment.TickCount64;
            var keep = new List<(ImapClient Client, long ReturnedAt)>();
            foreach (var entry in _fetchIdle)
            {
                if (_disposed || now - entry.ReturnedAt >= FetchConnectionIdle.TotalMilliseconds) stale.Add(entry.Client);
                else keep.Add(entry);
            }
            if (stale.Count == 0) return;
            _fetchIdle.Clear();
            for (var i = keep.Count - 1; i >= 0; i--) _fetchIdle.Push(keep[i]); // most recently used stays on top
        }
        foreach (var client in stale) await DiscardAsync(client);
    }

    // ---- change hints ----------------------------------------------------------------------------

    public Task SubscribeAsync(IReadOnlyCollection<string> folderIds, CancellationToken ct)
    {
        // One extra connection idles on the most important folder (the Inbox when mapped). IMAP IDLE can
        // watch a single mailbox per connection; the other folders are covered by polling.
        var watch = folderIds.FirstOrDefault(f => f.Equals("INBOX", StringComparison.OrdinalIgnoreCase)) ?? folderIds.FirstOrDefault();
        if (watch == null) return Task.CompletedTask;
        lock (_state)
        {
            _watch = watch;
            // After a rejected sign-in the loop stays down. It starts again by itself once the main connection
            // has signed in successfully (see SignedInAgain), i.e. after the account was re-authenticated.
            if (_signInRejected != null) { _idleStoppedBySignIn = true; return Task.CompletedTask; }
        }
        StartIdle(watch);
        return Task.CompletedTask;
    }

    private void StartIdle(string watch)
    {
        lock (_state)
        {
            if (_disposed || !_idleSupported || _idleTask is { IsCompleted: false }) return;
            _idleCts?.Dispose();
            _idleCts = new CancellationTokenSource();
            var token = _idleCts.Token;
            _idleTask = Task.Run(() => IdleLoopAsync(watch, token), CancellationToken.None);
        }
    }

    private async Task IdleLoopAsync(string folderId, CancellationToken ct)
    {
        var delay = TimeSpan.FromSeconds(5);
        while (!ct.IsCancellationRequested)
        {
            ImapClient? client = null;
            try
            {
                client = await ImapSessions.OpenAsync(_endpoint, _auth, ct);
                if (!client.Capabilities.Contains(ImapCapability.Idle)) { _idleSupported = false; return; }
                var folder = await client.GetFolderAsync(folderId, ct);
                await folder.OpenAsync(FolderAccess.ReadOnly, ct);
                delay = TimeSpan.FromSeconds(5);
                while (!ct.IsCancellationRequested)
                {
                    using var done = new CancellationTokenSource(TimeSpan.FromMinutes(9));
                    void Changed(object? s, EventArgs e) { try { done.Cancel(); } catch (ObjectDisposedException) { } ChangeHint?.Invoke(folderId); }
                    folder.CountChanged += Changed;
                    folder.MessageExpunged += Changed;
                    folder.MessageFlagsChanged += Changed;
                    try { await client.IdleAsync(done.Token, ct); }
                    finally { folder.CountChanged -= Changed; folder.MessageExpunged -= Changed; folder.MessageFlagsChanged -= Changed; }
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
            catch (Exception ex)
            {
                if (MailErrors.Translate(ex, "Waiting for new mail") is AuthenticationRequiredException rejected)
                {
                    // The server refuses these credentials. Presenting them again every few minutes helps nobody
                    // and can lock the account out: stop, and let the main connection report it. Polling goes on.
                    lock (_state) { _signInRejected = rejected; _idleStoppedBySignIn = true; }
                    return;
                }
                // Hints are best effort; polling still finds everything. Back off and reconnect.
                try { await Task.Delay(delay, ct); } catch (OperationCanceledException) { }
                delay = TimeSpan.FromSeconds(Math.Min(delay.TotalSeconds * 2, 300));
            }
            finally { await ImapSessions.CloseAsync(client); }
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed) return;
        _disposed = true;
        Task? idle;
        lock (_state) { _idleCts?.Cancel(); idle = _idleTask; }
        if (idle != null) { try { await idle.WaitAsync(TimeSpan.FromSeconds(5)); } catch { /* shutting down */ } }
        Timer? reaper;
        lock (_fetchIdle) { reaper = _fetchReaper; _fetchReaper = null; }
        if (reaper != null) await reaper.DisposeAsync();
        await ReapAsync();
        await ImapSessions.CloseAsync(_client);
        _client = null;
    }
}
