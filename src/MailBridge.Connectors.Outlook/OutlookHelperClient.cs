using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;
using System.Text.Json;
using MailBridge.Core;
using MailBridge.Outlook.Protocol;

namespace MailBridge.Connectors.Outlook;

/// <summary>A running helper as the client sees it: two byte streams and a way to end it.</summary>
public interface IHelperProcess : IDisposable
{
    /// <summary>The helper's standard input; the agent writes requests here.</summary>
    Stream Input { get; }
    /// <summary>The helper's standard output; the agent reads responses and events here.</summary>
    Stream Output { get; }
    /// <summary>Free-text diagnostics (standard error), when available.</summary>
    Stream? Diagnostics { get; }
    /// <summary>Ends the helper process. Never touches Outlook itself. Must not throw.</summary>
    void Kill();
}

/// <summary>Starts helper processes. Tests substitute an in-memory pair of streams.</summary>
public interface IHelperLauncher
{
    string Description { get; }
    IHelperProcess Start();
}

/// <summary>Launches MailBridge.OutlookHelper.exe as a hidden child process of the agent, in the user's interactive session.</summary>
public sealed class ProcessHelperLauncher(string helperPath) : IHelperLauncher
{
    public string Description => helperPath;

    public IHelperProcess Start()
    {
        if (!File.Exists(helperPath)) throw new FileNotFoundException("The Outlook helper executable is missing.", helperPath);
        var info = new ProcessStartInfo(helperPath)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };
        var process = Process.Start(info) ?? throw new InvalidOperationException("The Outlook helper could not be started.");
        return new Child(process);
    }

    private sealed class Child(Process process) : IHelperProcess
    {
        public Stream Input => process.StandardInput.BaseStream;
        public Stream Output => process.StandardOutput.BaseStream;
        public Stream? Diagnostics => process.StandardError.BaseStream;

        public void Kill()
        {
            try { if (!process.HasExited) process.Kill(entireProcessTree: false); }
            catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception or NotSupportedException) { }
        }

        public void Dispose()
        {
            Kill();
            process.Dispose();
        }
    }
}

public sealed record OutlookHelperOptions
{
    /// <summary>Limit for ordinary requests; for listings it is the longest allowed silence between two parts.</summary>
    public TimeSpan RequestTimeout { get; init; } = TimeSpan.FromSeconds(90);
    /// <summary>Limit for converting one message to MIME.</summary>
    public TimeSpan FetchTimeout { get; init; } = TimeSpan.FromMinutes(5);
    /// <summary>Limit for the helper to start and answer the first hello.</summary>
    public TimeSpan StartTimeout { get; init; } = TimeSpan.FromSeconds(30);
    public TimeSpan RestartBackoffInitial { get; init; } = TimeSpan.FromSeconds(2);
    public TimeSpan RestartBackoffMax { get; init; } = TimeSpan.FromMinutes(2);
    /// <summary>A helper that lived at least this long is considered healthy; its crash starts the backoff afresh.</summary>
    public TimeSpan HealthyAfter { get; init; } = TimeSpan.FromMinutes(1);
    /// <summary>After this many consecutive unanswered requests the helper is presumed hung and is replaced.</summary>
    public int TimeoutsBeforeRestart { get; init; } = 3;
    public TimeProvider Time { get; init; } = TimeProvider.System;
    /// <summary>Receives diagnostics (helper stderr, protocol problems). Never receives message content.</summary>
    public Action<string>? Log { get; init; }
}

public sealed record HelperEvent(string Name, JsonElement? Data)
{
    /// <summary>Raised by the client itself (not by the helper) after a replacement helper has started: all subscriptions are gone.</summary>
    public const string HelperRestarted = "helperRestarted";
    /// <summary>Raised by the client itself when the helper process ended unexpectedly.</summary>
    public const string HelperStopped = "helperStopped";
}

/// <summary>An error answer from the helper that has no more specific Core exception.</summary>
public class OutlookHelperException(string code, string message) : Exception(message)
{
    public string Code { get; } = code;
}

