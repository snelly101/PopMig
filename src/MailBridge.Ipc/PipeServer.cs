using System.Text.Json;

namespace MailBridge.Ipc;

public delegate Task<object?> IpcHandler(string method, JsonElement? args, CancellationToken ct);

/// <summary>Accepts any number of local clients (desktop application, command line) and dispatches their calls.</summary>
public sealed class PipeServer(string name, IpcHandler handler, Action<string>? log = null) : IAsyncDisposable
{
    private readonly CancellationTokenSource _cts = new();
    private Task? _accept;

    public void Start() => _accept = Task.Run(AcceptLoopAsync);

    private async Task AcceptLoopAsync()
    {
        var ct = _cts.Token;
        while (!ct.IsCancellationRequested)
        {
            System.IO.Pipes.NamedPipeServerStream? pipe = null;
            try
            {
                pipe = IpcProtocol.CreateServer(name);
                await pipe.WaitForConnectionAsync(ct).ConfigureAwait(false);
                var connected = pipe;
                pipe = null;
                _ = Task.Run(() => ServeAsync(connected, ct), CancellationToken.None);
            }
            catch (OperationCanceledException) { break; }
            catch (Exception ex)
            {
                log?.Invoke("IPC accept failed: " + ex.GetType().Name + ": " + ex.Message);
                try { await Task.Delay(1000, ct).ConfigureAwait(false); } catch (OperationCanceledException) { break; }
            }
            finally { if (pipe != null) await pipe.DisposeAsync().ConfigureAwait(false); }
        }
    }

    private async Task ServeAsync(Stream pipe, CancellationToken ct)
    {
        await using var owner = pipe;
        var carry = new MemoryStream();
        var writeGate = new SemaphoreSlim(1, 1);
        try
        {
            while (!ct.IsCancellationRequested)
            {
                var line = await IpcProtocol.ReadLineAsync(pipe, carry, ct).ConfigureAwait(false);
                if (line == null) break;
                IpcRequest? request;
                try { request = JsonSerializer.Deserialize<IpcRequest>(line, IpcProtocol.Json); }
                catch (JsonException) { break; }
                if (request == null) break;
                // Calls on one connection may overlap (a long verification must not block status polling).
                _ = Task.Run(async () =>
                {
                    IpcResponse response;
                    try
                    {
                        var result = await handler(request.Method, request.Args, ct).ConfigureAwait(false);
                        response = new IpcResponse(request.Id, true, result == null ? null : JsonSerializer.SerializeToElement(result, result.GetType(), IpcProtocol.Json), null, null);
                    }
                    catch (IpcException ex) { response = new IpcResponse(request.Id, false, null, ex.Message, ex.Code); }
                    catch (OperationCanceledException) { response = new IpcResponse(request.Id, false, null, "The operation was cancelled.", IpcErrors.Failed); }
                    catch (ArgumentException ex) { response = new IpcResponse(request.Id, false, null, ex.Message, IpcErrors.Invalid); }
                    catch (Exception ex) { response = new IpcResponse(request.Id, false, null, ex.Message, Classify(ex)); }
                    await writeGate.WaitAsync(CancellationToken.None).ConfigureAwait(false);
                    try { await IpcProtocol.WriteLineAsync(pipe, response, CancellationToken.None).ConfigureAwait(false); }
                    catch (Exception) { /* client went away */ }
                    finally { writeGate.Release(); }
                }, CancellationToken.None);
            }
        }
        catch (Exception ex) when (ex is IOException or OperationCanceledException or InvalidDataException or ObjectDisposedException) { }
    }

    private static string Classify(Exception ex) => ex switch
    {
        Core.AuthenticationRequiredException => IpcErrors.Auth,
        Core.ProviderUnavailableException => IpcErrors.Unavailable,
        KeyNotFoundException => IpcErrors.NotFound,
        _ => IpcErrors.Failed,
    };

    public async ValueTask DisposeAsync()
    {
        _cts.Cancel();
        if (_accept != null) { try { await _accept.ConfigureAwait(false); } catch { /* stopping */ } }
        _cts.Dispose();
    }
}
