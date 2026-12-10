using System.Collections.Concurrent;
using MailBridge.Core;
using MailBridge.Core.Mappings;
using MailBridge.Storage;

namespace MailBridge.Engine;

public interface IEngineLog
{
    /// <summary>Messages must never contain tokens, passwords, bodies or (unless opted in) subjects.</summary>
    void Write(string level, string message);
}

public sealed class NullLog : IEngineLog
{
    public void Write(string level, string message) { }
}

/// <summary>Optional cheap change detector a source connector may offer (e.g. IMAP STATUS).</summary>
public interface IChangeTokenProvider
{
    /// <summary>A token that is identical if and only if the set of items in the folder is unchanged. Null if unknown.</summary>
    Task<string?> GetChangeTokenAsync(string folderId, CancellationToken ct);
}

public enum BreakerState { Closed, Open, AuthRequired, Quota }

/// <summary>Per-account circuit breaker so one failing account never stalls the others.</summary>
public sealed class Breaker
{
    private int _failures;
    public BreakerState State { get; private set; }
    public DateTimeOffset Until { get; private set; }
    public string? Reason { get; private set; }

    public bool Blocks(DateTimeOffset now)
    {
        if (State == BreakerState.Closed) return false;
        if (State is BreakerState.Open or BreakerState.Quota && now >= Until) { State = BreakerState.Closed; _failures = 0; return false; }
        return true;
    }

    public void Success() { _failures = 0; State = BreakerState.Closed; Reason = null; }

    public void Fail(string errorClass, string reason, DateTimeOffset now, EngineSettings s, TimeSpan? retryAfter = null)
    {
        Reason = reason;
        switch (errorClass)
        {
            case ErrorClass.Auth:
                State = BreakerState.AuthRequired; Until = DateTimeOffset.MaxValue; break;
            case ErrorClass.Quota:
                State = BreakerState.Quota; Until = now.AddMinutes(30); break;
            case ErrorClass.Throttled:
                State = BreakerState.Open; Until = now + (retryAfter ?? TimeSpan.FromSeconds(s.CircuitBreakerCooldownSeconds)); break;
            case ErrorClass.Unavailable:
                State = BreakerState.Open; Until = now.AddSeconds(Math.Min(s.CircuitBreakerCooldownSeconds, 30)); break;
            default:
                if (++_failures >= s.CircuitBreakerFailures) { State = BreakerState.Open; Until = now.AddSeconds(s.CircuitBreakerCooldownSeconds); }
                break;
        }
    }

    /// <summary>Called after the engineer re-authenticated or pressed "retry now".</summary>
    public void Reset() => Success();
}

/// <summary>
/// A limit on concurrent work whose size is read each time someone asks to enter, so a changed setting takes
/// effect on running work: raising it lets waiting callers in, lowering it lets the excess drain.
/// </summary>
public sealed class ConcurrencyGate
{
    private readonly Lock _gate = new();
    private TaskCompletionSource? _released;
    private int _inUse;

    public int InUse { get { lock (_gate) return _inUse; } }

    public async Task<IDisposable> EnterAsync(Func<int> limit, CancellationToken ct)
    {
        while (true)
        {
            var max = Math.Max(1, limit());
            Task released;
            lock (_gate)
            {
                if (_inUse < max) { _inUse++; return new Lease(this); }
                _released ??= new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                released = _released.Task;
            }
            // Woken when someone leaves; the timeout lets a raised limit take effect even if nobody does.
            await Task.WhenAny(released, Task.Delay(500, ct));
            ct.ThrowIfCancellationRequested();
        }
    }

    private void Leave()
    {
        TaskCompletionSource? waiting;
        lock (_gate) { _inUse--; waiting = _released; _released = null; }
        waiting?.TrySetResult();
    }

