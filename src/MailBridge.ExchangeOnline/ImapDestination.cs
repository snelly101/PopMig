using MailBridge.Connectors.Imap;
using MailBridge.Core;
using MailKit;
using MailKit.Net.Imap;
using MailKit.Search;
using MimeKit;

namespace MailBridge.ExchangeOnline;

/// <summary>
/// Destination transport: one IMAP connection bound to exactly one mailbox. Messages are imported with APPEND
/// (flags and INTERNALDATE set explicitly), which keeps them as ordinary received/sent mail rather than drafts.
/// Moves use server-side UID MOVE only; there is no copy-and-delete fallback and EXPUNGE is never issued.
/// </summary>
public sealed class ImapDestination(MailEndpoint endpoint, IMailAuthenticator auth, string mailboxAddress) : IDestinationMailbox
{
    private readonly SemaphoreSlim _gate = new(1, 1);
    private ImapClient? _client;
    private DestinationCapabilities? _caps;

    private async Task<T> RunAsync<T>(string what, Func<ImapClient, Task<T>> work, CancellationToken ct)
    {
        await _gate.WaitAsync(ct);
        try
        {
            if (_client is not { IsConnected: true, IsAuthenticated: true })
                throw new ProviderUnavailableException($"The connection to {mailboxAddress} is not open.");
            try { return await work(_client); }
            catch (Exception ex) when (ex is not OperationCanceledException) { throw MailErrors.Translate(ex, what); }
        }
        finally { _gate.Release(); }
    }

    public async Task<DestinationCapabilities> ConnectAsync(CancellationToken ct)
    {
        await _gate.WaitAsync(ct);
        try
        {
            await ImapSessions.CloseAsync(_client);
            _client = await ImapSessions.OpenAsync(endpoint, auth, ct);
            var c = _client.Capabilities;
            long? limit = null, used = null;
            if (_client.SupportsQuotas)
            {
                try
                {
                    var quota = await _client.Inbox.GetQuotaAsync(ct);
                    if (quota is { StorageLimit: not null }) { limit = quota.StorageLimit.Value * 1024L; used = (quota.CurrentStorageSize ?? 0) * 1024L; }
                }
                catch (Exception ex) when (ex is ImapCommandException or NotSupportedException) { /* quota is informational */ }
            }
            return _caps = new DestinationCapabilities
            {
                UidPlus = c.Contains(ImapCapability.UidPlus),
                Move = c.Contains(ImapCapability.Move),
                SpecialUse = c.Contains(ImapCapability.SpecialUse),
                Idle = c.Contains(ImapCapability.Idle),
                AppendLimitBytes = _client.AppendLimit is { } l ? (long)l : null,
                QuotaLimitBytes = limit, QuotaUsedBytes = used,
                ServerDescription = $"{endpoint.Host}:{endpoint.Port}",
                // IMAP has no "who am I". The mailbox is selected by the user name in the SASL exchange, which is
                // always the configured mailbox address and never defaults to the signed-in identity.
                AuthenticatedMailbox = mailboxAddress,
            };
        }
        catch (Exception ex) when (ex is not OperationCanceledException) { throw MailErrors.Translate(ex, $"Connecting to {mailboxAddress}"); }
        finally { _gate.Release(); }
    }

    // ---- paths ---------------------------------------------------------------------------------

    private static string[] Segments(string path) => path.Split('/', StringSplitOptions.RemoveEmptyEntries);

    private static async Task<IMailFolder?> FindAsync(ImapClient client, string path, CancellationToken ct)
    {
        var segments = Segments(path);
        if (segments.Length == 0) return null;
        IMailFolder current;
        var start = 0;
        if (segments[0].Equals("INBOX", StringComparison.OrdinalIgnoreCase)) { current = client.Inbox; start = 1; }
        else current = client.GetFolder(client.PersonalNamespaces[0]);
        for (var i = start; i < segments.Length; i++)
        {
            IMailFolder? next = null;
            foreach (var sub in await current.GetSubfoldersAsync(false, ct))
                if (sub.Name.Equals(segments[i], StringComparison.OrdinalIgnoreCase)) { next = sub; break; }
            if (next == null) return null;
            current = next;
        }
        return current;
    }

    private static async Task<IMailFolder> RequireAsync(ImapClient client, string path, FolderAccess access, CancellationToken ct)
    {
        var folder = await FindAsync(client, path, ct) ?? throw new IOException($"Destination folder '{path}' does not exist.");
        if (!folder.IsOpen || folder.Access != access)
        {
            if (folder.IsOpen) await folder.CloseAsync(false, ct);
            await folder.OpenAsync(access, ct);
        }
        return folder;
    }

