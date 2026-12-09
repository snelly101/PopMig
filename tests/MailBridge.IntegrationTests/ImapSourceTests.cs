using System.Collections.Concurrent;
using MailBridge.Connectors.Imap;
using MailBridge.Core;
using MailBridge.Testing;
using MailKit;
using MimeKit;

namespace MailBridge.IntegrationTests;

/// <summary>An authenticator whose password the test can change, and which counts what it presented.</summary>
public sealed class SwitchableAuthenticator(string user) : IMailAuthenticator
{
    private int _attempts, _rejected;
    public volatile string Password = DovecotFixture.Password;
    public int Attempts => Volatile.Read(ref _attempts);
    public int Rejected => Volatile.Read(ref _rejected);

    public async Task AuthenticateAsync(IMailService client, CancellationToken ct)
    {
        Interlocked.Increment(ref _attempts);
        try { await client.AuthenticateAsync(user, Password, ct); }
        catch (MailKit.Security.AuthenticationException)
        {
            Interlocked.Increment(ref _rejected);
            throw;
        }
    }
}

/// <summary>The IMAP source against a real server: change hints, download connections, identifiers.</summary>
[Collection("dovecot")]
public class ImapSourceTests(DovecotFixture dovecot)
{
    private static readonly DateTimeOffset Received = new(2024, 11, 5, 14, 30, 12, TimeSpan.Zero);

    private void Require() => Assert.True(dovecot.Available, dovecot.UnavailableReason);

    private string Temp => Path.Combine(dovecot.Dir, "tmp");

    // Generous on purpose: the test server delays its answer to a wrong password, and longer after each one.
    private static async Task EventuallyAsync(Func<bool> condition, string what, int seconds = 90)
    {
        var deadline = DateTime.UtcNow.AddSeconds(seconds);
        while (!condition())
        {
            if (DateTime.UtcNow > deadline) Assert.Fail("Timed out waiting for: " + what);
            await Task.Delay(50);
        }
    }

    private async Task<List<string>> DeliverAsync(string user, int count, int bodyBytes = 200)
    {
        using var mua = await dovecot.UserClientAsync(user);
        var ids = new List<string>();
        for (var i = 0; i < count; i++)
        {
            var uid = await mua.Inbox.AppendAsync(new AppendRequest(MimeMessage.Load(new MemoryStream(Mime.Build($"message {i}", body: new string('x', bodyBytes + i)))), MessageFlags.None, Received));
            ids.Add(uid!.Value.Id.ToString());
        }
        return ids;
    }

    private async Task AssertNothingReadAsync(string user, int expected)
    {
        using var check = await dovecot.UserClientAsync(user);
        await check.Inbox.OpenAsync(FolderAccess.ReadOnly);
        var flags = await check.Inbox.FetchAsync(0, -1, MessageSummaryItems.Flags | MessageSummaryItems.UniqueId);
        Assert.Equal(expected, flags.Count);
        Assert.DoesNotContain(flags, f => f.Flags!.Value.HasFlag(MessageFlags.Seen));
    }

    [DovecotFact]
    public async Task Idle_stops_presenting_rejected_credentials_and_starts_again_after_a_successful_sign_in()
    {
        Require();
        var user = DovecotFixture.NewUser("idle");
        await using var proxy = new ImapSpyProxy(dovecot);
        var auth = new SwitchableAuthenticator(user);
        await using var source = new ImapSourceConnector(dovecot.Imap with { Port = proxy.Port }, auth, Temp);
        var hints = new ConcurrentQueue<string?>();
        source.ChangeHint += hints.Enqueue;
        await source.ListFoldersAsync(default);                               // the listing connection is signed in
        Assert.Equal(1, auth.Attempts);

        // The password stops working (changed on the server, account locked…). The connection that waits for new
        // mail is refused once and then leaves the server alone, instead of trying again every few seconds.
        auth.Password = "no longer valid";
        await source.SubscribeAsync(["INBOX"], default);
        await EventuallyAsync(() => auth.Rejected == 1, "the first refusal");
        await EventuallyAsync(() => !source.PushActive, "the waiting connection to stop");
        await Task.Delay(TimeSpan.FromSeconds(7));                            // longer than the first reconnect delay
        Assert.Equal(1, auth.Rejected);
        await source.SubscribeAsync(["INBOX"], default);                      // the engine's next folder discovery
        await Task.Delay(500);
        Assert.Equal(1, auth.Rejected);
        Assert.Equal(2, auth.Attempts);
        Assert.False(source.PushActive);

        // Re-authenticated. As soon as the listing connection has signed in afresh, the waiting connection returns.
        auth.Password = DovecotFixture.Password;
        proxy.CutAll();
        FolderListing? listing = null;
        for (var attempt = 0; listing == null && attempt < 5; attempt++)
        {
            try { listing = await source.ListItemsAsync("INBOX", default); }
            catch (Exception ex) when (ex is ProviderUnavailableException or IOException) { /* the cut connection is noticed and replaced */ }
        }
        Assert.NotNull(listing);
        await EventuallyAsync(() => source.PushActive, "the waiting connection to come back");
        Assert.Equal(1, auth.Rejected);
        // The connection needs a moment to reach IDLE, and how long is the machine's business: keep delivering
        // until a hint arrives.
        var deadline = DateTime.UtcNow.AddSeconds(60);
        while (!hints.Contains("INBOX"))
        {
            Assert.True(DateTime.UtcNow < deadline, "no change hint arrived after the waiting connection was restarted");
            await DeliverAsync(user, 1);
            await Task.Delay(1000);
        }
    }

