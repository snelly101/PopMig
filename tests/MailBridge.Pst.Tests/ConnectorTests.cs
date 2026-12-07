using System.Text;
using MailBridge.Connectors.Pst;
using MailBridge.Core;
using MimeKit;

namespace MailBridge.Pst.Tests;

public class FolderTests
{
    [Fact]
    public async Task Folders_are_mapped_with_canonical_paths_special_use_and_stable_ids()
    {
        using var sb = new PstSandbox();
        var f = SampleStore.Build();
        f.Folder(SampleStore.Inbox).Add(SampleStore.ReceivedMessage(0x200024)).Add(SampleStore.ReceivedMessage(0x200044));
        await using var c = new PstSourceConnector(sb.PstPath, sb.TempDir, f);

        var folders = (await c.ListFoldersAsync(default)).ToDictionary(x => x.Path);

        // The store's system folders and the invisible top folder are not listed.
        Assert.Equal(
            ["Calendar", "Contacts", "Entwürfe", "Gelöschte Elemente", "Gesendete Elemente", "Inbox", "Inbox/Projects", "Inbox/Projects/Q1_Q2 Übersicht", "Junk-E-Mail", "Postausgang"],
            folders.Keys.Order(StringComparer.Ordinal));

        // Node ids as folder ids: stable across renames.
        Assert.Equal("8062", folders["Inbox"].FolderId);
        Assert.Equal("8182", folders["Inbox/Projects/Q1_Q2 Übersicht"].FolderId);

        // Special folders: by store/root properties regardless of language; Inbox by its name.
        Assert.Equal(SpecialFolder.Inbox, folders["Inbox"].Special);
        Assert.Equal(SpecialFolder.Sent, folders["Gesendete Elemente"].Special);
        Assert.Equal(SpecialFolder.Deleted, folders["Gelöschte Elemente"].Special);
        Assert.Equal(SpecialFolder.Drafts, folders["Entwürfe"].Special);
        Assert.Equal(SpecialFolder.Junk, folders["Junk-E-Mail"].Special);
        Assert.Equal(SpecialFolder.Outbox, folders["Postausgang"].Special);
        Assert.Equal(SpecialFolder.None, folders["Inbox/Projects"].Special);

        // Non-mail folders are visible but not selectable, with an explanation.
        Assert.False(folders["Contacts"].Selectable);
        Assert.Contains("IPF.Contact", folders["Contacts"].Note);
        Assert.Contains("Calendar folder", folders["Calendar"].Note);
        Assert.True(folders["Inbox"].Selectable);
        Assert.Null(folders["Inbox"].Note);

        Assert.Equal(2, folders["Inbox"].ItemCountHint);
        Assert.Equal(0, folders["Postausgang"].ItemCountHint);
    }

    [Fact]
    public async Task Renaming_a_folder_keeps_its_id()
    {
        using var sb = new PstSandbox();
        var f = SampleStore.Build();
        string before;
        await using (var c = new PstSourceConnector(sb.PstPath, sb.TempDir, f))
            before = (await c.ListFoldersAsync(default)).Single(x => x.Path == "Inbox/Projects").FolderId;
        f.Folder(SampleStore.Projects).DisplayName = "Projekte";
        await using (var c = new PstSourceConnector(sb.PstPath, sb.TempDir, f))
            Assert.Equal(before, (await c.ListFoldersAsync(default)).Single(x => x.Path == "Inbox/Projekte").FolderId);
    }

