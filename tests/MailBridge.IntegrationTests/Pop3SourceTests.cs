using System.Net;
using System.Net.Sockets;
using System.Text;
using MailBridge.Connectors.Imap;
using MailBridge.Core;
using MailBridge.Testing;
using MailKit;
using MimeKit;

namespace MailBridge.IntegrationTests;

/// <summary>The POP3 source against a real server: sessions, identifiers, streamed downloads, TLS.</summary>
[Collection("dovecot")]
public class Pop3SourceTests(DovecotFixture dovecot)
{
    private void Require() => Assert.True(dovecot.Available, dovecot.UnavailableReason);

    private string Temp => Path.Combine(dovecot.Dir, "tmp-pop");

    private static async Task EventuallyAsync(Func<bool> condition, string what, int seconds = 20)
    {
        var deadline = DateTime.UtcNow.AddSeconds(seconds);
        while (!condition())
        {
            if (DateTime.UtcNow > deadline) Assert.Fail("Timed out waiting for: " + what);
            await Task.Delay(50);
        }
    }

    /// <summary>Delivers messages of clearly different sizes and returns exactly the bytes the server now holds.</summary>
    private async Task<List<byte[]>> DeliverAsync(string user, params byte[][] messages)
    {
        using var mua = await dovecot.UserClientAsync(user);
        var stored = new List<byte[]>();
        foreach (var message in messages)
        {
            var uid = await mua.Inbox.AppendAsync(new AppendRequest(MimeMessage.Load(new MemoryStream(message)), MessageFlags.None));
            await mua.Inbox.OpenAsync(FolderAccess.ReadOnly);
            using var raw = await mua.Inbox.GetStreamAsync(uid!.Value, string.Empty);
            using var copy = new MemoryStream();
            await raw.CopyToAsync(copy);
            stored.Add(copy.ToArray());
            await mua.Inbox.CloseAsync();
        }
        return stored;
    }

    private static byte[][] Numbered(int count) => Enumerable.Range(0, count).Select(i => Mime.Build($"pop message {i}", body: new string('p', 100 + 37 * i))).ToArray();

    private static async Task<byte[]> ReadAllAsync(FetchedMessage fetched)
    {
        using var copy = new MemoryStream();
        fetched.Mime.Position = 0;
        await fetched.Mime.CopyToAsync(copy);
        return copy.ToArray();
    }

    [DovecotFact]
    public async Task One_sign_in_serves_a_listing_and_everything_that_follows_it_and_the_session_is_closed_when_idle()
    {
        Require();
        var user = DovecotFixture.NewUser("pop");
        await DeliverAsync(user, Numbered(5));
        await using var proxy = new Pop3SpyProxy(dovecot);
        await using var source = new Pop3SourceConnector(dovecot.Pop3 with { Port = proxy.Port }, dovecot.Auth(user), Temp) { SessionIdle = TimeSpan.FromMilliseconds(600) };

        Assert.Equal(5, Assert.Single(await source.ListFoldersAsync(default)).ItemCountHint);
        var listing = await source.ListItemsAsync(Pop3SourceConnector.InboxId, default);
        Assert.Equal(Pop3SourceConnector.UidlEpoch, listing.Epoch);
        Assert.All(listing.Items.Keys, id => Assert.StartsWith("u:", id));
        var metas = await source.FetchMetadataAsync(Pop3SourceConnector.InboxId, listing.Items.Keys.ToList(), default);
        Assert.Equal(5, metas.Count);
        foreach (var m in metas)
        {
            using var fetched = await source.FetchMimeAsync(Pop3SourceConnector.InboxId, m.ItemId, default);
            Assert.Equal(m.Subject, MimeMessage.Load(fetched!.Mime).Subject);
        }

        // Discovery, listing, five sets of headers and five downloads: one sign-in (it used to be twelve).
        Assert.Equal(1, proxy.Connections);
        Assert.Equal(1, source.SessionsOpened);
        Assert.Equal(1, proxy.Count("UIDL"));
        Assert.Equal(5, proxy.Count("TOP"));
        Assert.Equal(5, proxy.Count("RETR"));

        // The mailbox is not held: shortly after the last request the session ends with QUIT.
        await EventuallyAsync(() => proxy.Count("QUIT") == 1, "the idle session to be closed");
        Assert.Null(await source.FetchMimeAsync(Pop3SourceConnector.InboxId, "u:no-such-message", default));
        Assert.Equal(2, proxy.Connections);

        // A listing never reuses a session that has already answered one: it must see mail that arrived since.
        await DeliverAsync(user, Mime.Build("arrived later"));
        var second = await source.ListItemsAsync(Pop3SourceConnector.InboxId, default);
        Assert.Equal(6, second.Items.Count);
        Assert.Equal(3, proxy.Connections);
        Assert.Equal(0, proxy.Count("DELE"));                                    // never, in any session
        Assert.Equal(0, proxy.Count("RSET"));

        using var check = await dovecot.UserClientAsync(user);
        await check.Inbox.OpenAsync(FolderAccess.ReadOnly);
        Assert.Equal(6, check.Inbox.Count);
    }

