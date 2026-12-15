using System.Collections.Concurrent;
using System.Text;
using System.Threading.Channels;
using MailBridge.Connectors.Outlook;
using MailBridge.Outlook.Protocol;

namespace MailBridge.Outlook.Tests;

/// <summary>One direction of an in-memory pipe. Completing it gives the reader end-of-stream, like a closed process pipe.</summary>
public sealed class PipeStream : Stream
{
    private readonly Channel<byte[]> _channel = Channel.CreateUnbounded<byte[]>();
    private byte[]? _current;
    private int _offset;

    public void Complete() => _channel.Writer.TryComplete();

    public override void Write(byte[] buffer, int offset, int count)
    {
        if (!_channel.Writer.TryWrite(buffer.AsSpan(offset, count).ToArray())) throw new IOException("The pipe is closed.");
    }

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        while (_current == null || _offset >= _current.Length)
        {
            if (!await _channel.Reader.WaitToReadAsync(cancellationToken).ConfigureAwait(false)) return 0;
            if (_channel.Reader.TryRead(out var next)) { _current = next; _offset = 0; }
        }
        var n = Math.Min(buffer.Length, _current.Length - _offset);
        _current.AsMemory(_offset, n).CopyTo(buffer);
        _offset += n;
        return n;
    }

    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) => ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();
    public override int Read(byte[] buffer, int offset, int count) => ReadAsync(buffer.AsMemory(offset, count)).AsTask().GetAwaiter().GetResult();
    public override void Flush() { }
    protected override void Dispose(bool disposing) { Complete(); base.Dispose(disposing); }
    public override bool CanRead => true;
    public override bool CanSeek => false;
    public override bool CanWrite => true;
    public override long Length => throw new NotSupportedException();
    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
}

public sealed class FakeItem
{
    public required string Id { get; init; }
    public int Flags { get; set; }
    public ItemMetaDto? Meta { get; set; }
    public byte[] Mime { get; set; } = Encoding.ASCII.GetBytes("Subject: synthetic\r\nMessage-ID: <1@old.example>\r\n\r\nBody\r\n");
    public bool HeaderOnly { get; set; }
    public bool Native { get; set; } = true;
    /// <summary>Why Outlook's converter cannot be used for any message (the helper's ConversionDetail).</summary>
    public string? ConversionDetail { get; set; }
    public List<string> Notes { get; set; } = [];
}

public enum Behaviour { Answer, Drop, Crash }

/// <summary>
/// A stand-in for MailBridge.OutlookHelper.exe: speaks the JSON-lines protocol over in-memory pipes and serves a
/// synthetic store. Every "process" it starts can be crashed, made silent or made slow by the test.
/// </summary>
public sealed class FakeHelper : IHelperLauncher
{
    public string Description => "fake helper";
    public string StoreId { get; set; } = "STORE-1";
    public string Profile { get; set; } = "Outlook";
    public bool OutlookRunning { get; set; } = true;
    public bool ConverterAvailable { get; set; } = true;
    public int ProtocolVersion { get; set; } = OutlookProtocol.Version;
    public bool FailToStart { get; set; }
    public int ListPageSize { get; set; } = 1000;
    public string? IncompleteReason { get; set; }
    public string? DefaultProfile { get; set; }
    public List<string> StoreListWarnings { get; } = [];
    public List<string> FolderListWarnings { get; } = [];
    /// <summary>The helper converts the message and writes the file, but its answer never reaches the agent.</summary>
    public bool FetchWritesButNeverAnswers { get; set; }
    /// <summary>How many converted messages the helper has written to disk.</summary>
    public int FilesWritten;
    public List<StoreDto> Stores { get; } = [];
    public List<FolderDto> Folders { get; } = [];
    public ConcurrentDictionary<string, List<FakeItem>> Items { get; } = new();
    public ConcurrentDictionary<string, string> FailWith { get; } = new();
    public ConcurrentDictionary<string, string?> Tokens { get; } = new();
    public ConcurrentQueue<ProtocolLine> Requests { get; } = new();
    public Func<ProtocolLine, Behaviour>? Behave { get; set; }
    public Func<ProtocolLine, TimeSpan>? Delay { get; set; }
    public int Starts;
    public volatile FakeProcess? Current;

    public FakeHelper()
    {
        Stores.Add(new StoreDto { StoreId = StoreId, DisplayName = "Old mail", FilePath = @"C:\Mail\old.pst", Kind = StoreKinds.Pop3DeliveryPst, DeliveryAccounts = ["sales@old.example"] });
    }

    public IHelperProcess Start()
    {
        if (FailToStart) throw new FileNotFoundException("no helper here");
        Interlocked.Increment(ref Starts);
        return Current = new FakeProcess(this);
    }

    public IEnumerable<ProtocolLine> RequestsOf(string op) => Requests.Where(r => r.Op == op);

    public sealed class FakeProcess : IHelperProcess
    {
        private readonly FakeHelper _owner;
        private readonly PipeStream _toHelper = new();
        private readonly PipeStream _fromHelper = new();
        private readonly Lock _writeLock = new();