    private static async Task<DestFolderState> StateAsync(IMailFolder folder, string path, bool created, CancellationToken ct)
    {
        if (folder.IsOpen) await folder.CloseAsync(false, ct);
        await folder.StatusAsync(StatusItems.UidValidity | StatusItems.UidNext | StatusItems.Count, ct);
        return new DestFolderState(path, folder.UidValidity, folder.UidNext?.Id ?? 0, folder.Count, created);
    }

    public Task<IReadOnlyList<DestFolderInfo>> ListFoldersAsync(CancellationToken ct) => RunAsync<IReadOnlyList<DestFolderInfo>>("Listing destination folders", async client =>
    {
        var list = new List<DestFolderInfo> { new("INBOX", Core.SpecialFolder.Inbox, true) };
        foreach (var f in await client.GetFoldersAsync(client.PersonalNamespaces[0], StatusItems.None, false, ct))
        {
            if (ReferenceEquals(f, client.Inbox) || f.FullName.Equals("INBOX", StringComparison.OrdinalIgnoreCase)) continue;
            var path = f.DirectorySeparator == '\0' ? f.FullName : string.Join('/', f.FullName.Split(f.DirectorySeparator));
            list.Add(new DestFolderInfo(path, ImapSessions.Special(f, client), !f.Attributes.HasFlag(FolderAttributes.NoSelect)));
        }
        return list;
    }, ct);

    public Task<DestFolderState?> GetFolderAsync(string path, CancellationToken ct) => RunAsync<DestFolderState?>($"Opening '{path}'", async client =>
    {
        var folder = await FindAsync(client, path, ct);
        return folder == null ? null : await StateAsync(folder, path, false, ct);
    }, ct);

    public Task<DestFolderState> EnsureFolderAsync(string path, CancellationToken ct) => RunAsync($"Creating '{path}'", async client =>
    {
        var segments = Segments(path);
        IMailFolder current;
        var start = 0;
        var created = false;
        if (segments[0].Equals("INBOX", StringComparison.OrdinalIgnoreCase)) { current = client.Inbox; start = 1; }
        else current = client.GetFolder(client.PersonalNamespaces[0]);
        for (var i = start; i < segments.Length; i++)
        {
            IMailFolder? next = null;
            foreach (var sub in await current.GetSubfoldersAsync(false, ct))
                if (sub.Name.Equals(segments[i], StringComparison.OrdinalIgnoreCase)) { next = sub; break; }
            if (next == null)
            {
                // Only missing path segments are created. Existing folders, shared or not, are never renamed or altered.
                next = await current.CreateAsync(segments[i], true, ct);
                created = i == segments.Length - 1 || created;
            }
            current = next;
        }
        return await StateAsync(current, path, created, ct);
    }, ct);

    // ---- writes --------------------------------------------------------------------------------

    public Task<AppendResult> AppendAsync(string path, Stream mime, MailFlags flags, DateTimeOffset internalDate, CancellationToken ct) => RunAsync($"Uploading to '{path}'", async client =>
    {
        var folder = await FindAsync(client, path, ct) ?? throw new IOException($"Destination folder '{path}' does not exist.");
        // MimeKit re-emits unmodified headers and content exactly as parsed, so signed and unusual messages
        // survive; only bare line feeds are normalised to CRLF, as IMAP requires. Content stays in the source
        // stream (no in-memory copy), which also lets the bandwidth limiter pace the upload.
        var message = await MimeMessage.LoadAsync(mime, mime.CanSeek ? MimeContentStorage.Source : MimeContentStorage.Memory, ct);
        var request = new AppendRequest(message, ImapSessions.FromFlags(flags), internalDate);
        var uid = await folder.AppendAsync(FormatOptions.Default, request, ct);
        return new AppendResult(folder.UidValidity, uid?.Id);
    }, ct);

    public Task<MoveResult> MoveAsync(string fromPath, uint uid, string toPath, CancellationToken ct) => RunAsync($"Moving from '{fromPath}' to '{toPath}'", async client =>
    {
        // MailKit emulates MOVE with COPY + STORE \Deleted + EXPUNGE when the server lacks it. That emulation
        // could expunge unrelated mail, so it must never be reached.
        if (!client.Capabilities.Contains(ImapCapability.Move)) throw new MoveNotSupportedException();
        var destination = await FindAsync(client, toPath, ct) ?? throw new IOException($"Destination folder '{toPath}' does not exist.");
        var source = await RequireAsync(client, fromPath, FolderAccess.ReadWrite, ct);
        var moved = await source.MoveToAsync(new UniqueId(source.UidValidity, uid), destination, ct);
        return new MoveResult(destination.UidValidity, moved?.Id);
    }, ct);

