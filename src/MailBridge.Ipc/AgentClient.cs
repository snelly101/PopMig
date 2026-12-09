using System.Collections.Concurrent;
using System.IO.Pipes;
using System.Text.Json;
using MailBridge.Core;
using MailBridge.Engine;
using MailBridge.Storage;

namespace MailBridge.Ipc;

/// <summary>Raised when no agent is running for the current user (nobody signed in to the desktop, or it was shut down).</summary>
public sealed class AgentNotRunningException() : Exception("MailBridge is not running for this user.");

/// <summary>Client side of the control channel, used by the desktop application and the command line.</summary>
public sealed class AgentClient : IAsyncDisposable
{
    private readonly NamedPipeClientStream _pipe;
    private readonly ConcurrentDictionary<long, TaskCompletionSource<IpcResponse>> _pending = new();
    private readonly SemaphoreSlim _writeGate = new(1, 1);
    private readonly CancellationTokenSource _cts = new();
    private Task? _reader;
    private long _next;

    private AgentClient(NamedPipeClientStream pipe) => _pipe = pipe;

    public bool IsConnected => _pipe.IsConnected;

    public static async Task<AgentClient> ConnectAsync(int timeoutMs = 2000, string? pipeName = null, CancellationToken ct = default)
    {
        var pipe = new NamedPipeClientStream(".", pipeName ?? IpcProtocol.PipeName(), PipeDirection.InOut, IpcProtocol.ClientOptions);
        try { await pipe.ConnectAsync(timeoutMs, ct).ConfigureAwait(false); }
        catch (Exception ex) when (ex is TimeoutException or IOException or UnauthorizedAccessException)
        {
            await pipe.DisposeAsync().ConfigureAwait(false);
            throw new AgentNotRunningException();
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
        foreach (var p in _pending) if (_pending.TryRemove(p.Key, out var tcs)) tcs.TrySetException(new AgentNotRunningException());
    }

    public async Task<T> CallAsync<T>(string method, object? args = null, CancellationToken ct = default)
    {
        var id = Interlocked.Increment(ref _next);
        var tcs = new TaskCompletionSource<IpcResponse>(TaskCreationOptions.RunContinuationsAsynchronously);
        _pending[id] = tcs;
        var request = new IpcRequest(id, method, args == null ? null : JsonSerializer.SerializeToElement(args, args.GetType(), IpcProtocol.Json));
        await _writeGate.WaitAsync(ct).ConfigureAwait(false);
        try { await IpcProtocol.WriteLineAsync(_pipe, request, ct).ConfigureAwait(false); }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException) { _pending.TryRemove(id, out _); throw new AgentNotRunningException(); }
        finally { _writeGate.Release(); }
        using var reg = ct.Register(() => { if (_pending.TryRemove(id, out var t)) t.TrySetCanceled(ct); });
        var response = await tcs.Task.ConfigureAwait(false);
        if (!response.Ok) throw new IpcException(response.Error ?? "The request failed.", response.ErrorCode ?? IpcErrors.Failed);
        if (response.Result == null) return default!;
        return response.Result.Value.Deserialize<T>(IpcProtocol.Json)!;
    }

    public Task CallAsync(string method, object? args = null, CancellationToken ct = default) => CallAsync<JsonElement?>(method, args, ct);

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
