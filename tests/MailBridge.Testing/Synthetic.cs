using System.Text;
using MailBridge.Core;
using MailBridge.Engine;
using MimeKit;

namespace MailBridge.Testing;

/// <summary>A clock tests move by hand, so settlement windows and intervals are deterministic.</summary>
public sealed class ManualTime : TimeProvider
{
    private DateTimeOffset _now = new(2026, 3, 2, 9, 0, 0, TimeSpan.Zero);
    public override DateTimeOffset GetUtcNow() => _now;
    public void Advance(TimeSpan by) => _now += by;
    public void AdvanceSeconds(double s) => _now += TimeSpan.FromSeconds(s);
}

public static class Mime
{
    private static int _counter;

    /// <summary>Build a small synthetic message. Pass messageId: "" for a message without a Message-ID header.</summary>
    public static byte[] Build(string subject, string from = "alice@old.example", string to = "sales@old.example", string? messageId = null,
        DateTimeOffset? date = null, string body = "Synthetic body.", string? html = null, (string Name, byte[] Data)[]? attachments = null, string? bcc = null)
    {
        var n = Interlocked.Increment(ref _counter);
        var m = new MimeMessage();
        m.From.Add(MailboxAddress.Parse(from));
        m.To.Add(MailboxAddress.Parse(to));
        if (bcc != null) m.Bcc.Add(MailboxAddress.Parse(bcc));
        m.Subject = subject;
        m.Date = date ?? new DateTimeOffset(2026, 2, 1, 10, 0, 0, TimeSpan.Zero).AddMinutes(n);
        var builder = new BodyBuilder { TextBody = body, HtmlBody = html };
        foreach (var (name, data) in attachments ?? []) builder.Attachments.Add(name, data);
        m.Body = builder.ToMessageBody();
        if (messageId == "") m.Headers.Remove(HeaderId.MessageId);
        else m.MessageId = messageId ?? $"synthetic-{n}@old.example";
        using var ms = new MemoryStream();
        // Real mail uses CRLF line endings whatever the platform that runs the tests.
        var format = FormatOptions.Default.Clone();
        format.NewLineFormat = NewLineFormat.Dos;
        m.WriteTo(format, ms);
        var bytes = ms.ToArray();
        if (messageId == "")
        {
            // MimeKit regenerates a Message-ID on write; strip the header line to model mail that truly has none.
            var text = Encoding.Latin1.GetString(bytes);
            var idx = text.IndexOf("Message-Id:", StringComparison.OrdinalIgnoreCase);
            if (idx >= 0) { var end = text.IndexOf("\r\n", idx, StringComparison.Ordinal); text = text.Remove(idx, end + 2 - idx); bytes = Encoding.Latin1.GetBytes(text); }
        }
        return bytes;
    }
}

/// <summary>Counts work in flight and remembers the highest number seen at once.</summary>
public sealed class ConcurrencyMeter
{
    private int _now, _peak;
    public int Peak => Volatile.Read(ref _peak);
    public int Now => Volatile.Read(ref _now);
    public void Reset() => Volatile.Write(ref _peak, Volatile.Read(ref _now));
    public IDisposable Enter()
    {
        var n = Interlocked.Increment(ref _now);
        int seen;
        while (n > (seen = Volatile.Read(ref _peak)) && Interlocked.CompareExchange(ref _peak, n, seen) != seen) { }
        return new Exit(this);
    }
    private sealed class Exit(ConcurrencyMeter meter) : IDisposable
    {
        private int _done;
        public void Dispose() { if (Interlocked.Exchange(ref _done, 1) == 0) Interlocked.Decrement(ref meter._now); }
    }
}

/// <summary>
/// Holds work in flight until a test lets it through, so that what runs at once can be observed exactly instead
/// of being guessed from timings: a number of callers at a time with <see cref="Release"/>, or everyone from
/// then on with <see cref="Open"/>.
/// </summary>
public sealed class Hold
{
    private readonly SemaphoreSlim _gate = new(0);
    private volatile bool _open;
    public Task WaitAsync(CancellationToken ct) => _open ? Task.CompletedTask : _gate.WaitAsync(ct);
    public void Release(int callers = 1) => _gate.Release(callers);
    public void Open() { _open = true; _gate.Release(1_000_000); }
}

