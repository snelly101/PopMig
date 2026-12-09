using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using MailBridge.Core;

namespace MailBridge.Connectors.Imap;

/// <summary>The server answered a command MailBridge sent itself (RETR) with -ERR.</summary>
internal sealed class Pop3RefusedException(string serverText) : IOException($"The POP3 server answered: {serverText}")
{
    public string ServerText { get; } = serverText;
}

/// <summary>
/// The byte stream of one POP3 connection: TCP, then TLS – either from the first byte, or after a mandatory
/// STLS. There is no third mode: if TLS cannot be established the connection is abandoned.
///
/// Why MailBridge sets the connection up itself instead of letting the mail library do it: the library's POP3
/// client can only return a retrieved message as an in-memory stream (see docs/compatibility.md §6.1). Owning the
/// stream lets <see cref="RetrieveAsync"/> issue RETR itself and write the answer straight into a file, so a large
/// message is never held in memory. Everything else (CAPA, authentication, STAT, UIDL, LIST, TOP, QUIT) is still
/// done by the library over <see cref="ForClient"/>. The two never use the connection at the same time.
///
/// The certificate is checked by the operating system's default rules (chain and host name; revocation as
/// configured). No validation callback is installed, so nothing can relax them.
/// </summary>
internal sealed class Pop3Wire : IAsyncDisposable
{
    private const int MaxLineBytes = 2048;
    private readonly SslStream _tls;
    private readonly byte[] _buffer = new byte[64 * 1024];
    private readonly byte[] _decoded = new byte[64 * 1024 + 2];

    private Pop3Wire(SslStream tls, Stream forClient)
    {
        _tls = tls;
        ForClient = forClient;
    }

    /// <summary>
    /// The stream handed to the mail library. It is encrypted by construction: there is no way to obtain one that
    /// is not. Every asynchronous read and write on it has a time limit (see <see cref="ClientStream"/>).
    /// </summary>
    public Stream ForClient { get; }

    public static async Task<Pop3Wire> ConnectAsync(MailEndpoint endpoint, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(endpoint.Host)) throw new ProviderUnavailableException("No server name is configured for this account.");
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(TimeSpan.FromSeconds(endpoint.TimeoutSeconds));
        var socket = new Socket(SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
        NetworkStream? network = null;
        SslStream? tls = null;
        try
        {
            await socket.ConnectAsync(endpoint.Host, endpoint.Port, limit.Token);
            network = new NetworkStream(socket, ownsSocket: true);

            byte[]? greeting = null;
            if (endpoint.Security == TransportSecurity.StartTlsRequired)
            {
                // RFC 2595 §4. Read one byte at a time: nothing the server sent before TLS may be left in a
                // buffer and be mistaken for an answer given inside TLS.
                greeting = await ReadPlainLineAsync(network, limit.Token);
                if (!IsOk(greeting)) throw new ProviderUnavailableException($"The POP3 server at {endpoint.Host} refused the connection: {Text(greeting)}");
                await network.WriteAsync("STLS\r\n"u8.ToArray(), limit.Token);
                await network.FlushAsync(limit.Token);
                var answer = await ReadPlainLineAsync(network, limit.Token);
                if (!IsOk(answer))
                    throw new ProviderUnavailableException($"The POP3 server at {endpoint.Host} does not offer STARTTLS (it answered: {Text(answer)}). MailBridge never falls back to an unencrypted connection.");
            }

            tls = new SslStream(network, leaveInnerStreamOpen: false);
            await tls.AuthenticateAsClientAsync(new SslClientAuthenticationOptions
            {
                TargetHost = endpoint.Host,
                EnabledSslProtocols = SslProtocols.None, // the operating system's current defaults
                CertificateRevocationCheckMode = endpoint.CheckRevocation ? X509RevocationMode.Online : X509RevocationMode.NoCheck,
            }, limit.Token);
            if (!tls.IsAuthenticated || !tls.IsEncrypted) throw new AuthenticationException("The connection is not encrypted.");

            // After STLS the server sends no second greeting, but the mail library expects to read one: give it the original.
            return new Pop3Wire(tls, new ClientStream(greeting, tls, endpoint.TimeoutSeconds * 1000));
        }
        catch (Exception ex)
        {
            if (tls != null) await tls.DisposeAsync();
            else if (network != null) await network.DisposeAsync();
            else socket.Dispose();
            if (ex is OperationCanceledException && !ct.IsCancellationRequested)
                throw new TimeoutException($"The POP3 server at {endpoint.Host}:{endpoint.Port} did not answer within {endpoint.TimeoutSeconds} s.");
            throw;
        }
    }