    [Fact]
    public async Task English_names_identify_special_folders_when_the_store_has_no_hints()
    {
        using var sb = new PstSandbox();
        var f = new FakePstFactory();
        var top = new FakeFolder(0x8022, "Top of Outlook data file");
        f.Root.Add(top).Add(new FakeFolder(0x8042, "Search Root")).Add(new FakeFolder(0x8262, "IPM_COMMON_VIEWS"));
        var inbox = new FakeFolder(0x8062, "Inbox");
        inbox.Add(new FakeFolder(0x8202, "Sent Items")); // a user folder that merely shares the name: not top level
        top.Add(inbox).Add(new FakeFolder(0x8082, "Sent Items")).Add(new FakeFolder(0x80A2, "Deleted Items")).Add(new FakeFolder(0x80C2, "Drafts"))
           .Add(new FakeFolder(0x80E2, "Junk E-mail")).Add(new FakeFolder(0x8102, "Outbox")).Add(new FakeFolder(0x8222, "Archive"))
           .Add(new FakeFolder(0x8242, "Clients")).Add(new FakeFolder(0x8282, "Clients"));
        top.Add(new FakeMessage(0x200024)); // mail filed directly in the top folder

        await using var c = new PstSourceConnector(sb.PstPath, sb.TempDir, f);
        var folders = await c.ListFoldersAsync(default);
        SpecialFolder Special(string path) => folders.Single(x => x.Path == path).Special;

        Assert.Equal(SpecialFolder.Inbox, Special("Inbox"));
        Assert.Equal(SpecialFolder.Sent, Special("Sent Items"));
        Assert.Equal(SpecialFolder.Deleted, Special("Deleted Items"));
        Assert.Equal(SpecialFolder.Drafts, Special("Drafts"));
        Assert.Equal(SpecialFolder.Junk, Special("Junk E-mail"));
        Assert.Equal(SpecialFolder.Outbox, Special("Outbox"));
        Assert.Equal(SpecialFolder.Archive, Special("Archive"));
        Assert.Equal(SpecialFolder.None, Special("Inbox/Sent Items"));

        // Sibling folders with the same name get distinct paths; system folders are absent.
        Assert.Contains(folders, x => x.Path == "Clients");
        Assert.Contains(folders, x => x.Path == "Clients (2)");
        Assert.DoesNotContain(folders, x => x.Path.Contains("Search Root") || x.Path.Contains("IPM_COMMON_VIEWS"));

        // The top folder appears only because it holds mail itself.
        var topInfo = folders.Single(x => x.Path == "Top of Outlook data file");
        Assert.Equal("8022", topInfo.FolderId);
        Assert.Equal(1, topInfo.ItemCountHint);
        Assert.Contains("top folder", topInfo.Note);
    }

    [Fact]
    public async Task Reader_without_node_ids_falls_back_to_path_ids()
    {
        using var sb = new PstSandbox();
        var f = SampleStore.Build();
        f.ExposesNodeIds = false;
        await using var c = new PstSourceConnector(sb.PstPath, sb.TempDir, f);
        Assert.False(c.Capabilities.StableFolderIds);
        Assert.Contains(c.Capabilities.Warnings, w => w.Contains("node ids"));
        var folders = await c.ListFoldersAsync(default);
        Assert.Equal("p:Inbox/Projects", folders.Single(x => x.Path == "Inbox/Projects").FolderId);
        // Without node ids only names can identify special folders.
        Assert.Equal(SpecialFolder.Inbox, folders.Single(x => x.Path == "Inbox").Special);
        Assert.Equal(SpecialFolder.None, folders.Single(x => x.Path == "Gesendete Elemente").Special);
    }
}

public class ItemListingTests
{
    private static (PstSandbox, FakePstFactory, PstSourceConnector) Setup(Action<FakePstFactory>? arrange = null)
    {
        var sb = new PstSandbox();
        var f = SampleStore.Build();
        arrange?.Invoke(f);
        return (sb, f, new PstSourceConnector(sb.PstPath, sb.TempDir, f));
    }

    [Fact]
    public async Task Listing_uses_node_ids_and_maps_flags()
    {
        var (sb, f, c) = Setup(f => f.Folder(SampleStore.Inbox)
            .Add(new FakeMessage(0x200024).With(PstTag.MessageFlags, PstTag.MsgFlagRead))
            .Add(new FakeMessage(0x200044).With(PstTag.MessageFlags, 0))
            .Add(new FakeMessage(0x200064).With(PstTag.MessageFlags, PstTag.MsgFlagRead | PstTag.MsgFlagUnsent))
            .Add(new FakeMessage(0x200084).With(PstTag.MessageFlags, PstTag.MsgFlagRead | 0x10).With(PstTag.FlagStatus, 2))
            .Add(new FakeMessage(0x2000A4).With(PstTag.MessageFlags, PstTag.MsgFlagRead).With(PstTag.FlagStatus, 1).With(0x1081, 102))
            .Add(new FakeMessage(0x2000C4).With(0x1081, 104)));
        using var _ = sb; await using var __ = c;

        var listing = await c.ListItemsAsync("8062", default);
        Assert.True(listing.Complete);
        Assert.Null(listing.IncompleteReason);
        Assert.Equal(6, listing.Items.Count);
        Assert.Equal(MailFlags.Seen, listing.Items["200024"]);
        Assert.Equal(MailFlags.None, listing.Items["200044"]);
        Assert.Equal(MailFlags.Seen | MailFlags.Draft, listing.Items["200064"]);
        Assert.Equal(MailFlags.Seen | MailFlags.Flagged, listing.Items["200084"]);
        Assert.Equal(MailFlags.Seen | MailFlags.Answered, listing.Items["2000a4"]); // flag status 1 = completed, not flagged
        Assert.Equal(MailFlags.Forwarded, listing.Items["2000c4"]);
    }

