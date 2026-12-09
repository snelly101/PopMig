using System.Collections.Concurrent;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography.X509Certificates;
using System.Text;

namespace MailBridge.IntegrationTests;

/// <summary>
/// A TLS relay in front of the test server's POP3 port that counts what the client does: how many times it
/// connects and how often it sends each command. Optionally it behaves like a server that
///   * supports UIDL but does not announce it in CAPA (<see cref="HideUidlCapability"/>), or
///   * has no UIDL at all (<see cref="RefuseUidl"/>: not announced, and every UIDL command is refused).
/// Everything else is the real server's traffic, passed through unchanged.
/// </summary>
public sealed class Pop3SpyProxy : IAsyncDisposable
{
    private readonly DovecotFixture _dovecot;
    private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
    private readonly CancellationTokenSource _cts = new();
    private readonly X509Certificate2 _certificate;
    private readonly ConcurrentDictionary<string, int> _commands = new(StringComparer.OrdinalIgnoreCase);
    private int _connections;

    public int Port { get; }
    public bool HideUidlCapability { get; init; }
    public bool RefuseUidl { get; init; }

    /// <summary>Connections accepted so far: one per POP3 session of the client.</summary>
    public int Connections => Volatile.Read(ref _connections);

    /// <summary>How often the client sent a command ("TOP", "RETR", "QUIT", "DELE"…).</summary>
    public int Count(string command) => _commands.GetValueOrDefault(command);

    public Pop3SpyProxy(DovecotFixture dovecot)
    {
        _dovecot = dovecot;
        _certificate = X509Certificate2.CreateFromPemFile(Path.Combine(dovecot.Dir, "server.crt"), Path.Combine(dovecot.Dir, "server.key"));
        _listener.Start();
        Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
        _ = Task.Run(AcceptAsync);
    }

    private async Task AcceptAsync()
    {
        while (!_cts.IsCancellationRequested)
        {
            TcpClient client;
            try { client = await _listener.AcceptTcpClientAsync(_cts.Token); }
            catch (Exception ex) when (ex is OperationCanceledException or SocketException or ObjectDisposedException) { return; }
            Interlocked.Increment(ref _connections);
            _ = Task.Run(() => RelayAsync(client));
        }
    }

    private static async Task<byte[]?> ReadLineAsync(Stream stream, CancellationToken ct)
    {
        var line = new MemoryStream();
        var one = new byte[1];
        while (true)
        {
            var n = await stream.ReadAsync(one, ct);
            if (n == 0) return line.Length == 0 ? null : line.ToArray();
            line.WriteByte(one[0]);
            if (one[0] == (byte)'\n') return line.ToArray();
        }
    }

    private async Task RelayAsync(TcpClient client)
    {
        var ct = _cts.Token;
        try
        {
            using var accepted = client;
            await using var down = new SslStream(client.GetStream());
            await down.AuthenticateAsServerAsync(new SslServerAuthenticationOptions { ServerCertificate = _certificate, EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13 }, ct);
            using var server = new TcpClient();
            await server.ConnectAsync(IPAddress.Loopback, _dovecot.Pop3Port, ct);
            // The hop to the real test server is inside the test; only the product's own connection is validated.
            await using var up = new SslStream(server.GetStream(), false, (_, _, _, _) => true);
            await up.AuthenticateAsClientAsync(new SslClientAuthenticationOptions { TargetHost = "localhost" }, ct);
            var gate = new SemaphoreSlim(1, 1);

            var toClient = Task.Run(async () =>
            {
                while (await ReadLineAsync(up, ct) is { } line)
                {
                    var text = Encoding.ASCII.GetString(line).TrimEnd('\r', '\n');
                    if ((HideUidlCapability || RefuseUidl) && text is "UIDL" or "PIPELINING") continue;   // not announced in CAPA
                    await gate.WaitAsync(ct);
                    try { await down.WriteAsync(line, ct); await down.FlushAsync(ct); } finally { gate.Release(); }
                }
            }, ct);

            while (await ReadLineAsync(down, ct) is { } line)
            {
                var verb = Encoding.ASCII.GetString(line).TrimEnd('\r', '\n').Split(' ', 2)[0].ToUpperInvariant();
                _commands.AddOrUpdate(verb, 1, (_, n) => n + 1);
                if (RefuseUidl && verb == "UIDL")
                {
                    await gate.WaitAsync(ct);
                    try { await down.WriteAsync("-ERR Unknown command.\r\n"u8.ToArray(), ct); await down.FlushAsync(ct); } finally { gate.Release(); }
                    continue;
                }
                await up.WriteAsync(line, ct);
                await up.FlushAsync(ct);
            }
            await toClient.WaitAsync(TimeSpan.FromSeconds(2), ct);
        }
        catch (Exception ex) when (ex is IOException or OperationCanceledException or AuthenticationException or SocketException or ObjectDisposedException or TimeoutException) { /* connection ended */ }
    }

    public ValueTask DisposeAsync()
    {
        _cts.Cancel();
        _listener.Stop();
        _certificate.Dispose();
        return ValueTask.CompletedTask;
    }
}