    private sealed class Lease(ConcurrencyGate owner) : IDisposable
    {
        private int _disposed;
        public void Dispose() { if (Interlocked.Exchange(ref _disposed, 1) == 0) owner.Leave(); }
    }
}

/// <summary>Shared services and caches for the engine's components.</summary>
public sealed class EngineContext : IAsyncDisposable
{
    private readonly ConcurrentDictionary<string, ISourceConnector> _sources = new();
    private readonly ConcurrentDictionary<string, Breaker> _breakers = new();
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _locks = new();
    private readonly ConcurrentDictionary<string, ConcurrencyGate> _gates = new();
    private int _replanRequested = 1;

    public Store Store { get; }
    public ISourceConnectorFactory Sources { get; }
    public IDestinationFactory Destinations { get; }
    public TimeProvider Time { get; }
    public IEngineLog Log { get; }
    public string TempDir { get; }
    /// <summary>Tracked items whose decoded content fingerprint the correlator asked for.</summary>
    public ConcurrentDictionary<long, byte> ContentRequests { get; } = new();
    public BandwidthLimiter Bandwidth { get; } = new();

    public EngineContext(Store store, ISourceConnectorFactory sources, IDestinationFactory destinations, string tempDir, TimeProvider? time = null, IEngineLog? log = null)
    {
        Store = store; Sources = sources; Destinations = destinations; TempDir = tempDir;
        Time = time ?? store.Time; Log = log ?? new NullLog();
        Directory.CreateDirectory(tempDir);
    }

    public DateTimeOffset Now => Time.GetUtcNow();
    public EngineSettings Settings => Store.Settings;

    public Breaker Breaker(string key) => _breakers.GetOrAdd(key, _ => new Breaker());
    public Breaker SourceBreaker(string accountId) => Breaker("src:" + accountId);
    public Breaker TargetBreaker(string mailboxId) => Breaker("dst:" + mailboxId);

    public SemaphoreSlim LockFor(string key) => _locks.GetOrAdd(key, _ => new SemaphoreSlim(1, 1));

    public ConcurrencyGate Gate(string key) => _gates.GetOrAdd(key, _ => new ConcurrencyGate());

    /// <summary>One of at most <see cref="EngineSettings.PerSourceConcurrency"/> (1 to 8) concurrent message fetches from a source account.</summary>
    public Task<IDisposable> EnterSourceFetchAsync(string accountId, CancellationToken ct) =>
        Gate("srcfetch:" + accountId).EnterAsync(() => Math.Clamp(Settings.PerSourceConcurrency, 1, 8), ct);

    /// <summary>
    /// One of at most <see cref="EngineSettings.PerTenantConcurrency"/> (1 to 16) concurrent destination writes
    /// across every mailbox of the tenant. A mailbox without a tenant id is limited on its own.
    /// </summary>
    public Task<IDisposable> EnterTenantWriteAsync(TargetMailbox mailbox, CancellationToken ct) =>
        Gate("tenant:" + TenantKey(mailbox)).EnterAsync(() => Math.Clamp(Settings.PerTenantConcurrency, 1, 16), ct);

    public static string TenantKey(TargetMailbox mailbox) =>
        string.IsNullOrWhiteSpace(mailbox.TenantId) ? "mailbox:" + mailbox.Id : mailbox.TenantId.Trim().ToLowerInvariant();

    /// <summary>Folders whose listing is being fetched right now (folder row id to number of scans).</summary>
    public ConcurrentDictionary<long, int> ScansInProgress { get; } = new();

    private readonly ConcurrentDictionary<long, (int Failures, DateTimeOffset Until)> _unreadable = new();