    [DovecotFact]
    public async Task A_session_is_replaced_after_its_share_of_downloads()
    {
        Require();
        var user = DovecotFixture.NewUser("pop");
        await DeliverAsync(user, Numbered(5));
        await using var proxy = new Pop3SpyProxy(dovecot);
        await using var source = new Pop3SourceConnector(dovecot.Pop3 with { Port = proxy.Port }, dovecot.Auth(user), Temp) { SessionMaxDownloads = 2 };

        var listing = await source.ListItemsAsync(Pop3SourceConnector.InboxId, default);
        foreach (var id in listing.Items.Keys)
            (await source.FetchMimeAsync(Pop3SourceConnector.InboxId, id, default))!.Dispose();

        Assert.Equal(3, proxy.Connections);                                      // 2 + 2 + 1 downloads
        Assert.Equal(5, proxy.Count("RETR"));
        Assert.Equal(2, proxy.Count("QUIT"));                                    // each replaced session was ended properly
    }

    [DovecotFact]
    public async Task Without_uidl_headers_are_read_once_per_session_and_a_later_session_finds_a_message_without_reading_them_all()
    {
        Require();
        var user = DovecotFixture.NewUser("nouidl");
        var twin = Mime.Build("identical twin", messageId: "", body: new string('t', 900));
        await DeliverAsync(user, [.. Numbered(4), twin, twin]);
        await using var proxy = new Pop3SpyProxy(dovecot) { RefuseUidl = true };
        await using var source = new Pop3SourceConnector(dovecot.Pop3 with { Port = proxy.Port }, dovecot.Auth(user), Temp) { SessionIdle = TimeSpan.FromMilliseconds(600) };

        var listing = await source.ListItemsAsync(Pop3SourceConnector.InboxId, default);
        Assert.Equal(Pop3SourceConnector.FingerprintEpoch, listing.Epoch);       // not the epoch of UIDL identifiers
        Assert.Equal(6, listing.Items.Count);
        Assert.All(listing.Items.Keys, id => Assert.StartsWith("h:", id));
        var metas = await source.FetchMetadataAsync(Pop3SourceConnector.InboxId, listing.Items.Keys.ToList(), default);
        foreach (var m in metas)
            (await source.FetchMimeAsync(Pop3SourceConnector.InboxId, m.ItemId, default))!.Dispose();

        // Six messages: six TOPs in all – not six for the listing, six for the metadata and six more per download.
        Assert.Equal(6, proxy.Count("TOP"));
        Assert.Equal(6, proxy.Count("RETR"));
        Assert.Equal(1, proxy.Connections);
        Assert.Contains(source.Capabilities.Warnings, w => w.Contains("does not support UIDL"));

        // Later, in a new session, one message is wanted again: only messages of its size have their headers read.
        await EventuallyAsync(() => proxy.Count("QUIT") == 1, "the idle session to be closed");
        var third = metas.Single(m => m.Subject == "pop message 2");
        using (var again = await source.FetchMimeAsync(Pop3SourceConnector.InboxId, third.ItemId, default))
            Assert.Equal("pop message 2", MimeMessage.Load(again!.Mime).Subject);
        Assert.Equal(2, proxy.Connections);
        Assert.Equal(7, proxy.Count("TOP"));

        // The second of two identical messages: both candidates are looked at, nothing else.
        var secondTwin = metas.Where(m => m.Subject == "identical twin").Select(m => m.ItemId).Single(id => id.EndsWith("#2"));
        using (var again = await source.FetchMimeAsync(Pop3SourceConnector.InboxId, secondTwin, default))
            Assert.Equal("identical twin", MimeMessage.Load(again!.Mime).Subject);
        Assert.Equal(9, proxy.Count("TOP"));

        // Another client removes the first message, which renumbers the rest. Identifiers still find the right mail,
        // and the one that has gone is simply not there.
        await EventuallyAsync(() => proxy.Count("QUIT") == 2, "the second session to be closed");
        using (var mua = await dovecot.UserClientAsync(user))
        {
            await mua.Inbox.OpenAsync(FolderAccess.ReadWrite);
            await mua.Inbox.AddFlagsAsync(new[] { 0 }, MessageFlags.Deleted, true);
            await mua.Inbox.ExpungeAsync();
        }
        using (var again = await source.FetchMimeAsync(Pop3SourceConnector.InboxId, third.ItemId, default))
            Assert.Equal("pop message 2", MimeMessage.Load(again!.Mime).Subject);
        var first = metas.Single(m => m.Subject == "pop message 0");
        Assert.Null(await source.FetchMimeAsync(Pop3SourceConnector.InboxId, first.ItemId, default));
        Assert.Null(await source.FetchMimeAsync(Pop3SourceConnector.InboxId, "u:0000000100000001", default));   // an identifier of the other scheme
        Assert.Equal(0, proxy.Count("DELE"));
    }