/// <summary>Only the headers of the item are cached in Outlook; the body has not been downloaded. Retrying later may succeed.</summary>
public sealed class OutlookBodyNotAvailableException(string message) : OutlookHelperException(ErrorCodes.BodyNotAvailable, message);

/// <summary>
/// Launches and supervises the Outlook helper process and multiplexes concurrent requests over its
/// stdin/stdout. No call blocks indefinitely: every request has a timeout, a dead helper fails all
/// waiting requests at once, and a replacement is started (with backoff) by the next request.
/// </summary>
public sealed class OutlookHelperClient : IAsyncDisposable
{
    private readonly IHelperLauncher _launcher;
    private readonly OutlookHelperOptions _options;
    private readonly SemaphoreSlim _startLock = new(1, 1);
    private readonly Lock _gate = new();
    private Connection? _connection;
    private long _nextId;
    private int _consecutiveTimeouts;
    private int _crashes;
    private int _starts;
    private DateTimeOffset _notBefore = DateTimeOffset.MinValue;
    private volatile bool _disposed;
    private volatile HelloResult? _lastHello;

    public OutlookHelperClient(IHelperLauncher launcher, OutlookHelperOptions? options = null)
    {
        _launcher = launcher;
        _options = options ?? new OutlookHelperOptions();
    }

    /// <summary>Unsolicited helper events plus the client's own <see cref="HelperEvent.HelperRestarted"/>/<see cref="HelperEvent.HelperStopped"/>. Handlers must return quickly.</summary>
    public event Action<HelperEvent>? Event;

    /// <summary>The most recent hello answer; null before the helper has ever started.</summary>
    public HelloResult? LastHello => _lastHello;

    /// <summary>How many helper processes this client has started (1 after the first start).</summary>
    public int StartCount => Volatile.Read(ref _starts);

    // ---- typed requests ------------------------------------------------------------------------

    public async Task<HelloResult> HelloAsync(CancellationToken ct)
    {
        var hello = await RequestAsync<HelloResult>(Ops.Hello, null, null, ct).ConfigureAwait(false);
        _lastHello = hello;
        return hello;
    }

    public Task<PingResult> PingAsync(CancellationToken ct) => RequestAsync<PingResult>(Ops.Ping, null, null, ct);

    public Task<ListProfilesAndStoresResult> ListProfilesAndStoresAsync(CancellationToken ct) =>
        RequestAsync<ListProfilesAndStoresResult>(Ops.ListProfilesAndStores, null, null, ct);

    public Task<ListFoldersResult> ListFoldersAsync(StoreArgs args, CancellationToken ct) =>
        RequestAsync<ListFoldersResult>(Ops.ListFolders, args, null, ct);

    /// <summary>Lists a folder. Partial responses are merged; an interruption reported by the helper is preserved.</summary>
    public async Task<ListItemsResult> ListItemsAsync(FolderArgs args, CancellationToken ct)
    {
        var parts = await RequestPartsAsync(Ops.ListItems, args, null, ct).ConfigureAwait(false);
        var merged = new ListItemsResult();
        foreach (var part in parts)
        {
            var p = OutlookProtocol.FromElement<ListItemsResult>(part);
            if (p == null) continue;
            merged.Epoch ??= p.Epoch;
            merged.Items.AddRange(p.Items);
            if (!p.Complete)
            {
                merged.Complete = false;
                merged.IncompleteReason ??= p.IncompleteReason ?? "The Outlook helper reported an interrupted listing.";
            }
        }
        return merged;
    }

    public async Task<FetchMetadataResult> FetchMetadataAsync(FetchMetadataArgs args, CancellationToken ct)
    {
        var parts = await RequestPartsAsync(Ops.FetchMetadata, args, null, ct).ConfigureAwait(false);
        var merged = new FetchMetadataResult();
        foreach (var part in parts)
            if (OutlookProtocol.FromElement<FetchMetadataResult>(part) is { } p) merged.Items.AddRange(p.Items);
        return merged;
    }

