using System.Collections.Concurrent;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.RegularExpressions;

namespace MailBridge.IntegrationTests;

/// <summary>
/// A TLS relay in front of a test server's IMAP port. Everything is the real server's traffic; the relay only
/// watches it and, when asked, takes something away:
///   * <see cref="HideUidPlusAndMove"/> makes the server look like one without UIDPLUS and MOVE: the two words are
///     removed from every capability list, APPENDUID/COPYUID response codes are removed, and MOVE commands are refused;
///   * message downloads (BODY.PEEK[] fetches) are counted, can be held back so that overlap becomes observable,
///     and the connection carrying one can be cut.
/// It understands IMAP literals, so message content passes through untouched and is never inspected.
/// </summary>
public sealed partial class ImapSpyProxy : IAsyncDisposable
{
    private readonly int _targetPort;
    private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
    private readonly CancellationTokenSource _cts = new();
    private readonly X509Certificate2 _certificate;
    private readonly Lock _gate = new();
    private readonly SemaphoreSlim _arrived = new(0);
    private int _inFlight, _maxInFlight, _bodyFetches, _connections, _cutNext;

    public int Port { get; }
    public bool HideUidPlusAndMove { get; init; }
    /// <summary>Every download command waits this long before it is passed on.</summary>
    public TimeSpan HoldBodyFetch { get; init; }
    /// <summary>A download command is held until this many are waiting together (or <see cref="HoldTimeout"/> passes).</summary>
    public int HoldUntilConcurrent { get; init; }
    public TimeSpan HoldTimeout { get; init; } = TimeSpan.FromSeconds(15);

    public int Connections => Volatile.Read(ref _connections);
    public int BodyFetches => Volatile.Read(ref _bodyFetches);
    public int MaxConcurrentBodyFetches => Volatile.Read(ref _maxInFlight);
    /// <summary>The command words the client sent ("UID FETCH", "APPEND", "STORE"…), in order.</summary>
    public ConcurrentQueue<string> Commands { get; } = new();

    /// <summary>The connection that carries the next download is closed instead of answering it.</summary>
    public void CutNextBodyFetch() => Interlocked.Exchange(ref _cutNext, 1);

    /// <summary>Closes every connection that is open right now, as a network failure would.</summary>
    public void CutAll()
    {
        foreach (var (client, _) in _open) { try { client.Close(); } catch (Exception ex) when (ex is IOException or SocketException or ObjectDisposedException) { } }
    }

    private readonly ConcurrentDictionary<TcpClient, byte> _open = new();