    [DovecotFact]
    public async Task An_empty_mailbox_does_not_decide_that_the_server_has_no_uidl()
    {
        Require();
        var user = DovecotFixture.NewUser("pop");
        // An older server: UIDL works, but CAPA does not mention it. Whether it works can only be seen on a message.
        await using var proxy = new Pop3SpyProxy(dovecot) { HideUidlCapability = true };
        await using var source = new Pop3SourceConnector(dovecot.Pop3 with { Port = proxy.Port }, dovecot.Auth(user), Temp);

        var empty = await source.ListItemsAsync(Pop3SourceConnector.InboxId, default);
        Assert.Empty(empty.Items);
        Assert.True(empty.Complete);
        Assert.Equal(Pop3SourceConnector.UidlEpoch, empty.Epoch);
        Assert.DoesNotContain(source.Capabilities.Warnings, w => w.Contains("UIDL"));    // nothing is known yet, so nothing is claimed

        await DeliverAsync(user, Numbered(2));
        var listing = await source.ListItemsAsync(Pop3SourceConnector.InboxId, default);
        Assert.Equal(2, listing.Items.Count);
        Assert.All(listing.Items.Keys, id => Assert.StartsWith("u:", id));               // the server's own identifiers, not fingerprints
        Assert.Equal(Pop3SourceConnector.UidlEpoch, listing.Epoch);
        Assert.True((await source.FetchMetadataAsync(Pop3SourceConnector.InboxId, listing.Items.Keys.ToList(), default)).All(m => m.CorrelationStrong));
        Assert.DoesNotContain(source.Capabilities.Warnings, w => w.Contains("UIDL"));
    }

