using MailBridge.Core;
using MailKit.Net.Pop3;
using MimeKit;

namespace MailBridge.Connectors.Imap;

/// <summary>
/// Direct, read-only POP3 source. It only ever issues UIDL, LIST, TOP and RETR; DELE is never sent, so a
/// session's QUIT changes nothing on the server. POP3 has one mailbox, no Sent folder and no move semantics:
/// a message that is no longer listed says nothing about deletion, and is never treated as one.
/// </summary>
public sealed class Pop3SourceConnector(MailEndpoint endpoint, IMailAuthenticator auth, string tempDir) : ISourceConnector
{
    public const string InboxId = "INBOX";
    private readonly SemaphoreSlim _gate = new(1, 1);
    private bool? _uidl;

    public SourceKind Kind => SourceKind.Pop3;

    public SourceCapabilities Capabilities => new()
    {
        StableFolderIds = true,
        PushHints = false,
        DisappearanceIsMeaningful = false,
        HasFolders = false,
        HasSentFolder = false,
        Warnings =
        [
            "POP3 only offers what the server still holds. Mail already downloaded and removed by another client is not here: use the Outlook connector for downloaded-only mail.",
            "POP3 has no Sent folder and no folders at all; filing actions cannot be followed.",
            "Some servers allow one POP3 session at a time. MailBridge keeps its sessions short, but the user's mail client may occasionally report that the mailbox is busy.",
            "A few providers mark messages as read or apply their own retention when a message is retrieved over POP3. That is server behaviour MailBridge cannot switch off.",
            .. _uidl == false ? new[] { "The server does not support UIDL. Messages are identified by a fingerprint of their headers and size, which is less certain; identical messages cannot be told apart." } : [],
        ],
    };

#pragma warning disable CS0067 // POP3 has no push notifications
    public event Action<string?>? ChangeHint;
#pragma warning restore CS0067

    private async Task<T> SessionAsync<T>(string what, Func<Pop3Client, Task<T>> work, CancellationToken ct)
    {
        await _gate.WaitAsync(ct);
        var client = new Pop3Client { Timeout = endpoint.TimeoutSeconds * 1000, CheckCertificateRevocation = endpoint.CheckRevocation };
        try
        {
            if (string.IsNullOrWhiteSpace(endpoint.Host)) throw new ProviderUnavailableException("No server name is configured for this account.");
            await client.ConnectAsync(endpoint.Host, endpoint.Port, endpoint.Options, ct);
            await auth.AuthenticateAsync(client, ct);
            _uidl ??= client.Capabilities.Contains(Pop3Capability.UIDL);
            var result = await work(client);
            // No DELE was issued in this session, so QUIT enters the UPDATE state with nothing to remove.
            await client.DisconnectAsync(true, ct);
            return result;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            throw ex is Pop3CommandException cmd && (cmd.Message.Contains("lock", StringComparison.OrdinalIgnoreCase) || cmd.Message.Contains("in use", StringComparison.OrdinalIgnoreCase))
                ? new ProviderUnavailableException("The POP3 mailbox is in use by another mail client; it will be tried again shortly.", ex)
                : ex is Pop3CommandException or Pop3ProtocolException
                    ? new ProviderUnavailableException($"{what}: {ex.Message}", ex)
                    : MailErrors.Translate(ex, what);
        }
        finally
        {
            client.Dispose();
            _gate.Release();
        }
    }

    /// <summary>Identifier → message index for this session. Indexes are only valid inside one session.</summary>
    private async Task<Dictionary<string, int>> IdsAsync(Pop3Client client, CancellationToken ct)
    {
        var map = new Dictionary<string, int>(client.Count);
        if (_uidl == true)
        {
            var uids = await client.GetMessageUidsAsync(ct);
            for (var i = 0; i < uids.Count; i++) map["u:" + uids[i]] = i;
            return map;
        }
        // No UIDL: identify conservatively by headers + size. Identical messages collapse to "…#n" in listing order.
        var sizes = await client.GetMessageSizesAsync(ct);
        var counts = new Dictionary<string, int>();
        for (var i = 0; i < client.Count; i++)
        {
            var headers = await client.GetMessageHeadersAsync(i, ct);
            var basis = Fingerprints.Hash(Fingerprints.HeaderFromList(headers).Fingerprint + ":" + sizes[i]);
            var n = counts[basis] = counts.GetValueOrDefault(basis) + 1;
            map[$"h:{basis}#{n}"] = i;
        }
        return map;
    }