        public FakeProcess(FakeHelper owner)
        {
            _owner = owner;
            _ = Task.Run(RunAsync);
        }

        public Stream Input => _toHelper;
        public Stream Output => _fromHelper;
        public Stream? Diagnostics => null;
        public bool Killed { get; private set; }

        public void Kill()
        {
            Killed = true;
            _toHelper.Complete();
            _fromHelper.Complete();
        }

        /// <summary>The helper process dies: its pipes close.</summary>
        public void Crash() => Kill();
        public void Dispose() => Kill();

        public void Emit(ProtocolLine line) => WriteRaw(OutlookProtocol.Serialise(line));

        public void WriteRaw(string text)
        {
            lock (_writeLock)
            {
                try { _fromHelper.Write(Encoding.UTF8.GetBytes(text + "\n")); }
                catch (IOException) { }
            }
        }

        private async Task RunAsync()
        {
            using var reader = new StreamReader(_toHelper, Encoding.UTF8);
            while (await reader.ReadLineAsync() is { } text)
            {
                var line = OutlookProtocol.TryParse(text);
                if (line is not { IsRequest: true }) continue;
                _owner.Requests.Enqueue(line);
                _ = Task.Run(() => HandleAsync(line));
            }
            _fromHelper.Complete(); // like the real helper: when its input closes, it exits
        }

        private async Task HandleAsync(ProtocolLine request)
        {
            var id = request.Id!.Value;
            switch (_owner.Behave?.Invoke(request) ?? Behaviour.Answer)
            {
                case Behaviour.Drop: return;
                case Behaviour.Crash: Crash(); return;
            }
            if (_owner.Delay?.Invoke(request) is { } delay && delay > TimeSpan.Zero) await Task.Delay(delay);
            if (request.Op != Ops.Hello && _owner.FailWith.TryGetValue(request.Op!, out var code))
            {
                Emit(OutlookProtocol.Failure(id, code, $"synthetic {code}"));
                return;
            }
            if (request.Op is not (Ops.Hello or Ops.Ping) && !_owner.OutlookRunning)
            {
                Emit(OutlookProtocol.Failure(id, ErrorCodes.OutlookNotRunning, "Classic Outlook is not running."));
                return;
            }

            switch (request.Op)
            {
                case Ops.Hello:
                    Emit(OutlookProtocol.Success(id, new HelloResult
                    {
                        ProtocolVersion = _owner.ProtocolVersion, HelperVersion = "0.1.0", HelperBitness = 64, OutlookRunning = _owner.OutlookRunning,
                        OutlookVersion = "16.0.0.1", OutlookBitness = 64, ProfileName = _owner.Profile, ConverterAvailable = _owner.ConverterAvailable,
                        ConverterDetail = _owner.ConverterAvailable ? null : "class not registered",
                    }));
                    break;
                case Ops.Ping:
                    Emit(OutlookProtocol.Success(id, new PingResult { OutlookRunning = _owner.OutlookRunning }));
                    break;
                case Ops.ListProfilesAndStores:
                    Emit(OutlookProtocol.Success(id, new ListProfilesAndStoresResult { ProfileName = _owner.Profile, DefaultProfileName = _owner.DefaultProfile, Stores = _owner.Stores, Warnings = _owner.StoreListWarnings }));
                    break;
                case Ops.ListFolders:
                    if (!CheckStore(request, id)) break;
                    Emit(OutlookProtocol.Success(id, new ListFoldersResult { Folders = _owner.Folders, Warnings = _owner.FolderListWarnings }));
                    break;
                case Ops.ListItems:
                {
                    if (!CheckStore(request, id)) break;
                    var args = OutlookProtocol.FromElement<FolderArgs>(request.Args)!;
                    if (!_owner.Items.TryGetValue(args.FolderId, out var items)) { Emit(OutlookProtocol.Failure(id, ErrorCodes.FolderNotFound, "no such folder")); break; }
                    var all = items.Select(i => new ItemFlagsDto { Id = i.Id, Flags = i.Flags }).ToList();
                    var first = true;
                    for (var offset = 0; offset < all.Count; offset += _owner.ListPageSize)
                    {
                        Emit(OutlookProtocol.Success(id, new ListItemsResult { Epoch = first ? "epoch-1" : null, Items = all.Skip(offset).Take(_owner.ListPageSize).ToList() }, more: true));
                        first = false;
                    }
                    Emit(OutlookProtocol.Success(id, new ListItemsResult { Epoch = "epoch-1", Complete = _owner.IncompleteReason == null, IncompleteReason = _owner.IncompleteReason }));
                    break;
                }
                case Ops.FetchMetadata:
                {
                    if (!CheckStore(request, id)) break;
                    var args = OutlookProtocol.FromElement<FetchMetadataArgs>(request.Args)!;
                    if (!_owner.Items.TryGetValue(args.FolderId, out var items)) { Emit(OutlookProtocol.Failure(id, ErrorCodes.FolderNotFound, "no such folder")); break; }
                    var metas = items.Where(i => args.ItemIds.Contains(i.Id)).Select(i => i.Meta ?? new ItemMetaDto { Id = i.Id, CorrelationKey = "k-" + i.Id, Flags = i.Flags, BodyAvailable = !i.HeaderOnly }).ToList();
                    Emit(OutlookProtocol.Success(id, new FetchMetadataResult { Items = metas }));
                    break;
                }
                case Ops.FetchMime:
                {
                    if (!CheckStore(request, id)) break;
                    var args = OutlookProtocol.FromElement<FetchMimeArgs>(request.Args)!;
                    var item = _owner.Items.TryGetValue(args.FolderId, out var items) ? items.FirstOrDefault(i => i.Id == args.ItemId) : null;
                    if (item == null) { Emit(OutlookProtocol.Failure(id, ErrorCodes.ItemNotFound, "The item is no longer in that folder.")); break; }
                    if (item.HeaderOnly) { Emit(OutlookProtocol.Failure(id, ErrorCodes.BodyNotAvailable, "Fidelity error: only the headers were downloaded.")); break; }
                    File.WriteAllBytes(args.OutFile, item.Mime);
                    Interlocked.Increment(ref _owner.FilesWritten);
                    if (_owner.FetchWritesButNeverAnswers) break;
                    Emit(OutlookProtocol.Success(id, new FetchMimeResult { NativeConversion = item.Native, ConversionDetail = item.ConversionDetail, FidelityNotes = item.Notes, Size = item.Mime.Length }));
                    break;
                }
                case Ops.Subscribe:
                {
                    if (!CheckStore(request, id)) break;
                    var args = OutlookProtocol.FromElement<SubscribeArgs>(request.Args)!;
                    Emit(OutlookProtocol.Success(id, new SubscribeResult { Subscribed = args.FolderIds.Count }));
                    break;
                }
                case Ops.GetChangeToken:
                {
                    var args = OutlookProtocol.FromElement<FolderArgs>(request.Args)!;
                    Emit(OutlookProtocol.Success(id, new ChangeTokenResult { Token = _owner.Tokens.TryGetValue(args.FolderId, out var token) ? token : null }));
                    break;
                }
                default:
                    Emit(OutlookProtocol.Failure(id, ErrorCodes.BadRequest, "unknown request"));
                    break;
            }
        }