    [DovecotFact]
    public async Task A_download_is_written_straight_to_a_self_deleting_file_and_is_exactly_what_the_server_holds()
    {
        Require();
        var user = DovecotFixture.NewUser("pop");
        // Lines that begin with a dot are escaped on the wire and must come back as they were; the attachment makes
        // the message several megabytes, far more than one read from the connection.
        var payload = new byte[3_000_000];
        new Random(11).NextBytes(payload);
        var dots = "First line\r\n.\r\n..\r\n.leading dot\r\n...three\r\nlast line without a dot\r\n.";
        var stored = await DeliverAsync(user,
            Mime.Build("dots", body: dots),
            Mime.Build("large", body: dots, attachments: [("payload.bin", payload)]),
            Encoding.ASCII.GetBytes("Subject: tiny\r\nMessage-ID: <tiny@old.example>\r\n\r\n.\r\n"));

        await using var source = new Pop3SourceConnector(dovecot.Pop3, dovecot.Auth(user), Temp);
        var listing = await source.ListItemsAsync(Pop3SourceConnector.InboxId, default);
        var metas = (await source.FetchMetadataAsync(Pop3SourceConnector.InboxId, listing.Items.Keys.ToList(), default)).ToDictionary(m => m.Subject!);
        Assert.Equal(3, metas.Count);

        var paths = new List<string>();
        foreach (var (subject, expected) in new[] { ("dots", stored[0]), ("large", stored[1]), ("tiny", stored[2]) })
        {
            using var fetched = await source.FetchMimeAsync(Pop3SourceConnector.InboxId, metas[subject].ItemId, default);
            Assert.NotNull(fetched);
            Assert.True(fetched.OriginalBytes);
            var file = Assert.IsType<FileStream>(fetched.Mime);
            Assert.Equal(Path.GetFullPath(Temp), Path.GetDirectoryName(Path.GetFullPath(file.Name)));
            Assert.True(File.Exists(file.Name));
            Assert.Equal(0, file.Position);
            paths.Add(file.Name);
            Assert.Equal(expected, await ReadAllAsync(fetched));                 // byte for byte what IMAP returns for the same message
            Assert.Equal(metas[subject].Size, expected.Length);
        }
        Assert.All(paths, p => Assert.False(File.Exists(p)));
        Assert.Empty(Directory.GetFiles(Temp));
    }

    [DovecotFact]
    public async Task Starttls_is_completed_before_anything_else_is_said()
    {
        Require();
        await using var extra = await ExtraDovecot.StartAsync(dovecot);
        var user = DovecotFixture.NewUser("stls");
        var bytes = Mime.Build("over starttls", body: "Line one\r\n.dot\r\n");
        using (var mua = await extra.UserClientAsync(user))
            await mua.Inbox.AppendAsync(new AppendRequest(MimeMessage.Load(new MemoryStream(bytes)), MessageFlags.None));

        await using var source = new Pop3SourceConnector(extra.Pop3StartTls, extra.Auth(user), Temp);
        Assert.True((await source.TestAsync(default)).Ok);
        var listing = await source.ListItemsAsync(Pop3SourceConnector.InboxId, default);
        var id = Assert.Single(listing.Items.Keys);
        Assert.StartsWith("u:", id);
        using var fetched = await source.FetchMimeAsync(Pop3SourceConnector.InboxId, id, default);
        Assert.Equal(bytes, await ReadAllAsync(fetched!));
        Assert.Equal(1, source.SessionsOpened);

        // The same port by its address instead of its name: the certificate does not match, so no session at all.
        await using var mismatched = new Pop3SourceConnector(extra.Pop3StartTls with { Host = "127.0.0.1" }, extra.Auth(user), Temp);
        await Assert.ThrowsAsync<ProviderUnavailableException>(() => mismatched.ListItemsAsync(Pop3SourceConnector.InboxId, default));
        Assert.Equal(0, mismatched.SessionsOpened);
    }

    [DovecotFact]
    public async Task A_certificate_for_another_name_is_refused_with_no_fallback()
    {
        Require();
        await using var source = new Pop3SourceConnector(dovecot.Pop3 with { Host = "127.0.0.1" }, dovecot.Auth("x@test.example"), Temp);
        var ex = await Assert.ThrowsAsync<ProviderUnavailableException>(() => source.ListFoldersAsync(default));
        Assert.Contains("never falls back", ex.Message);
        Assert.Equal(0, source.SessionsOpened);
    }

