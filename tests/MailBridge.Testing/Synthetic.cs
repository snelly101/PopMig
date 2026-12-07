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
}

public sealed class SynFolder
{
    public required string Id { get; init; }
    public string Path { get; set; } = "";
    public SpecialFolder Special { get; set; }
    public string Epoch { get; set; } = "1";
    public List<SynItem> Items { get; } = [];
    public bool IncompleteListing { get; set; }
    /// <summary>Hidden from folder discovery (permission loss).</summary>
    public bool Hidden { get; set; }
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
    public event Action<string?>? Changed;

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
            return Task.FromResult<IReadOnlyList<SourceFolderInfo>>(store.Folders.Where(f => !f.Hidden).Select(f => new SourceFolderInfo { FolderId = f.Id, Path = f.Path, Special = f.Special, ItemCountHint = f.Items.Count }).ToList());
    }

    public Task<string?> GetChangeTokenAsync(string folderId, CancellationToken ct)
    {
        Guard();
        lock (store.Gate) { var f = Find(folderId); return Task.FromResult<string?>($"{f.Epoch}:{f.Items.Count}:{(f.Items.Count == 0 ? "" : f.Items.Max(i => int.Parse(i.Id)).ToString())}:{string.Join(',', f.Items.Select(i => (int)i.Flags)).GetHashCode()}"); }
    }

    public Task<FolderListing> ListItemsAsync(string folderId, CancellationToken ct)
    {
        Guard();
        lock (store.Gate)
        {
            var f = Find(folderId);
            var items = f.IncompleteListing ? f.Items.Take(f.Items.Count / 2) : f.Items;
            return Task.FromResult(new FolderListing { Epoch = f.Epoch, Items = items.ToDictionary(i => i.Id, i => i.Flags), Complete = !f.IncompleteListing, IncompleteReason = f.IncompleteListing ? "synthetic partial listing" : null });
        }
    }

    public Task<IReadOnlyList<SourceItemMeta>> FetchMetadataAsync(string folderId, IReadOnlyCollection<string> itemIds, CancellationToken ct)
    {
        Guard();
        lock (store.Gate)
        {
            var f = Find(folderId);
            var wanted = itemIds.ToHashSet();
            var list = new List<SourceItemMeta>();
            foreach (var i in f.Items.Where(i => wanted.Contains(i.Id)))
            {
                using var ms = new MemoryStream(i.Data);
                var (fp, mid, date, subject) = Fingerprints.HeaderFromStream(ms);
                var (key, strong) = Fingerprints.Correlation(i.StrongId, mid, fp, i.Data.Length);
                list.Add(new SourceItemMeta { ItemId = i.Id, CorrelationKey = key, CorrelationStrong = strong, HeaderFingerprint = fp, MessageId = mid, Size = i.Data.Length, ReceivedDate = i.Received, HeaderDate = date, Flags = i.Flags, Subject = subject });
            }
            return Task.FromResult<IReadOnlyList<SourceItemMeta>>(list);
        }
    }

    public Task<FetchedMessage?> FetchMimeAsync(string folderId, string itemId, CancellationToken ct)
    {
        Guard();
        lock (store.Gate)
        {
            store.CountFetch();
            var item = Find(folderId).Items.FirstOrDefault(i => i.Id == itemId);
            if (item is { BodyPending: true }) throw new ItemNotReadyException("The message has only been downloaded as headers so far.");
            return Task.FromResult(item == null ? null : new FetchedMessage { Mime = new MemoryStream(item.Data, writable: false) });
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

public enum Fault { None, FailBefore, FailAfter, HangAfter, Throttle, Quota, Auth }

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
    public int AppendCalls { get; private set; }
    public int MoveCalls { get; private set; }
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

    internal void CountAppend() => AppendCalls++;
    internal void CountMove() => MoveCalls++;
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

    private static DestFolderState State(SynMailboxFolder f, bool created) => new(f.Path, f.UidValidity, f.UidNext, f.Messages.Count, created);

    public Task<DestFolderState?> GetFolderAsync(string path, CancellationToken ct)
    {
        Guard();
        lock (box.Gate) return Task.FromResult(box.Folders.TryGetValue(path, out var f) ? State(f, false) : null);
    }

    public Task<DestFolderState> EnsureFolderAsync(string path, CancellationToken ct)
    {
        Guard();
        lock (box.Gate)
        {
            var existed = box.Folders.ContainsKey(path);
            return Task.FromResult(State(box.Ensure(path), !existed));
        }
    }

    private async Task<bool> ApplyFaultBeforeAsync(Fault fault)
    {
        switch (fault)
        {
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
        await ApplyFaultBeforeAsync(fault);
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
        await ApplyFaultBeforeAsync(fault);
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
        lock (box.Gate) return Task.FromResult<IReadOnlyList<DestItemMeta>>(box.Folders[path].Messages.Where(m => m.Uid >= minUid).Select(Meta).ToList());
    }

    public Task<IReadOnlyList<uint>> ListUidsAsync(string path, CancellationToken ct)
    {
        Guard();
        lock (box.Gate) return Task.FromResult<IReadOnlyList<uint>>(box.Folders.TryGetValue(path, out var f) ? f.Messages.Select(m => m.Uid).ToList() : []);
    }

    public Task<Stream?> FetchMimeAsync(string path, uint uid, CancellationToken ct)
    {
        Guard();
        lock (box.Gate)
        {
            var m = box.Folders.TryGetValue(path, out var f) ? f.Messages.FirstOrDefault(x => x.Uid == uid) : null;
            return Task.FromResult<Stream?>(m == null ? null : new MemoryStream(m.Data, writable: false));
        }
    }

    public Task<DestItemMeta?> FetchOneAsync(string path, uint uid, CancellationToken ct)
    {
        Guard();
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
            var m = box.Folders[path].Messages.FirstOrDefault(x => x.Uid == uid);
            if (m != null) m.Flags = (m.Flags & ~mask) | (flags & mask);
        }
        return Task.CompletedTask;
    }

    public Task<string?> GetDeletedItemsPathAsync(CancellationToken ct) => Task.FromResult<string?>("Deleted Items");
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}