public sealed class SynItem
{
    public required string Id { get; init; }
    public required byte[] Data { get; init; }
    public MailFlags Flags { get; set; }
    public DateTimeOffset Received { get; init; }
    /// <summary>Provider identity that survives moves (models a MAPI search key). Null models plain IMAP.</summary>
    public string? StrongId { get; init; }
    /// <summary>Models a headers-only item whose body the mail client has not downloaded yet.</summary>
    public bool BodyPending { get; set; }
    /// <summary>What the connector noticed about this message while converting it (an attachment it could not read…).</summary>
    public List<string> FidelityNotes { get; } = [];
}

public sealed class SynFolder
{
    public required string Id { get; init; }
    public string Path { get; set; } = "";
    public SpecialFolder Special { get; set; }
    public string Epoch { get; set; } = "1";
    public List<SynItem> Items { get; } = [];
    public bool IncompleteListing { get; set; }
    /// <summary>Listing this one folder fails (no permission any more, a damaged folder) while the account itself is fine.</summary>
    public bool FailListing { get; set; }
    /// <summary>Listing this one folder throws the exception made here (a protocol error or time-out that concerns this folder only).</summary>
    public Func<Exception>? ListError { get; set; }
    /// <summary>How many times listing the folder was attempted and failed because of <see cref="FailListing"/>.</summary>
    public int FailedListings { get; internal set; }
    /// <summary>Hidden from folder discovery (permission loss).</summary>
    public bool Hidden { get; set; }
    /// <summary>False models a folder that holds no mail: a calendar folder, an IMAP container that cannot be selected.</summary>
    public bool Selectable { get; set; } = true;
    /// <summary>How many times the folder's items were listed.</summary>
    public int Listings { get; internal set; }
    /// <summary>Listings of this folder in flight; more than one at once means two scans overlapped.</summary>
    public ConcurrencyMeter ListingsInFlight { get; } = new();
}

/// <summary>
/// In-memory mail store that plays the role of the user's existing account. Tests act on it the way a
/// user or mail client would (deliver, move, copy, delete, rename) and MailBridge only ever reads it.
/// </summary>
public sealed class SyntheticStore
{
    private int _next = 1;
    private int _folderNext = 1;
    public Lock Gate { get; } = new();
    public List<SynFolder> Folders { get; } = [];
    public bool Unavailable { get; set; }
    public bool AuthFailure { get; set; }
    public bool StableFolderIds { get; set; } = true;
    public bool StrongIds { get; set; }
    public bool DisappearanceMeaningful { get; set; } = true;
    public int FetchCount { get; private set; }
    public int WritesAttempted => 0;   // there is deliberately no write path
    /// <summary>Message fetches in flight, to observe how many the engine runs at once against this account.</summary>
    public ConcurrencyMeter Fetches { get; } = new();
    /// <summary>Makes every message fetch take this long, so concurrent fetches overlap observably.</summary>
    public TimeSpan FetchDelay { get; set; }
    /// <summary>When set, every message fetch waits here, counted as in flight, until the test lets it through.</summary>
    public Hold? FetchHold { get; set; }
    /// <summary>Called (outside the store's lock) each time metadata for a page of items has been read: folder path and page size.</summary>
    public Action<string, int>? MetadataPageRead { get; set; }
    /// <summary>
    /// When set, every message is handed over as a conversion (not original bytes) with this account-wide
    /// explanation of how it was produced: a source read through Outlook whose own converter cannot be used.
    /// </summary>
    public string? ConversionNote { get; set; }
    /// <summary>Calls to list the folders of the account.</summary>
    public int Discoveries { get; internal set; }
    /// <summary>Folder paths in the order their items were listed.</summary>
    public List<string> ListingLog { get; } = [];
    public event Action<string?>? Changed;