    /// <summary>
    /// A source folder could not be listed although its account answers. The folder backs off by itself: it is
    /// tried again after one poll interval, then two, four and so on, up to the reconciliation interval. Like
    /// the circuit breakers this is kept in memory; after a restart the folder is simply tried again.
    /// Returns when the next attempt is due.
    /// </summary>
    public DateTimeOffset FolderFailed(long folderId)
    {
        var s = Settings;
        var failures = _unreadable.TryGetValue(folderId, out var known) ? known.Failures + 1 : 1;
        var longest = Math.Max(s.LightReconcileSeconds, s.IncrementalPollSeconds);
        var wait = Math.Min(longest, Math.Max(1, s.IncrementalPollSeconds) * Math.Pow(2, Math.Min(failures - 1, 16)));
        var until = Now.AddSeconds(wait);
        _unreadable[folderId] = (failures, until);
        return until;
    }

    /// <summary>The folder answered: it is no longer backing off. Returns true when it had been.</summary>
    public bool FolderListed(long folderId) => _unreadable.TryRemove(folderId, out _);

    /// <summary>True while a folder that could not be listed is waiting for its next attempt.</summary>
    public bool FolderBackingOff(long folderId, DateTimeOffset now) => _unreadable.TryGetValue(folderId, out var known) && now < known.Until;

    /// <summary>
    /// Ask for the next correlation pass to look through the whole inventory for in-scope items that have
    /// neither a destination copy nor an operation. Raised by anything that can leave such an item behind.
    /// </summary>
    public void RequestReplan() => Interlocked.Exchange(ref _replanRequested, 1);
    public bool TakeReplanRequest() => Interlocked.Exchange(ref _replanRequested, 0) == 1;

    public ISourceConnector Source(SourceAccount account) => _sources.GetOrAdd(account.Id, _ =>
    {
        var c = Sources.Create(account);
        c.ChangeHint += folderId => OnHint(account.Id, folderId);
        return c;
    });

    public event Action? Wake;
    public void RaiseWake() => Wake?.Invoke();

    private void OnHint(string accountId, string? providerFolderId)
    {
        // Callbacks do the minimum: persist the hint and wake the scheduler. No I/O against the provider here.
        try
        {
            if (providerFolderId == null) Store.Db.Exec("UPDATE source_folder SET hint=1 WHERE account_id=?", accountId);
            else Store.Db.Exec("UPDATE source_folder SET hint=1 WHERE account_id=? AND provider_id=?", accountId, providerFolderId);
            if (providerFolderId == null) Store.SetMeta("rediscover:" + accountId, "1");
        }
        catch (Exception ex) { Log.Write("warn", "Could not persist change hint: " + ex.GetType().Name); }
        RaiseWake();
    }

    public async Task DropSourceAsync(string accountId)
    {
        if (_sources.TryRemove(accountId, out var c)) { try { await c.DisposeAsync(); } catch { /* best effort */ } }
    }

    /// <summary>
    /// The mapping engine with the rows it was built from. Immutable; replaced as a whole. It is current for as
    /// long as its version is the version of the context.
    /// </summary>
    private sealed class MappingSnapshot(long version, List<Core.Mapping> mappings, List<FolderRow> folders)
    {
        private readonly ConcurrentDictionary<string, IReadOnlyDictionary<long, ResolvedTarget>> _coverage = new();
        public long Version { get; } = version;
        public IReadOnlyList<Core.Mapping> Mappings { get; } = mappings;
        public MappingEngine Engine { get; } = new(mappings, folders.Where(f => f.Present).Select(ToRef));

        /// <summary>Worked out once per set and snapshot. Pure: it reads nothing but the rows the snapshot holds.</summary>
        public IReadOnlyDictionary<long, ResolvedTarget> Coverage(string setId) => _coverage.GetOrAdd(setId, id =>
        {
            var covered = new Dictionary<long, ResolvedTarget>();
            foreach (var f in folders)
                if (f.Present && Engine.Resolve(id, ToRef(f)) is { } target) covered[f.Id] = target;
            return covered;
        });
    }

    private MappingSnapshot? _mappingSnapshot;
    private long _mappingVersion;