    [DovecotFact]
    public async Task A_server_that_falls_silent_is_given_up_after_the_time_limit_instead_of_being_waited_for_for_ever()
    {
        Require();
        // A server that completes TLS, greets, and then never answers a command.
        using var certificate = System.Security.Cryptography.X509Certificates.X509Certificate2.CreateFromPemFile(Path.Combine(dovecot.Dir, "server.crt"), Path.Combine(dovecot.Dir, "server.key"));
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        using var stop = new CancellationTokenSource();
        var server = Task.Run(async () =>
        {
            using var client = await listener.AcceptTcpClientAsync(stop.Token);
            await using var tls = new System.Net.Security.SslStream(client.GetStream());
            await tls.AuthenticateAsServerAsync(new System.Net.Security.SslServerAuthenticationOptions { ServerCertificate = certificate }, stop.Token);
            await tls.WriteAsync("+OK ready, and then nothing\r\n"u8.ToArray(), stop.Token);
            await tls.FlushAsync(stop.Token);
            var sink = new byte[1024];
            while (await tls.ReadAsync(sink, stop.Token) > 0) { /* hears the client, says nothing */ }
        });

        var endpoint = new MailEndpoint("localhost", port, TransportSecurity.Tls, TimeoutSeconds: 2) { CheckRevocation = false };
        await using var source = new Pop3SourceConnector(endpoint, dovecot.Auth("x@test.example"), Temp);
        var started = DateTime.UtcNow;

        var ex = await Assert.ThrowsAsync<ProviderUnavailableException>(() => source.ListItemsAsync(Pop3SourceConnector.InboxId, default)).WaitAsync(TimeSpan.FromSeconds(60));

        Assert.InRange((DateTime.UtcNow - started).TotalSeconds, 1.5, 45);
        Assert.Equal(ErrorClass.Unavailable, ErrorClass.Classify(ex));
        Assert.Equal(0, source.SessionsOpened);
        stop.Cancel();
        try { await server.WaitAsync(TimeSpan.FromSeconds(5)); } catch (Exception e) when (e is OperationCanceledException or IOException or TimeoutException) { /* the client hung up */ }
    }

    [DovecotFact]
    public async Task A_wrong_pop3_password_is_reported_as_authentication_required()
    {
        Require();
        var user = DovecotFixture.NewUser("pop");
        await using var source = new Pop3SourceConnector(dovecot.Pop3, new PasswordAuthenticator(user, () => "wrong"), Temp);
        await Assert.ThrowsAsync<AuthenticationRequiredException>(() => source.ListItemsAsync(Pop3SourceConnector.InboxId, default));
    }
}

/// <summary>What the POP3 connection set-up does when a server will not encrypt. Needs no mail server.</summary>
public class Pop3StartTlsRefusalTests
{
    [Fact]
    public async Task A_server_that_refuses_starttls_gets_no_credentials_and_no_unencrypted_session()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        var said = new List<string>();
        var server = Task.Run(async () =>
        {
            using var client = await listener.AcceptTcpClientAsync();
            var stream = client.GetStream();
            using var reader = new StreamReader(stream, Encoding.ASCII);
            await stream.WriteAsync("+OK old server ready\r\n"u8.ToArray());
            var first = await reader.ReadLineAsync();
            if (first != null) lock (said) said.Add(first);
            await stream.WriteAsync("-ERR TLS is not available here\r\n"u8.ToArray());
            // Whatever the client says next would be said in the clear. Record all of it.
            while (await reader.ReadLineAsync() is { } more) lock (said) said.Add(more);
        });

        var temp = Path.Combine(Path.GetTempPath(), "mailbridge-pop3-tests-" + Guid.NewGuid().ToString("N")[..8]);
        var endpoint = new MailEndpoint("localhost", port, TransportSecurity.StartTlsRequired, 10) { CheckRevocation = false };
        var asked = 0;
        var auth = new PasswordAuthenticator("user@old.example", () => { Interlocked.Increment(ref asked); return "secret-that-must-not-leak"; });
        await using (var source = new Pop3SourceConnector(endpoint, auth, temp))
        {
            var ex = await Assert.ThrowsAsync<ProviderUnavailableException>(() => source.ListItemsAsync(Pop3SourceConnector.InboxId, default));
            Assert.Contains("does not offer STARTTLS", ex.Message);
            Assert.Contains("never falls back to an unencrypted connection", ex.Message);
            Assert.Equal(0, source.SessionsOpened);
        }
        await server.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Equal(0, asked);                                                  // the password was never even fetched
        lock (said) Assert.Equal(["STLS"], said);                                // and nothing but the request for TLS was sent
        Assert.False(Directory.Exists(temp) && Directory.GetFiles(temp).Length > 0);
    }
}