    [Fact]
    public async Task Epoch_and_ids_are_stable_until_the_file_is_replaced()
    {
        using var sb = new PstSandbox();
        var f = SampleStore.Build();
        f.Folder(SampleStore.Inbox).Add(SampleStore.ReceivedMessage(0x200024));
        f.Folder(SampleStore.Sent).Add(SampleStore.SentMessage(0x200044));

        FolderListing first, again, sent;
        await using (var c = new PstSourceConnector(sb.PstPath, sb.TempDir, f))
        {
            first = await c.ListItemsAsync("8062", default);
            again = await c.ListItemsAsync("8062", default);
            sent = await c.ListItemsAsync("8082", default);
        }
        Assert.Equal(first.Epoch, again.Epoch);
        Assert.Equal(first.Epoch, sent.Epoch); // one file, one epoch
        Assert.Equal(first.Items.Keys, again.Items.Keys);

        // A new connector over the unchanged file sees the same epoch and ids.
        await using (var c = new PstSourceConnector(sb.PstPath, sb.TempDir, f))
        {
            var reopened = await c.ListItemsAsync("8062", default);
            Assert.Equal(first.Epoch, reopened.Epoch);
            Assert.Equal(first.Items.Keys, reopened.Items.Keys);
        }

        // Same length, later write time: still a different file as far as identifiers go.
        File.SetLastWriteTimeUtc(sb.PstPath, File.GetLastWriteTimeUtc(sb.PstPath).AddMinutes(5));
        string touched;
        await using (var c = new PstSourceConnector(sb.PstPath, sb.TempDir, f))
            touched = (await c.ListItemsAsync("8062", default)).Epoch;
        Assert.NotEqual(first.Epoch, touched);

        File.WriteAllBytes(sb.PstPath, PstSandbox.Header(length: 4096));
        await using (var c = new PstSourceConnector(sb.PstPath, sb.TempDir, f))
        {
            var replaced = (await c.ListItemsAsync("8062", default)).Epoch;
            Assert.NotEqual(first.Epoch, replaced);
            Assert.NotEqual(touched, replaced);
        }
    }

    [Fact]
    public async Task Corruption_part_way_yields_an_incomplete_listing_with_a_reason()
    {
        var (sb, f, c) = Setup(f =>
        {
            var inbox = f.Folder(SampleStore.Inbox);
            for (uint i = 0; i < 5; i++) inbox.Add(new FakeMessage(0x200024 + i * 0x20));
            inbox.FailEnumerationAfter = 3;
        });
        using var _ = sb; await using var __ = c;

        var listing = await c.ListItemsAsync("8062", default);
        Assert.False(listing.Complete);
        Assert.Equal(3, listing.Items.Count);
        Assert.Contains("stopped after 3 item(s)", listing.IncompleteReason);
        Assert.Contains("Out of bounds reading table data", listing.IncompleteReason);

        // The connector is still usable afterwards.
        Assert.True((await c.ListItemsAsync("8082", default)).Complete);
    }

    [Fact]
    public async Task Fewer_rows_than_the_folder_counter_is_incomplete()
    {
        var (sb, f, c) = Setup(f =>
        {
            var inbox = f.Folder(SampleStore.Inbox);
            inbox.Add(new FakeMessage(0x200024));
            inbox.ContentCountOverride = 40; // e.g. a reader that swallowed a table error
        });
        using var _ = sb; await using var __ = c;
        var listing = await c.ListItemsAsync("8062", default);
        Assert.False(listing.Complete);
        Assert.Single(listing.Items);
        Assert.Contains("reports 40 item(s) but only 1", listing.IncompleteReason);
    }