    /// <summary>
    /// RETR, streamed. Writes the message exactly as the server holds it (dot-stuffing removed, terminator not
    /// included) to <paramref name="destination"/>. Nothing on the server changes: RETR does not delete.
    /// </summary>
    /// <param name="index">Zero-based index of the message in this session.</param>
    /// <param name="silence">The longest the server may send nothing before the download is given up.</param>
    public async Task RetrieveAsync(int index, Stream destination, TimeSpan silence, CancellationToken ct)
    {
        // Through the same guarded stream as the library's own commands, so that the write has a time limit too.
        await ForClient.WriteAsync(Encoding.ASCII.GetBytes($"RETR {index + 1}\r\n"), ct);
        await ForClient.FlushAsync(ct);

        var filled = 0;
        var consumed = 0;

        // Status line.
        var status = new MemoryStream();
        while (true)
        {
            if (consumed == filled) { filled = await ReadAsync(silence, ct); consumed = 0; }
            var b = _buffer[consumed++];
            status.WriteByte(b);
            if (b == (byte)'\n') break;
            if (status.Length > MaxLineBytes) throw new InvalidDataException("The POP3 server sent an over-long status line.");
        }
        var line = status.ToArray();
        if (!IsOk(line)) throw new Pop3RefusedException(Text(line));

        // Multi-line data up to the line that holds a single dot (RFC 1939 §3).
        var state = Stuffing.LineStart;
        while (true)
        {
            if (consumed == filled) { filled = await ReadAsync(silence, ct); consumed = 0; }
            var n = 0;
            var end = false;
            while (consumed < filled && !end)
            {
                var b = _buffer[consumed++];
                switch (state)
                {
                    case Stuffing.LineStart:
                        if (b == (byte)'.') { state = Stuffing.Dot; break; }
                        _decoded[n++] = b;
                        state = b == (byte)'\n' ? Stuffing.LineStart : Stuffing.Middle;
                        break;
                    case Stuffing.Middle:
                        _decoded[n++] = b;
                        if (b == (byte)'\n') state = Stuffing.LineStart;
                        break;
                    case Stuffing.Dot:
                        if (b == (byte)'\r') { state = Stuffing.DotCr; break; }
                        if (b == (byte)'\n') { end = true; break; }             // ".\n": a lenient terminator
                        _decoded[n++] = b;                                       // the leading dot was stuffing: dropped
                        state = Stuffing.Middle;
                        break;
                    case Stuffing.DotCr:
                        if (b == (byte)'\n') { end = true; break; }
                        _decoded[n++] = (byte)'\r';                              // ".\r" followed by text: not a terminator
                        _decoded[n++] = b;
                        state = b == (byte)'\n' ? Stuffing.LineStart : Stuffing.Middle;
                        break;
                }
            }
            if (n > 0) await destination.WriteAsync(_decoded.AsMemory(0, n), ct);
            if (end) break;
        }
        // The server says nothing more until the next command. Anything left over would mean the two ends disagree
        // about where the message stopped, and the connection could not be trusted for another command.
        if (consumed != filled) throw new InvalidDataException("The POP3 server sent data after the end of the message.");
    }

    private enum Stuffing { LineStart, Middle, Dot, DotCr }