        private bool CheckStore(ProtocolLine request, long id)
        {
            var args = OutlookProtocol.FromElement<StoreArgs>(request.Args)!;
            if (args.Profile is { Length: > 0 } profile && !string.Equals(profile, _owner.Profile, StringComparison.OrdinalIgnoreCase))
            {
                Emit(OutlookProtocol.Failure(id, ErrorCodes.ProfileChanged, $"Outlook is running with profile '{_owner.Profile}'."));
                return false;
            }
            static string Normalise(string path) => path.Replace('/', '\\').TrimEnd('\\').ToLowerInvariant();
            var byFile = args.StoreFile is { Length: > 0 } file && _owner.Stores.Any(s => s.FilePath != null && Normalise(s.FilePath) == Normalise(file));
            if (!string.Equals(args.StoreId, _owner.StoreId, StringComparison.OrdinalIgnoreCase) && !byFile)
            {
                Emit(OutlookProtocol.Failure(id, ErrorCodes.StoreUnavailable, "The mail store is not open."));
                return false;
            }
            return true;
        }
    }
}

public static class TestSupport
{
    public static OutlookHelperOptions FastOptions(TimeSpan? requestTimeout = null, TimeSpan? backoff = null, int timeoutsBeforeRestart = 3) => new()
    {
        // Limits that are not the subject of a test are generous: the suite also runs on slow, busy build machines.
        RequestTimeout = requestTimeout ?? TimeSpan.FromSeconds(20),
        FetchTimeout = requestTimeout ?? TimeSpan.FromSeconds(20),
        StartTimeout = TimeSpan.FromSeconds(20),
        RestartBackoffInitial = backoff ?? TimeSpan.FromMilliseconds(30),
        RestartBackoffMax = TimeSpan.FromMilliseconds(200),
        TimeoutsBeforeRestart = timeoutsBeforeRestart,
    };

    /// <summary>Polls until the condition holds; fails the test when it never does.</summary>
    public static async Task Eventually(Func<bool> condition, string what, int milliseconds = 20000)
    {
        var deadline = DateTime.UtcNow.AddMilliseconds(milliseconds);
        while (!condition())
        {
            if (DateTime.UtcNow > deadline) Assert.Fail($"Timed out waiting for: {what}");
            await Task.Delay(10);
        }
    }

    /// <summary>Repeats a request until the client has got past its restart backoff.</summary>
    public static async Task<T> AfterBackoff<T>(Func<Task<T>> request)
    {
        var deadline = DateTime.UtcNow.AddSeconds(30);
        while (true)
        {
            try { return await request(); }
            catch (MailBridge.Core.ProviderUnavailableException) when (DateTime.UtcNow < deadline) { await Task.Delay(20); }
        }
    }
}