    [DovecotFact]
    public async Task Rejected_credentials_are_not_presented_by_the_waiting_connection_until_a_sign_in_has_worked()
    {
        Require();
        var user = DovecotFixture.NewUser("idle");
        var auth = new SwitchableAuthenticator(user) { Password = "wrong from the start" };
        await using var source = new ImapSourceConnector(dovecot.Imap, auth, Temp);

        await Assert.ThrowsAsync<AuthenticationRequiredException>(() => source.ListFoldersAsync(default));
        await source.SubscribeAsync(["INBOX"], default);
        await Task.Delay(1000);
        Assert.Equal(1, auth.Attempts);                                       // only the engine's own attempt
        Assert.False(source.PushActive);

        auth.Password = DovecotFixture.Password;
        await source.ListFoldersAsync(default);
        await EventuallyAsync(() => source.PushActive, "the waiting connection to start after the sign-in worked");
        Assert.Equal(1, auth.Rejected);
    }

    [DovecotFact]
    public async Task Two_downloads_overlap_with_two_fetch_connections_and_never_with_one_and_nothing_is_marked_read()
    {
        Require();
        var user = DovecotFixture.NewUser("pool");
        var ids = await DeliverAsync(user, 4);

        // Two download connections: the relay holds each download until two are waiting side by side.
        await using (var proxy = new ImapSpyProxy(dovecot) { HoldUntilConcurrent = 2 })
        await using (var source = new ImapSourceConnector(dovecot.Imap with { Port = proxy.Port }, dovecot.Auth(user), Temp, fetchConnections: 2))
        {
            Assert.Equal(2, source.FetchConnections);
            Assert.Equal(4, (await source.ListItemsAsync("INBOX", default)).Items.Count);
            var fetched = await Task.WhenAll(ids.Select(id => source.FetchMimeAsync("INBOX", id, default)));
            try
            {
                Assert.All(fetched, f => Assert.NotNull(f));
                Assert.Equal(["message 0", "message 1", "message 2", "message 3"], fetched.Select(f => MimeMessage.Load(f!.Mime).Subject).Order());
                Assert.Equal(4, proxy.BodyFetches);
                Assert.Equal(2, proxy.MaxConcurrentBodyFetches);              // two at once, and never a third
                Assert.Equal(2, source.OpenFetchConnections);
                Assert.Equal(3, proxy.Connections);                           // listing + two for downloads (no IDLE was asked for)
            }
            finally { foreach (var f in fetched) f?.Dispose(); }
        }

        // One (the default): however many are asked for together, they go one after another on the listing connection.
        await using (var proxy = new ImapSpyProxy(dovecot) { HoldBodyFetch = TimeSpan.FromMilliseconds(150) })
        await using (var source = new ImapSourceConnector(dovecot.Imap with { Port = proxy.Port }, dovecot.Auth(user), Temp))
        {
            Assert.Equal(1, source.FetchConnections);
            await source.ListItemsAsync("INBOX", default);
            var fetched = await Task.WhenAll(ids.Select(id => source.FetchMimeAsync("INBOX", id, default)));
            foreach (var f in fetched) { Assert.NotNull(f); f!.Dispose(); }
            Assert.Equal(4, proxy.BodyFetches);
            Assert.Equal(1, proxy.MaxConcurrentBodyFetches);
            Assert.Equal(0, source.OpenFetchConnections);
            Assert.Equal(1, proxy.Connections);
        }

        await AssertNothingReadAsync(user, 4);
        Assert.Empty(Directory.GetFiles(Temp));
    }