    /// <summary>
    /// The current snapshot, built when there is none or the one kept is out of date. No lock is held here, by
    /// design: the rows are read from the store first (which takes the database gate, as every statement does)
    /// and the finished snapshot is then published with one atomic exchange. A caller inside a database
    /// transaction and a caller outside one can therefore never wait for each other. See "Lock order" in
    /// docs/architecture.md.
    /// </summary>
    private MappingSnapshot Snapshot()
    {
        var kept = Volatile.Read(ref _mappingSnapshot);
        // The version is read before the rows: a change that is saved while the rows are being read raises it
        // afterwards, so a snapshot that missed the change can never pass for current.
        var version = Interlocked.Read(ref _mappingVersion);
        if (kept != null && kept.Version == version) return kept;
        var folders = Store.Folders();
        var mappings = Store.Mappings();
        var built = new MappingSnapshot(version, mappings, folders);
        Interlocked.CompareExchange(ref _mappingSnapshot, built, kept);
        return built;
    }

    /// <summary>Mapping engine over the current configuration and folder catalogue. Invalidate after either changes.</summary>
    public MappingEngine Mapping => Snapshot().Engine;

    /// <summary>The mappings the cached <see cref="Mapping"/> engine was built from.</summary>
    public IReadOnlyList<Core.Mapping> Mappings => Snapshot().Mappings;

    /// <summary>
    /// Every present source folder a replication set covers (paused mappings included), by folder row id, with the
    /// target it resolves to. Worked out once per set for as long as configuration and catalogue stay the same.
    /// </summary>
    public IReadOnlyDictionary<long, ResolvedTarget> Coverage(string setId) => Snapshot().Coverage(setId);

    public void InvalidateMapping()
    {
        Interlocked.Increment(ref _mappingVersion);
        RequestReplan();
    }

    /// <summary>Where the position in the global sequence of an account's newest successful folder discovery is kept.</summary>
    public static string DiscoveredSeqKey(string accountId) => "discoveredSeq:" + accountId;

    /// <summary>Where the time of a set's last look for departed messages outside its selection is kept.</summary>
    public static string LookedElsewhereKey(string setId) => "lookedElsewhere:" + setId;
    /// <summary>"notBeforeMs|failures": when the look outside the selection may next be tried after an account refused it, and how often in a row it has.</summary>
    public static string LookElsewhereDeferredKey(string setId) => "lookElsewhereDeferred:" + setId;

    /// <summary>The source accounts a replication set has a mapping for.</summary>
    public IReadOnlyList<string> AccountsOf(string setId) => Mappings.Where(m => m.SetId == setId).Select(m => m.SourceAccountId).Distinct().ToList();

    /// <summary>
    /// The folders outside a set's selection: present folders that can hold mail, in the source accounts the
    /// set maps, that the set does not cover. A message that leaves the mapped folders may have gone there.
    /// </summary>
    public IReadOnlyList<FolderRow> FoldersOutside(string setId)
    {
        var coverage = Coverage(setId);
        return AccountsOf(setId).SelectMany(a => Store.Folders(a)).Where(f => f.Present && f.Selectable && !coverage.ContainsKey(f.Id)).ToList();
    }

    public static SourceFolderRef ToRef(FolderRow f) => new(f.AccountId, f.ProviderId, f.Path, f.Special, f.Selectable);

    /// <summary>Active (enabled, unpaused) sets with the target a folder resolves to in each.</summary>
    public List<(ReplicationSet Set, ResolvedTarget Target)> TargetsFor(FolderRow folder, bool includePaused = false)
    {
        var result = new List<(ReplicationSet, ResolvedTarget)>();
        if (!folder.Present) return result;
        foreach (var set in Store.Sets())
        {
            if (!set.Enabled) continue;
            if (!includePaused && set.Paused) continue;
            var t = Mapping.Resolve(set.Id, ToRef(folder));
            if (t == null) continue;
            if (!includePaused && t.Mapping.Paused) continue;
            result.Add((set, t));
        }
        return result;
    }