    private TaskCompletionSource? _holdNextListing;
    /// <summary>Completes when a listing armed with <see cref="HoldNextListing"/> has taken its snapshot and is being held back.</summary>
    public TaskCompletionSource ListingHeld { get; private set; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    /// <summary>
    /// The next item listing takes its snapshot and then does not return until the returned source is completed:
    /// a slow reply, during which the folder can change.
    /// </summary>
    public TaskCompletionSource HoldNextListing()
    {
        ListingHeld = new(TaskCreationOptions.RunContinuationsAsynchronously);
        return _holdNextListing = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    }
    internal TaskCompletionSource? TakeListingHold() => Interlocked.Exchange(ref _holdNextListing, null);

    /// <summary>Raise the change notification a mail client or server would send for the folder.</summary>
    public void Notify(string path) => Changed?.Invoke(Folder(path).Id);

    public SynFolder Folder(string path)
    {
        lock (Gate)
        {
            var f = Folders.FirstOrDefault(x => x.Path.Equals(path, StringComparison.OrdinalIgnoreCase));
            if (f != null) return f;
            f = new SynFolder { Id = StableFolderIds ? "F" + _folderNext++ : path, Path = path };
            if (path.Equals("Inbox", StringComparison.OrdinalIgnoreCase)) f.Special = SpecialFolder.Inbox;
            if (path.Equals("Sent Items", StringComparison.OrdinalIgnoreCase)) f.Special = SpecialFolder.Sent;
            if (path.Equals("Deleted Items", StringComparison.OrdinalIgnoreCase)) f.Special = SpecialFolder.Deleted;
            Folders.Add(f);
            return f;
        }
    }

    public SynItem Deliver(string path, byte[] mime, MailFlags flags = MailFlags.None, DateTimeOffset? received = null, bool notify = false)
    {
        lock (Gate)
        {
            var f = Folder(path);
            var item = new SynItem { Id = (_next++).ToString(), Data = mime, Flags = flags, Received = received ?? new DateTimeOffset(2026, 2, 1, 10, 0, 0, TimeSpan.Zero).AddMinutes(_next), StrongId = StrongIds ? Guid.NewGuid().ToString("N") : null };
            f.Items.Add(item);
            if (notify) Changed?.Invoke(f.Id);
            return item;
        }
    }

    /// <summary>User drags a message to another folder. Like IMAP and MAPI, the item gets a new identifier there.</summary>
    public SynItem Move(string fromPath, SynItem item, string toPath)
    {
        lock (Gate)
        {
            if (!Folder(fromPath).Items.Remove(item)) throw new InvalidOperationException("item not in folder");
            var moved = new SynItem { Id = (_next++).ToString(), Data = item.Data, Flags = item.Flags, Received = item.Received, StrongId = item.StrongId };
            Folder(toPath).Items.Add(moved);
            return moved;
        }
    }

    public SynItem Copy(SynItem item, string toPath)
    {
        lock (Gate)
        {
            var copy = new SynItem { Id = (_next++).ToString(), Data = item.Data, Flags = item.Flags, Received = item.Received, StrongId = item.StrongId };
            Folder(toPath).Items.Add(copy);
            return copy;
        }
    }

    public void Delete(string path, SynItem item) { lock (Gate) Folder(path).Items.Remove(item); }

    public void Rename(string path, string newPath)
    {
        lock (Gate)
            foreach (var f in Folders.Where(f => f.Path.Equals(path, StringComparison.OrdinalIgnoreCase) || f.Path.StartsWith(path + "/", StringComparison.OrdinalIgnoreCase)).ToList())
            {
                f.Path = newPath + f.Path[path.Length..];
                if (!StableFolderIds) throw new InvalidOperationException("rename without stable ids is modelled as delete + create");
            }
    }

    public void ResetEpoch(string path)
    {
        lock (Gate)
        {
            var f = Folder(path);
            f.Epoch = (int.Parse(f.Epoch) + 1).ToString();
            var items = f.Items.ToList();
            f.Items.Clear();
            foreach (var i in items) f.Items.Add(new SynItem { Id = (_next++).ToString(), Data = i.Data, Flags = i.Flags, Received = i.Received, StrongId = i.StrongId });
        }
    }

    internal void CountFetch() => FetchCount++;
}

public sealed class SyntheticSource(SyntheticStore store, SourceKind kind = SourceKind.Synthetic) : ISourceConnector, IChangeTokenProvider
{
    public SourceKind Kind => kind;
    public SourceCapabilities Capabilities => new() { StableFolderIds = store.StableFolderIds, PushHints = true, DisappearanceIsMeaningful = store.DisappearanceMeaningful };
    public event Action<string?>? ChangeHint { add => store.Changed += value; remove => store.Changed -= value; }

