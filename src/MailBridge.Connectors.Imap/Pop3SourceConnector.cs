using MailBridge.Core;
using MailKit.Net.Pop3;
using MailKit.Security;
using MimeKit;

namespace MailBridge.Connectors.Imap;

/// <summary>
/// Direct, read-only POP3 source. It only ever issues UIDL, LIST, TOP and RETR; DELE is never sent, so a
/// session's QUIT changes nothing on the server. POP3 has one mailbox, no Sent folder and no move semantics:
/// a message that is no longer listed says nothing about deletion, and is never treated as one.
///
/// Sessions. Signing in for every single message is slow, trips servers that limit how often a mailbox may be
/// opened, and without UIDL costs a pass over the whole mailbox each time. One session is therefore kept while
/// work continues and for a short idle window afterwards (<see cref="SessionIdle"/>), up to
/// <see cref="SessionMaxDownloads"/> downloads or <see cref="SessionMaxAge"/>, then closed with QUIT. A listing
/// always starts a new session, because a POP3 session only sees the mailbox as it was when it began; the
/// metadata requests and downloads that follow the listing then use that same session.
///
/// Identifiers. With UIDL they are "u:" + the server's unique id (epoch <see cref="UidlEpoch"/>). Without UIDL
/// they are "h:" + a fingerprint of headers and size (epoch <see cref="FingerprintEpoch"/>). The two never
/// share an epoch, so a change of scheme is seen by the engine as an identifier reset and not as new mail.
/// </summary>
public sealed class Pop3SourceConnector : ISourceConnector
{
    public const string InboxId = "INBOX";
    /// <summary>Listing epoch while identifiers come from UIDL.</summary>
    public const string UidlEpoch = "pop3";
    /// <summary>Listing epoch while identifiers are header fingerprints because the server has no UIDL.</summary>
    public const string FingerprintEpoch = "pop3-nouidl";

    /// <summary>
    /// A session that has only just signed in, and has not answered a listing yet, still shows the mailbox "as it
    /// is now". This lets the folder discovery and the listing that follows it share one sign-in.
    /// </summary>
    private static readonly TimeSpan FreshFor = TimeSpan.FromSeconds(3);

    private readonly MailEndpoint _endpoint;
    private readonly IMailAuthenticator _auth;
    private readonly string _tempDir;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly Lock _timerLock = new();
    private Session? _session;
    private Timer? _idleTimer;
    private volatile bool _disposed;
    private int _sessionsOpened;

    // Whether the server identifies messages by UIDL. Unknown (null) until the server has either announced UIDL
    // or been asked about an actual message: a mailbox that happens to be empty proves nothing either way.
    private bool? _uidl;

    // Fingerprint identifiers seen in the last full pass, with the size of their message. Lets a later session
    // find one message again by looking only at messages of that size, instead of reading every header.
    private readonly Dictionary<string, long> _knownSizes = new(StringComparer.Ordinal);

    public Pop3SourceConnector(MailEndpoint endpoint, IMailAuthenticator auth, string tempDir)
    {
        _endpoint = endpoint;
        _auth = auth;
        _tempDir = tempDir;
    }

    /// <summary>How long a session is kept open after its last use before it is closed with QUIT.</summary>
    public TimeSpan SessionIdle { get; init; } = TimeSpan.FromSeconds(20);

    /// <summary>A session older than this is replaced before the next request, so the mailbox is never held for long.</summary>
    public TimeSpan SessionMaxAge { get; init; } = TimeSpan.FromMinutes(2);

    /// <summary>A session is replaced after this many downloads.</summary>
    public int SessionMaxDownloads { get; init; } = 50;

    /// <summary>How many times this connector has signed in. For diagnostics.</summary>
    public int SessionsOpened => Volatile.Read(ref _sessionsOpened);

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
            "Some servers allow one POP3 session at a time. MailBridge holds a session only while it is working and for a few seconds afterwards, but the user's mail client may occasionally report that the mailbox is busy.",
            "A few providers mark messages as read or apply their own retention when a message is retrieved over POP3. That is server behaviour MailBridge cannot switch off.",
            .. _uidl == false ? new[] { "The server does not support UIDL. Messages are identified by a fingerprint of their headers and size, which is less certain; identical messages cannot be told apart." } : [],
        ],
    };

#pragma warning disable CS0067 // POP3 has no push notifications
    public event Action<string?>? ChangeHint;