    [DovecotFact]
    public async Task A_download_connection_that_failed_is_closed_and_never_used_again()
    {
        Require();
        var user = DovecotFixture.NewUser("pool");
        var ids = await DeliverAsync(user, 2);
        await using var proxy = new ImapSpyProxy(dovecot);
        await using var source = new ImapSourceConnector(dovecot.Imap with { Port = proxy.Port }, dovecot.Auth(user), Temp, fetchConnections: 2);
        await source.ListItemsAsync("INBOX", default);

        using (var first = await source.FetchMimeAsync("INBOX", ids[0], default)) Assert.NotNull(first);
        Assert.Equal(1, source.OpenFetchConnections);
        var connections = proxy.Connections;

        proxy.CutNextBodyFetch();
        var failure = await Assert.ThrowsAnyAsync<Exception>(() => source.FetchMimeAsync("INBOX", ids[1], default));
        Assert.Contains(ErrorClass.Classify(failure), new[] { ErrorClass.Unavailable, ErrorClass.Transient });
        Assert.Equal(0, source.OpenFetchConnections);                         // discarded, not put back

        using (var again = await source.FetchMimeAsync("INBOX", ids[1], default))
            Assert.Equal("message 1", MimeMessage.Load(again!.Mime).Subject);
        Assert.Equal(connections + 1, proxy.Connections);                     // on a new connection
        Assert.Equal(1, source.OpenFetchConnections);
        Assert.Null(await source.FetchMimeAsync("INBOX", "999999", default)); // "not there" is an answer, not a failure
        Assert.Equal(1, source.OpenFetchConnections);
        await AssertNothingReadAsync(user, 2);
    }

    [DovecotFact]
    public async Task A_sign_in_rejected_on_a_download_connection_is_reported_but_presented_only_once()
    {
        Require();
        var user = DovecotFixture.NewUser("pool");
        var ids = await DeliverAsync(user, 3);
        var auth = new SwitchableAuthenticator(user);
        await using var source = new ImapSourceConnector(dovecot.Imap, auth, Temp, fetchConnections: 3);
        await source.ListItemsAsync("INBOX", default);
        auth.Password = "no longer valid";

        var outcomes = await Task.WhenAll(ids.Select(async id =>
        {
            try { (await source.FetchMimeAsync("INBOX", id, default))?.Dispose(); return null; }
            catch (Exception ex) { return ex; }
        }));

        Assert.All(outcomes, ex => Assert.IsType<AuthenticationRequiredException>(ex));   // every caller is told
        Assert.Equal(1, auth.Rejected);                                                    // the server was asked once
        await Assert.ThrowsAsync<AuthenticationRequiredException>(() => source.FetchMimeAsync("INBOX", ids[0], default));
        Assert.Equal(1, auth.Rejected);                                                    // and not again
        Assert.Equal(0, source.OpenFetchConnections);
        Assert.Equal(3, (await source.ListItemsAsync("INBOX", default)).Items.Count);      // the listing connection is unaffected
    }

    [DovecotFact]
    public async Task Unused_download_connections_are_closed_after_the_idle_time_and_on_dispose()
    {
        Require();
        var user = DovecotFixture.NewUser("pool");
        var ids = await DeliverAsync(user, 2);
        var source = new ImapSourceConnector(dovecot.Imap, dovecot.Auth(user), Temp, fetchConnections: 2) { FetchConnectionIdle = TimeSpan.FromSeconds(1) };
        await using (source)
        {
            (await source.FetchMimeAsync("INBOX", ids[0], default))!.Dispose();
            Assert.Equal(1, source.OpenFetchConnections);
            await EventuallyAsync(() => source.OpenFetchConnections == 0, "the idle download connection to be closed");

            (await source.FetchMimeAsync("INBOX", ids[1], default))!.Dispose();   // a new one is opened when needed again
            Assert.Equal(1, source.OpenFetchConnections);
        }
        Assert.Equal(0, source.OpenFetchConnections);
        await Assert.ThrowsAsync<ObjectDisposedException>(() => source.FetchMimeAsync("INBOX", ids[0], default));
    }

    [DovecotFact]
    public async Task Email_id_is_not_requested_from_a_server_that_does_not_announce_object_ids()
    {
        Require();
        var user = DovecotFixture.NewUser("src");
        var ids = await DeliverAsync(user, 1);
        // Dovecot 2.3 has no OBJECTID. Asking it for EMAILID would be refused; the metadata request must still work.
        using (var mua = await dovecot.UserClientAsync(user))
            Assert.DoesNotContain(MailKit.Net.Imap.ImapCapability.ObjectID, mua.Capabilities);
        await using var source = new ImapSourceConnector(dovecot.Imap, dovecot.Auth(user), Temp);
        var meta = Assert.Single(await source.FetchMetadataAsync("INBOX", ids, default));
        Assert.True(meta.CorrelationStrong);                                    // from its Message-ID
    }
}