    [Fact]
    public async Task Item_with_damaged_properties_is_still_listed()
    {
        var (sb, f, c) = Setup(f => f.Folder(SampleStore.Inbox)
            .Add(new FakeMessage(0x200024) { Corrupt = new InvalidDataException("Was expecting a PC") })
            .Add(new FakeMessage(0x200044).With(PstTag.MessageFlags, 1)));
        using var _ = sb; await using var __ = c;
        var listing = await c.ListItemsAsync("8062", default);
        Assert.True(listing.Complete);
        Assert.Equal(MailFlags.None, listing.Items["200024"]);
        Assert.Equal(MailFlags.Seen, listing.Items["200044"]);
    }

    [Fact]
    public async Task Non_mail_and_unknown_folders_are_handled_safely()
    {
        var (sb, f, c) = Setup(f => f.Folder(SampleStore.Contacts).Add(new FakeMessage(0x200024)));
        using var _ = sb; await using var __ = c;

        var contacts = await c.ListItemsAsync("8122", default);
        Assert.Empty(contacts.Items);
        Assert.False(contacts.Complete); // absence proves nothing
        Assert.Contains("not a mail folder", contacts.IncompleteReason);
        Assert.Empty(await c.FetchMetadataAsync("8122", ["200024"], default));
        Assert.Null(await c.FetchMimeAsync("8122", "200024", default));

        var ex = await Assert.ThrowsAsync<ProviderUnavailableException>(() => c.ListItemsAsync("dead", default));
        Assert.Contains("does not exist in the PST", ex.Message);
    }

    [Fact]
    public async Task Device_failure_while_listing_is_unavailability_not_corruption()
    {
        var (sb, f, c) = Setup(f => f.Folder(SampleStore.Inbox).Add(new FakeMessage(0x200024) { Corrupt = new IOException("The specified network name is no longer available.") }));
        using var _ = sb; await using var __ = c;
        var ex = await Assert.ThrowsAsync<ProviderUnavailableException>(() => c.ListItemsAsync("8062", default));
        Assert.Contains("became unreadable", ex.Message);
        await Assert.ThrowsAsync<ProviderUnavailableException>(() => c.FetchMimeAsync("8062", "200024", default));
    }

    [Fact]
    public async Task Composite_item_ids_are_stable_and_distinct_without_node_ids()
    {
        var (sb, f, c) = Setup(f =>
        {
            f.ExposesNodeIds = false;
            f.Folder(SampleStore.Inbox)
                .Add(SampleStore.ReceivedMessage(1))
                .Add(SampleStore.ReceivedMessage(2)) // an identical copy in the same folder
                .Add(SampleStore.SentMessage(3));
        });
        using var _ = sb; await using var __ = c;

        var first = await c.ListItemsAsync("p:Inbox", default);
        var second = await c.ListItemsAsync("p:Inbox", default);
        Assert.Equal(3, first.Items.Count);
        Assert.Equal(first.Items.Keys, second.Items.Keys);
        Assert.Contains(first.Items.Keys, k => k.EndsWith("#2"));

        var metas = await c.FetchMetadataAsync("p:Inbox", first.Items.Keys.ToList(), default);
        Assert.Equal(3, metas.Count);
        using var fetched = await c.FetchMimeAsync("p:Inbox", first.Items.Keys.First(), default);
        Assert.NotNull(fetched);
    }

    [Fact]
    public async Task Reader_without_direct_open_enumerates_each_folder_once()
    {
        var (sb, f, c) = Setup(f =>
        {
            f.SupportsDirectOpen = false;
            f.Folder(SampleStore.Inbox).Add(SampleStore.ReceivedMessage(0x200024)).Add(SampleStore.SentMessage(0x200044));
        });
        using var _ = sb; await using var __ = c;
        var metas = await c.FetchMetadataAsync("8062", ["200024", "200044", "200999"], default);
        Assert.Equal(["200024", "200044"], metas.Select(m => m.ItemId));
        using (var m = await c.FetchMimeAsync("8062", "200044", default)) Assert.NotNull(m);
        Assert.Null(await c.FetchMimeAsync("8062", "200999", default));
        Assert.Equal(1, f.Folder(SampleStore.Inbox).Enumerations);
    }
}