    private async Task<int> ReadAsync(TimeSpan silence, CancellationToken ct)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(silence);
        int n;
        try { n = await _tls.ReadAsync(_buffer, limit.Token); }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { throw new TimeoutException($"The POP3 server sent nothing for {silence.TotalSeconds:0} s during a download."); }
        if (n == 0) throw new IOException("The POP3 server closed the connection during a download.");
        return n;
    }

    private static async Task<byte[]> ReadPlainLineAsync(Stream stream, CancellationToken ct)
    {
        var line = new MemoryStream();
        var one = new byte[1];
        while (true)
        {
            if (await stream.ReadAsync(one, ct) == 0) throw new IOException("The POP3 server closed the connection before TLS was started.");
            line.WriteByte(one[0]);
            if (one[0] == (byte)'\n') return line.ToArray();
            if (line.Length > MaxLineBytes) throw new InvalidDataException("The POP3 server sent an over-long line before TLS was started.");
        }
    }

    private static bool IsOk(byte[] line) => line.Length >= 3 && line[0] == (byte)'+' && (line[1] | 0x20) == 'o' && (line[2] | 0x20) == 'k';

    private static string Text(byte[] line)
    {
        var text = Encoding.ASCII.GetString(line).TrimEnd('\r', '\n');
        return text.Length > 200 ? text[..200] : text;
    }

    public ValueTask DisposeAsync() => _tls.DisposeAsync();

    /// <summary>
    /// What the mail library talks over. It adds the two things the library would otherwise have done for a
    /// connection it opened itself:
    ///   * a time limit on every asynchronous read and write. The library applies its Timeout inside its own
    ///     socket stream; on a stream it is handed, an asynchronous read would wait for a silent server for ever.
    ///     The library sets ReadTimeout/WriteTimeout on this stream, and they are honoured here.
    ///   * after STLS, the server's greeting: it is sent once, before TLS, but the library expects to read it.
    /// A read that runs out of time leaves the TLS stream unusable; the session is then discarded by the caller.
    /// </summary>
    private sealed class ClientStream(byte[]? greeting, Stream inner, int timeoutMilliseconds) : Stream
    {
        private int _offset;
        private int _readTimeout = timeoutMilliseconds;
        private int _writeTimeout = timeoutMilliseconds;

        private bool Replaying => greeting != null && _offset < greeting.Length;

        private int Replay(Span<byte> buffer)
        {
            var n = Math.Min(buffer.Length, greeting!.Length - _offset);
            greeting.AsSpan(_offset, n).CopyTo(buffer);
            _offset += n;
            return n;
        }

        public override int Read(byte[] buffer, int offset, int count) => Replaying ? Replay(buffer.AsSpan(offset, count)) : inner.Read(buffer, offset, count);
        public override int Read(Span<byte> buffer) => Replaying ? Replay(buffer) : inner.Read(buffer);
        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) => ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (Replaying) return Replay(buffer.Span);
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            if (_readTimeout > 0) limit.CancelAfter(_readTimeout);
            try { return await inner.ReadAsync(buffer, limit.Token).ConfigureAwait(false); }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                throw new TimeoutException($"The POP3 server did not answer within {_readTimeout / 1000.0:0.#} s.");
            }
        }

        public override void Write(byte[] buffer, int offset, int count) => inner.Write(buffer, offset, count);
        public override void Write(ReadOnlySpan<byte> buffer) => inner.Write(buffer);
        public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) => WriteAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            if (_writeTimeout > 0) limit.CancelAfter(_writeTimeout);
            try { await inner.WriteAsync(buffer, limit.Token).ConfigureAwait(false); }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                throw new TimeoutException($"The POP3 server did not accept data within {_writeTimeout / 1000.0:0.#} s.");
            }
        }

        public override void Flush() => inner.Flush();
        public override Task FlushAsync(CancellationToken cancellationToken) => inner.FlushAsync(cancellationToken);

        public override bool CanRead => true;
        public override bool CanWrite => true;
        public override bool CanSeek => false;
        public override bool CanTimeout => true;

        /// <summary>Milliseconds; <see cref="Timeout.Infinite"/> switches the limit off.</summary>
        public override int ReadTimeout
        {
            get => _readTimeout;
            set { _readTimeout = value; if (inner.CanTimeout) inner.ReadTimeout = value; }
        }

        public override int WriteTimeout
        {
            get => _writeTimeout;
            set { _writeTimeout = value; if (inner.CanTimeout) inner.WriteTimeout = value; }
        }

        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            if (disposing) inner.Dispose();
            base.Dispose(disposing);
        }

        public override async ValueTask DisposeAsync()
        {
            await inner.DisposeAsync();
            await base.DisposeAsync();
        }
    }
}
