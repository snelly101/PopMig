using System.Text;
using MailBridge.Connectors.Imap;
using MailBridge.Core;
using MailBridge.ExchangeOnline;
using MailBridge.Testing;
using MailKit;
using MimeKit;
using SpecialFolder = MailBridge.Core.SpecialFolder;

namespace MailBridge.IntegrationTests;

[Collection("dovecot")]
public class TransportTests(DovecotFixture dovecot)
{
    private static readonly DateTimeOffset Received = new(2024, 11, 5, 14, 30, 12, TimeSpan.Zero);

    private void Require() => Assert.True(dovecot.Available, dovecot.UnavailableReason);

    [DovecotFact]
    public async Task Destination_append_preserves_bytes_flags_and_internal_date_and_returns_the_uid()
    {
        Require();
        var user = DovecotFixture.NewUser("dst");
        await using var dest = new ImapDestination(dovecot.Imap, dovecot.Auth(user), user);
        var caps = await dest.ConnectAsync(default);
        Assert.True(caps.UidPlus);
        Assert.True(caps.Move);

        var state = await dest.EnsureFolderAsync("Customers/ABC Ltd/Ünïcode ✓", default);
        Assert.True(state.CreatedNow);
        Assert.False((await dest.EnsureFolderAsync("Customers/ABC Ltd/Ünïcode ✓", default)).CreatedNow);

        var bytes = Mime.Build("Fidelity check", html: "<p>Hello <b>world</b></p>", attachments: [("report.bin", Enumerable.Range(0, 5000).Select(i => (byte)i).ToArray())]);
        var result = await dest.AppendAsync("Customers/ABC Ltd/Ünïcode ✓", new MemoryStream(bytes), MailFlags.Seen | MailFlags.Flagged, Received, default);
        Assert.NotNull(result.Uid);
        Assert.Equal(state.UidValidity, result.UidValidity);

        var index = await dest.FetchIndexAsync("Customers/ABC Ltd/Ünïcode ✓", 1, default);
        var item = Assert.Single(index);
        Assert.Equal(result.Uid, item.Uid);
        Assert.Equal(Received, item.InternalDate);                                 // not the time of upload
        Assert.Equal(MailFlags.Seen | MailFlags.Flagged, item.Flags);              // not a draft
        Assert.Equal(Fingerprints.HeaderFromStream(new MemoryStream(bytes)).Fingerprint, item.HeaderFingerprint);

        await using var stored = await dest.FetchMimeAsync("Customers/ABC Ltd/Ünïcode ✓", item.Uid, default);
        using var copy = new MemoryStream();
        await stored!.CopyToAsync(copy);
        Assert.Equal(bytes, copy.ToArray());                                        // byte-identical round trip
    }

    [DovecotFact]
    public async Task Destination_move_is_server_side_and_reports_the_new_identity()
    {
        Require();
        var user = DovecotFixture.NewUser("dst");
        await using var dest = new ImapDestination(dovecot.Imap, dovecot.Auth(user), user);
        await dest.ConnectAsync(default);
        await dest.EnsureFolderAsync("A", default);
        await dest.EnsureFolderAsync("B", default);
        var keep = await dest.AppendAsync("A", new MemoryStream(Mime.Build("stays")), MailFlags.None, Received, default);
        var go = await dest.AppendAsync("A", new MemoryStream(Mime.Build("moves")), MailFlags.Seen, Received, default);

        var moved = await dest.MoveAsync("A", go.Uid!.Value, "B", default);
        Assert.NotNull(moved.DestUid);
        Assert.Null(await dest.FetchOneAsync("A", go.Uid.Value, default));
        Assert.NotNull(await dest.FetchOneAsync("A", keep.Uid!.Value, default));    // unrelated message untouched, nothing expunged
        var there = await dest.FetchOneAsync("B", moved.DestUid!.Value, default);
        Assert.Equal(MailFlags.Seen, there!.Flags);
        Assert.Equal(Received, there.InternalDate);
        Assert.Equal([keep.Uid.Value], await dest.ListUidsAsync("A", default));

        await dest.SetFlagsAsync("B", moved.DestUid.Value, MailFlags.Flagged, MailFlags.Flagged | MailFlags.Seen, default);
        Assert.Equal(MailFlags.Flagged, (await dest.FetchOneAsync("B", moved.DestUid.Value, default))!.Flags);
        Assert.Equal("Deleted Items", await dest.GetDeletedItemsPathAsync(default));
        Assert.Null(await dest.GetFolderAsync("No/Such/Folder", default));
    }