    public Task SetFlagsAsync(string path, uint uid, MailFlags flags, MailFlags mask, CancellationToken ct) => RunAsync($"Updating flags in '{path}'", async client =>
    {
        var folder = await RequireAsync(client, path, FolderAccess.ReadWrite, ct);
        var id = new[] { new UniqueId(folder.UidValidity, uid) };
        var add = ImapSessions.FromFlags(flags & mask);
        var remove = ImapSessions.FromFlags(~flags & mask);
        if (add != MessageFlags.None) await folder.StoreAsync(id, new StoreFlagsRequest(StoreAction.Add, add) { Silent = true }, ct);
        if (remove != MessageFlags.None) await folder.StoreAsync(id, new StoreFlagsRequest(StoreAction.Remove, remove) { Silent = true }, ct);
        return 0;
    }, ct);

    // ---- reads ---------------------------------------------------------------------------------

    private static readonly FetchRequest IndexRequest = new(MessageSummaryItems.UniqueId | MessageSummaryItems.Flags | MessageSummaryItems.InternalDate | MessageSummaryItems.Size)
    {
        Headers = new HeaderSet(Fingerprints.IndexHeaderFields),
    };

    private static DestItemMeta Meta(IMessageSummary s)
    {
        var (fp, mid, _, _) = Fingerprints.HeaderFromList(s.Headers ?? new HeaderList());
        return new DestItemMeta { Uid = s.UniqueId.Id, HeaderFingerprint = fp, MessageId = mid, Size = (long)(s.Size ?? 0), InternalDate = s.InternalDate, Flags = ImapSessions.ToFlags(s.Flags) };
    }

    public Task<IReadOnlyList<DestItemMeta>> FetchIndexAsync(string path, uint minUid, CancellationToken ct) => RunAsync<IReadOnlyList<DestItemMeta>>($"Indexing '{path}'", async client =>
    {
        var folder = await RequireAsync(client, path, FolderAccess.ReadOnly, ct);
        var list = new List<DestItemMeta>();
        if (folder.Count == 0) return list;
        var range = new UniqueIdRange(new UniqueId(folder.UidValidity, Math.Max(1, minUid)), UniqueId.MaxValue);
        // "n:*" always includes the highest message even when its UID is below n; filter it out.
        foreach (var s in await folder.FetchAsync(range, IndexRequest, ct))
            if (s.UniqueId.Id >= minUid) list.Add(Meta(s));
        return list;
    }, ct);

    public Task<IReadOnlyList<uint>> ListUidsAsync(string path, CancellationToken ct) => RunAsync<IReadOnlyList<uint>>($"Listing '{path}'", async client =>
    {
        var folder = await FindAsync(client, path, ct);
        if (folder == null) return [];
        if (!folder.IsOpen) await folder.OpenAsync(FolderAccess.ReadOnly, ct);
        return (await folder.SearchAsync(SearchQuery.All, ct)).Select(u => u.Id).ToList();
    }, ct);

    public Task<DestItemMeta?> FetchOneAsync(string path, uint uid, CancellationToken ct) => RunAsync<DestItemMeta?>($"Checking '{path}'", async client =>
    {
        var folder = await FindAsync(client, path, ct);
        if (folder == null) return null;
        if (!folder.IsOpen) await folder.OpenAsync(FolderAccess.ReadOnly, ct);
        var found = await folder.FetchAsync([new UniqueId(folder.UidValidity, uid)], IndexRequest, ct);
        return found.Count == 0 ? null : Meta(found[0]);
    }, ct);

    public Task<Stream?> FetchMimeAsync(string path, uint uid, CancellationToken ct) => RunAsync<Stream?>($"Reading from '{path}'", async client =>
    {
        var folder = await FindAsync(client, path, ct);
        if (folder == null) return null;
        if (!folder.IsOpen) await folder.OpenAsync(FolderAccess.ReadOnly, ct);
        try { return await folder.GetStreamAsync(new UniqueId(folder.UidValidity, uid), string.Empty, ct); }
        catch (MessageNotFoundException) { return null; }
    }, ct);

    public Task<string?> GetDeletedItemsPathAsync(CancellationToken ct) => RunAsync<string?>("Locating Deleted Items", async client =>
    {
        IMailFolder? trash = null;
        if (client.Capabilities.Contains(ImapCapability.SpecialUse))
        {
            try { trash = client.GetFolder(MailKit.SpecialFolder.Trash); } catch (Exception ex) when (ex is NotSupportedException or FolderNotFoundException) { }
        }
        trash ??= await FindAsync(client, "Deleted Items", ct) ?? await FindAsync(client, "Trash", ct);
        if (trash == null) return null;
        return trash.DirectorySeparator == '\0' ? trash.FullName : string.Join('/', trash.FullName.Split(trash.DirectorySeparator));
    }, ct);

    public async ValueTask DisposeAsync()
    {
        await ImapSessions.CloseAsync(_client);
        _client = null;
    }
}
