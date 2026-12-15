using System.Text;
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
/// <param name="tempDir">
/// Directory for messages read back from the mailbox (deep verification, the write test). They are streamed
/// into files that remove themselves when closed. Defaults to a MailBridge folder below the user's temporary directory.
/// </param>
public sealed class ImapDestination(MailEndpoint endpoint, IMailAuthenticator auth, string mailboxAddress, string? tempDir = null) : IDestinationMailbox, IDestinationProbe
{
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly string _tempDir = string.IsNullOrWhiteSpace(tempDir) ? DefaultTempDirectory : tempDir;

    /// <summary>Where messages read back from a mailbox are spooled when the host names no directory.</summary>
    public static string DefaultTempDirectory => Path.Combine(Path.GetTempPath(), "MailBridge", "destination");

    private static int _defaultDirectorySwept;
    private ImapClient? _client;
    private DestinationCapabilities? _caps;

    /// <summary>
    /// Folders this connection has already located, by path. Locating a folder costs one LIST per path segment,
    /// and a bulk upload asks for the same folder before and at every message: without this, most of the time of
    /// an upload was spent finding a folder that had not moved. Only ever read or changed while <see cref="_gate"/>
    /// is held. Emptied with the connection and after any failure, and an entry the server no longer knows is
    /// dropped and looked up afresh (see <see cref="FolderIsGone"/>), so a folder renamed or removed in Microsoft 365
    /// is noticed exactly as it was before.
    /// </summary>
    private readonly Dictionary<string, IMailFolder> _located = new(StringComparer.OrdinalIgnoreCase);