    [DovecotFact]
    public async Task Imap_source_reads_without_marking_anything_as_read()
    {
        Require();
        var user = DovecotFixture.NewUser("src");
        using (var mua = await dovecot.UserClientAsync(user))
        {
            var customers = await mua.GetFolder(mua.PersonalNamespaces[0]).CreateAsync("Customers", true);
            await customers.CreateAsync("ABC Ltd", true);
            await mua.Inbox.AppendAsync(new AppendRequest(MimeMessage.Load(new MemoryStream(Mime.Build("unread one", messageId: "one@old.example"))), MessageFlags.None, Received));
            await mua.Inbox.AppendAsync(new AppendRequest(MimeMessage.Load(new MemoryStream(Mime.Build("flagged two"))), MessageFlags.Flagged, Received));
            await mua.DisconnectAsync(true);
        }

        await using var source = new ImapSourceConnector(dovecot.Imap, dovecot.Auth(user), Path.Combine(dovecot.Dir, "tmp"));
        Assert.True((await source.TestAsync(default)).Ok);
        var folders = await source.ListFoldersAsync(default);
        Assert.Contains(folders, f => f.Path == "INBOX" && f.Special == SpecialFolder.Inbox);
        Assert.Contains(folders, f => f.Path == "Customers/ABC Ltd");

        var token = await source.GetChangeTokenAsync("INBOX", default);
        var listing = await source.ListItemsAsync("INBOX", default);
        Assert.True(listing.Complete);
        Assert.Equal(2, listing.Items.Count);
        var metas = await source.FetchMetadataAsync("INBOX", listing.Items.Keys.ToList(), default);
        var one = metas.Single(m => m.MessageId == "one@old.example");
        Assert.True(one.CorrelationStrong);
        Assert.Equal(Received, one.ReceivedDate);
        Assert.Equal("unread one", one.Subject);

        using (var fetched = await source.FetchMimeAsync("INBOX", one.ItemId, default))
        {
            Assert.NotNull(fetched);
            Assert.True(fetched!.OriginalBytes);
            Assert.Equal("unread one", MimeMessage.Load(fetched.Mime).Subject);
        }
        Assert.Null(await source.FetchMimeAsync("INBOX", "999999", default));

        // After metadata and full-body fetches the message is still unread and the mailbox unchanged.
        var after = await source.ListItemsAsync("INBOX", default);
        Assert.Equal(MailFlags.None, after.Items[one.ItemId]);
        Assert.Equal(token, await source.GetChangeTokenAsync("INBOX", default));
        using var check = await dovecot.UserClientAsync(user);
        await check.Inbox.OpenAsync(FolderAccess.ReadOnly);
        var flags = await check.Inbox.FetchAsync(0, -1, MessageSummaryItems.Flags | MessageSummaryItems.UniqueId);
        Assert.DoesNotContain(flags, f => f.Flags!.Value.HasFlag(MessageFlags.Seen));
    }

    [DovecotFact]
    public async Task Imap_source_raises_a_hint_when_new_mail_arrives()
    {
        Require();
        var user = DovecotFixture.NewUser("idle");
        await using var source = new ImapSourceConnector(dovecot.Imap, dovecot.Auth(user), Path.Combine(dovecot.Dir, "tmp"));
        await source.ListFoldersAsync(default);
        var hint = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        source.ChangeHint += f => hint.TrySetResult(f);
        await source.SubscribeAsync(["INBOX"], default);
        await Task.Delay(1500);     // let the IDLE connection establish
        using (var mua = await dovecot.UserClientAsync(user))
            await mua.Inbox.AppendAsync(new AppendRequest(MimeMessage.Load(new MemoryStream(Mime.Build("pushed"))), MessageFlags.None));
        Assert.Equal("INBOX", await hint.Task.WaitAsync(TimeSpan.FromSeconds(20)));
    }