    public ImapSpyProxy(DovecotFixture dovecot, int? targetPort = null)
    {
        _targetPort = targetPort ?? dovecot.ImapPort;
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

    /// <summary>Length of the literal a line announces at its end ("{123}" or "{123+}"), or -1.</summary>
    private static long LiteralLength(string line)
    {
        var m = LiteralPattern().Match(line);
        return m.Success ? long.Parse(m.Groups[1].Value) : -1;
    }

    private static async Task CopyExactlyAsync(Stream from, Stream to, long count, SemaphoreSlim? writeLock, CancellationToken ct)
    {
        var buffer = new byte[81920];
        while (count > 0)
        {
            var n = await from.ReadAsync(buffer.AsMemory(0, (int)Math.Min(buffer.Length, count)), ct);
            if (n == 0) throw new IOException("connection closed inside a literal");
            if (writeLock != null) await writeLock.WaitAsync(ct);
            try { await to.WriteAsync(buffer.AsMemory(0, n), ct); }
            finally { writeLock?.Release(); }
            count -= n;
        }
        await to.FlushAsync(ct);
    }

    private async Task RelayAsync(TcpClient client)
    {
        var ct = _cts.Token;
        var downloading = new ConcurrentDictionary<string, byte>();
        try
        {
            using var accepted = client;
            _open[client] = 0;
            await using var down = new SslStream(client.GetStream());
            await down.AuthenticateAsServerAsync(new SslServerAuthenticationOptions { ServerCertificate = _certificate, EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13 }, ct);
            using var server = new TcpClient();
            await server.ConnectAsync(IPAddress.Loopback, _targetPort, ct);
            // The hop to the real test server is inside the test; only the product's own connection is validated.
            await using var up = new SslStream(server.GetStream(), false, (_, _, _, _) => true);
            await up.AuthenticateAsClientAsync(new SslClientAuthenticationOptions { TargetHost = "localhost" }, ct);
            var toClientLock = new SemaphoreSlim(1, 1);

            async Task SendToClientAsync(byte[] bytes)
            {
                await toClientLock.WaitAsync(ct);
                try { await down.WriteAsync(bytes, ct); await down.FlushAsync(ct); } finally { toClientLock.Release(); }
            }

            var toClient = Task.Run(async () =>
            {
                while (await ReadLineAsync(up, ct) is { } line)
                {
                    var text = Encoding.Latin1.GetString(line);
                    if (HideUidPlusAndMove)
                    {
                        if (CapabilityLine().IsMatch(text)) text = HiddenWords().Replace(text, "");
                        text = UidPlusCode().Replace(text, "$1");
                    }
                    var tag = text.Split(' ', 2)[0];
                    if (TaggedCompletion().IsMatch(text) && downloading.TryRemove(tag, out byte _)) Interlocked.Decrement(ref _inFlight);
                    await SendToClientAsync(Encoding.Latin1.GetBytes(text));
                    var literal = LiteralLength(text);
                    if (literal >= 0) await CopyExactlyAsync(up, down, literal, toClientLock, ct);
                }
            }, ct);

            var commandStart = true;
            while (await ReadLineAsync(down, ct) is { } line)
            {
                var text = Encoding.Latin1.GetString(line);
                if (commandStart)
                {
                    var words = text.TrimEnd('\r', '\n').Split(' ');
                    var tag = words[0];
                    var verb = words.Length > 1 ? words[1].ToUpperInvariant() : "";
                    if (verb == "UID" && words.Length > 2) verb += " " + words[2].ToUpperInvariant();
                    if (verb.Length > 0) Commands.Enqueue(verb);

                    if (HideUidPlusAndMove && verb is "MOVE" or "UID MOVE" or "UID EXPUNGE")
                    {
                        await SendToClientAsync(Encoding.ASCII.GetBytes($"{tag} BAD Unknown command.\r\n"));
                        continue;
                    }
                    if (text.Contains("BODY.PEEK[]", StringComparison.OrdinalIgnoreCase))
                    {
                        Interlocked.Increment(ref _bodyFetches);
                        if (Interlocked.Exchange(ref _cutNext, 0) == 1) return; // the usings close both ends
                        downloading[tag] = 0;
                        int now;
                        lock (_gate) { now = ++_inFlight; if (now > _maxInFlight) _maxInFlight = now; }
                        if (HoldUntilConcurrent > 1)
                        {
                            // Hold until enough downloads are waiting side by side; each arrival wakes the others.
                            _arrived.Release(HoldUntilConcurrent);
                            var deadline = DateTime.UtcNow + HoldTimeout;
                            while (Volatile.Read(ref _maxInFlight) < HoldUntilConcurrent && DateTime.UtcNow < deadline)
                                await _arrived.WaitAsync(TimeSpan.FromMilliseconds(50), ct);
                        }
                        else if (HoldBodyFetch > TimeSpan.Zero) await Task.Delay(HoldBodyFetch, ct);
                    }
                }
                await up.WriteAsync(line, ct);
                await up.FlushAsync(ct);
                var literal = LiteralLength(text);
                if (literal >= 0) await CopyExactlyAsync(down, up, literal, null, ct);
                commandStart = literal < 0;
            }
            await toClient.WaitAsync(TimeSpan.FromSeconds(2), ct);
        }
        catch (Exception ex) when (ex is IOException or OperationCanceledException or AuthenticationException or SocketException or ObjectDisposedException or TimeoutException) { /* connection ended */ }
        finally
        {
            // A connection that ends with a download outstanding no longer counts as one in flight.
            for (var n = downloading.Count; n > 0; n--) Interlocked.Decrement(ref _inFlight);
            _open.TryRemove(client, out byte _);
        }
    }

    public ValueTask DisposeAsync()
    {
        _cts.Cancel();
        _listener.Stop();
        _certificate.Dispose();
        return ValueTask.CompletedTask;
    }

    [GeneratedRegex(@"\{(\d+)\+?\}\r\n$")]
    private static partial Regex LiteralPattern();

    [GeneratedRegex(@"^(\* CAPABILITY |\* OK \[CAPABILITY |\S+ OK \[CAPABILITY )")]
    private static partial Regex CapabilityLine();

    [GeneratedRegex(@" (UIDPLUS|MOVE)(?=[ \]\r])")]
    private static partial Regex HiddenWords();

    [GeneratedRegex(@"^(\S+ OK )\[(?:APPENDUID|COPYUID) [^\]]*\] ")]
    private static partial Regex UidPlusCode();

    [GeneratedRegex(@"^\S+ (OK|NO|BAD)[ \r]")]
    private static partial Regex TaggedCompletion();
}
