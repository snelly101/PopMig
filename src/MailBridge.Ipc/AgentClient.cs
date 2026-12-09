using System.Collections.Concurrent;
using System.IO.Pipes;
using System.Text.Json;
using MailBridge.Core;
using MailBridge.Engine;
using MailBridge.Storage;

namespace MailBridge.Ipc;

/// <summary>Raised when no agent is running for the current user (nobody signed in to the desktop, or it was shut down).</summary>
public sealed class AgentNotRunningException() : Exception("MailBridge is not running for this user.");

/// <summary>Raised when the agent accepted the connection but did not answer a call within its time limit (hung, or stopped at a breakpoint).</summary>
public sealed class AgentNotRespondingException(string method, TimeSpan limit)
    : Exception($"MailBridge did not answer '{method}' within {(limit.TotalSeconds >= 1 ? $"{limit.TotalSeconds:0} second(s)" : $"{limit.TotalMilliseconds:0} ms")}.")
{
    public string Method { get; } = method;
    public TimeSpan Limit { get; } = limit;
}

/// <summary>Client side of the control channel, used by the desktop application and the command line.</summary>
public sealed class AgentClient : IAsyncDisposable
{
    private readonly NamedPipeClientStream _pipe;
    private readonly ConcurrentDictionary<long, TaskCompletionSource<IpcResponse>> _pending = new();
    private readonly SemaphoreSlim _writeGate = new(1, 1);
    private readonly CancellationTokenSource _cts = new();
    private Task? _reader;
    private long _next;
    private volatile bool _closed;

    private AgentClient(NamedPipeClientStream pipe) => _pipe = pipe;

    /// <summary>False as soon as the other end has gone, even where the operating system still reports the pipe as open.</summary>
    public bool IsConnected => !_closed && _pipe.IsConnected;

    public static async Task<AgentClient> ConnectAsync(int timeoutMs = 2000, string? pipeName = null, CancellationToken ct = default)
    {
        var pipe = new NamedPipeClientStream(".", pipeName ?? IpcProtocol.PipeName(), PipeDirection.InOut, IpcProtocol.ClientOptions);
        try
        {
            // The framework's ConnectAsync waits on a thread-pool thread for the whole timeout. Waiting for an agent
            // that is not there (which is the normal case while it starts, or after it was stopped) must not take
            // threads away from everything else, so the wait is done in short slices on a thread of its own.
            await Task.Factory.StartNew(() =>
            {
                var watch = System.Diagnostics.Stopwatch.StartNew();
                while (true)
                {
                    ct.ThrowIfCancellationRequested();
                    var left = timeoutMs - (int)watch.ElapsedMilliseconds;
                    try { pipe.Connect(Math.Clamp(left, 1, 100)); return; }
                    catch (TimeoutException) when (left > 100) { }
                }
            }, ct, TaskCreationOptions.LongRunning, TaskScheduler.Default).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is TimeoutException or IOException or UnauthorizedAccessException)
        {
            await pipe.DisposeAsync().ConfigureAwait(false);
            throw new AgentNotRunningException();
        }
        catch (OperationCanceledException)
        {
            await pipe.DisposeAsync().ConfigureAwait(false);
            throw;
        }
        // Nothing is sent until the other end is proven to be this user's own agent.
        if (!IpcProtocol.ServerIsTrusted(pipe))
        {
            await pipe.DisposeAsync().ConfigureAwait(false);
            throw new AgentNotRunningException();
        }
        var client = new AgentClient(pipe);
        client._reader = Task.Run(client.ReadLoopAsync);
        return client;
    }

    private async Task ReadLoopAsync()
    {
        var carry = new MemoryStream();
        try
        {
            while (!_cts.IsCancellationRequested)
            {
                var line = await IpcProtocol.ReadLineAsync(_pipe, carry, _cts.Token).ConfigureAwait(false);
                if (line == null) break;
                var response = JsonSerializer.Deserialize<IpcResponse>(line, IpcProtocol.Json);
                if (response != null && _pending.TryRemove(response.Id, out var tcs)) tcs.TrySetResult(response);
            }
        }
        catch (Exception ex) when (ex is IOException or OperationCanceledException or ObjectDisposedException or JsonException or InvalidDataException) { }
        // Nothing will ever be read again: fail what is waiting, and whatever is asked from now on.
        _closed = true;
        foreach (var p in _pending) if (_pending.TryRemove(p.Key, out var tcs)) tcs.TrySetException(new AgentNotRunningException());
    }