/// <summary>Parts of the IMAP/POP3 connectors that need no server.</summary>
public class ImapSourceUnitTests
{
    [Fact]
    public void Email_id_is_requested_exactly_when_the_server_offers_object_ids()
    {
        Assert.True(ImapSourceConnector.MetadataItems(serverOffersObjectId: true).HasFlag(MessageSummaryItems.EmailId));
        Assert.False(ImapSourceConnector.MetadataItems(serverOffersObjectId: false).HasFlag(MessageSummaryItems.EmailId));
        foreach (var offered in new[] { true, false })
        {
            var items = ImapSourceConnector.MetadataItems(offered);
            Assert.True(items.HasFlag(MessageSummaryItems.UniqueId | MessageSummaryItems.Flags | MessageSummaryItems.InternalDate | MessageSummaryItems.Size));
        }
    }

    [Theory]
    [InlineData(-3, 1)]
    [InlineData(0, 1)]
    [InlineData(1, 1)]
    [InlineData(4, 4)]
    [InlineData(8, 8)]
    [InlineData(500, 8)]
    public async Task Fetch_connections_are_kept_between_one_and_eight(int asked, int expected)
    {
        var endpoint = new MailEndpoint("mail.invalid", 993, TransportSecurity.Tls);
        await using var source = new ImapSourceConnector(endpoint, new PasswordAuthenticator("u", () => "p"), Path.GetTempPath(), asked);
        Assert.Equal(expected, source.FetchConnections);
        Assert.Equal(0, source.OpenFetchConnections);                          // nothing is opened until a download asks for it
    }

    [Theory]
    [InlineData("Request is throttled. Suggested Backoff Time: 165839 milliseconds", 165839)]
    [InlineData("Request is throttled. Suggested Backoff Time: 284482 milliseconds", 284482)]
    [InlineData("request is throttled. suggested backoff time: 500 MILLISECONDS.", 500)]
    [InlineData("Suggested Backoff Time: 1500", 1500)]                         // no unit: milliseconds, as the server writes them
    [InlineData("Suggested Backoff Time: 90 seconds", 90_000)]
    [InlineData("Suggested Backoff Time: 2 minutes", 120_000)]
    [InlineData("Suggested Backoff Time: 999999999999 milliseconds", 3_600_000)]  // absurd values are capped at an hour
    public void Suggested_backoff_time_is_read_from_the_servers_throttling_text(string text, double expectedMilliseconds)
    {
        Assert.Equal(TimeSpan.FromMilliseconds(expectedMilliseconds), MailErrors.SuggestedBackoff(text));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("Request is throttled.")]
    [InlineData("Suggested Backoff Time: soon")]
    [InlineData("Suggested Backoff Time: 0 milliseconds")]
    [InlineData("Suggested Backoff Time: 12 parsecs")]
    public void Throttling_text_without_a_usable_time_yields_none(string? text)
    {
        Assert.Null(MailErrors.SuggestedBackoff(text));
    }

    [Fact]
    public void A_throttled_imap_command_becomes_a_throttled_error_that_carries_the_wait()
    {
        // The wording Exchange Online uses, as reported by IMAP clients (docs/compatibility.md §2.3).
        foreach (var response in new[] { MailKit.Net.Imap.ImapCommandResponse.Bad, MailKit.Net.Imap.ImapCommandResponse.No })
        {
            var server = new MailKit.Net.Imap.ImapCommandException(response, "Request is throttled. Suggested Backoff Time: 299961 milliseconds", "The IMAP server replied to the 'APPEND' command with an error.");
            var translated = Assert.IsType<ThrottledException>(MailErrors.Translate(server, "Uploading to 'Inbox'"));
            Assert.Equal(TimeSpan.FromMilliseconds(299961), translated.RetryAfter);
            Assert.Equal(ErrorClass.Throttled, ErrorClass.Classify(translated));
            Assert.Contains("Request is throttled", translated.Message);
        }
        var plain = new MailKit.Net.Imap.ImapCommandException(MailKit.Net.Imap.ImapCommandResponse.No, "Too many simultaneous connections.", "refused");
        Assert.Null(Assert.IsType<ThrottledException>(MailErrors.Translate(plain, "Connecting")).RetryAfter);
    }
}
