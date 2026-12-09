using System.Net.Sockets;
using System.Security.Authentication;
using System.Text.RegularExpressions;
using MailBridge.Core;
using MailKit;
using MailKit.Net.Imap;
using MailKit.Security;

namespace MailBridge.Connectors.Imap;

public enum TransportSecurity
{
    /// <summary>TLS from the first byte (IMAPS 993 / POP3S 995).</summary>
    Tls,
    /// <summary>STARTTLS is mandatory; the connection is abandoned if the server does not offer it.</summary>
    StartTlsRequired,
}

/// <summary>How a mail client proves its identity. Implementations never log what they send.</summary>
public interface IMailAuthenticator
{
    Task AuthenticateAsync(IMailService client, CancellationToken ct);
}

public sealed class PasswordAuthenticator(string user, Func<string?> password) : IMailAuthenticator
{
    public async Task AuthenticateAsync(IMailService client, CancellationToken ct)
    {
        var secret = password() ?? throw new AuthenticationRequiredException("No password is stored for this account. Open the account and enter it again.");
        await client.AuthenticateAsync(user, secret, ct);
    }
}

/// <summary>SASL XOAUTH2 / OAUTHBEARER with a token obtained elsewhere (MSAL for Microsoft 365).</summary>
public sealed class OAuthAuthenticator(string user, Func<CancellationToken, Task<string>> accessToken) : IMailAuthenticator
{
    public async Task AuthenticateAsync(IMailService client, CancellationToken ct)
    {
        var token = await accessToken(ct);
        // The user name in the SASL string selects the mailbox. For a shared mailbox it is the shared
        // mailbox address while the token belongs to the delegate (see docs/compatibility.md §1).
        await client.AuthenticateAsync(new SaslMechanismOAuth2(user, token), ct);
    }
}

public sealed record MailEndpoint(string Host, int Port, TransportSecurity Security, int TimeoutSeconds = 60)
{
    /// <summary>
    /// Online revocation checking. On by default; may be switched off per account for servers whose private
    /// certificate authority publishes no revocation endpoint. Chain and host-name validation always stay on.
    /// </summary>
    public bool CheckRevocation { get; init; } = true;

    public SecureSocketOptions Options => Security == TransportSecurity.Tls ? SecureSocketOptions.SslOnConnect : SecureSocketOptions.StartTls;

    public static MailEndpoint FromSettings(SourceAccount account, int defaultTlsPort, int defaultStartTlsPort)
    {
        var security = account.Setting("security", "tls").Equals("starttls", StringComparison.OrdinalIgnoreCase) ? TransportSecurity.StartTlsRequired : TransportSecurity.Tls;
        var port = int.TryParse(account.Setting("port"), out var p) ? p : security == TransportSecurity.Tls ? defaultTlsPort : defaultStartTlsPort;
        var timeout = int.TryParse(account.Setting("timeoutSeconds"), out var t) ? Math.Clamp(t, 10, 600) : 60;
        return new MailEndpoint(account.Setting("host"), port, security, timeout) { CheckRevocation = !account.Setting("checkRevocation", "true").Equals("false", StringComparison.OrdinalIgnoreCase) };
    }
}

public static partial class MailErrors
{
    /// <summary>Translate MailKit/network failures into the engine's error classes. Never includes credentials.</summary>
    public static Exception Translate(Exception ex, string what)
    {
        switch (ex)
        {
            case OperationCanceledException or AuthenticationRequiredException or ProviderUnavailableException or ThrottledException or QuotaExceededException or PermanentItemException or MoveNotSupportedException:
                return ex;
            case MailKit.Security.AuthenticationException:
                return new AuthenticationRequiredException($"{what}: the server rejected the sign-in. {Trim(ex.Message)}", ex);
            case SslHandshakeException or System.Security.Authentication.AuthenticationException:
                return new ProviderUnavailableException($"{what}: the TLS certificate or handshake was not accepted. MailBridge never falls back to an unencrypted connection. {Trim(ex.Message)}", ex);
            case ImapCommandException cmd:
                {
                    var text = cmd.ResponseText ?? cmd.Message;
                    if (Contains(text, "throttl") || Contains(text, "backoff") || Contains(text, "too many") || Contains(text, "rate limit"))
                        return new ThrottledException($"{what}: {Trim(text)}", SuggestedBackoff(text));
                    if (Contains(text, "quota") || Contains(text, "mailbox is full") || Contains(text, "over limit"))
                        return new QuotaExceededException($"{what}: {Trim(text)}");
                    if (Contains(text, "too large") || Contains(text, "exceeds") || Contains(text, "size limit") || Contains(text, "TOOBIG"))
                        return new PermanentItemException($"{what}: the server refused the message as too large. {Trim(text)}");
                    if (Contains(text, "AUTHENTICATIONFAILED") || Contains(text, "not authenticated") || Contains(text, "AUTHORIZATIONFAILED"))
                        return new AuthenticationRequiredException($"{what}: {Trim(text)}", ex);
                    return new IOException($"{what}: the server answered {cmd.Response}: {Trim(text)}", ex);
                }
            case ServiceNotConnectedException or ServiceNotAuthenticatedException or SocketException or TimeoutException or ImapProtocolException or ProtocolException:
                return new ProviderUnavailableException($"{what}: connection lost or server unreachable. {Trim(ex.Message)}", ex);
            case IOException:
                return ex;
            default:
                return ex;
        }
    }