    /// <summary>
    /// A mapping's history and monitoring coverage in words. For a mapping that does not monitor it says when its
    /// snapshot was closed: mail that arrived in its folders after that moment is not migrated.
    /// </summary>
    public string ScopeText(Core.Mapping m)
    {
        var text = MappingEngine.DescribeScope(m);
        if (m.History != HistoryMode.HistoricalOnly && m.Monitor) return text;
        return Store.MappingSnapshot(m.Id) is { } taken
            ? $"{text} (snapshot taken {taken.UtcDateTime:yyyy-MM-dd HH:mm} UTC; later arrivals are not migrated)"
            : $"{text} (snapshot not complete yet)";
    }

    public FileStream CreateTempFile() => new(
        System.IO.Path.Combine(TempDir, Guid.NewGuid().ToString("N") + ".tmp"), FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, 81920,
        FileOptions.DeleteOnClose | FileOptions.SequentialScan);

    /// <summary>Remove anything a previous run left behind (crash, power loss).</summary>
    public void CleanTemp()
    {
        try { foreach (var f in Directory.EnumerateFiles(TempDir, "*.tmp")) { try { File.Delete(f); } catch { /* in use elsewhere */ } } }
        catch { /* directory missing */ }
    }

    public long FreeDiskBytes()
    {
        try { return new DriveInfo(System.IO.Path.GetPathRoot(System.IO.Path.GetFullPath(TempDir)) ?? "/").AvailableFreeSpace; }
        catch { return long.MaxValue; }
    }

    public async ValueTask DisposeAsync()
    {
        foreach (var key in _sources.Keys.ToList()) await DropSourceAsync(key);
    }
}

/// <summary>Simple token bucket shared by all uploads.</summary>
public sealed class BandwidthLimiter
{
    private readonly Lock _gate = new();
    private double _available;
    private long _lastTicks = Environment.TickCount64;
    public long BytesPerSecond { get; set; }

    public async ValueTask ConsumeAsync(int bytes, CancellationToken ct)
    {
        var rate = BytesPerSecond;
        if (rate <= 0) return;
        while (true)
        {
            int waitMs;
            lock (_gate)
            {
                var now = Environment.TickCount64;
                _available = Math.Min(rate, _available + (now - _lastTicks) / 1000.0 * rate);
                _lastTicks = now;
                if (_available >= bytes || _available >= rate) { _available -= bytes; return; }
                waitMs = (int)Math.Clamp((bytes - _available) / rate * 1000, 5, 1000);
            }
            await Task.Delay(waitMs, ct);
        }
    }
}

/// <summary>Read-through stream that meters bytes against the bandwidth limiter.</summary>
public sealed class MeteredStream(Stream inner, BandwidthLimiter limiter) : Stream
{
    public long BytesRead { get; private set; }
    public override bool CanRead => true;
    public override bool CanSeek => inner.CanSeek;
    public override bool CanWrite => false;
    public override long Length => inner.Length;
    public override long Position { get => inner.Position; set => inner.Position = value; }
    public override void Flush() { }
    public override int Read(byte[] buffer, int offset, int count)
    {
        var n = inner.Read(buffer, offset, Math.Min(count, 65536));
        if (n > 0) { BytesRead += n; limiter.ConsumeAsync(n, CancellationToken.None).AsTask().GetAwaiter().GetResult(); }
        return n;
    }
    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default)
    {
        var n = await inner.ReadAsync(buffer.Length > 65536 ? buffer[..65536] : buffer, ct);
        if (n > 0) { BytesRead += n; await limiter.ConsumeAsync(n, ct); }
        return n;
    }
    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken ct) => ReadAsync(buffer.AsMemory(offset, count), ct).AsTask();
    public override long Seek(long offset, SeekOrigin origin) => inner.Seek(offset, origin);
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
}