    /// <summary>
    /// Returns null when the item is no longer at that location. If the caller stops waiting (time limit or
    /// cancellation) the helper may still finish the conversion and write <see cref="FetchMimeArgs.OutFile"/>
    /// afterwards; that file is then removed as soon as the helper answers, or when the helper is stopped.
    /// </summary>
    public async Task<FetchMimeResult?> FetchMimeAsync(FetchMimeArgs args, CancellationToken ct)
    {
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            ct.ThrowIfCancellationRequested();
            var connection = await EnsureConnectionAsync(ct).ConfigureAwait(false);
            var outFile = args.OutFile;
            var parts = await SendAsync(connection, Ops.FetchMime, args, _options.FetchTimeout, ct, () => OutlookTempFiles.DeleteSoon(outFile)).ConfigureAwait(false);
            return OutlookProtocol.FromElement<FetchMimeResult>(parts.Count > 0 ? parts[^1] : null) ?? new FetchMimeResult();
        }
        catch (OutlookHelperException ex) when (ex.Code == ErrorCodes.ItemNotFound) { return null; }
    }

    public Task<SubscribeResult> SubscribeAsync(SubscribeArgs args, CancellationToken ct) =>
        RequestAsync<SubscribeResult>(Ops.Subscribe, args, null, ct);

    public Task<ChangeTokenResult> GetChangeTokenAsync(FolderArgs args, CancellationToken ct) =>
        RequestAsync<ChangeTokenResult>(Ops.GetChangeToken, args, null, ct);

    // ---- generic request -----------------------------------------------------------------------

    public async Task<T> RequestAsync<T>(string op, object? args, TimeSpan? timeout, CancellationToken ct) where T : new()
    {
        var parts = await RequestPartsAsync(op, args, timeout, ct).ConfigureAwait(false);
        return OutlookProtocol.FromElement<T>(parts.Count > 0 ? parts[^1] : null) ?? new T();
    }

    /// <summary>Sends one request and returns the result of every response line (partials first, final last).</summary>
    public async Task<IReadOnlyList<JsonElement?>> RequestPartsAsync(string op, object? args, TimeSpan? timeout, CancellationToken ct)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ct.ThrowIfCancellationRequested();
        var connection = await EnsureConnectionAsync(ct).ConfigureAwait(false);
        return await SendAsync(connection, op, args, timeout ?? _options.RequestTimeout, ct).ConfigureAwait(false);
    }

    // ---- connection management -----------------------------------------------------------------

    private async Task<Connection> EnsureConnectionAsync(CancellationToken ct)
    {
        var current = Volatile.Read(ref _connection);
        if (current is { Dead: false }) return current;

        if (!await _startLock.WaitAsync(_options.StartTimeout, ct).ConfigureAwait(false))
            throw new ProviderUnavailableException("The Outlook helper is still starting; try again shortly.");
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            current = Volatile.Read(ref _connection);
            if (current is { Dead: false }) return current;

            // Fail fast while backing off: the caller is never parked behind a crashing helper.
            TimeSpan wait;
            lock (_gate) wait = _notBefore - _options.Time.GetUtcNow();
            if (wait > TimeSpan.Zero)
                throw new ProviderUnavailableException($"The Outlook helper stopped unexpectedly and will be restarted in {Math.Ceiling(wait.TotalSeconds):F0} s.");

            IHelperProcess process;
            try { process = _launcher.Start(); }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                RegisterCrash(null);
                throw new ProviderUnavailableException($"The Outlook helper could not be started ({_launcher.Description}): {ex.Message}", ex);
            }

            var connection = new Connection(process, _options.Time.GetUtcNow());
            var generation = Interlocked.Increment(ref _starts);
            connection.Reader = Task.Run(() => ReadLoopAsync(connection));
            if (process.Diagnostics is { } diagnostics) _ = Task.Run(() => DrainDiagnosticsAsync(diagnostics));

            try
            {
                var parts = await SendAsync(connection, Ops.Hello, null, _options.StartTimeout, ct).ConfigureAwait(false);
                var hello = OutlookProtocol.FromElement<HelloResult>(parts.Count > 0 ? parts[^1] : null) ?? new HelloResult { ProtocolVersion = 0 };
                if (hello.ProtocolVersion != OutlookProtocol.Version)
                    throw new ProviderUnavailableException($"The Outlook helper speaks protocol version {hello.ProtocolVersion}, but this agent needs version {OutlookProtocol.Version}. Repair the MailBridge installation.");
                _lastHello = hello;
            }
            catch (OperationCanceledException)
            {
                // The caller gave up; that says nothing about the helper's health, but a half-greeted helper is not kept.
                Retire(connection, "start cancelled", countAsCrash: false, notify: false);
                throw;
            }
            catch
            {
                Retire(connection, "handshake failed", countAsCrash: true, notify: false);
                throw;
            }

            Volatile.Write(ref _connection, connection);
            if (connection.Dead) throw new ProviderUnavailableException("The Outlook helper stopped while starting.");
            if (generation > 1) Raise(new HelperEvent(HelperEvent.HelperRestarted, null));
            return connection;
        }
        finally { _startLock.Release(); }
    }

    private void RegisterCrash(Connection? connection)
    {
        lock (_gate)
        {
            var now = _options.Time.GetUtcNow();
            var healthy = connection != null && now - connection.Started >= _options.HealthyAfter;
            _crashes = healthy ? 1 : _crashes + 1;
            var factor = Math.Pow(2, Math.Min(_crashes - 1, 16));
            var delay = TimeSpan.FromTicks((long)Math.Min(_options.RestartBackoffMax.Ticks, _options.RestartBackoffInitial.Ticks * factor));
            _notBefore = now + delay;
        }
    }

    /// <summary>Ends a connection exactly once: fails everything waiting on it and kills the helper process (never Outlook).</summary>
    private void Retire(Connection connection, string reason, bool countAsCrash, bool notify)
    {
        if (!connection.MarkDead()) return;
        if (countAsCrash) RegisterCrash(connection);
        Interlocked.Exchange(ref _consecutiveTimeouts, 0);
        foreach (var id in connection.Pending.Keys.ToArray())
            if (connection.Pending.TryRemove(id, out var pending))
                pending.Completion.TrySetException(new ProviderUnavailableException($"The Outlook helper stopped ({reason}) before answering '{pending.Op}'."));
        try { connection.Process.Kill(); } catch { /* by contract Kill does not throw; be defensive */ }
        try { connection.Process.Dispose(); } catch { }
        // Whatever the helper was still producing for requests nobody waits for any more is rubbish now.
        foreach (var id in connection.Abandoned.Keys.ToArray())
            if (connection.Abandoned.TryRemove(id, out var cleanUp)) RunCleanUp(cleanUp);
        Interlocked.CompareExchange(ref _connection, null, connection);
        if (notify && !_disposed)
        {
            _options.Log?.Invoke($"Outlook helper stopped: {reason}.");
            Raise(new HelperEvent(HelperEvent.HelperStopped, null));
        }
    }

    private async Task ReadLoopAsync(Connection connection)
    {
        var reason = "the helper process exited";
        try
        {
            using var reader = new StreamReader(connection.Process.Output, new UTF8Encoding(false), false, 1 << 16, leaveOpen: true);
            while (await reader.ReadLineAsync().ConfigureAwait(false) is { } text)
            {
                if (connection.Dead) break;
                Dispatch(connection, text);
            }
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or OperationCanceledException) { reason = "the connection to the helper broke"; }
        catch (Exception ex) { reason = $"reading from the helper failed: {ex.Message}"; }
        Retire(connection, reason, countAsCrash: !_disposed, notify: true);
    }

    private async Task DrainDiagnosticsAsync(Stream diagnostics)
    {
        try
        {
            using var reader = new StreamReader(diagnostics, Encoding.UTF8, false, 4096, leaveOpen: true);
            while (await reader.ReadLineAsync().ConfigureAwait(false) is { } text)
                if (text.Length > 0) _options.Log?.Invoke("helper: " + text);
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException) { }
    }

    private void Dispatch(Connection connection, string text)
    {
        var line = OutlookProtocol.TryParse(text);
        if (line == null)
        {
            if (!string.IsNullOrWhiteSpace(text)) _options.Log?.Invoke("Ignored a malformed line from the Outlook helper.");
            return;
        }
        if (line.IsEvent)
        {
            Raise(new HelperEvent(line.Event!, line.Data));
            return;
        }
        if (!line.IsResponse) return;
        Interlocked.Exchange(ref _consecutiveTimeouts, 0);
        var id = line.Id!.Value;
        if (line.Ok == true && line.More == true)
        {
            if (connection.Pending.TryGetValue(id, out var open)) open.AddPart(line.Result);
            return;
        }
        if (!connection.Pending.TryRemove(id, out var pending))
        {
            // Answered after its time limit or cancellation: nobody is waiting. Discard the answer, and remove
            // anything the request left on disk in the meantime.
            if (connection.Abandoned.TryRemove(id, out var cleanUp)) RunCleanUp(cleanUp);
            return;
        }
        if (line.Ok == true) pending.Complete(line.Result);
        else pending.Completion.TrySetException(MapError(line.Error?.Code ?? ErrorCodes.Internal, line.Error?.Message ?? "The Outlook helper reported an error without details."));
    }

    /// <param name="whenAbandoned">
    /// Run once if the caller stops waiting for this request (time limit or cancellation) and the helper answers it
    /// later after all, or is stopped: the place to remove what the request may have left on disk.
    /// </param>
    private async Task<IReadOnlyList<JsonElement?>> SendAsync(Connection connection, string op, object? args, TimeSpan timeout, CancellationToken ct, Action? whenAbandoned = null)
    {
        var id = Interlocked.Increment(ref _nextId);
        var pending = new Pending(op);
        connection.Pending[id] = pending;

        // Stops waiting for the answer. The clean-up is registered before the request is given up, so an answer that
        // arrives at this very moment finds either the waiting request or the clean-up, never neither.
        bool Abandon(out Pending? abandoned)
        {
            if (whenAbandoned != null) connection.Abandoned[id] = whenAbandoned;
            if (connection.Pending.TryRemove(id, out abandoned))
            {
                // The helper may have died in between and will never answer: its clean-up has to run now.
                if (connection.Dead && connection.Abandoned.TryRemove(id, out var orphan)) RunCleanUp(orphan);
                return true;
            }
            connection.Abandoned.TryRemove(id, out _); // it was answered (or failed) in the ordinary way after all
            return false;
        }

        void OnTimeout(object? _)
        {
            if (!Abandon(out var p)) return;
            p!.Completion.TrySetException(new ProviderUnavailableException(
                $"The Outlook helper did not answer '{op}' within {Describe(timeout)}. Outlook may be busy or showing a dialogue.", new TimeoutException()));
            if (Interlocked.Increment(ref _consecutiveTimeouts) >= _options.TimeoutsBeforeRestart)
                Retire(connection, "it stopped answering and was replaced", countAsCrash: true, notify: true);
        }

        using var timer = _options.Time.CreateTimer(OnTimeout, null, timeout, Timeout.InfiniteTimeSpan);
        pending.Touch = () => { try { timer.Change(timeout, Timeout.InfiniteTimeSpan); } catch (ObjectDisposedException) { } };
        using var registration = ct.Register(() => { if (Abandon(out var p)) p!.Completion.TrySetCanceled(ct); });

        // Registered before the liveness check, so a helper that dies at any point from here on fails this request.
        if (connection.Dead)
        {
            connection.Pending.TryRemove(id, out _);
            throw new ProviderUnavailableException($"The Outlook helper stopped before '{op}' could be sent.");
        }

        try
        {
            var bytes = Encoding.UTF8.GetBytes(OutlookProtocol.Serialise(OutlookProtocol.Request(id, op, args)) + "\n");
            if (!await connection.WriteLock.WaitAsync(timeout, ct).ConfigureAwait(false)) throw new TimeoutException("The helper is not reading its input.");
            try
            {
                // A helper that has stopped reading would block this write once the pipe is full: bound it.
                var write = WriteAsync(connection.Process.Input, bytes);
                await write.WaitAsync(timeout, _options.Time, ct).ConfigureAwait(false);
            }
            finally { connection.WriteLock.Release(); }
        }
        catch (OperationCanceledException)
        {
            connection.Pending.TryRemove(id, out _);
            throw;
        }
        catch (Exception ex)
        {
            connection.Pending.TryRemove(id, out _);
            Retire(connection, "writing to the helper failed", countAsCrash: true, notify: true);
            throw new ProviderUnavailableException($"The Outlook helper could not be reached: {ex.Message}", ex);
        }

        return await pending.Completion.Task.ConfigureAwait(false);
    }

    /// <summary>A time limit in words a person can check against the settings: "400 ms", "2.5 s", "90 s".</summary>
    public static string Describe(TimeSpan limit)
    {
        var culture = System.Globalization.CultureInfo.InvariantCulture;
        if (limit < TimeSpan.FromSeconds(1)) return string.Create(culture, $"{Math.Max(0, limit.TotalMilliseconds):0} ms");
        return string.Create(culture, $"{limit.TotalSeconds:0.#} s");
    }

    private void RunCleanUp(Action cleanUp)
    {
        try { cleanUp(); }
        catch (Exception ex) { _options.Log?.Invoke($"Removing the output of an abandoned request failed: {ex.GetType().Name}."); }
    }

    private static async Task WriteAsync(Stream stream, byte[] bytes)
    {
        await stream.WriteAsync(bytes).ConfigureAwait(false);
        await stream.FlushAsync().ConfigureAwait(false);
    }

    private void Raise(HelperEvent e)
    {
        if (e.Name is Events.OutlookClosed or Events.OutlookAvailable && _lastHello is { } hello)
        {
            hello.OutlookRunning = e.Name == Events.OutlookAvailable;
            if (e.Name == Events.OutlookAvailable && OutlookProtocol.FromElement<OutlookAvailableData>(e.Data)?.ProfileName is { } profile) hello.ProfileName = profile;
        }
        var handlers = Event;
        if (handlers == null) return;
        foreach (var handler in handlers.GetInvocationList().Cast<Action<HelperEvent>>())
        {
            try { handler(e); }
            catch (Exception ex) { _options.Log?.Invoke($"An Outlook event handler failed: {ex.Message}"); }
        }
    }

    /// <summary>Maps a helper error code to the exception the engine understands.</summary>
    public static Exception MapError(string code, string message)
    {
        var detail = new OutlookHelperException(code, message);
        return code switch
        {
            ErrorCodes.OutlookNotRunning or ErrorCodes.StoreUnavailable or ErrorCodes.FolderNotFound or ErrorCodes.ProfileChanged
                or ErrorCodes.NewOutlookUnsupported or ErrorCodes.OutlookBusy => new ProviderUnavailableException(message, detail),
            ErrorCodes.SecurityPromptDenied => new UnauthorizedAccessException(message, detail),
            ErrorCodes.BodyNotAvailable => new OutlookBodyNotAvailableException(message),
            _ => detail, // item-not-found, bad-request, internal and codes from a newer helper
        };
    }

    /// <summary>The helper error code behind an exception produced by <see cref="MapError"/>, if any.</summary>
    public static string? ErrorCodeOf(Exception? ex) => ex switch
    {
        OutlookHelperException h => h.Code,
        { InnerException: OutlookHelperException h } => h.Code,
        _ => null,
    };

    public async ValueTask DisposeAsync()
    {
        if (_disposed) return;
        _disposed = true;
        var connection = Interlocked.Exchange(ref _connection, null);
        if (connection != null)
        {
            // Closing stdin asks the helper to release its COM references and exit on its own.
            try { connection.Process.Input.Dispose(); } catch { }
            if (connection.Reader != null)
            {
                try { await connection.Reader.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false); }
                catch (Exception ex) when (ex is TimeoutException or OperationCanceledException) { }
            }
            Retire(connection, "the agent is shutting down", countAsCrash: false, notify: false);
        }
    }

    private sealed class Connection(IHelperProcess process, DateTimeOffset started)
    {
        private int _dead;
        public IHelperProcess Process { get; } = process;
        public DateTimeOffset Started { get; } = started;
        public ConcurrentDictionary<long, Pending> Pending { get; } = new();
        /// <summary>Requests the caller gave up on, with what must be tidied if the helper still answers them.</summary>
        public ConcurrentDictionary<long, Action> Abandoned { get; } = new();
        public SemaphoreSlim WriteLock { get; } = new(1, 1);
        public Task? Reader { get; set; }
        public bool Dead => Volatile.Read(ref _dead) != 0;
        public bool MarkDead() => Interlocked.Exchange(ref _dead, 1) == 0;
    }

    private sealed class Pending(string op)
    {
        private readonly List<JsonElement?> _parts = [];
        public string Op { get; } = op;
        public Action? Touch { get; set; }
        public TaskCompletionSource<IReadOnlyList<JsonElement?>> Completion { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public void AddPart(JsonElement? part)
        {
            lock (_parts) _parts.Add(part);
            Touch?.Invoke(); // progress: the silence timer starts again
        }

        public void Complete(JsonElement? final)
        {
            lock (_parts)
            {
                _parts.Add(final);
                Completion.TrySetResult(_parts.ToArray());
            }
        }
    }
}