    private void Guard()
    {
        if (store.AuthFailure) throw new AuthenticationRequiredException("synthetic: credentials rejected");
        if (store.Unavailable) throw new ProviderUnavailableException("synthetic: store disconnected");
    }

    private SynFolder Find(string id) => store.Folders.FirstOrDefault(f => f.Id == id && !f.Hidden) ?? throw new ProviderUnavailableException($"synthetic: folder {id} cannot be opened");

    public Task<ConnectionTestResult> TestAsync(CancellationToken ct) { Guard(); return Task.FromResult(new ConnectionTestResult(true, "ok", [])); }

    public Task<IReadOnlyList<SourceFolderInfo>> ListFoldersAsync(CancellationToken ct)
    {
        Guard();
        lock (store.Gate)
        {
            store.Discoveries++;
            return Task.FromResult<IReadOnlyList<SourceFolderInfo>>(store.Folders.Where(f => !f.Hidden)
                .Select(f => new SourceFolderInfo { FolderId = f.Id, Path = f.Path, Special = f.Special, Selectable = f.Selectable, ItemCountHint = f.Items.Count }).ToList());
        }
    }

    public Task<string?> GetChangeTokenAsync(string folderId, CancellationToken ct)
    {
        Guard();
        lock (store.Gate) { var f = Find(folderId); return Task.FromResult<string?>($"{f.Epoch}:{f.Items.Count}:{(f.Items.Count == 0 ? "" : f.Items.Max(i => int.Parse(i.Id)).ToString())}:{string.Join(',', f.Items.Select(i => (int)i.Flags)).GetHashCode()}"); }
    }

    public async Task<FolderListing> ListItemsAsync(string folderId, CancellationToken ct)
    {
        Guard();
        FolderListing listing;
        SynFolder folder;
        lock (store.Gate)
        {
            folder = Find(folderId);
            if (folder.ListError is { } make) { folder.FailedListings++; throw make(); }
            if (folder.FailListing)
            {
                folder.FailedListings++;
                throw new IOException("synthetic: this folder cannot be opened");
            }
            folder.Listings++;
            store.ListingLog.Add(folder.Path);
            var items = folder.IncompleteListing ? folder.Items.Take(folder.Items.Count / 2) : folder.Items;
            listing = new FolderListing { Epoch = folder.Epoch, Items = items.ToDictionary(i => i.Id, i => i.Flags), Complete = !folder.IncompleteListing, IncompleteReason = folder.IncompleteListing ? "synthetic partial listing" : null };
        }
        using var inFlight = folder.ListingsInFlight.Enter();
        // The snapshot above is what the server saw. A held listing models a reply that arrives late.
        if (store.TakeListingHold() is { } hold)
        {
            store.ListingHeld.TrySetResult();
            await hold.Task.WaitAsync(ct);
        }
        return listing;
    }

    public Task<IReadOnlyList<SourceItemMeta>> FetchMetadataAsync(string folderId, IReadOnlyCollection<string> itemIds, CancellationToken ct)
    {
        Guard();
        List<SourceItemMeta> list;
        string path;
        lock (store.Gate)
        {
            var f = Find(folderId);
            path = f.Path;
            var wanted = itemIds.ToHashSet();
            list = new List<SourceItemMeta>();
            foreach (var i in f.Items.Where(i => wanted.Contains(i.Id)))
            {
                using var ms = new MemoryStream(i.Data);
                var (fp, mid, date, subject) = Fingerprints.HeaderFromStream(ms);
                var (key, strong) = Fingerprints.Correlation(i.StrongId, mid, fp, i.Data.Length);
                list.Add(new SourceItemMeta { ItemId = i.Id, CorrelationKey = key, CorrelationStrong = strong, HeaderFingerprint = fp, MessageId = mid, Size = i.Data.Length, ReceivedDate = i.Received, HeaderDate = date, Flags = i.Flags, Subject = subject });
            }
        }
        store.MetadataPageRead?.Invoke(path, itemIds.Count);
        return Task.FromResult<IReadOnlyList<SourceItemMeta>>(list);
    }

