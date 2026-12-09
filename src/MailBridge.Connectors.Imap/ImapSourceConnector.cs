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
/// </summary>
public sealed class ImapSourceConnector(MailEndpoint endpoint, IMailAuthenticator auth, string tempDir) : ISourceConnector, IChangeTokenProvider, IEpochAwareSource
{
    private const int ChunkBytes = 4 * 1024 * 1024;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private ImapClient? _client;
    private CancellationTokenSource? _idleCts;
    private Task? _idleTask;
    private volatile bool _idleSupported = true;

    public SourceKind Kind => SourceKind.Imap;
    public SourceCapabilities Capabilities { get; } = new()
    {
        StableFolderIds = false,
        PushHints = true,
        Warnings = ["IMAP folders are identified by name: renaming a folder on the server looks like a new folder plus a removed one."],
    };
    public event Action<string?>? ChangeHint;

    private async Task<T> RunAsync<T>(string what, Func<ImapClient, Task<T>> work, CancellationToken ct)
    {
        await _gate.WaitAsync(ct);
        try
        {
            if (_client is not { IsConnected: true, IsAuthenticated: true })
            {
                await ImapSessions.CloseAsync(_client);
                _client = null;
                _client = await ImapSessions.OpenAsync(endpoint, auth, ct);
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
        return new ConnectionTestResult(true, $"Connected to {endpoint.Host} over TLS.", warnings);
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

    public Task<IReadOnlyList<SourceItemMeta>> FetchMetadataAsync(string folderId, IReadOnlyCollection<string> itemIds, CancellationToken ct) => RunAsync<IReadOnlyList<SourceItemMeta>>("Reading message headers", async client =>
    {
        var folder = await ExamineAsync(client, folderId, ct);
        var uids = itemIds.Select(i => new UniqueId(folder.UidValidity, uint.Parse(i))).OrderBy(u => u.Id).ToList();
        var request = new FetchRequest(MessageSummaryItems.UniqueId | MessageSummaryItems.Flags | MessageSummaryItems.InternalDate | MessageSummaryItems.Size)
        {
            Headers = new HeaderSet(Fingerprints.IndexHeaderFields),
        };
        var list = new List<SourceItemMeta>(uids.Count);
        if (uids.Count == 0) return list;
        foreach (var s in await folder.FetchAsync(uids, request, ct))
        {
            var (fp, mid, date, subject) = Fingerprints.HeaderFromList(s.Headers ?? new HeaderList());
            var size = (long)(s.Size ?? 0);
            // EMAILID (RFC 8474) survives moves on servers that support it and makes correlation strong on its own.
            var (key, strong) = Fingerprints.Correlation(s.EmailId, mid, fp, size);
            list.Add(new SourceItemMeta
            {
                ItemId = s.UniqueId.Id.ToString(), CorrelationKey = key, CorrelationStrong = strong, HeaderFingerprint = fp, MessageId = mid,
                Size = size, ReceivedDate = s.InternalDate, HeaderDate = date, Flags = ImapSessions.ToFlags(s.Flags), Subject = subject,
            });
        }
        return list;
    }, ct);

    public Task<FetchedMessage?> FetchMimeAsync(string folderId, string itemId, CancellationToken ct) => FetchMimeAsync(folderId, itemId, null, ct);

    public Task<FetchedMessage?> FetchMimeAsync(string folderId, string itemId, string? expectedEpoch, CancellationToken ct) => RunAsync<FetchedMessage?>("Downloading a message", async client =>
    {
        var folder = await ExamineAsync(client, folderId, ct);
        // A UID only names a message within one UIDVALIDITY. If the folder was rebuilt since it was listed,
        // the same number may now be a different message: report "not there" and let the next scan re-identify.
        if (expectedEpoch != null && folder.UidValidity.ToString() != expectedEpoch) return null;
        var uid = new UniqueId(folder.UidValidity, uint.Parse(itemId));
        Directory.CreateDirectory(tempDir);
        var file = new FileStream(Path.Combine(tempDir, Guid.NewGuid().ToString("N") + ".tmp"), FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, 81920, FileOptions.DeleteOnClose);
        try
        {
            // Streamed in ranges (BODY.PEEK[]<offset.count>) so a large message is never held in memory.
            long offset = 0;
            while (true)
            {
                using var chunk = await folder.GetStreamAsync(uid, (int)offset, ChunkBytes, ct);
                var n = chunk.Length;
                if (n == 0) break;
                await chunk.CopyToAsync(file, ct);
                offset += n;
                if (n < ChunkBytes) break;
            }
            if (file.Length == 0) { file.Dispose(); return null; }
            file.Position = 0;
            return new FetchedMessage { Mime = file, OriginalBytes = true };
        }
        catch (MessageNotFoundException) { file.Dispose(); return null; }
        catch { file.Dispose(); throw; }
    }, ct);

    public Task SubscribeAsync(IReadOnlyCollection<string> folderIds, CancellationToken ct)
    {
        // One extra connection idles on the most important folder (the Inbox when mapped). IMAP IDLE can
        // watch a single mailbox per connection; the other folders are covered by polling.
        var watch = folderIds.FirstOrDefault(f => f.Equals("INBOX", StringComparison.OrdinalIgnoreCase)) ?? folderIds.FirstOrDefault();
        if (watch == null || !_idleSupported || _idleTask is { IsCompleted: false }) return Task.CompletedTask;
        _idleCts = new CancellationTokenSource();
        _idleTask = Task.Run(() => IdleLoopAsync(watch, _idleCts.Token), CancellationToken.None);
        return Task.CompletedTask;
    }

    private async Task IdleLoopAsync(string folderId, CancellationToken ct)
    {
        var delay = TimeSpan.FromSeconds(5);
        while (!ct.IsCancellationRequested)
        {
            ImapClient? client = null;
            try
            {
                client = await ImapSessions.OpenAsync(endpoint, auth, ct);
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
            catch
            {
                // Hints are best effort; polling still finds everything. Back off and reconnect.
                try { await Task.Delay(delay, ct); } catch (OperationCanceledException) { }
                delay = TimeSpan.FromSeconds(Math.Min(delay.TotalSeconds * 2, 300));
            }
            finally { await ImapSessions.CloseAsync(client); }
        }
    }

    public async ValueTask DisposeAsync()
    {
        _idleCts?.Cancel();
        if (_idleTask != null) { try { await _idleTask.WaitAsync(TimeSpan.FromSeconds(5)); } catch { /* shutting down */ } }
        await ImapSessions.CloseAsync(_client);
        _client = null;
    }
}
