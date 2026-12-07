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

/// <summary>Shared services and caches for the engine's components.</summary>
public sealed class EngineContext : IAsyncDisposable
{
    private readonly ConcurrentDictionary<string, ISourceConnector> _sources = new();
    private readonly ConcurrentDictionary<string, Breaker> _breakers = new();
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _locks = new();
    private MappingEngine? _mapping;
    private List<FolderRow>? _folders;
    private readonly Lock _cacheGate = new();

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

    /// <summary>Mapping engine over the current configuration and folder catalogue. Invalidate after either changes.</summary>
    public MappingEngine Mapping
    {
        get
        {
            lock (_cacheGate)
            {
                if (_mapping != null) return _mapping;
                _folders = Store.Folders();
                return _mapping = new MappingEngine(Store.Mappings(), _folders.Where(f => f.Present).Select(ToRef));
            }
        }
    }

    public void InvalidateMapping() { lock (_cacheGate) { _mapping = null; _folders = null; } }

    public static SourceFolderRef ToRef(FolderRow f) => new(f.AccountId, f.ProviderId, f.Path, f.Special);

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