    public async Task<FetchedMessage?> FetchMimeAsync(string folderId, string itemId, CancellationToken ct)
    {
        Guard();
        using var inFlight = store.Fetches.Enter();
        if (store.FetchDelay > TimeSpan.Zero) await Task.Delay(store.FetchDelay, ct);
        if (store.FetchHold is { } hold) await hold.WaitAsync(ct);
        lock (store.Gate)
        {
            store.CountFetch();
            var item = Find(folderId).Items.FirstOrDefault(i => i.Id == itemId);
            if (item is { BodyPending: true }) throw new ItemNotReadyException("The message has only been downloaded as headers so far.");
            if (item == null) return null;
            return new FetchedMessage
            {
                Mime = new MemoryStream(item.Data, writable: false),
                FidelityNotes = [.. item.FidelityNotes],
                ConversionNote = store.ConversionNote,
                OriginalBytes = store.ConversionNote == null && item.FidelityNotes.Count == 0,
            };
        }
    }

    public Task SubscribeAsync(IReadOnlyCollection<string> folderIds, CancellationToken ct) => Task.CompletedTask;
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}

public sealed class SynMessage
{
    public uint Uid { get; init; }
    public required byte[] Data { get; init; }
    public MailFlags Flags { get; set; }
    public DateTimeOffset InternalDate { get; init; }
}

public sealed class SynMailboxFolder
{
    public string Path { get; init; } = "";
    public uint UidValidity { get; set; } = 1000;
    public uint UidNext { get; set; } = 1;
    public List<SynMessage> Messages { get; } = [];
}

/// <summary>
/// What happens to the next write. FailBefore / HangBefore: the command never reaches the server (connection
/// lost, or the process dies after journalling and before sending). FailAfter / HangAfter: the server carried it
/// out but the answer never arrives.
/// </summary>
public enum Fault { None, FailBefore, FailAfter, HangAfter, Throttle, Quota, Auth, HangBefore }

/// <summary>
/// In-memory mailbox with IMAP semantics (UIDVALIDITY, UIDNEXT, APPENDUID/COPYUID optional, UID MOVE optional)
/// and switchable faults at each side of a write, to prove reconcile-before-retry.
/// </summary>
public sealed class SyntheticMailbox
{
    public Lock Gate { get; } = new();
    public Dictionary<string, SynMailboxFolder> Folders { get; } = new(StringComparer.OrdinalIgnoreCase);
    public bool UidPlus { get; set; } = true;
    public bool SupportsMove { get; set; } = true;
    public bool Unavailable { get; set; }
    public bool AuthFailure { get; set; }
    public Fault NextAppend { get; set; }
    public Fault NextMove { get; set; }
    private int _appendCalls, _moveCalls, _indexFetches, _folderLooks;
    /// <summary>Counted exactly, however many writes run at once.</summary>
    public int AppendCalls => Volatile.Read(ref _appendCalls);
    public int MoveCalls => Volatile.Read(ref _moveCalls);
    /// <summary>Times a folder was opened and its messages read into the index (the expensive look).</summary>
    public int IndexFetches => Volatile.Read(ref _indexFetches);
    /// <summary>Times the state of a folder was asked for (the cheap look made before every write).</summary>
    public int FolderLooks => Volatile.Read(ref _folderLooks);
    internal void CountIndexFetch() => Interlocked.Increment(ref _indexFetches);
    internal void CountFolderLook() => Interlocked.Increment(ref _folderLooks);
    public int FlagCalls { get; internal set; }
    public int FoldersCreated { get; internal set; }
    /// <summary>Writes in flight against this mailbox. Mailboxes of one tenant share a meter (see <see cref="TenantWrites"/>).</summary>
    public ConcurrencyMeter Writes { get; } = new();
    /// <summary>Writes in flight across every mailbox of the tenant this mailbox belongs to.</summary>
    public ConcurrencyMeter TenantWrites { get; set; } = new();
    /// <summary>Makes every write take this long, so concurrent writes overlap observably.</summary>
    public TimeSpan WriteDelay { get; set; }
    /// <summary>When set, every write waits here, counted as in flight, until the test lets it through.</summary>
    public Hold? WriteHold { get; set; }
    /// <summary>
    /// Called, outside the mailbox's lock, whenever something is about to be read from the mailbox, with the name
    /// of the read (GetFolder, EnsureFolder, FetchIndex, ListUids, FetchMime, FetchOne). A test uses it to change the world
    /// between a read and the write that would follow it.
    /// </summary>
    public Action<string>? BeforeRead { get; set; }
    /// <summary>
    /// Models a server whose folder counters (the answer to STATUS) have not caught up with the folder: the next
    /// identifier and the message count it reports trail the truth by this many messages. What is read from the
    /// folder itself is always the truth.
    /// </summary>
    public int StatusLagsBy { get; set; }
    /// <summary>The recoverable Deleted Items folder as the server identifies it; null models a server that does not say which folder it is.</summary>
    public string? DeletedItemsPath { get; set; } = "Deleted Items";
    public TaskCompletionSource Hang { get; private set; } = new();
    public TaskCompletionSource HangReached { get; private set; } = new();