public class MetadataTests
{
    [Fact]
    public async Task Metadata_from_transport_headers_matches_the_rebuilt_message()
    {
        using var sb = new PstSandbox();
        var f = SampleStore.Build();
        f.Folder(SampleStore.Inbox).Add(SampleStore.ReceivedMessage(0x200024));
        await using var c = new PstSourceConnector(sb.PstPath, sb.TempDir, f);

        var meta = Assert.Single(await c.FetchMetadataAsync("8062", ["200024"], default));
        Assert.Equal("200024", meta.ItemId);
        Assert.Equal("abc.123@example.net", meta.MessageId);
        Assert.Equal(new DateTimeOffset(SampleStore.Received, TimeSpan.Zero), meta.ReceivedDate);
        Assert.Equal(new DateTimeOffset(2021, 3, 4, 10, 15, 0, TimeSpan.Zero), meta.HeaderDate);
        Assert.Equal(4321, meta.Size);
        Assert.Equal("Quarterly figures", meta.Subject);
        Assert.Equal(MailFlags.Seen, meta.Flags);
        Assert.True(meta.BodyAvailable);

        var expectedFingerprint = Fingerprints.Header("abc.123@example.net", meta.HeaderDate, ["alice@example.net"], ["bob@example.org", "carol@example.org"], "Quarterly figures");
        Assert.Equal(expectedFingerprint, meta.HeaderFingerprint);

        // Correlation: PR_SEARCH_KEY (hex) + Message-ID + header fingerprint + size, and it is a strong key.
        var (key, strong) = Fingerprints.Correlation("0102030405060708090a0b0c0d0e0f10", "abc.123@example.net", expectedFingerprint, 4321);
        Assert.Equal(key, meta.CorrelationKey);
        Assert.True(strong);
        Assert.True(meta.CorrelationStrong);

        // What gets uploaded carries exactly that fingerprint.
        using var fetched = await c.FetchMimeAsync("8062", "200024", default);
        Assert.Equal(meta.HeaderFingerprint, Fingerprints.HeaderFromStream(fetched!.Mime).Fingerprint);
    }

    [Fact]
    public async Task Metadata_without_transport_headers_is_computed_from_properties_and_matches_the_rebuilt_message()
    {
        using var sb = new PstSandbox();
        var f = SampleStore.Build();
        f.Folder(SampleStore.Sent).Add(SampleStore.SentMessage(0x200044).With(PstTag.Body, "Hallo"));
        await using var c = new PstSourceConnector(sb.PstPath, sb.TempDir, f);

        var meta = Assert.Single(await c.FetchMetadataAsync("8082", ["200044"], default));
        Assert.Equal("sent.1@example.org", meta.MessageId);
        Assert.Equal("Grüße aus Zürich – 日本語", meta.Subject); // PST subject-prefix marker removed
        Assert.Equal(new DateTimeOffset(SampleStore.Sent1, TimeSpan.Zero), meta.HeaderDate);       // PR_CLIENT_SUBMIT_TIME
        Assert.Equal(new DateTimeOffset(SampleStore.Received, TimeSpan.Zero), meta.ReceivedDate);  // PR_MESSAGE_DELIVERY_TIME
        Assert.Equal(99000, meta.Size);
        Assert.True(meta.CorrelationStrong); // Message-ID, although there is no search key
        Assert.Equal(
            Fingerprints.Header("sent.1@example.org", meta.HeaderDate, ["bob@example.org"], ["alice@example.net", "carol@example.org"], meta.Subject),
            meta.HeaderFingerprint);
        Assert.Equal(Fingerprints.Correlation(null, meta.MessageId, meta.HeaderFingerprint!, 99000).Key, meta.CorrelationKey);

        using var fetched = await c.FetchMimeAsync("8082", "200044", default);
        Assert.Equal(meta.HeaderFingerprint, Fingerprints.HeaderFromStream(fetched!.Mime).Fingerprint);
    }

    [Fact]
    public async Task Same_message_in_two_folders_shares_a_correlation_key_and_unknown_ids_are_omitted()
    {
        using var sb = new PstSandbox();
        var f = SampleStore.Build();
        f.Folder(SampleStore.Inbox).Add(SampleStore.ReceivedMessage(0x200024)).Add(SampleStore.SentMessage(0x200064));
        f.Folder(SampleStore.Projects).Add(SampleStore.ReceivedMessage(0x200044));
        await using var c = new PstSourceConnector(sb.PstPath, sb.TempDir, f);

        var inbox = await c.FetchMetadataAsync("8062", ["200024", "200064", "200044", "ffffff", "not-an-id"], default);
        Assert.Equal(["200024", "200064"], inbox.Select(m => m.ItemId)); // 200044 lives in another folder
        var projects = Assert.Single(await c.FetchMetadataAsync("8162", ["200044"], default));
        Assert.Equal(inbox[0].CorrelationKey, projects.CorrelationKey);
        Assert.NotEqual(inbox[0].CorrelationKey, inbox[1].CorrelationKey);
    }