/// <summary>
/// One helper process is shared by every Outlook account of the user: Outlook runs a single MAPI
/// session, so several helpers would only compete for it. Clients are keyed by helper path and
/// reference counted; the helper exits when the last connector lets go.
/// </summary>
public static class SharedOutlookHelper
{
    private static readonly Lock Gate = new();
    private static readonly Dictionary<string, Entry> Clients = new(StringComparer.OrdinalIgnoreCase);

    public static Lease Acquire(string helperPath, OutlookHelperOptions? options = null) =>
        Acquire(Path.GetFullPath(helperPath), () => new ProcessHelperLauncher(helperPath), options);

    /// <summary>Shares one client per key. The launcher factory is only called when no client exists for the key yet.</summary>
    public static Lease Acquire(string key, Func<IHelperLauncher> launcher, OutlookHelperOptions? options = null)
    {
        lock (Gate)
        {
            if (!Clients.TryGetValue(key, out var entry))
                Clients[key] = entry = new Entry(new OutlookHelperClient(launcher(), options));
            entry.References++;
            return new Lease(key, entry.Client);
        }
    }

    private sealed class Entry(OutlookHelperClient client)
    {
        public OutlookHelperClient Client { get; } = client;
        public int References { get; set; }
    }

    public sealed class Lease : IAsyncDisposable
    {
        private readonly string _key;
        private int _released;

        internal Lease(string key, OutlookHelperClient client)
        {
            _key = key;
            Client = client;
        }

        public OutlookHelperClient Client { get; }

        public async ValueTask DisposeAsync()
        {
            if (Interlocked.Exchange(ref _released, 1) != 0) return;
            OutlookHelperClient? last = null;
            lock (Gate)
            {
                if (Clients.TryGetValue(_key, out var entry) && ReferenceEquals(entry.Client, Client) && --entry.References == 0)
                {
                    Clients.Remove(_key);
                    last = entry.Client;
                }
            }
            if (last != null) await last.DisposeAsync().ConfigureAwait(false);
        }
    }
}