    public SyntheticMailbox() { Ensure("INBOX"); Ensure("Deleted Items"); }

    public SynMailboxFolder Ensure(string path)
    {
        lock (Gate)
        {
            if (Folders.TryGetValue(path, out var f)) return f;
            return Folders[path] = new SynMailboxFolder { Path = path, UidValidity = (uint)(1000 + Folders.Count) };
        }
    }

    /// <summary>Mail that exists independently of MailBridge (pre-existing or delivered by the user).</summary>
    public SynMessage UserAdd(string path, byte[] data, DateTimeOffset? internalDate = null)
    {
        lock (Gate)
        {
            var f = Ensure(path);
            var m = new SynMessage { Uid = f.UidNext++, Data = data, InternalDate = internalDate ?? DateTimeOffset.UnixEpoch.AddYears(55) };
            f.Messages.Add(m);
            return m;
        }
    }

    public void UserMove(string from, uint uid, string to)
    {
        lock (Gate)
        {
            var src = Folders[from];
            var m = src.Messages.First(x => x.Uid == uid);
            src.Messages.Remove(m);
            var dst = Ensure(to);
            dst.Messages.Add(new SynMessage { Uid = dst.UidNext++, Data = m.Data, Flags = m.Flags, InternalDate = m.InternalDate });
        }
    }

    public void UserDelete(string path, uint uid) { lock (Gate) Folders[path].Messages.RemoveAll(m => m.Uid == uid); }

    /// <summary>
    /// Another message takes the place of one, under the same identifiers: what a restore from a backup or a
    /// repair tool can leave behind. The folder's UIDVALIDITY does not change, so only the content tells.
    /// </summary>
    public void UserReplace(string path, uint uid, byte[] data)
    {
        lock (Gate)
        {
            var messages = Folders[path].Messages;
            var at = messages.FindIndex(m => m.Uid == uid);
            messages[at] = new SynMessage { Uid = uid, Data = data, Flags = messages[at].Flags, InternalDate = messages[at].InternalDate };
        }
    }

    public void ResetUidValidity(string path)
    {
        lock (Gate)
        {
            var f = Folders[path];
            f.UidValidity += 5000;
            var old = f.Messages.ToList();
            f.Messages.Clear();
            f.UidNext = 1;
            foreach (var m in old) f.Messages.Add(new SynMessage { Uid = f.UidNext++, Data = m.Data, Flags = m.Flags, InternalDate = m.InternalDate });
        }
    }

    public int Count(string path) { lock (Gate) return Folders.TryGetValue(path, out var f) ? f.Messages.Count : 0; }
    public IReadOnlyList<string> Subjects(string path)
    {
        lock (Gate)
            return Folders.TryGetValue(path, out var f) ? f.Messages.Select(SubjectOf).Order().ToList() : [];
    }
    private static string SubjectOf(SynMessage m)
    {
        try { return MimeMessage.Load(new MemoryStream(m.Data)).Subject ?? ""; }
        catch (FormatException) { return "(unparseable)"; }
    }
    public int Total { get { lock (Gate) return Folders.Values.Sum(f => f.Messages.Count); } }