    public Task<ConnectionTestResult> TestAsync(CancellationToken ct) => SessionAsync("Testing the connection", client =>
        Task.FromResult(new ConnectionTestResult(true, $"Connected to {endpoint.Host} over TLS; the server currently offers {client.Count} message(s).", Capabilities.Warnings)), ct);

    public Task<IReadOnlyList<SourceFolderInfo>> ListFoldersAsync(CancellationToken ct) => SessionAsync<IReadOnlyList<SourceFolderInfo>>("Listing the mailbox", client =>
        Task.FromResult<IReadOnlyList<SourceFolderInfo>>([new SourceFolderInfo
        {
            FolderId = InboxId, Path = "Inbox", Special = SpecialFolder.Inbox, ItemCountHint = client.Count,
            Note = "POP3 mailbox: only messages the server still holds.",
        }]), ct);

    public Task<FolderListing> ListItemsAsync(string folderId, CancellationToken ct) => SessionAsync("Listing messages", async client =>
    {
        var ids = await IdsAsync(client, ct);
        return new FolderListing { Epoch = "pop3", Items = ids.Keys.ToDictionary(k => k, _ => MailFlags.None), Complete = true };
    }, ct);

    public Task<IReadOnlyList<SourceItemMeta>> FetchMetadataAsync(string folderId, IReadOnlyCollection<string> itemIds, CancellationToken ct) => SessionAsync<IReadOnlyList<SourceItemMeta>>("Reading message headers", async client =>
    {
        var ids = await IdsAsync(client, ct);
        var sizes = await client.GetMessageSizesAsync(ct);
        var list = new List<SourceItemMeta>();
        foreach (var id in itemIds)
        {
            if (!ids.TryGetValue(id, out var index)) continue;
            var headers = await client.GetMessageHeadersAsync(index, ct);
            var (fp, mid, date, subject) = Fingerprints.HeaderFromList(headers);
            var (key, strong) = Fingerprints.Correlation(null, mid, fp, sizes[index]);
            list.Add(new SourceItemMeta
            {
                ItemId = id, CorrelationKey = key, CorrelationStrong = strong && _uidl == true, HeaderFingerprint = fp, MessageId = mid, Size = sizes[index],
                ReceivedDate = ReceivedTime(headers) ?? date, HeaderDate = date, Flags = MailFlags.None, Subject = subject,
            });
        }
        return list;
    }, ct);

    /// <summary>POP3 has no internal date; the topmost Received header is the closest thing to the delivery time.</summary>
    private static DateTimeOffset? ReceivedTime(HeaderList headers)
    {
        var received = headers.FirstOrDefault(h => h.Id == HeaderId.Received)?.Value;
        if (received == null) return null;
        var semi = received.LastIndexOf(';');
        return semi >= 0 && MimeKit.Utils.DateUtils.TryParse(received[(semi + 1)..], out var d) ? d : null;
    }

    public Task<FetchedMessage?> FetchMimeAsync(string folderId, string itemId, CancellationToken ct) => SessionAsync<FetchedMessage?>("Downloading a message", async client =>
    {
        var ids = await IdsAsync(client, ct);
        if (!ids.TryGetValue(itemId, out var index)) return null;
        Directory.CreateDirectory(tempDir);
        var file = new FileStream(Path.Combine(tempDir, Guid.NewGuid().ToString("N") + ".tmp"), FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, 81920, FileOptions.DeleteOnClose);
        try
        {
            using (var stream = await client.GetStreamAsync(index, false, ct)) await stream.CopyToAsync(file, ct);
            file.Position = 0;
            return new FetchedMessage { Mime = file, OriginalBytes = true };
        }
        catch { file.Dispose(); throw; }
    }, ct);

    public Task SubscribeAsync(IReadOnlyCollection<string> folderIds, CancellationToken ct) => Task.CompletedTask;
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}