    [DovecotFact]
    public async Task Pop3_source_lists_and_fetches_and_never_deletes()
    {
        Require();
        var user = DovecotFixture.NewUser("pop");
        using (var mua = await dovecot.UserClientAsync(user))
            for (var i = 0; i < 3; i++)
                await mua.Inbox.AppendAsync(new AppendRequest(MimeMessage.Load(new MemoryStream(Mime.Build($"pop message {i}"))), MessageFlags.None));

        await using var source = new Pop3SourceConnector(dovecot.Pop3, dovecot.Auth(user), Path.Combine(dovecot.Dir, "tmp"));
        Assert.False(source.Capabilities.DisappearanceIsMeaningful);
        var folder = Assert.Single(await source.ListFoldersAsync(default));
        Assert.Equal(SpecialFolder.Inbox, folder.Special);
        var listing = await source.ListItemsAsync(folder.FolderId, default);
        Assert.Equal(3, listing.Items.Count);
        var metas = await source.FetchMetadataAsync(folder.FolderId, listing.Items.Keys.ToList(), default);
        Assert.Equal(3, metas.Count);
        foreach (var m in metas)
        {
            using var fetched = await source.FetchMimeAsync(folder.FolderId, m.ItemId, default);
            Assert.StartsWith("pop message", MimeMessage.Load(fetched!.Mime).Subject);
        }
        // Identifiers are stable across sessions and every message is still on the server.
        var again = await source.ListItemsAsync(folder.FolderId, default);
        Assert.Equal(listing.Items.Keys.Order(), again.Items.Keys.Order());
        using var check = await dovecot.UserClientAsync(user);
        await check.Inbox.OpenAsync(FolderAccess.ReadOnly);
        Assert.Equal(3, check.Inbox.Count);
    }

    [DovecotFact]
    public async Task Pop3_source_without_uidl_identifies_messages_conservatively_and_says_so()
    {
        Require();
        await using var proxy = new NoUidlPop3Proxy(dovecot);
        var user = DovecotFixture.NewUser("nouidl");
        var twin = Mime.Build("identical", messageId: "");
        using (var mua = await dovecot.UserClientAsync(user))
        {
            await mua.Inbox.AppendAsync(new AppendRequest(MimeMessage.Load(new MemoryStream(Mime.Build("only one"))), MessageFlags.None));
            await mua.Inbox.AppendAsync(new AppendRequest(MimeMessage.Load(new MemoryStream(twin)), MessageFlags.None));
            await mua.Inbox.AppendAsync(new AppendRequest(MimeMessage.Load(new MemoryStream(twin)), MessageFlags.None));
        }

        await using var source = new Pop3SourceConnector(dovecot.Pop3 with { Port = proxy.Port }, dovecot.Auth(user), Path.Combine(dovecot.Dir, "tmp"));
        var listing = await source.ListItemsAsync(Pop3SourceConnector.InboxId, default);
        Assert.True(proxy.UidlRefused > 0);
        Assert.Equal(3, listing.Items.Count);                              // the identical pair stays two items
        Assert.All(listing.Items.Keys, id => Assert.StartsWith("h:", id));
        Assert.Contains(source.Capabilities.Warnings, w => w.Contains("does not support UIDL"));
        var metas = await source.FetchMetadataAsync(Pop3SourceConnector.InboxId, listing.Items.Keys.ToList(), default);
        Assert.Equal(3, metas.Count);
        Assert.All(metas, m => Assert.False(m.CorrelationStrong));         // never a strong identity without UIDL
        foreach (var m in metas)
        {
            using var fetched = await source.FetchMimeAsync(Pop3SourceConnector.InboxId, m.ItemId, default);
            Assert.NotNull(fetched);
        }
        var again = await source.ListItemsAsync(Pop3SourceConnector.InboxId, default);
        Assert.Equal(listing.Items.Keys.Order(), again.Items.Keys.Order()); // stable across sessions
    }

    [DovecotFact]
    public async Task Wrong_password_is_reported_as_authentication_required_not_as_an_outage()
    {
        Require();
        var bad = new PasswordAuthenticator(DovecotFixture.NewUser("bad"), () => "wrong");
        await using var source = new ImapSourceConnector(dovecot.Imap, bad, Path.Combine(dovecot.Dir, "tmp"));
        await Assert.ThrowsAsync<AuthenticationRequiredException>(() => source.ListFoldersAsync(default));
    }

    [DovecotFact]
    public async Task Untrusted_certificate_is_refused_with_no_fallback()
    {
        Require();
        // Same server, addressed by IP: the certificate is for "localhost", so host-name validation must fail.
        var endpoint = dovecot.Imap with { Host = "127.0.0.1" };
        await using var source = new ImapSourceConnector(endpoint, dovecot.Auth("x@test.example"), Path.Combine(dovecot.Dir, "tmp"));
        await Assert.ThrowsAsync<ProviderUnavailableException>(() => source.ListFoldersAsync(default));
    }
}