    /// <summary>
    /// The wait a server asks for in its throttling text. Exchange Online answers a throttled IMAP command with
    /// "Request is throttled. Suggested Backoff Time: 165839 milliseconds" (wording as reported by clients; see
    /// docs/compatibility.md §2.3). Null when the text names no time. A unit other than milliseconds is honoured when
    /// the server writes one; an absurd value is capped so a garbled answer cannot park an account for days.
    /// </summary>
    public static TimeSpan? SuggestedBackoff(string? responseText)
    {
        if (string.IsNullOrEmpty(responseText)) return null;
        var match = BackoffPattern().Match(responseText);
        if (!match.Success || !double.TryParse(match.Groups[1].Value, System.Globalization.NumberStyles.AllowDecimalPoint, System.Globalization.CultureInfo.InvariantCulture, out var value)) return null;
        var unit = match.Groups[2].Value.ToLowerInvariant();
        var wait = unit switch
        {
            "" or "ms" or "msec" or "msecs" or "millisecond" or "milliseconds" => TimeSpan.FromMilliseconds(value),
            "s" or "sec" or "secs" or "second" or "seconds" => TimeSpan.FromSeconds(value),
            "min" or "mins" or "minute" or "minutes" => TimeSpan.FromMinutes(value),
            _ => (TimeSpan?)null,
        };
        if (wait == null || wait <= TimeSpan.Zero) return null;
        return wait > MaxSuggestedBackoff ? MaxSuggestedBackoff : wait;
    }

    /// <summary>Longest wait accepted from a server's throttling text.</summary>
    public static readonly TimeSpan MaxSuggestedBackoff = TimeSpan.FromHours(1);