    [Fact]
    public async Task Message_without_any_identifier_gets_a_weak_key()
    {
        using var sb = new PstSandbox();
        var f = SampleStore.Build();
        f.Folder(SampleStore.Drafts).Add(new FakeMessage(0x200024).With(PstTag.Subject, "Unsent idea").With(PstTag.MessageFlags, PstTag.MsgFlagUnsent));
        await using var c = new PstSourceConnector(sb.PstPath, sb.TempDir, f);
        var meta = Assert.Single(await c.FetchMetadataAsync("80c2", ["200024"], default));
        Assert.False(meta.CorrelationStrong);
        Assert.Null(meta.MessageId);
        Assert.Null(meta.HeaderDate);
        Assert.Equal(MailFlags.Draft, meta.Flags);
    }

    [Fact]
    public async Task Damaged_item_still_yields_metadata_so_that_the_failure_is_recorded_on_fetch()
    {
        using var sb = new PstSandbox();
        var f = SampleStore.Build();
        f.Folder(SampleStore.Inbox)
            .Add(new FakeMessage(0x200024) { Corrupt = new InvalidDataException("Was expecting a PC") })
            .Add(SampleStore.ReceivedMessage(0x200044));
        await using var c = new PstSourceConnector(sb.PstPath, sb.TempDir, f);
        var metas = await c.FetchMetadataAsync("8062", ["200024", "200044"], default);
        Assert.Equal(2, metas.Count);
        Assert.False(metas[0].CorrelationStrong);
        Assert.Null(metas[0].HeaderFingerprint);
        Assert.NotEqual(metas[0].CorrelationKey, metas[1].CorrelationKey);
        Assert.True(metas[1].CorrelationStrong);
    }
}

public class ConcurrencyTests
{
    [Fact]
    public async Task Concurrent_calls_are_serialised_over_the_reader()
    {
        using var sb = new PstSandbox();
        var f = SampleStore.Build();
        f.DelayMs = 1;
        var inbox = f.Folder(SampleStore.Inbox);
        for (uint i = 0; i < 12; i++)
            inbox.Add(SampleStore.ReceivedMessage(0x200024 + i * 0x20).Attach(FakeAttachment.File("a.bin", new byte[20_000], "application/octet-stream")));
        var ids = inbox.Messages.Select(m => m.Node.ToString("x")).ToList();
        await using var c = new PstSourceConnector(sb.PstPath, sb.TempDir, f);

        var tasks = new List<Task>();
        for (var worker = 0; worker < 8; worker++)
        {
            var w = worker;
            tasks.Add(Task.Run(async () =>
            {
                Assert.NotEmpty(await c.ListFoldersAsync(default));
                Assert.Equal(12, (await c.ListItemsAsync("8062", default)).Items.Count);
                Assert.Equal(12, (await c.FetchMetadataAsync("8062", ids, default)).Count);
                for (var i = w % 3; i < ids.Count; i += 3)
                {
                    using var m = await c.FetchMimeAsync("8062", ids[i], default);
                    var parsed = await MimeMessage.LoadAsync(m!.Mime);
                    Assert.Equal(20_000, parsed.Attachments.OfType<MimePart>().Single().Content.Open().ReadAllBytes().Length);
                }
                Assert.True((await c.TestAsync(default)).Ok);
            }));
        }
        await Task.WhenAll(tasks);

        Assert.Equal(1, f.OpenCount);        // opened once, despite the race to be first
        Assert.Equal(1, f.MaxConcurrency);   // never two threads inside the reader
        Assert.True(f.Calls > 500);
        Assert.Empty(sb.SpoolFiles());
    }

    [Fact]
    public async Task Cancellation_is_honoured()
    {
        using var sb = new PstSandbox();
        var f = SampleStore.Build();
        await using var c = new PstSourceConnector(sb.PstPath, sb.TempDir, f);
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => c.ListFoldersAsync(cts.Token));
        Assert.NotEmpty(await c.ListFoldersAsync(default));
    }
}

internal static class StreamExtensions
{
    public static byte[] ReadAllBytes(this Stream stream)
    {
        using var ms = new MemoryStream();
        stream.CopyTo(ms);
        return ms.ToArray();
    }

    public static string Utf8(this byte[] bytes) => Encoding.UTF8.GetString(bytes);
}