    public async Task<T> CallAsync<T>(string method, object? args = null, CancellationToken ct = default)
    {
        if (_closed) throw new AgentNotRunningException();
        var id = Interlocked.Increment(ref _next);
        var tcs = new TaskCompletionSource<IpcResponse>(TaskCreationOptions.RunContinuationsAsynchronously);
        _pending[id] = tcs;
        // The reader may have finished between the check and the registration; a call must never wait for an answer nobody will read.
        if (_closed && _pending.TryRemove(id, out _)) throw new AgentNotRunningException();
        var request = new IpcRequest(id, method, args == null ? null : JsonSerializer.SerializeToElement(args, args.GetType(), IpcProtocol.Json));
        try { await _writeGate.WaitAsync(ct).ConfigureAwait(false); }
        catch (OperationCanceledException) { _pending.TryRemove(id, out _); throw; }
        try { await IpcProtocol.WriteLineAsync(_pipe, request, ct).ConfigureAwait(false); }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException) { _pending.TryRemove(id, out _); throw new AgentNotRunningException(); }
        catch (OperationCanceledException) { _pending.TryRemove(id, out _); throw; }
        finally { _writeGate.Release(); }
        using var reg = ct.Register(() => { if (_pending.TryRemove(id, out var t)) t.TrySetCanceled(ct); });
        var response = await tcs.Task.ConfigureAwait(false);
        if (!response.Ok) throw new IpcException(response.Error ?? "The request failed.", response.ErrorCode ?? IpcErrors.Failed);
        if (response.Result == null) return default!;
        return response.Result.Value.Deserialize<T>(IpcProtocol.Json)!;
    }

    public Task CallAsync(string method, object? args = null, CancellationToken ct = default) => CallAsync<JsonElement?>(method, args, ct);

    /// <summary>
    /// A call with a time limit. When the agent does not answer in time <see cref="AgentNotRespondingException"/>
    /// is thrown; the agent may still complete the request (a verification that was started keeps running).
    /// </summary>
    public async Task<T> CallAsync<T>(string method, object? args, TimeSpan timeout, CancellationToken ct = default)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(timeout);
        try { return await CallAsync<T>(method, args, limit.Token).ConfigureAwait(false); }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { throw new AgentNotRespondingException(method, timeout); }
    }

    public Task CallAsync(string method, object? args, TimeSpan timeout, CancellationToken ct = default) => CallAsync<JsonElement?>(method, args, timeout, ct);

    // Typed conveniences for the calls used from more than one place.
    public Task<HelloResult> HelloAsync(CancellationToken ct = default) => CallAsync<HelloResult>(Api.Hello, null, ct);
    public Task<EngineStatus> StatusAsync(CancellationToken ct = default) => CallAsync<EngineStatus>(Api.Status, null, ct);
    public Task PauseAsync(ScopeArgs scope, CancellationToken ct = default) => CallAsync(Api.Pause, scope, ct);
    public Task ResumeAsync(ScopeArgs scope, CancellationToken ct = default) => CallAsync(Api.Resume, scope, ct);
    public Task<CountResult> DeltaAsync(ScopeArgs scope, CancellationToken ct = default) => CallAsync<CountResult>(Api.Delta, scope, ct);
    public Task<VerificationReport> VerifyAsync(VerifyArgs args, CancellationToken ct = default) => CallAsync<VerificationReport>(Api.Verify, args, ct);
    public Task<CutoverReport> CutoverAsync(CutoverArgs args, CancellationToken ct = default) => CallAsync<CutoverReport>(Api.Cutover, args, ct);
    public Task<PathResult> ExportReportAsync(ReportArgs args, CancellationToken ct = default) => CallAsync<PathResult>(Api.ReportExport, args, ct);
    public Task<List<SourceView>> SourcesAsync(CancellationToken ct = default) => CallAsync<List<SourceView>>(Api.SourcesList, null, ct);
    public Task<List<MailboxView>> MailboxesAsync(CancellationToken ct = default) => CallAsync<List<MailboxView>>(Api.MailboxesList, null, ct);
    public Task<List<SetView>> SetsAsync(CancellationToken ct = default) => CallAsync<List<SetView>>(Api.SetsList, null, ct);
    public Task<List<IssueRow>> IssuesAsync(ListArgs args, CancellationToken ct = default) => CallAsync<List<IssueRow>>(Api.IssuesList, args, ct);
    public Task<List<ConflictRow>> ConflictsAsync(ListArgs args, CancellationToken ct = default) => CallAsync<List<ConflictRow>>(Api.ConflictsList, args, ct);
    public Task<List<ActivityRow>> ActivityAsync(ActivityArgs args, CancellationToken ct = default) => CallAsync<List<ActivityRow>>(Api.ActivityList, args, ct);
    public Task<QueuePage> QueueAsync(QueueArgs args, CancellationToken ct = default) => CallAsync<QueuePage>(Api.QueueList, args, ct);
    public Task<EngineSettings> SettingsAsync(CancellationToken ct = default) => CallAsync<EngineSettings>(Api.SettingsGet, null, ct);

    public async ValueTask DisposeAsync()
    {
        _cts.Cancel();
        await _pipe.DisposeAsync().ConfigureAwait(false);
        if (_reader != null) { try { await _reader.ConfigureAwait(false); } catch { /* closing */ } }
        _cts.Dispose();
    }
}