    internal void CountAppend() => Interlocked.Increment(ref _appendCalls);
    internal void CountMove() => Interlocked.Increment(ref _moveCalls);
    public void ResetHang() { Hang = new(); HangReached = new(); }
}

public sealed class SyntheticDestination(SyntheticMailbox box) : IDestinationMailbox
{
    private void Guard()
    {
        if (box.AuthFailure) throw new AuthenticationRequiredException("synthetic: token expired");
        if (box.Unavailable) throw new ProviderUnavailableException("synthetic: IMAP blocked or offline");
    }

    public Task<DestinationCapabilities> ConnectAsync(CancellationToken ct)
    {
        Guard();
        return Task.FromResult(new DestinationCapabilities { UidPlus = box.UidPlus, Move = box.SupportsMove, SpecialUse = true, ServerDescription = "synthetic" });
    }

    public Task<IReadOnlyList<DestFolderInfo>> ListFoldersAsync(CancellationToken ct)
    {
        Guard();
        lock (box.Gate) return Task.FromResult<IReadOnlyList<DestFolderInfo>>(box.Folders.Keys.Select(p => new DestFolderInfo(p, SpecialFolder.None, true)).ToList());
    }

    // The counters a STATUS would report. With StatusLagsBy they trail what is really in the folder.
    private DestFolderState State(SynMailboxFolder f, bool created) =>
        new(f.Path, f.UidValidity, (uint)Math.Max(1, (long)f.UidNext - box.StatusLagsBy), Math.Max(0, f.Messages.Count - box.StatusLagsBy), created);

    public Task<DestFolderState?> GetFolderAsync(string path, CancellationToken ct)
    {
        Guard();
        box.CountFolderLook();
        box.BeforeRead?.Invoke("GetFolder");
        lock (box.Gate) return Task.FromResult(box.Folders.TryGetValue(path, out var f) ? State(f, false) : null);
    }

    public Task<DestFolderState> EnsureFolderAsync(string path, CancellationToken ct)
    {
        Guard();
        box.CountFolderLook();
        box.BeforeRead?.Invoke("EnsureFolder");
        lock (box.Gate)
        {
            var existed = box.Folders.ContainsKey(path);
            if (!existed) box.FoldersCreated++;
            return Task.FromResult(State(box.Ensure(path), !existed));
        }
    }

    private async Task<bool> ApplyFaultBeforeAsync(Fault fault, CancellationToken ct)
    {
        switch (fault)
        {
            case Fault.HangBefore:
                // Nothing is sent: the caller is stopped while it waits (a process kill after the journal was written).
                box.HangReached.TrySetResult();
                await box.Hang.Task.WaitAsync(ct);
                throw new IOException("synthetic: connection lost before the command was sent");
            case Fault.FailBefore: throw new IOException("synthetic: connection lost before the command was sent");
            case Fault.Throttle: throw new ThrottledException("synthetic: slow down", TimeSpan.FromSeconds(20));
            case Fault.Quota: throw new QuotaExceededException("synthetic: mailbox full");
            case Fault.Auth: throw new AuthenticationRequiredException("synthetic: token expired");
        }
        await Task.CompletedTask;
        return true;
    }

    private async Task ApplyFaultAfterAsync(Fault fault, CancellationToken ct)
    {
        if (fault == Fault.FailAfter) throw new IOException("synthetic: connection lost before the response arrived");
        if (fault == Fault.HangAfter)
        {
            box.HangReached.TrySetResult();
            await box.Hang.Task.WaitAsync(ct);
        }
    }

    public async Task<AppendResult> AppendAsync(string path, Stream mime, MailFlags flags, DateTimeOffset internalDate, CancellationToken ct)
    {
        Guard();
        box.CountAppend();
        var fault = box.NextAppend;
        box.NextAppend = Fault.None;
        using var write = box.Writes.Enter();
        using var tenantWrite = box.TenantWrites.Enter();
        if (box.WriteDelay > TimeSpan.Zero) await Task.Delay(box.WriteDelay, ct);
        if (box.WriteHold is { } hold) await hold.WaitAsync(ct);
        await ApplyFaultBeforeAsync(fault, ct);
        using var ms = new MemoryStream();
        await mime.CopyToAsync(ms, ct);
        uint uid, validity;
        lock (box.Gate)
        {
            var f = box.Folders[path];
            uid = f.UidNext++;
            validity = f.UidValidity;
            f.Messages.Add(new SynMessage { Uid = uid, Data = ms.ToArray(), Flags = flags, InternalDate = internalDate });
        }
        await ApplyFaultAfterAsync(fault, ct);
        return new AppendResult(validity, box.UidPlus ? uid : null);
    }