#pragma warning restore CS0067

    // ---- sessions --------------------------------------------------------------------------------

    private sealed record HeaderInfo(string Fingerprint, string? MessageId, DateTimeOffset? Date, string? Subject, DateTimeOffset? Received, string Basis);

    private sealed class Session
    {
        public required Pop3Client Client { get; init; }
        public required Pop3Wire Wire { get; init; }
        /// <summary>The server lists unique ids in this session.</summary>
        public required bool Uidl { get; init; }
        public long OpenedAt { get; } = Environment.TickCount64;
        public long LastUsed { get; set; } = Environment.TickCount64;
        public int Downloads { get; set; }
        /// <summary>Nothing but the sign-in itself has been asked of this session yet.</summary>
        public bool Pristine { get; set; } = true;
        /// <summary>Identifier → message index. Indexes are only valid inside this session.</summary>
        public Dictionary<string, int>? Ids { get; set; }
        public IList<long>? Sizes { get; set; }
        /// <summary>Headers already read in this session, by message index.</summary>
        public Dictionary<int, HeaderInfo> Headers { get; } = [];
    }

    private async Task<Session> OpenAsync(CancellationToken ct)
    {
        var wire = await Pop3Wire.ConnectAsync(_endpoint, ct);
        var client = new Pop3Client { Timeout = _endpoint.TimeoutSeconds * 1000 };
        try
        {
            // "None" tells the library not to negotiate TLS itself: the stream it is given is already inside a
            // validated TLS session (Pop3Wire cannot produce any other kind). This is not a cleartext connection.
            await client.ConnectAsync(wire.ForClient, _endpoint.Host, _endpoint.Port, SecureSocketOptions.None, ct);
            await _auth.AuthenticateAsync(client, ct);
        }
        catch
        {
            client.Dispose();
            await wire.DisposeAsync();
            throw;
        }
        Interlocked.Increment(ref _sessionsOpened);
        // The library asks about UIDL for message 1 when the server did not announce it, but it can only ask when
        // there is a message. So "no UIDL" is only a finding for a mailbox that holds something.
        var uidl = client.Capabilities.Contains(Pop3Capability.UIDL);
        if (uidl) _uidl = true;
        else if (client.Count > 0) _uidl = false;
        return new Session { Client = client, Wire = wire, Uidl = uidl };
    }

    private static async Task CloseAsync(Session session, bool quit)
    {
        try
        {
            // No DELE was ever issued, so QUIT enters the UPDATE state with nothing to remove.
            if (quit && session.Client.IsConnected)
            {
                using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                await session.Client.DisconnectAsync(true, limit.Token);
            }
        }
        catch (Exception ex) when (ex is IOException or OperationCanceledException or ObjectDisposedException or Pop3CommandException or Pop3ProtocolException) { /* closing anyway */ }
        session.Client.Dispose();
        await session.Wire.DisposeAsync();
    }

    /// <param name="fresh">The request must see the mailbox as it is now, not as it was when an older session began.</param>
    /// <param name="signInOnly">The request needs nothing but what the sign-in itself reported (the message count).</param>
    private async Task<T> RunAsync<T>(string what, bool fresh, bool signInOnly, Func<Session, Task<T>> work, CancellationToken ct)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        await _gate.WaitAsync(ct);
        try
        {
            if (_session is { } current)
            {
                var age = Environment.TickCount64 - current.OpenedAt;
                var stale = fresh && (!current.Pristine || age > FreshFor.TotalMilliseconds);
                if (!current.Client.IsConnected || age > SessionMaxAge.TotalMilliseconds || current.Downloads >= SessionMaxDownloads || stale)
                {
                    _session = null;
                    await CloseAsync(current, quit: true);
                }
            }
            try
            {
                var session = _session ??= await OpenAsync(ct);
                if (!signInOnly) session.Pristine = false;
                var result = await work(session);
                session.LastUsed = Environment.TickCount64;
                return result;
            }
            catch (Exception ex)
            {
                // Whatever went wrong (cancellation included), a command may be half-finished: this session is not used again.
                if (_session is { } broken)
                {
                    _session = null;
                    await CloseAsync(broken, quit: false);
                }
                if (ex is OperationCanceledException) throw;
                throw Translate(ex, what);
            }
        }
        finally
        {
            ArmIdleTimer();
            _gate.Release();
        }
    }

    private static Exception Translate(Exception ex, string what)
    {
        var text = ex switch { Pop3RefusedException refused => refused.ServerText, Pop3CommandException cmd => cmd.Message, _ => null };
        if (text != null)
        {
            if (text.Contains("lock", StringComparison.OrdinalIgnoreCase) || text.Contains("in use", StringComparison.OrdinalIgnoreCase))
                return new ProviderUnavailableException("The POP3 mailbox is in use by another mail client; it will be tried again shortly.", ex);
            if (text.Contains("throttl", StringComparison.OrdinalIgnoreCase) || text.Contains("backoff", StringComparison.OrdinalIgnoreCase))
                return new ThrottledException($"{what}: {text}", MailErrors.SuggestedBackoff(text));
            return new ProviderUnavailableException($"{what}: {text}", ex);
        }
        if (ex is Pop3ProtocolException or InvalidDataException) return new ProviderUnavailableException($"{what}: {ex.Message}", ex);
        return MailErrors.Translate(ex, what);
    }

    private void ArmIdleTimer()
    {
        lock (_timerLock)
        {
            if (_disposed) return;
            _idleTimer ??= new Timer(_ => _ = CloseIfIdleAsync(), null, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
            _idleTimer.Change(SessionIdle, Timeout.InfiniteTimeSpan);
        }
    }

    private async Task CloseIfIdleAsync()
    {
        // Busy right now: whoever holds the gate arms the timer again when it has finished.
        if (!await _gate.WaitAsync(0)) return;
        try
        {
            if (_session is not { } session) return;
            if (!_disposed && Environment.TickCount64 - session.LastUsed < SessionIdle.TotalMilliseconds - 50) { ArmIdleTimer(); return; }
            _session = null;
            await CloseAsync(session, quit: true);
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException) { /* closing a session that has already gone */ }
        finally { _gate.Release(); }
    }

    // ---- identifiers -----------------------------------------------------------------------------

    private static async Task<IList<long>> SizesAsync(Session s, CancellationToken ct) => s.Sizes ??= await s.Client.GetMessageSizesAsync(ct);

    /// <summary>Headers of one message (TOP n 0), read at most once per session.</summary>
    private static async Task<HeaderInfo> HeadersAsync(Session s, int index, CancellationToken ct)
    {
        if (s.Headers.TryGetValue(index, out var known)) return known;
        var sizes = await SizesAsync(s, ct);
        var headers = await s.Client.GetMessageHeadersAsync(index, ct);
        var (fp, mid, date, subject) = Fingerprints.HeaderFromList(headers);
        var info = new HeaderInfo(fp, mid, date, subject, ReceivedTime(headers), Fingerprints.Hash(fp + ":" + sizes[index]));
        s.Headers[index] = info;
        return info;
    }

    /// <summary>Identifier → message index for the whole mailbox, built once per session.</summary>
    private async Task<Dictionary<string, int>> IdsAsync(Session s, CancellationToken ct)
    {
        if (s.Ids != null) return s.Ids;
        var count = s.Client.Count;
        var map = new Dictionary<string, int>(count, StringComparer.Ordinal);
        if (s.Uidl)
        {
            var uids = await s.Client.GetMessageUidsAsync(ct);
            for (var i = 0; i < uids.Count; i++) map["u:" + uids[i]] = i;
        }
        else if (count > 0)
        {
            // No UIDL: identify conservatively by headers + size. Identical messages collapse to "…#n" in listing order.
            var sizes = await SizesAsync(s, ct);
            var seen = new Dictionary<string, int>(StringComparer.Ordinal);
            var known = new Dictionary<string, long>(count, StringComparer.Ordinal);
            for (var i = 0; i < count; i++)
            {
                var basis = (await HeadersAsync(s, i, ct)).Basis;
                var n = seen[basis] = seen.GetValueOrDefault(basis) + 1;
                var id = $"h:{basis}#{n}";
                map[id] = i;
                known[id] = sizes[i];
            }
            _knownSizes.Clear();
            foreach (var (id, size) in known) _knownSizes[id] = size;
        }
        return s.Ids = map;
    }

    /// <summary>
    /// The index of one message in this session, or null when the server no longer offers it. An identifier of
    /// the other scheme is "not there": it belongs to an epoch that has ended.
    /// </summary>
    private async Task<int?> FindAsync(Session s, string itemId, CancellationToken ct)
    {
        if (s.Ids != null) return s.Ids.TryGetValue(itemId, out var cached) ? cached : null;
        if (itemId.StartsWith("u:", StringComparison.Ordinal) != s.Uidl) return null;
        if (!s.Uidl && _knownSizes.TryGetValue(itemId, out var size) && TryParseFingerprintId(itemId, out var basis, out var ordinal))
        {
            // A message has the same identifier only if its size is the same, so only those need their headers read.
            // The n-th match in mailbox order is the one, exactly as a full pass would have numbered it.
            var sizes = await SizesAsync(s, ct);
            var matches = 0;
            for (var i = 0; i < sizes.Count; i++)
            {
                if (sizes[i] != size) continue;
                if ((await HeadersAsync(s, i, ct)).Basis != basis) continue;
                if (++matches == ordinal) return i;
            }
            return null;
        }
        return (await IdsAsync(s, ct)).TryGetValue(itemId, out var index) ? index : null;
    }

    private static bool TryParseFingerprintId(string id, out string basis, out int ordinal)
    {
        basis = "";
        ordinal = 0;
        var hash = id.LastIndexOf('#');
        if (!id.StartsWith("h:", StringComparison.Ordinal) || hash < 3) return false;
        basis = id[2..hash];
        return int.TryParse(id.AsSpan(hash + 1), System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out ordinal) && ordinal > 0;
    }

    // ---- ISourceConnector ------------------------------------------------------------------------

    public Task<ConnectionTestResult> TestAsync(CancellationToken ct) => RunAsync("Testing the connection", true, true, s =>
        Task.FromResult(new ConnectionTestResult(true, $"Connected to {_endpoint.Host} over TLS; the server currently offers {s.Client.Count} message(s).", Capabilities.Warnings)), ct);

    public Task<IReadOnlyList<SourceFolderInfo>> ListFoldersAsync(CancellationToken ct) => RunAsync<IReadOnlyList<SourceFolderInfo>>("Listing the mailbox", true, true, s =>
        Task.FromResult<IReadOnlyList<SourceFolderInfo>>([new SourceFolderInfo
        {
            FolderId = InboxId, Path = "Inbox", Special = SpecialFolder.Inbox, ItemCountHint = s.Client.Count,
            Note = "POP3 mailbox: only messages the server still holds.",
        }]), ct);

    public Task<FolderListing> ListItemsAsync(string folderId, CancellationToken ct) => RunAsync("Listing messages", true, false, async s =>
    {
        var ids = await IdsAsync(s, ct);
        // An empty mailbox on a server that did not announce UIDL shows nothing about the scheme: keep the epoch
        // of whatever was established before (UIDL unless this connector has seen otherwise).
        var uidl = s.Uidl || (s.Client.Count == 0 && _uidl != false);
        return new FolderListing { Epoch = uidl ? UidlEpoch : FingerprintEpoch, Items = ids.Keys.ToDictionary(k => k, _ => MailFlags.None), Complete = true };
    }, ct);

    public Task<IReadOnlyList<SourceItemMeta>> FetchMetadataAsync(string folderId, IReadOnlyCollection<string> itemIds, CancellationToken ct) => RunAsync<IReadOnlyList<SourceItemMeta>>("Reading message headers", false, false, async s =>
    {
        var ids = await IdsAsync(s, ct);
        var sizes = await SizesAsync(s, ct);
        var list = new List<SourceItemMeta>();
        foreach (var id in itemIds)
        {
            if (!ids.TryGetValue(id, out var index)) continue;
            var h = await HeadersAsync(s, index, ct);
            var (key, strong) = Fingerprints.Correlation(null, h.MessageId, h.Fingerprint, sizes[index]);
            list.Add(new SourceItemMeta
            {
                ItemId = id, CorrelationKey = key, CorrelationStrong = strong && s.Uidl, HeaderFingerprint = h.Fingerprint, MessageId = h.MessageId, Size = sizes[index],
                ReceivedDate = h.Received ?? h.Date, HeaderDate = h.Date, Flags = MailFlags.None, Subject = h.Subject,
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

    public Task<FetchedMessage?> FetchMimeAsync(string folderId, string itemId, CancellationToken ct) => RunAsync<FetchedMessage?>("Downloading a message", false, false, async s =>
    {
        if (await FindAsync(s, itemId, ct) is not { } index) return null;
        var file = TempFiles.Create(_tempDir);
        try
        {
            // Written straight from the connection into the file: the message is never held in memory as a whole.
            await s.Wire.RetrieveAsync(index, file, TimeSpan.FromSeconds(_endpoint.TimeoutSeconds), ct);
            s.Downloads++;
            await file.FlushAsync(ct);
            file.Position = 0;
            return new FetchedMessage { Mime = file, OriginalBytes = true };
        }
        catch
        {
            await file.DisposeAsync();
            throw;
        }
    }, ct);

    public Task SubscribeAsync(IReadOnlyCollection<string> folderIds, CancellationToken ct) => Task.CompletedTask;

    public async ValueTask DisposeAsync()
    {
        if (_disposed) return;
        _disposed = true;
        Timer? timer;
        lock (_timerLock) { timer = _idleTimer; _idleTimer = null; }
        if (timer != null) await timer.DisposeAsync();
        await _gate.WaitAsync();
        try
        {
            if (_session is { } session)
            {
                _session = null;
                await CloseAsync(session, quit: true);
            }
        }
        finally { _gate.Release(); }
    }
}
