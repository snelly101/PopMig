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
            await customers!.CreateAsync("ABC Ltd", true);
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

    // ---- the write test (destination probe) -------------------------------------------------------

    private sealed record Stored(uint Uid, MessageFlags Flags, DateTimeOffset? InternalDate, long Size, string Subject);

    /// <summary>Every folder of a mailbox with everything in it, as an independent mail client sees it.</summary>
    private static async Task<Dictionary<string, List<Stored>>> SnapshotAsync(Func<Task<MailKit.Net.Imap.ImapClient>> connect)
    {
        using var mua = await connect();
        var result = new Dictionary<string, List<Stored>>(StringComparer.Ordinal);
        var folders = new List<IMailFolder> { mua.Inbox };
        folders.AddRange(await mua.GetFoldersAsync(mua.PersonalNamespaces[0]));
        foreach (var folder in folders.DistinctBy(f => f.FullName))
        {
            if (folder.Attributes.HasFlag(FolderAttributes.NoSelect)) continue;
            await folder.OpenAsync(FolderAccess.ReadOnly);
            var items = new List<Stored>();
            if (folder.Count > 0)
                foreach (var m in await folder.FetchAsync(0, -1, MessageSummaryItems.UniqueId | MessageSummaryItems.Flags | MessageSummaryItems.InternalDate | MessageSummaryItems.Size | MessageSummaryItems.Envelope))
                    items.Add(new Stored(m.UniqueId.Id, (m.Flags ?? MessageFlags.None) & ~MessageFlags.Recent, m.InternalDate, (long)(m.Size ?? 0), m.Envelope?.Subject ?? ""));
            result[folder.FullName] = items;
        }
        return result;
    }

    private static string ProbeTemp(DovecotFixture dovecot) => Path.Combine(dovecot.Dir, "tmp-" + Guid.NewGuid().ToString("N")[..8]);

    [DovecotFact]
    public async Task Write_test_exercises_every_write_in_its_own_folder_and_leaves_only_its_own_message_behind()
    {
        Require();
        var user = DovecotFixture.NewUser("probe");
        using (var mua = await dovecot.UserClientAsync(user))
        {
            await mua.Inbox.AppendAsync(new AppendRequest(MimeMessage.Load(new MemoryStream(Mime.Build("was here before, unread"))), MessageFlags.None, Received));
            var customers = (await mua.GetFolder(mua.PersonalNamespaces[0]).CreateAsync("Customers", true))!;
            await customers.AppendAsync(new AppendRequest(MimeMessage.Load(new MemoryStream(Mime.Build("was here before, flagged"))), MessageFlags.Flagged, Received));
        }
        var before = await SnapshotAsync(() => dovecot.UserClientAsync(user));
        var temp = ProbeTemp(dovecot);

        await using var dest = new ImapDestination(dovecot.Imap, dovecot.Auth(user), user, temp);
        IDestinationProbe probe = dest;
        var result = await probe.ProbeWritesAsync("MailBridge Test", default);     // connects by itself when it has to

        Assert.Equal("MailBridge Test", result.TestFolderPath);
        Assert.True(result.FolderCreated, string.Join(" | ", result.Notes));
        Assert.True(result.Appended);
        Assert.True(result.AppendIdentityReturned);
        Assert.True(result.FlagsPreserved);
        Assert.True(result.InternalDatePreserved);
        Assert.True(result.BytesIdentical);
        Assert.True(result.FlagsChangeable);
        Assert.True(result.ServerSideMove);
        // This server advertises neither; that is said, not guessed.
        Assert.Null(result.AppendLimitBytes);
        Assert.Null(result.Quota);
        Assert.Contains(result.Notes, n => n.Contains("APPENDLIMIT"));
        Assert.Contains(result.Notes, n => n.Contains("quota"));
        Assert.Contains(result.Notes, n => n.StartsWith("Left behind") && n.Contains("'MailBridge Test/Moved'") && n.Contains("Nothing was deleted"));

        var after = await SnapshotAsync(() => dovecot.UserClientAsync(user));
        foreach (var (folder, items) in before) Assert.Equal(items, after[folder]);           // nothing that existed was touched
        Assert.Equal(before.Count + 2, after.Count);                                           // only the two test folders are new
        Assert.Empty(after["MailBridge Test"]);
        var left = Assert.Single(after["MailBridge Test/Moved"]);
        Assert.Equal(ImapDestination.ProbeSubject, left.Subject);
        Assert.Equal(MessageFlags.Seen, left.Flags);                                           // \Flagged was taken off by the STORE step
        Assert.Equal(ImapDestination.ProbeInternalDate, left.InternalDate);

        // A second run finds its folders in place, says that creating them was not tested again, and adds one message.
        var again = await probe.ProbeWritesAsync("/MailBridge Test/", default);
        Assert.Null(again.FolderCreated);
        Assert.Contains(again.Notes, n => n.Contains("already existed"));
        Assert.True(again.Appended);
        Assert.True(again.ServerSideMove);
        var third = await SnapshotAsync(() => dovecot.UserClientAsync(user));
        Assert.Equal(2, third["MailBridge Test/Moved"].Count);
        Assert.Empty(third["MailBridge Test"]);
        foreach (var (folder, items) in before) Assert.Equal(items, third[folder]);
        Assert.Empty(Directory.GetFiles(temp));                                                // what was read back is gone again
    }

    [DovecotFact]
    public async Task Write_test_on_a_server_without_uidplus_and_move_says_so_and_never_copies_and_deletes()
    {
        Require();
        var user = DovecotFixture.NewUser("probe");
        await using var proxy = new ImapSpyProxy(dovecot) { HideUidPlusAndMove = true };
        await using var dest = new ImapDestination(dovecot.Imap with { Port = proxy.Port }, dovecot.Auth(user), user, ProbeTemp(dovecot));
        var caps = await dest.ConnectAsync(default);
        Assert.False(caps.UidPlus);
        Assert.False(caps.Move);

        var result = await dest.ProbeWritesAsync("MailBridge Test", default);

        Assert.True(result.FolderCreated, string.Join(" | ", result.Notes));
        Assert.True(result.Appended);
        Assert.False(result.AppendIdentityReturned);
        Assert.Contains(result.Notes, n => n.Contains("did not return the identity"));
        // Found again by its own Message-ID, so the read-back and the flag change could still be tested.
        Assert.True(result.FlagsPreserved);
        Assert.True(result.InternalDatePreserved);
        Assert.True(result.BytesIdentical);
        Assert.True(result.FlagsChangeable);
        Assert.False(result.ServerSideMove);
        Assert.Contains(result.Notes, n => n.Contains("does not offer server-side move") && n.Contains("never copies and deletes"));
        Assert.Contains(result.Notes, n => n.StartsWith("Left behind") && n.Contains("in 'MailBridge Test'."));

        string[] forbidden = ["COPY", "UID COPY", "MOVE", "UID MOVE", "EXPUNGE", "UID EXPUNGE", "CLOSE", "DELETE", "RENAME"];
        Assert.DoesNotContain(proxy.Commands, c => forbidden.Contains(c));
        Assert.Contains("APPEND", proxy.Commands);                                             // the relay did see the session
        var after = await SnapshotAsync(() => dovecot.UserClientAsync(user));
        var left = Assert.Single(after["MailBridge Test"]);                                    // still where it was appended
        Assert.Equal(MessageFlags.Seen, left.Flags);
        Assert.False(after.ContainsKey("MailBridge Test/Moved"));                              // no folder is created for a move that cannot happen
    }

    [DovecotFact]
    public async Task Write_test_reports_the_append_limit_and_the_quota_a_server_advertises()
    {
        Require();
        await using var extra = await ExtraDovecot.StartAsync(dovecot);
        var user = DovecotFixture.NewUser("probe");
        await using var dest = new ImapDestination(extra.Imap, extra.Auth(user), user, ProbeTemp(dovecot));
        var caps = await dest.ConnectAsync(default);
        Assert.Equal(ExtraDovecot.AdvertisedAppendLimit, caps.AppendLimitBytes);

        var result = await dest.ProbeWritesAsync("Tests/MailBridge", default);

        Assert.Equal("Tests/MailBridge", result.TestFolderPath);
        Assert.Equal(ExtraDovecot.AdvertisedAppendLimit, result.AppendLimitBytes);
        Assert.NotNull(result.Quota);
        Assert.Contains("of 64 MB used", result.Quota);
        Assert.True(result.FolderCreated, string.Join(" | ", result.Notes));
        Assert.True(result.BytesIdentical);
        Assert.True(result.ServerSideMove);
        var after = await SnapshotAsync(() => extra.UserClientAsync(user));
        Assert.Single(after["Tests/MailBridge/Moved"]);
    }

    [DovecotFact]
    public async Task Write_test_refuses_the_inbox_and_the_mailboxs_own_folders_and_writes_nothing_there()
    {
        Require();
        var user = DovecotFixture.NewUser("probe");
        await using var dest = new ImapDestination(dovecot.Imap, dovecot.Auth(user), user, ProbeTemp(dovecot));
        await dest.ConnectAsync(default);
        var before = await SnapshotAsync(() => dovecot.UserClientAsync(user));

        foreach (var path in new[] { "INBOX", "Sent Items", "Deleted Items", "", "  " })
        {
            var result = await dest.ProbeWritesAsync(path, default);
            Assert.Null(result.FolderCreated);
            Assert.Null(result.Appended);
            Assert.Null(result.ServerSideMove);
            Assert.Contains(result.Notes, n => n.Contains("nothing was written", StringComparison.OrdinalIgnoreCase));
        }

        var after = await SnapshotAsync(() => dovecot.UserClientAsync(user));
        Assert.Equal(before.Keys.Order(), after.Keys.Order());
        Assert.All(after.Values, Assert.Empty);
    }

    // ---- identity returned by the server ------------------------------------------------------------

    [DovecotFact]
    public async Task Append_and_move_report_the_uidvalidity_the_server_returned_not_one_remembered_from_before()
    {
        Require();
        var user = DovecotFixture.NewUser("dst");
        await using var dest = new ImapDestination(dovecot.Imap, dovecot.Auth(user), user, ProbeTemp(dovecot));
        await dest.ConnectAsync(default);
        var remembered = await dest.EnsureFolderAsync("Rebuilt", default);         // this connection now knows the folder's UIDVALIDITY
        await dest.EnsureFolderAsync("From", default);
        var moving = await dest.AppendAsync("From", new MemoryStream(Mime.Build("to be moved")), MailFlags.None, Received, default);

        // Somebody else deletes the folder and creates it again: same name, different UIDVALIDITY.
        uint actual;
        using (var mua = await dovecot.UserClientAsync(user))
        {
            await (await mua.GetFolderAsync("Rebuilt")).DeleteAsync();
            var recreated = (await mua.GetFolder(mua.PersonalNamespaces[0]).CreateAsync("Rebuilt", true))!;
            await recreated.StatusAsync(StatusItems.UidValidity);
            actual = recreated.UidValidity;
        }
        Assert.NotEqual(remembered.UidValidity, actual);

        var appended = await dest.AppendAsync("Rebuilt", new MemoryStream(Mime.Build("after the rebuild")), MailFlags.Seen, Received, default);
        Assert.NotNull(appended.Uid);
        Assert.Equal(actual, appended.UidValidity);                                // the one in APPENDUID

        var moved = await dest.MoveAsync("From", moving.Uid!.Value, "Rebuilt", default);
        Assert.NotNull(moved.DestUid);
        Assert.Equal(actual, moved.DestUidValidity);                               // the one in COPYUID
    }

    [DovecotFact]
    public async Task Deleted_items_is_only_ever_found_by_the_servers_special_use_mark_never_by_its_name()
    {
        Require();
        // The shared server marks "Deleted Items" with \Trash: found, whatever it is called.
        var marked = DovecotFixture.NewUser("dst");
        await using (var dest = new ImapDestination(dovecot.Imap, dovecot.Auth(marked), marked))
        {
            await dest.ConnectAsync(default);
            await dest.EnsureFolderAsync("Trash", default);                         // an ordinary folder with a tempting name
            Assert.Equal("Deleted Items", await dest.GetDeletedItemsPathAsync(default));
        }

        // A server that marks nothing: folders called "Deleted Items" and "Trash" are just folders.
        await using var extra = await ExtraDovecot.StartAsync(dovecot);
        var unmarked = DovecotFixture.NewUser("dst");
        await using var plain = new ImapDestination(extra.Imap, extra.Auth(unmarked), unmarked);
        await plain.ConnectAsync(default);
        await plain.EnsureFolderAsync("Deleted Items", default);
        await plain.EnsureFolderAsync("Trash", default);
        Assert.Contains(await plain.ListFoldersAsync(default), f => f.Path == "Deleted Items");
        Assert.Null(await plain.GetDeletedItemsPathAsync(default));                // "cannot be identified", not a guess
    }

    [DovecotFact]
    public async Task Destination_reads_a_large_message_back_through_a_file_that_removes_itself()
    {
        Require();
        var user = DovecotFixture.NewUser("dst");
        var temp = ProbeTemp(dovecot);
        await using var dest = new ImapDestination(dovecot.Imap, dovecot.Auth(user), user, temp);
        await dest.ConnectAsync(default);
        await dest.EnsureFolderAsync("Big", default);
        // Larger than one download range, so the message comes back in several pieces.
        var payload = new byte[ImapSessions.DownloadChunkBytes + 1_500_000];
        new Random(7).NextBytes(payload);
        var bytes = Mime.Build("Large", attachments: [("payload.bin", payload)]);
        var appended = await dest.AppendAsync("Big", new MemoryStream(bytes), MailFlags.None, Received, default);

        string path;
        await using (var stored = await dest.FetchMimeAsync("Big", appended.Uid!.Value, default))
        {
            var file = Assert.IsType<FileStream>(stored);
            path = file.Name;
            Assert.Equal(Path.GetFullPath(temp), Path.GetDirectoryName(Path.GetFullPath(path)));
            Assert.True(File.Exists(path));
            Assert.Equal(0, file.Position);
            using var copy = new MemoryStream();
            await file.CopyToAsync(copy);
            Assert.Equal(bytes, copy.ToArray());
        }
        Assert.False(File.Exists(path));
        Assert.Null(await dest.FetchMimeAsync("Big", 999_999, default));
        Assert.Empty(Directory.GetFiles(temp));
        Assert.Equal(MailFlags.None, (await dest.FetchOneAsync("Big", appended.Uid.Value, default))!.Flags);   // reading it did not mark it read
    }
}