    public async Task<MoveResult> MoveAsync(string fromPath, uint uid, string toPath, CancellationToken ct)
    {
        Guard();
        if (!box.SupportsMove) throw new MoveNotSupportedException();
        box.CountMove();
        var fault = box.NextMove;
        box.NextMove = Fault.None;
        using var write = box.Writes.Enter();
        using var tenantWrite = box.TenantWrites.Enter();
        if (box.WriteDelay > TimeSpan.Zero) await Task.Delay(box.WriteDelay, ct);
        if (box.WriteHold is { } hold) await hold.WaitAsync(ct);
        await ApplyFaultBeforeAsync(fault, ct);
        uint newUid, validity;
        lock (box.Gate)
        {
            var src = box.Folders[fromPath];
            var m = src.Messages.FirstOrDefault(x => x.Uid == uid) ?? throw new IOException("synthetic: no such UID");
            src.Messages.Remove(m);
            var dst = box.Folders[toPath];
            newUid = dst.UidNext++;
            validity = dst.UidValidity;
            dst.Messages.Add(new SynMessage { Uid = newUid, Data = m.Data, Flags = m.Flags, InternalDate = m.InternalDate });
        }
        await ApplyFaultAfterAsync(fault, ct);
        return new MoveResult(validity, box.UidPlus ? newUid : null);
    }

    private static DestItemMeta Meta(SynMessage m)
    {
        using var ms = new MemoryStream(m.Data);
        var (fp, mid, _, _) = Fingerprints.HeaderFromStream(ms);
        return new DestItemMeta { Uid = m.Uid, HeaderFingerprint = fp, MessageId = mid, Size = m.Data.Length, InternalDate = m.InternalDate, Flags = m.Flags };
    }

    public Task<IReadOnlyList<DestItemMeta>> FetchIndexAsync(string path, uint minUid, CancellationToken ct)
    {
        Guard();
        box.CountIndexFetch();
        box.BeforeRead?.Invoke("FetchIndex");
        lock (box.Gate) return Task.FromResult<IReadOnlyList<DestItemMeta>>(box.Folders[path].Messages.Where(m => m.Uid >= minUid).Select(Meta).ToList());
    }

    public Task<IReadOnlyList<uint>> ListUidsAsync(string path, CancellationToken ct)
    {
        Guard();
        box.BeforeRead?.Invoke("ListUids");
        lock (box.Gate) return Task.FromResult<IReadOnlyList<uint>>(box.Folders.TryGetValue(path, out var f) ? f.Messages.Select(m => m.Uid).ToList() : []);
    }

    public Task<Stream?> FetchMimeAsync(string path, uint uid, CancellationToken ct)
    {
        Guard();
        box.BeforeRead?.Invoke("FetchMime");
        lock (box.Gate)
        {
            var m = box.Folders.TryGetValue(path, out var f) ? f.Messages.FirstOrDefault(x => x.Uid == uid) : null;
            return Task.FromResult<Stream?>(m == null ? null : new MemoryStream(m.Data, writable: false));
        }
    }

    public Task<DestItemMeta?> FetchOneAsync(string path, uint uid, CancellationToken ct)
    {
        Guard();
        box.BeforeRead?.Invoke("FetchOne");
        lock (box.Gate)
        {
            var m = box.Folders.TryGetValue(path, out var f) ? f.Messages.FirstOrDefault(x => x.Uid == uid) : null;
            return Task.FromResult(m == null ? null : Meta(m));
        }
    }

    public Task SetFlagsAsync(string path, uint uid, MailFlags flags, MailFlags mask, CancellationToken ct)
    {
        Guard();
        lock (box.Gate)
        {
            box.FlagCalls++;
            var m = box.Folders[path].Messages.FirstOrDefault(x => x.Uid == uid);
            if (m != null) m.Flags = (m.Flags & ~mask) | (flags & mask);
        }
        return Task.CompletedTask;
    }

    public Task<string?> GetDeletedItemsPathAsync(CancellationToken ct) => Task.FromResult(box.DeletedItemsPath);
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}