    [GeneratedRegex(@"Suggested\s+Back-?off\s+Time\s*:?\s*([0-9]+(?:\.[0-9]+)?)\s*([A-Za-z]*)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex BackoffPattern();

    private static bool Contains(string s, string v) => s.Contains(v, StringComparison.OrdinalIgnoreCase);
    private static string Trim(string s) => s.Length > 300 ? s[..300] : s;
}

/// <summary>Opens authenticated IMAP sessions with validated TLS only.</summary>
public static class ImapSessions
{
    public static async Task<ImapClient> OpenAsync(MailEndpoint endpoint, IMailAuthenticator auth, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(endpoint.Host)) throw new ProviderUnavailableException("No server name is configured for this account.");
        var client = new ImapClient { Timeout = endpoint.TimeoutSeconds * 1000, CheckCertificateRevocation = endpoint.CheckRevocation };
        // The default certificate validation is kept: chain and host name must be valid. There is no override
        // and no cleartext fallback. SslOnConnect or StartTls (required) are the only two modes.
        try
        {
            await client.ConnectAsync(endpoint.Host, endpoint.Port, endpoint.Options, ct);
            await auth.AuthenticateAsync(client, ct);
            return client;
        }
        catch (Exception ex)
        {
            client.Dispose();
            throw MailErrors.Translate(ex, $"Connecting to {endpoint.Host}:{endpoint.Port}");
        }
    }

    public static async Task CloseAsync(ImapClient? client)
    {
        if (client == null) return;
        try { if (client.IsConnected) await client.DisconnectAsync(true, new CancellationTokenSource(3000).Token); }
        catch { /* best effort */ }
        client.Dispose();
    }

    /// <summary>Largest piece of a message held in memory while it is downloaded.</summary>
    public const int DownloadChunkBytes = 4 * 1024 * 1024;

    /// <summary>
    /// Downloads one message into a temporary file that removes itself when closed. The message is read in ranges
    /// (BODY.PEEK[]&lt;offset.count&gt;), so it is never held in memory as a whole and nothing is marked as read.
    /// Returns null when the UID is not (or no longer) in the folder. The folder must already be open.
    /// </summary>
    public static async Task<FileStream?> DownloadToTempFileAsync(IMailFolder folder, UniqueId uid, string tempDir, CancellationToken ct)
    {
        var file = TempFiles.Create(tempDir);
        try
        {
            long offset = 0;
            while (true)
            {
                using var chunk = await folder.GetStreamAsync(uid, offset, DownloadChunkBytes, ct);
                var n = chunk.Length;
                if (n == 0) break;
                await chunk.CopyToAsync(file, ct);
                offset += n;
                if (n < DownloadChunkBytes) break;
            }
            if (file.Length == 0) { await file.DisposeAsync(); return null; }
            file.Position = 0;
            return file;
        }
        catch (MessageNotFoundException) { await file.DisposeAsync(); return null; }
        catch { await file.DisposeAsync(); throw; }
    }

    public static Core.SpecialFolder Special(IMailFolder f, ImapClient client)
    {
        if (ReferenceEquals(f, client.Inbox) || f.FullName.Equals("INBOX", StringComparison.OrdinalIgnoreCase)) return Core.SpecialFolder.Inbox;
        var a = f.Attributes;
        if (a.HasFlag(FolderAttributes.Sent)) return Core.SpecialFolder.Sent;
        if (a.HasFlag(FolderAttributes.Drafts)) return Core.SpecialFolder.Drafts;
        if (a.HasFlag(FolderAttributes.Trash)) return Core.SpecialFolder.Deleted;
        if (a.HasFlag(FolderAttributes.Junk)) return Core.SpecialFolder.Junk;
        if (a.HasFlag(FolderAttributes.Archive)) return Core.SpecialFolder.Archive;
        // Localised and conventional names, used only when the server sends no SPECIAL-USE attributes.
        return f.Name.ToLowerInvariant() switch
        {
            "sent" or "sent items" or "sent messages" or "sent mail" or "gesendete elemente" or "éléments envoyés" => Core.SpecialFolder.Sent,
            "drafts" or "entwürfe" or "brouillons" => Core.SpecialFolder.Drafts,
            "trash" or "deleted items" or "deleted messages" or "gelöschte elemente" or "éléments supprimés" => Core.SpecialFolder.Deleted,
            "junk" or "spam" or "junk e-mail" or "junk email" => Core.SpecialFolder.Junk,
            "archive" => Core.SpecialFolder.Archive,
            "outbox" => Core.SpecialFolder.Outbox,
            _ => Core.SpecialFolder.None,
        };
    }

    public static MailFlags ToFlags(MessageFlags? f)
    {
        var r = MailFlags.None;
        if (f == null) return r;
        if (f.Value.HasFlag(MessageFlags.Seen)) r |= MailFlags.Seen;
        if (f.Value.HasFlag(MessageFlags.Flagged)) r |= MailFlags.Flagged;
        if (f.Value.HasFlag(MessageFlags.Answered)) r |= MailFlags.Answered;
        if (f.Value.HasFlag(MessageFlags.Draft)) r |= MailFlags.Draft;
        return r;
    }

    public static MessageFlags FromFlags(MailFlags f)
    {
        var r = MessageFlags.None;
        if (f.HasFlag(MailFlags.Seen)) r |= MessageFlags.Seen;
        if (f.HasFlag(MailFlags.Flagged)) r |= MessageFlags.Flagged;
        if (f.HasFlag(MailFlags.Answered)) r |= MessageFlags.Answered;
        if (f.HasFlag(MailFlags.Draft)) r |= MessageFlags.Draft;
        return r;
    }
}

/// <summary>Temporary spool files for message content: private to the user and removed when closed.</summary>
public static class TempFiles
{
    public static FileStream Create(string directory)
    {
        Directory.CreateDirectory(directory);
        var options = new FileStreamOptions
        {
            Mode = FileMode.CreateNew,
            Access = FileAccess.ReadWrite,
            Share = FileShare.None,
            BufferSize = 81920,
            Options = FileOptions.DeleteOnClose,
        };
        // Mail content: on Windows the directory's access control list applies; elsewhere keep the file to its owner.
        if (!OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        return new FileStream(Path.Combine(directory, Guid.NewGuid().ToString("N") + ".tmp"), options);
    }

    /// <summary>
    /// Removes spool files ("*.tmp") in <paramref name="directory"/> that were last written longer ago than
    /// <paramref name="olderThan"/>: what a process that was killed could not delete on close. Files in use are
    /// skipped; nothing else is touched. Returns the number removed.
    /// </summary>
    public static int RemoveStale(string directory, TimeSpan olderThan)
    {
        var removed = 0;
        try
        {
            if (!Directory.Exists(directory)) return 0;
            var cutoff = DateTime.UtcNow - olderThan;
            foreach (var file in Directory.EnumerateFiles(directory, "*.tmp"))
            {
                try
                {
                    if (File.GetLastWriteTimeUtc(file) > cutoff) continue;
                    File.Delete(file);
                    removed++;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* in use, or not ours to remove */ }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        return removed;
    }
}