    private async Task<T> RunAsync<T>(string what, Func<ImapClient, Task<T>> work, CancellationToken ct)
    {
        await _gate.WaitAsync(ct);
        try
        {
            if (_client is not { IsConnected: true, IsAuthenticated: true })
            {
                _located.Clear();
                throw new ProviderUnavailableException($"The connection to {mailboxAddress} is not open.");
            }
            try { return await work(_client); }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _located.Clear();   // whatever went wrong, nothing remembered is trusted afterwards
                throw MailErrors.Translate(ex, what);
            }
        }
        finally { _gate.Release(); }
    }

    public async Task<DestinationCapabilities> ConnectAsync(CancellationToken ct)
    {
        await _gate.WaitAsync(ct);
        try
        {
            await ImapSessions.CloseAsync(_client);
            _located.Clear();   // folder objects belong to the connection that found them
            // The default spool directory belongs to nobody else: once per run, clear out what a killed process left
            // there. A directory named by the host is the host's to clean (the engine empties its spool at start).
            if (string.IsNullOrWhiteSpace(tempDir) && Interlocked.Exchange(ref _defaultDirectorySwept, 1) == 0)
                TempFiles.RemoveStale(DefaultTempDirectory, TimeSpan.FromDays(1));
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

    private static string PathOf(IMailFolder folder) =>
        folder.DirectorySeparator == '\0' ? folder.FullName : string.Join('/', folder.FullName.Split(folder.DirectorySeparator));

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

    /// <summary>Creates the missing segments of a path. Existing folders, shared or not, are never renamed or altered.</summary>
    private static async Task<(IMailFolder Folder, bool CreatedLeaf, bool CreatedAny)> EnsureAsync(ImapClient client, string path, CancellationToken ct)
    {
        var segments = Segments(path);
        if (segments.Length == 0) throw new IOException("A destination folder path is required.");
        IMailFolder current;
        var start = 0;
        bool createdLeaf = false, createdAny = false;
        if (segments[0].Equals("INBOX", StringComparison.OrdinalIgnoreCase)) { current = client.Inbox; start = 1; }
        else current = client.GetFolder(client.PersonalNamespaces[0]);
        for (var i = start; i < segments.Length; i++)
        {
            IMailFolder? next = null;
            foreach (var sub in await current.GetSubfoldersAsync(false, ct))
                if (sub.Name.Equals(segments[i], StringComparison.OrdinalIgnoreCase)) { next = sub; break; }
            if (next == null)
            {
                next = await current.CreateAsync(segments[i], true, ct)
                       ?? throw new IOException($"The server did not create the folder '{segments[i]}'.");
                createdAny = true;
                createdLeaf = i == segments.Length - 1;
            }
            current = next;
        }
        return (current, createdLeaf, createdAny);
    }

    /// <summary>The folder at <paramref name="path"/>: the one this connection located earlier, or found now with LIST.</summary>
    private async Task<IMailFolder?> LocateAsync(ImapClient client, string path, CancellationToken ct)
    {
        if (_located.TryGetValue(path, out var known)) return known;
        var found = await FindAsync(client, path, ct);
        if (found != null) _located[path] = found;
        return found;
    }

    /// <summary>
    /// The server refused a command that names a folder. For a folder located earlier that means "it may no longer
    /// be there" (removed or renamed in Microsoft 365 since): the caller forgets it and looks again, as a first look would.
    /// </summary>
    private static bool FolderIsGone(Exception ex) => ex is FolderNotFoundException or ImapCommandException { Response: ImapCommandResponse.No };

    private static IOException Missing(string path) => new($"Destination folder '{path}' does not exist.");

    /// <summary>The folder at <paramref name="path"/>, open for reading; null when there is no such folder (any more).</summary>
    private async Task<IMailFolder?> OpenForReadingAsync(ImapClient client, string path, CancellationToken ct)
    {
        var remembered = _located.ContainsKey(path);
        var folder = await LocateAsync(client, path, ct);
        if (folder == null) return null;
        try { if (!folder.IsOpen) await folder.OpenAsync(FolderAccess.ReadOnly, ct); }
        catch (Exception ex) when (remembered && FolderIsGone(ex))
        {
            _located.Remove(path);
            folder = await LocateAsync(client, path, ct);
            if (folder != null && !folder.IsOpen) await folder.OpenAsync(FolderAccess.ReadOnly, ct);
        }
        return folder;
    }

    private async Task<IMailFolder> RequireAsync(ImapClient client, string path, FolderAccess access, CancellationToken ct)
    {
        var remembered = _located.ContainsKey(path);
        var folder = await LocateAsync(client, path, ct) ?? throw Missing(path);
        try { await OpenAsync(folder, access, ct); }
        catch (Exception ex) when (remembered && FolderIsGone(ex))
        {
            _located.Remove(path);
            folder = await LocateAsync(client, path, ct) ?? throw Missing(path);
            await OpenAsync(folder, access, ct);
        }
        return folder;
    }

    private static async Task OpenAsync(IMailFolder folder, FolderAccess access, CancellationToken ct)
    {
        if (folder.IsOpen && folder.Access == access) return;
        if (folder.IsOpen) await folder.CloseAsync(false, ct);
        await folder.OpenAsync(access, ct);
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
            list.Add(new DestFolderInfo(PathOf(f), ImapSessions.Special(f, client), !f.Attributes.HasFlag(FolderAttributes.NoSelect)));
        }
        return list;
    }, ct);

    public Task<DestFolderState?> GetFolderAsync(string path, CancellationToken ct) => RunAsync<DestFolderState?>($"Opening '{path}'", async client =>
    {
        if (await RememberedStateAsync(path, ct) is { } known) return known;
        var folder = await LocateAsync(client, path, ct);
        return folder == null ? null : await StateAsync(folder, path, false, ct);
    }, ct);

    public Task<DestFolderState> EnsureFolderAsync(string path, CancellationToken ct) => RunAsync($"Creating '{path}'", async client =>
    {
        if (await RememberedStateAsync(path, ct) is { } known) return known;
        var (folder, createdLeaf, _) = await EnsureAsync(client, path, ct);
        _located[path] = folder;
        return await StateAsync(folder, path, createdLeaf, ct);
    }, ct);

    /// <summary>
    /// The state of a folder this connection located earlier, asked of the server now (one STATUS). Null when the
    /// folder was not located before, or when the server no longer knows it: it is then forgotten, and the caller
    /// looks for it (or creates it) from scratch.
    /// </summary>
    private async Task<DestFolderState?> RememberedStateAsync(string path, CancellationToken ct)
    {
        if (!_located.TryGetValue(path, out var known)) return null;
        try { return await StateAsync(known, path, false, ct); }
        catch (Exception ex) when (FolderIsGone(ex))
        {
            _located.Remove(path);
            return null;
        }
    }

    // ---- writes --------------------------------------------------------------------------------

    public Task<AppendResult> AppendAsync(string path, Stream mime, MailFlags flags, DateTimeOffset internalDate, CancellationToken ct) => RunAsync($"Uploading to '{path}'", async client =>
    {
        var remembered = _located.ContainsKey(path);
        var folder = await LocateAsync(client, path, ct) ?? throw Missing(path);
        // MimeKit re-emits unmodified headers and content exactly as parsed, so signed and unusual messages
        // survive; only bare line feeds are normalised to CRLF, as IMAP requires. Content stays in the source
        // stream (no in-memory copy), which also lets the bandwidth limiter pace the upload.
        var message = await MimeMessage.LoadAsync(mime, mime.CanSeek ? MimeContentStorage.Source : MimeContentStorage.Memory, ct);
        var request = new AppendRequest(message, ImapSessions.FromFlags(flags), internalDate);
        UniqueId? uid;
        try { uid = await folder.AppendAsync(FormatOptions.Default, request, ct); }
        catch (Exception ex) when (remembered && FolderIsGone(ex))
        {
            // The server refused the upload: nothing was stored, and nothing is sent again from here. If the folder
            // has gone since this connection located it, say so in the words a first look would have used.
            _located.Remove(path);
            bool gone;
            try { gone = await FindAsync(client, path, ct) == null; }
            catch (Exception look) when (look is not OperationCanceledException) { gone = false; }   // the refusal itself is what gets reported
            if (gone) throw Missing(path);
            throw;
        }
        return new AppendResult(ReportedValidity(uid, folder), uid?.Id);
    }, ct);

    /// <summary>
    /// The UIDVALIDITY a returned UID belongs to is the one the server states in APPENDUID / COPYUID. What this
    /// connection last learnt about the folder may be older (the folder can have been re-created since), so it is
    /// only used when the server returned no identity at all.
    /// </summary>
    private static uint ReportedValidity(UniqueId? returned, IMailFolder folder) =>
        returned is { Validity: not 0 } uid ? uid.Validity : folder.UidValidity;

    public Task<MoveResult> MoveAsync(string fromPath, uint uid, string toPath, CancellationToken ct) => RunAsync($"Moving from '{fromPath}' to '{toPath}'", async client =>
    {
        // MailKit emulates MOVE with COPY + STORE \Deleted + EXPUNGE when the server lacks it. That emulation
        // could expunge unrelated mail, so it must never be reached.
        if (!client.Capabilities.Contains(ImapCapability.Move)) throw new MoveNotSupportedException();
        var destination = await FindAsync(client, toPath, ct) ?? throw new IOException($"Destination folder '{toPath}' does not exist.");
        var source = await RequireAsync(client, fromPath, FolderAccess.ReadWrite, ct);
        var moved = await source.MoveToAsync(new UniqueId(source.UidValidity, uid), destination, ct);
        return new MoveResult(ReportedValidity(moved, destination), moved?.Id);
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
        var folder = await OpenForReadingAsync(client, path, ct);
        if (folder == null) return [];
        return (await folder.SearchAsync(SearchQuery.All, ct)).Select(u => u.Id).ToList();
    }, ct);

    public Task<DestItemMeta?> FetchOneAsync(string path, uint uid, CancellationToken ct) => RunAsync<DestItemMeta?>($"Checking '{path}'", async client =>
    {
        var folder = await OpenForReadingAsync(client, path, ct);
        if (folder == null) return null;
        var found = await folder.FetchAsync([new UniqueId(folder.UidValidity, uid)], IndexRequest, ct);
        return found.Count == 0 ? null : Meta(found[0]);
    }, ct);

    /// <summary>
    /// The message as stored, in a temporary file that removes itself when the returned stream is closed. It is
    /// read in ranges, never held in memory as a whole, and reading it does not mark it as read.
    /// </summary>
    public Task<Stream?> FetchMimeAsync(string path, uint uid, CancellationToken ct) => RunAsync<Stream?>($"Reading from '{path}'", async client =>
    {
        var folder = await OpenForReadingAsync(client, path, ct);
        if (folder == null) return null;
        return await ImapSessions.DownloadToTempFileAsync(folder, new UniqueId(folder.UidValidity, uid), _tempDir, ct);
    }, ct);

    public Task<string?> GetDeletedItemsPathAsync(CancellationToken ct) => RunAsync<string?>("Locating Deleted Items", async client =>
    {
        var trash = await FindTrashAsync(client, ct);
        return trash == null ? null : PathOf(trash);
    }, ct);

    /// <summary>
    /// The recoverable Deleted Items folder is whatever the server marks with the special-use attribute \Trash
    /// (RFC 6154, or the older XLIST). A folder is never chosen because of its name: "Deleted Items" or "Trash"
    /// may be an ordinary folder a user created, and the real one has a different name in every language. When
    /// the server marks no folder, or more than one, the answer is "cannot be identified".
    /// </summary>
    private static async Task<IMailFolder?> FindTrashAsync(ImapClient client, CancellationToken ct)
    {
        try { if (client.GetFolder(MailKit.SpecialFolder.Trash) is { } declared) return declared; }
        catch (Exception ex) when (ex is NotSupportedException or FolderNotFoundException) { /* the server does not advertise special-use folders */ }
        // Some servers return the attribute in an ordinary LIST without advertising the extension.
        var marked = new List<IMailFolder>();
        foreach (var f in await client.GetFoldersAsync(client.PersonalNamespaces[0], StatusItems.None, false, ct))
            if (f.Attributes.HasFlag(FolderAttributes.Trash)) marked.Add(f);
        return marked.Count == 1 ? marked[0] : null;
    }

    // ---- write test ------------------------------------------------------------------------------

    /// <summary>Name of the subfolder the write test moves its message into.</summary>
    public const string ProbeMovedFolderName = "Moved";

    /// <summary>INTERNALDATE given to the test message: clearly in the past, so "now" can never pass for it.</summary>
    public static readonly DateTimeOffset ProbeInternalDate = new(2001, 2, 3, 4, 5, 6, TimeSpan.Zero);

    /// <summary>Subject of the test message, so that it can be recognised (and removed by hand) later.</summary>
    public const string ProbeSubject = "MailBridge write test - safe to delete";

    /// <summary>
    /// Tests the writes a migration needs, in <paramref name="testFolderPath"/> only: creates the folder when it is
    /// missing, appends one small synthetic message with \Seen, \Flagged and a past INTERNALDATE, reads it back,
    /// changes a flag, and moves it into the subfolder "Moved" with UID MOVE. It never issues EXPUNGE, never deletes,
    /// and only ever touches the message it appended itself. The notes say what was left behind.
    /// </summary>
    public async Task<DestinationProbeResult> ProbeWritesAsync(string testFolderPath, CancellationToken ct)
    {
        var path = string.Join('/', (testFolderPath ?? "").Split('/', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
        var notes = new List<string>();
        if (path.Length == 0)
        {
            notes.Add("No test folder was named, so nothing was tested and nothing was written.");
            return new DestinationProbeResult { TestFolderPath = path, Notes = notes };
        }
        if (_client is not { IsConnected: true, IsAuthenticated: true }) await ConnectAsync(ct);

        await _gate.WaitAsync(ct);
        try
        {
            if (_client is not { IsConnected: true, IsAuthenticated: true })
                throw new ProviderUnavailableException($"The connection to {mailboxAddress} is not open.");
            return await ProbeAsync(_client, path, notes, ct);
        }
        finally { _gate.Release(); }
    }

    private sealed class ProbeState
    {
        public bool? FolderCreated, Appended, IdentityReturned, FlagsPreserved, DatePreserved, BytesIdentical, FlagsChangeable, Moved;
        public long? AppendLimit;
        public string? Quota;
        /// <summary>Set when the connection itself failed: the remaining steps are not tested rather than reported as failed.</summary>
        public bool Stop;
    }

    private async Task<DestinationProbeResult> ProbeAsync(ImapClient client, string path, List<string> notes, CancellationToken ct)
    {
        var state = new ProbeState();
        var movedPath = path + "/" + ProbeMovedFolderName;
        string? leftIn = null;
        uint? leftUid = null;

        // One step: a failure becomes a plain-language note. Cancellation is never swallowed.
        async Task<bool> StepAsync(string what, Func<Task> step)
        {
            if (state.Stop) return false;
            try { await step(); return true; }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex)
            {
                var translated = MailErrors.Translate(ex, what);
                notes.Add($"{what} failed: {Plain(ex)}");
                if (translated is ProviderUnavailableException or AuthenticationRequiredException || !client.IsConnected || !client.IsAuthenticated)
                {
                    state.Stop = true;
                    notes.Add("The connection to the mailbox was lost during the test; the remaining steps were not tested.");
                }
                return false;
            }
        }

        // Limits the server advertises. Informational, independent of the write steps.
        state.AppendLimit = client.AppendLimit is { } limit ? limit : null;
        if (state.AppendLimit == null) notes.Add("The server does not advertise a message size limit for APPEND (APPENDLIMIT).");

        // The test never writes into a folder that has a role of its own.
        IMailFolder? folder = null;
        var refused = false;
        var existed = false;
        await StepAsync("Looking for the test folder", async () =>
        {
            folder = await FindAsync(client, path, ct);
            existed = folder != null;
            if (folder != null && (ReferenceEquals(folder, client.Inbox) || ImapSessions.Special(folder, client) != Core.SpecialFolder.None))
            {
                refused = true;
                notes.Add($"'{path}' is one of the mailbox's own folders ({ImapSessions.Special(folder, client)}). The write test only runs in a folder of its own; nothing was written.");
            }
        });
        if (refused || state.Stop) return Result();

        if (folder == null)
        {
            var ok = await StepAsync($"Creating the test folder '{path}'", async () => folder = (await EnsureAsync(client, path, ct)).Folder);
            state.FolderCreated = ok;
            if (!ok) { notes.Add("Nothing was written to the mailbox."); return Result(); }
        }

        if (client.SupportsQuotas)
        {
            await StepAsync("Reading the mailbox quota", async () =>
            {
                var quota = await folder!.GetQuotaAsync(ct);
                state.Quota = DescribeQuota(quota);
            });
        }
        else notes.Add("The server does not report mailbox quota over IMAP.");
        if (state.Stop) return Result();

        // --- APPEND with flags and a past INTERNALDATE ---
        var messageId = $"mailbridge-write-test.{Guid.NewGuid():N}@mailbridge.invalid";
        var sent = ProbeMessage(messageId);
        UniqueId? uid = null;
        state.Appended = await StepAsync("Appending the test message", async () =>
        {
            using var message = await MimeMessage.LoadAsync(new MemoryStream(sent), ct);
            var returned = await folder!.AppendAsync(FormatOptions.Default, new AppendRequest(message, MessageFlags.Seen | MessageFlags.Flagged, ProbeInternalDate), ct);
            state.IdentityReturned = returned != null;
            uid = returned;
        });
        if (state.Appended != true)
        {
            notes.Add(existed || state.FolderCreated == true ? $"No message was left behind. The folder '{path}' was kept." : "Nothing was left behind.");
            return Result();
        }
        leftIn = path;
        if (state.IdentityReturned == false)
            notes.Add("The server did not return the identity of the new message (no UIDPLUS APPENDUID). MailBridge then has to find each uploaded message again by inspecting the folder before it can claim it.");

        // --- read back: identity, bytes, flags, date ---
        byte[]? stored = null;
        IMessageSummary? summary = null;
        var located = await StepAsync("Reading the test message back", async () =>
        {
            await OpenAsync(folder!, FolderAccess.ReadOnly, ct);
            if (uid == null)
            {
                // Without APPENDUID the message is the one, and only the one, that carries the test's own Message-ID.
                var hits = await folder!.SearchAsync(SearchQuery.HeaderContains("Message-ID", messageId), ct);
                if (hits.Count != 1) throw new IOException(hits.Count == 0 ? "the message could not be found in the test folder after the upload" : "more than one message matched the test message");
                uid = hits[0];
            }
            var found = await folder!.FetchAsync([uid.Value], new FetchRequest(MessageSummaryItems.UniqueId | MessageSummaryItems.Flags | MessageSummaryItems.InternalDate | MessageSummaryItems.Size), ct);
            if (found.Count != 1) throw new IOException("the message is not in the test folder under the identity the server returned");
            summary = found[0];
            await using var file = await ImapSessions.DownloadToTempFileAsync(folder!, uid.Value, _tempDir, ct) ?? throw new IOException("the message has no content");
            using var copy = new MemoryStream();
            await file.CopyToAsync(copy, ct);
            stored = copy.ToArray();
        });
        if (!located || stored == null || summary == null || uid == null)
        {
            notes.Add(LeftBehind());
            return Result();
        }
        leftUid = uid.Value.Id;

        // Nothing below touches a message that is not provably the one this test appended.
        var mine = Fingerprints.NormaliseMessageId(HeaderOf(stored, HeaderId.MessageId)) == Fingerprints.NormaliseMessageId(messageId);
        if (!mine)
        {
            notes.Add("The message found under the returned identity is not the test message, so it was left untouched and the remaining steps were not tested.");
            notes.Add(LeftBehind());
            return Result();
        }

        state.BytesIdentical = stored.AsSpan().SequenceEqual(sent);
        if (state.BytesIdentical == false)
        {
            var same = ContentEquals(sent, stored);
            notes.Add($"The stored message is not byte-identical to what was sent ({sent.Length} bytes sent, {stored.Length} stored). " +
                      (same ? "Its decoded text and headers are the same: the server re-wrote the message in its own form."
                            : "Its decoded content differs as well; compare a real message at source and destination before relying on fidelity."));
        }
        var flags = summary.Flags ?? MessageFlags.None;
        state.FlagsPreserved = flags.HasFlag(MessageFlags.Seen) && flags.HasFlag(MessageFlags.Flagged) && !flags.HasFlag(MessageFlags.Draft);
        if (state.FlagsPreserved == false)
            notes.Add($"The message was uploaded as read and flagged, but the server shows it as: {Describe(flags)}.");
        state.DatePreserved = summary.InternalDate is { } stamp && Math.Abs((stamp - ProbeInternalDate).TotalSeconds) < 1;
        if (state.DatePreserved == false)
            notes.Add($"The received time was set to {ProbeInternalDate:u}, but the server reports {(summary.InternalDate is { } d ? d.ToString("u") : "none")}. Migrated mail would show the wrong arrival time.");

        // --- STORE: change one flag on the test message ---
        state.FlagsChangeable = await StepAsync("Changing a flag on the test message", async () =>
        {
            await OpenAsync(folder!, FolderAccess.ReadWrite, ct);
            await folder!.StoreAsync([uid.Value], new StoreFlagsRequest(StoreAction.Remove, MessageFlags.Flagged) { Silent = true }, ct);
            var after = await folder.FetchAsync([uid.Value], new FetchRequest(MessageSummaryItems.UniqueId | MessageSummaryItems.Flags), ct);
            var now = after.Count == 1 ? after[0].Flags ?? MessageFlags.None : throw new IOException("the message disappeared from the test folder");
            if (now.HasFlag(MessageFlags.Flagged) || !now.HasFlag(MessageFlags.Seen))
                throw new IOException($"the flag was removed but the server still shows the message as: {Describe(now)}");
        });
        if (state.Stop) { notes.Add(LeftBehind()); return Result(); }

        // --- UID MOVE into the subfolder; never copy-and-delete, never EXPUNGE ---
        if (!client.Capabilities.Contains(ImapCapability.Move))
        {
            state.Moved = false;
            notes.Add("The server does not offer server-side move (UID MOVE). MailBridge never copies and deletes instead, so a message filed into another folder at the source cannot be followed at the destination; such moves are held for review.");
            notes.Add(LeftBehind());
            return Result();
        }
        IMailFolder? target = null;
        var targetCreated = false;
        var haveTarget = await StepAsync($"Creating the subfolder '{movedPath}'", async () =>
        {
            var ensured = await EnsureAsync(client, movedPath, ct);
            target = ensured.Folder;
            targetCreated = ensured.CreatedAny;
        });
        if (state.FolderCreated == null)
        {
            // The test folder was already there. Creating the subfolder is then the proof that folders can be created.
            if (targetCreated) state.FolderCreated = true;
            else if (!haveTarget) state.FolderCreated = false;
            else notes.Add($"'{path}' and its subfolder '{ProbeMovedFolderName}' already existed from an earlier test, so creating folders was not tested this time.");
        }
        if (!haveTarget || target == null)
        {
            notes.Add(LeftBehind());
            return Result();
        }
        state.Moved = await StepAsync("Moving the test message with UID MOVE", async () =>
        {
            var source = folder!;
            var destination = target!;
            await OpenAsync(source, FolderAccess.ReadWrite, ct);
            var moved = await source.MoveToAsync(uid.Value, destination, ct);
            // Verify both ends instead of trusting the answer.
            var still = await source.FetchAsync([uid.Value], new FetchRequest(MessageSummaryItems.UniqueId), ct);
            await OpenAsync(destination, FolderAccess.ReadOnly, ct);
            UniqueId? arrived = moved;
            if (arrived == null)
            {
                var hits = await destination.SearchAsync(SearchQuery.HeaderContains("Message-ID", messageId), ct);
                if (hits.Count == 1) arrived = hits[0];
            }
            var there = arrived == null ? 0 : (await destination.FetchAsync([arrived.Value], new FetchRequest(MessageSummaryItems.UniqueId), ct)).Count;
            if (there == 1) { leftIn = movedPath; leftUid = arrived!.Value.Id; }
            else if (still.Count == 0) { leftIn = null; leftUid = null; }
            if (still.Count != 0) throw new IOException("the server accepted the move but the message is still in the test folder");
            if (there != 1) throw new IOException("the server accepted the move but the message cannot be found in the subfolder");
        });
        notes.Add(LeftBehind());
        return Result();

        string LeftBehind() => leftIn == null
            ? $"The test message could not be located after the last step; look for the subject '{ProbeSubject}' in '{path}' and '{movedPath}'. Nothing was deleted."
            : $"Left behind: one test message (subject '{ProbeSubject}'{(leftUid is { } u ? $", UID {u}" : "")}) in '{leftIn}'. Nothing was deleted or expunged; the folder and the message can be removed by hand.";

        DestinationProbeResult Result()
        {
            // "Not tested" must never be left unexplained.
            if (existed && !refused && state.FolderCreated == null && !notes.Exists(n => n.Contains("already existed")))
                notes.Add($"'{path}' already existed, so creating a folder was not tested this time.");
            return Build();
        }

        DestinationProbeResult Build() => new()
        {
            TestFolderPath = path,
            FolderCreated = state.FolderCreated,
            Appended = state.Appended,
            AppendIdentityReturned = state.IdentityReturned,
            FlagsPreserved = state.FlagsPreserved,
            InternalDatePreserved = state.DatePreserved,
            BytesIdentical = state.BytesIdentical,
            FlagsChangeable = state.FlagsChangeable,
            ServerSideMove = state.Moved,
            AppendLimitBytes = state.AppendLimit,
            Quota = state.Quota,
            Notes = notes,
        };
    }

    /// <summary>The synthetic message of the write test: plain ASCII with CRLF line ends, so what is sent is exactly these bytes.</summary>
    private static byte[] ProbeMessage(string messageId) => Encoding.ASCII.GetBytes(
        "From: MailBridge write test <mailbridge-write-test@mailbridge.invalid>\r\n" +
        "To: MailBridge write test <mailbridge-write-test@mailbridge.invalid>\r\n" +
        $"Subject: {ProbeSubject}\r\n" +
        "Date: Sat, 03 Feb 2001 04:05:06 +0000\r\n" +
        $"Message-ID: <{messageId}>\r\n" +
        "MIME-Version: 1.0\r\n" +
        "Content-Type: text/plain; charset=us-ascii\r\n" +
        "Content-Transfer-Encoding: 7bit\r\n" +
        "\r\n" +
        "This message was created by SnelsonServer MailBridge to test that it can write to this mailbox.\r\n" +
        "It is not real mail and can be deleted.\r\n");

    private static string? HeaderOf(byte[] mime, HeaderId id)
    {
        try
        {
            using var stream = new MemoryStream(mime);
            return HeaderList.Load(stream)[id];
        }
        catch (FormatException) { return null; }
    }

    private static bool ContentEquals(byte[] a, byte[] b)
    {
        try
        {
            using var first = new MemoryStream(a);
            using var second = new MemoryStream(b);
            return Fingerprints.Content(first).Hash == Fingerprints.Content(second).Hash;
        }
        catch (Exception ex) when (ex is FormatException or IOException) { return false; }
    }

    private static string DescribeQuota(FolderQuota? quota)
    {
        if (quota == null) return "The server reports no quota for this mailbox.";
        var parts = new List<string>();
        // RFC 9208 (and RFC 2087 before it) count STORAGE in units of 1024 octets.
        if (quota.StorageLimit is { } limit)
            parts.Add($"{Size((quota.CurrentStorageSize ?? 0) * 1024L)} of {Size(limit * 1024L)} used");
        else if (quota.CurrentStorageSize is { } used)
            parts.Add($"{Size(used * 1024L)} used, no storage limit reported");
        if (quota.MessageLimit is { } messages)
            parts.Add($"{quota.CurrentMessageCount ?? 0:N0} of {messages:N0} messages");
        return parts.Count == 0 ? "The server supports quota but reports no limit for this mailbox." : string.Join("; ", parts);
    }

    private static string Size(long bytes) => bytes switch
    {
        >= 1L << 30 => $"{bytes / (double)(1L << 30):0.##} GB",
        >= 1L << 20 => $"{bytes / (double)(1L << 20):0.#} MB",
        >= 1L << 10 => $"{bytes / (double)(1L << 10):0.#} KB",
        _ => $"{bytes} bytes",
    };

    private static string Describe(MessageFlags flags)
    {
        var names = new List<string>();
        names.Add(flags.HasFlag(MessageFlags.Seen) ? "read" : "unread");
        if (flags.HasFlag(MessageFlags.Flagged)) names.Add("flagged");
        if (flags.HasFlag(MessageFlags.Draft)) names.Add("draft");
        if (flags.HasFlag(MessageFlags.Answered)) names.Add("answered");
        if (flags.HasFlag(MessageFlags.Deleted)) names.Add("marked as deleted");
        return string.Join(", ", names);
    }

    /// <summary>What a server or the network said, without the class names a developer would want.</summary>
    private static string Plain(Exception ex) => ex switch
    {
        ImapCommandException cmd => $"the server answered {cmd.Response.ToString().ToUpperInvariant()}: {Shorten(cmd.ResponseText ?? cmd.Message)}",
        _ => Shorten(ex.Message),
    };

    private static string Shorten(string s) => s.Length > 300 ? s[..300] : s;

    public async ValueTask DisposeAsync()
    {
        await ImapSessions.CloseAsync(_client);
        _client = null;
    }
}
