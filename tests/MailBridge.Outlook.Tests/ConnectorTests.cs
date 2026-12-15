using System.Collections.Concurrent;
using System.Text;
using MailBridge.Connectors.Outlook;
using MailBridge.Core;
using MailBridge.Engine;
using MailBridge.Outlook.Protocol;
using static MailBridge.Outlook.Tests.TestSupport;

namespace MailBridge.Outlook.Tests;

public sealed class ConnectorTests : IDisposable
{
    private readonly FakeHelper _fake = new();
    private readonly string _temp = Path.Combine(Path.GetTempPath(), "mailbridge-outlook-tests", Guid.NewGuid().ToString("N"));
    private readonly List<IAsyncDisposable> _cleanup = [];

    public void Dispose()
    {
        foreach (var d in _cleanup) d.DisposeAsync().AsTask().GetAwaiter().GetResult();
        if (Directory.Exists(_temp)) Directory.Delete(_temp, recursive: true);
    }

    private SourceAccount Account(Action<Dictionary<string, string>>? settings = null, string? storeId = null)
    {
        var account = new SourceAccount { Id = "acc-1", Name = "Old mail", Kind = SourceKind.Outlook, Address = "sales@old.example" };
        account.Settings["storeId"] = storeId ?? _fake.StoreId;
        account.Settings["storeFile"] = @"C:\Mail\old.pst";
        account.Settings["profile"] = "Outlook";
        settings?.Invoke(account.Settings);
        return account;
    }

    private (OutlookSourceConnector Connector, OutlookHelperClient Client) Create(SourceAccount? account = null, OutlookHelperOptions? options = null, TimeProvider? time = null)
    {
        var client = new OutlookHelperClient(_fake, options ?? FastOptions());
        var connector = new OutlookSourceConnector(account ?? Account(), client, _temp, time: time);
        _cleanup.Add(connector);
        _cleanup.Add(client);
        return (connector, client);
    }

    private void SeedFolders()
    {
        _fake.Folders.AddRange(
        [
            new FolderDto { FolderId = "IN", Name = "Inbox", DefaultFolder = DefaultFolders.Inbox, ItemCount = 3 },
            new FolderDto { FolderId = "IN-1", ParentFolderId = "IN", Name = "Clients/2024" },
            new FolderDto { FolderId = "IN-2", ParentFolderId = "IN-1", Name = @"A\B" },
            new FolderDto { FolderId = "SENT", Name = "Sent Items", DefaultFolder = DefaultFolders.Sent },
            new FolderDto { FolderId = "DRAFT", Name = "Drafts", DefaultFolder = DefaultFolders.Drafts },
            new FolderDto { FolderId = "DEL", Name = "Deleted Items", DefaultFolder = DefaultFolders.Deleted },
            new FolderDto { FolderId = "JUNK", Name = "Junk E-mail", DefaultFolder = DefaultFolders.Junk },
            new FolderDto { FolderId = "OUT", Name = "Outbox", DefaultFolder = DefaultFolders.Outbox },
            new FolderDto { FolderId = "ARC", Name = "Archive", DefaultFolder = DefaultFolders.Archive },
            new FolderDto { FolderId = "CAL", Name = "Calendar", MailFolder = false },
            new FolderDto { FolderId = "X1", Name = "a/b" },
            new FolderDto { FolderId = "X2", Name = "a_b" },
            new FolderDto { FolderId = "X3", Name = "   " },
        ]);
    }

    [Fact]
    public void Kind_and_capabilities_are_those_of_an_outlook_store()
    {
        var (connector, _) = Create();
        Assert.Equal(SourceKind.Outlook, connector.Kind);
        Assert.True(connector.Capabilities.StableFolderIds);
        Assert.True(connector.Capabilities.PushHints);
        Assert.True(connector.Capabilities.DisappearanceIsMeaningful);
        Assert.IsAssignableFrom<IChangeTokenProvider>(connector);
        Assert.Equal(0, _fake.Starts); // constructing a connector does not start the helper
    }

    [Fact]
    public async Task Folder_paths_are_canonical_and_slashes_inside_names_are_replaced()
    {
        SeedFolders();
        var (connector, _) = Create();

        var folders = (await connector.ListFoldersAsync(CancellationToken.None)).ToDictionary(f => f.FolderId);

        Assert.Equal("Inbox", folders["IN"].Path);
        Assert.Equal("Inbox/Clients_2024", folders["IN-1"].Path);          // '/' in a name can never look like a level
        Assert.Equal("Inbox/Clients_2024/A_B", folders["IN-2"].Path);      // nor can '\'
        Assert.Equal("a_b", folders["X1"].Path);
        Assert.Equal("a_b (2)", folders["X2"].Path);                       // two different folders never share a path
        Assert.Equal("_", folders["X3"].Path);                             // an empty segment would break the path
        Assert.All(folders.Values, f => Assert.DoesNotContain("//", f.Path));
        Assert.Equal(folders.Count, folders.Values.Select(f => f.Path).Distinct(StringComparer.OrdinalIgnoreCase).Count());
        Assert.Equal(3, folders["IN"].ItemCountHint);
    }

    [Fact]
    public async Task Default_folders_map_to_special_folders()
    {
        SeedFolders();
        var (connector, _) = Create();

        var folders = (await connector.ListFoldersAsync(CancellationToken.None)).ToDictionary(f => f.FolderId);

        Assert.Equal(SpecialFolder.Inbox, folders["IN"].Special);
        Assert.Equal(SpecialFolder.Sent, folders["SENT"].Special);
        Assert.Equal(SpecialFolder.Drafts, folders["DRAFT"].Special);
        Assert.Equal(SpecialFolder.Deleted, folders["DEL"].Special);
        Assert.Equal(SpecialFolder.Junk, folders["JUNK"].Special);
        Assert.Equal(SpecialFolder.Outbox, folders["OUT"].Special);
        Assert.Equal(SpecialFolder.Archive, folders["ARC"].Special);
        Assert.Equal(SpecialFolder.None, folders["IN-1"].Special);
        Assert.Equal(SpecialFolder.None, OutlookSourceConnector.ToSpecial("something-new"));
        Assert.Equal(SpecialFolder.None, OutlookSourceConnector.ToSpecial(null));
    }

    [Fact]
    public async Task Non_mail_folders_cannot_be_selected_and_delivery_folders_are_annotated()
    {
        SeedFolders();
        var (connector, _) = Create(Account(s => s["deliveryFolderIds"] = "in; OTHER"));

        var folders = (await connector.ListFoldersAsync(CancellationToken.None)).ToDictionary(f => f.FolderId);

        Assert.False(folders["CAL"].Selectable);
        Assert.Contains("Not a mail folder", folders["CAL"].Note);
        Assert.True(folders["IN"].Selectable);
        Assert.Equal("POP3 delivery folder for sales@old.example", folders["IN"].Note);
        Assert.Null(folders["SENT"].Note);
    }

    [Fact]
    public void A_parent_cycle_or_missing_parent_cannot_hang_the_path_builder()
    {
        var folders = OutlookSourceConnector.BuildFolderList(
        [
            new FolderDto { FolderId = "A", ParentFolderId = "B", Name = "a" },
            new FolderDto { FolderId = "B", ParentFolderId = "A", Name = "b" },
            new FolderDto { FolderId = "C", ParentFolderId = "MISSING", Name = "c" },
            new FolderDto { FolderId = "C", Name = "duplicate id" },
        ]);
        Assert.Equal(3, folders.Count);
        Assert.Equal("c", folders.Single(f => f.FolderId == "C").Path);
    }

    [Fact]
    public async Task Listing_maps_flags_and_reports_completeness()
    {
        _fake.ListPageSize = 2;
        _fake.Items["IN"] =
        [
            new FakeItem { Id = "AA", Flags = WireFlags.Seen },
            new FakeItem { Id = "BB", Flags = WireFlags.Seen | WireFlags.Flagged | WireFlags.Answered },
            new FakeItem { Id = "CC", Flags = WireFlags.Draft | WireFlags.Forwarded | 1024 /* unknown bits are dropped */ },
        ];
        var (connector, _) = Create();

        var listing = await connector.ListItemsAsync("IN", CancellationToken.None);

        Assert.True(listing.Complete);
        Assert.Null(listing.IncompleteReason);
        Assert.Equal("epoch-1", listing.Epoch);
        Assert.Equal(MailFlags.Seen, listing.Items["AA"]);
        Assert.Equal(MailFlags.Seen | MailFlags.Flagged | MailFlags.Answered, listing.Items["BB"]);
        Assert.Equal(MailFlags.Draft | MailFlags.Forwarded, listing.Items["CC"]);
    }

    [Fact]
    public async Task An_interrupted_listing_is_marked_incomplete_with_the_reason()
    {
        _fake.Items["IN"] = [new FakeItem { Id = "AA" }];
        _fake.IncompleteReason = "Outlook interrupted the listing after 1 items (0x80040115).";
        var (connector, _) = Create();

        var listing = await connector.ListItemsAsync("IN", CancellationToken.None);

        Assert.False(listing.Complete);
        Assert.Equal("Outlook interrupted the listing after 1 items (0x80040115).", listing.IncompleteReason);
        Assert.Single(listing.Items); // what was read is still reported; absence just proves nothing
    }

    [Fact]
    public async Task The_same_item_listed_twice_makes_the_listing_incomplete()
    {
        _fake.Items["IN"] = [new FakeItem { Id = "AA" }, new FakeItem { Id = "AA" }];
        var (connector, _) = Create();

        var listing = await connector.ListItemsAsync("IN", CancellationToken.None);

        Assert.False(listing.Complete);
        Assert.Contains("more than once", listing.IncompleteReason);
    }

    [Fact]
    public async Task Metadata_is_translated_and_vanished_items_are_omitted()
    {
        var received = new DateTimeOffset(2026, 3, 1, 8, 30, 0, TimeSpan.Zero);
        _fake.Items["IN"] =
        [
            new FakeItem
            {
                Id = "AA",
                Meta = new ItemMetaDto
                {
                    Id = "AA", CorrelationKey = "key-aa", CorrelationStrong = true, HeaderFingerprint = "fp-aa", MessageId = "m1@old.example", Size = 4321,
                    Received = received, HeaderDate = received.AddMinutes(-1), Flags = WireFlags.Seen | WireFlags.Answered, BodyAvailable = true, Subject = "Quote",
                },
            },
            new FakeItem { Id = "BB", HeaderOnly = true, Meta = new ItemMetaDto { Id = "BB", CorrelationKey = "key-bb", HeaderFingerprint = "", MessageId = "", BodyAvailable = false } },
        ];
        var (connector, _) = Create();

        var metas = (await connector.FetchMetadataAsync("IN", ["AA", "BB", "GONE"], CancellationToken.None)).ToDictionary(m => m.ItemId);

        Assert.Equal(2, metas.Count);
        var a = metas["AA"];
        Assert.Equal(("key-aa", true, "fp-aa", "m1@old.example", 4321L), (a.CorrelationKey, a.CorrelationStrong, a.HeaderFingerprint, a.MessageId, a.Size));
        Assert.Equal(received, a.ReceivedDate);
        Assert.Equal(received.AddMinutes(-1), a.HeaderDate);
        Assert.Equal(MailFlags.Seen | MailFlags.Answered, a.Flags);
        Assert.True(a.BodyAvailable);
        Assert.Equal("Quote", a.Subject);
        var b = metas["BB"];
        Assert.False(b.BodyAvailable);       // header-only IMAP item
        Assert.False(b.CorrelationStrong);
        Assert.Null(b.HeaderFingerprint);    // empty strings are "unknown", not values
        Assert.Null(b.MessageId);

        Assert.Empty(await connector.FetchMetadataAsync("IN", [], CancellationToken.None));
    }

    [Fact]
    public async Task Fetch_returns_a_self_deleting_file_stream_with_the_helpers_fidelity_notes()
    {
        var mime = Encoding.ASCII.GetBytes("Subject: Quote\r\nMessage-ID: <m1@old.example>\r\n\r\nHello\r\n");
        _fake.Items["IN"] = [new FakeItem { Id = "AA", Mime = mime, Native = true, Notes = ["Item class 'IPM.Schedule.Meeting.Request' is not an ordinary e-mail."] }];
        var (connector, _) = Create();

        string path;
        using (var fetched = (await connector.FetchMimeAsync("IN", "AA", CancellationToken.None))!)
        {
            var file = Assert.IsType<FileStream>(fetched.Mime);
            path = file.Name;
            Assert.StartsWith(_temp, path);
            Assert.True(File.Exists(path));
            Assert.True(fetched.Mime.CanSeek);
            Assert.False(fetched.OriginalBytes); // always a conversion, never the provider's own bytes
            Assert.Equal(["Item class 'IPM.Schedule.Meeting.Request' is not an ordinary e-mail."], fetched.FidelityNotes);
            using var copy = new MemoryStream();
            fetched.Mime.CopyTo(copy);
            Assert.Equal(mime, copy.ToArray());
            fetched.Mime.Position = 0; // the engine reads it more than once
        }
        Assert.False(File.Exists(path)); // DeleteOnClose
        Assert.Empty(Directory.GetFiles(_temp));

        var sent = OutlookProtocol.FromElement<FetchMimeArgs>(_fake.RequestsOf(Ops.FetchMime).Single().Args)!;
        Assert.Equal(("IN", "AA", path), (sent.FolderId, sent.ItemId, sent.OutFile));
        Assert.Equal((_fake.StoreId, @"C:\Mail\old.pst", "Outlook"), (sent.StoreId, sent.StoreFile, sent.Profile));
    }

    [Fact]
    public async Task A_fallback_conversion_always_carries_a_fidelity_note()
    {
        _fake.Items["IN"] = [new FakeItem { Id = "AA", Native = false, Notes = [] }, new FakeItem { Id = "BB", Native = false, Notes = ["Rebuilt from Outlook item properties because Outlook's own MIME converter could not be used (x)."] }];
        var (connector, _) = Create();

        using var a = (await connector.FetchMimeAsync("IN", "AA", CancellationToken.None))!;
        using var b = (await connector.FetchMimeAsync("IN", "BB", CancellationToken.None))!;

        Assert.Contains(a.FidelityNotes, n => n.Contains("reconstruction"));
        Assert.Single(b.FidelityNotes); // the helper's own explanation is not duplicated
    }

    [Fact]
    public async Task A_converter_that_cannot_be_used_for_any_message_is_said_about_the_account_not_noted_on_each_message()
    {
        const string cause = "Outlook's message object cannot be used from another process (IMessage unavailable, 0x80004002)";
        _fake.Items["IN"] =
        [
            new FakeItem { Id = "AA", Native = false, ConversionDetail = cause, Notes = [] },
            new FakeItem { Id = "BB", Native = false, ConversionDetail = cause, Notes = ["Attachment 'scan.pdf' could not be read (Outlook could not save it) and is NOT in the migrated copy."] },
            new FakeItem { Id = "CC", Native = true },
        ];
        var (connector, _) = Create();

        using var a = (await connector.FetchMimeAsync("IN", "AA", CancellationToken.None))!;
        using var b = (await connector.FetchMimeAsync("IN", "BB", CancellationToken.None))!;
        using var c = (await connector.FetchMimeAsync("IN", "CC", CancellationToken.None))!;

        Assert.Empty(a.FidelityNotes);                                   // nothing is wrong with this message in particular
        Assert.Equal(OutlookSourceConnector.RebuiltNote(cause), a.ConversionNote);
        Assert.Contains(cause, a.ConversionNote);
        Assert.Contains("reconstructions, not the original message bytes", a.ConversionNote);
        Assert.False(a.OriginalBytes);

        Assert.Single(b.FidelityNotes);                                  // what concerns the message stays with the message
        Assert.Contains("scan.pdf", b.FidelityNotes[0]);
        Assert.Equal(a.ConversionNote, b.ConversionNote);                // the same words every time, so that it is said once

        Assert.Null(c.ConversionNote);                                   // Outlook's own converter was used
        Assert.Empty(c.FidelityNotes);
    }

    [Fact]
    public async Task An_item_that_is_no_longer_there_fetches_as_null_and_leaves_no_file()
    {
        _fake.Items["IN"] = [];
        var (connector, _) = Create();

        Assert.Null(await connector.FetchMimeAsync("IN", "GONE", CancellationToken.None));
        Assert.Empty(Directory.GetFiles(_temp));
    }

    [Fact]
    public async Task A_header_only_item_is_reported_as_not_ready_so_the_engine_waits_for_the_body()
    {
        _fake.Items["IN"] = [new FakeItem { Id = "AA", HeaderOnly = true }];
        var (connector, _) = Create();

        var ex = await Assert.ThrowsAsync<ItemNotReadyException>(() => connector.FetchMimeAsync("IN", "AA", CancellationToken.None));

        Assert.Contains("Fidelity error", ex.Message);
        Assert.IsType<OutlookBodyNotAvailableException>(ex.InnerException); // waits without using the retry budget; never an empty upload
        Assert.Empty(Directory.GetFiles(_temp));
    }

    [Fact]
    public async Task A_conversion_that_finishes_after_the_time_limit_does_not_leave_its_message_behind()
    {
        _fake.Items["IN"] = [new FakeItem { Id = "AA" }];
        _fake.Delay = r => r.Op == Ops.FetchMime ? TimeSpan.FromMilliseconds(1500) : TimeSpan.Zero;
        var (connector, client) = Create(options: FastOptions() with { FetchTimeout = TimeSpan.FromMilliseconds(300) });

        var ex = await Assert.ThrowsAsync<ProviderUnavailableException>(() => connector.FetchMimeAsync("IN", "AA", CancellationToken.None));
        Assert.Contains("within 300 ms", ex.Message);

        // The helper finishes late and writes the file after all. Nobody will ever read it: it is removed as soon
        // as the late answer arrives, without waiting for the next start-up.
        await Eventually(() => Volatile.Read(ref _fake.FilesWritten) == 1, "the helper to finish the abandoned conversion");
        await Eventually(() => Directory.GetFiles(_temp).Length == 0, "the abandoned message to be removed");
        Assert.True((await client.PingAsync(CancellationToken.None)).OutlookRunning);
        Assert.Equal(1, _fake.Starts);   // the helper was not replaced for it
    }

    [Fact]
    public async Task A_cancelled_fetch_does_not_leave_the_message_the_helper_finishes_later()
    {
        _fake.Items["IN"] = [new FakeItem { Id = "AA" }];
        _fake.Delay = r => r.Op == Ops.FetchMime ? TimeSpan.FromMilliseconds(1500) : TimeSpan.Zero;
        var (connector, _) = Create();
        using var cts = new CancellationTokenSource();

        var fetch = connector.FetchMimeAsync("IN", "AA", cts.Token);
        await Eventually(() => _fake.RequestsOf(Ops.FetchMime).Any(), "the request to reach the helper");
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => fetch);

        await Eventually(() => Volatile.Read(ref _fake.FilesWritten) == 1, "the helper to finish the cancelled conversion");
        await Eventually(() => Directory.GetFiles(_temp).Length == 0, "the cancelled message to be removed");
    }

    [Fact]
    public async Task Output_of_a_helper_that_stopped_answering_is_removed_when_the_helper_is_replaced()
    {
        _fake.Items["IN"] = [new FakeItem { Id = "AA" }, new FakeItem { Id = "BB" }];
        _fake.FetchWritesButNeverAnswers = true;
        var (connector, client) = Create(options: FastOptions(timeoutsBeforeRestart: 2) with { FetchTimeout = TimeSpan.FromMilliseconds(400) });

        await Assert.ThrowsAsync<ProviderUnavailableException>(() => connector.FetchMimeAsync("IN", "AA", CancellationToken.None));
        await Assert.ThrowsAsync<ProviderUnavailableException>(() => connector.FetchMimeAsync("IN", "BB", CancellationToken.None));

        // Two unanswered requests: the helper is presumed hung and is stopped. What it wrote goes with it.
        await Eventually(() => _fake.Current!.Killed, "the silent helper to be stopped");
        Assert.Equal(2, Volatile.Read(ref _fake.FilesWritten));
        await Eventually(() => Directory.GetFiles(_temp).Length == 0, "the orphaned messages to be removed");

        _fake.FetchWritesButNeverAnswers = false;
        using var fetched = await AfterBackoff(() => connector.FetchMimeAsync("IN", "AA", CancellationToken.None));
        Assert.NotNull(fetched);
        Assert.Equal(2, client.StartCount);
    }

    [Fact]
    public void Starting_up_removes_converted_messages_and_work_directories_an_earlier_run_left_behind()
    {
        Directory.CreateDirectory(_temp);
        var staleMessage = Path.Combine(_temp, $"mb-{Guid.NewGuid():N}.eml");
        var staleWork = Path.Combine(_temp, "mbh-" + Guid.NewGuid().ToString("N"));
        var engineSpool = Path.Combine(_temp, Guid.NewGuid().ToString("N") + ".tmp");      // the engine's own spool file
        var unrelated = Path.Combine(_temp, "notes.eml");                                     // not one of ours by name
        var unrelatedDirectory = Path.Combine(_temp, "reports");
        File.WriteAllText(staleMessage, "Subject: left by a crash\r\n\r\nbody");
        Directory.CreateDirectory(staleWork);
        File.WriteAllBytes(Path.Combine(staleWork, "attachment-1.bin"), [1, 2, 3]);
        File.WriteAllText(engineSpool, "x");
        File.WriteAllText(unrelated, "x");
        Directory.CreateDirectory(unrelatedDirectory);

        // An age limit is honoured: nothing here is an hour old.
        Assert.Equal(0, OutlookSourceConnector.SweepTempDirectory(_temp, TimeSpan.FromHours(1)));
        Assert.True(File.Exists(staleMessage));

        // The agent creates the factory once, when it starts. That is the moment everything of ours is stale.
        var factory = new OutlookSourceConnectorFactory(Path.Combine(_temp, "x64", OutlookEnvironment.HelperFileName), _temp, FastOptions());

        Assert.Equal(2, factory.LeftoversRemoved);
        Assert.False(File.Exists(staleMessage));
        Assert.False(Directory.Exists(staleWork));
        Assert.True(File.Exists(engineSpool));
        Assert.True(File.Exists(unrelated));
        Assert.True(Directory.Exists(unrelatedDirectory));
        Assert.Equal(0, OutlookSourceConnector.SweepTempDirectory(Path.Combine(_temp, "does-not-exist"), TimeSpan.Zero));
    }

    [Fact]
    public async Task Delivery_folders_name_every_account_that_delivers_into_them()
    {
        SeedFolders();
        // As discovery writes them: two accounts share the Inbox, a third folder id is known without its accounts.
        var (connector, _) = Create(Account(s =>
        {
            s["deliveryFolderIds"] = "IN;X1";
            s["deliveryFolderAccounts"] = "in=sales@old.example,info@old.example";
        }));

        var folders = (await connector.ListFoldersAsync(CancellationToken.None)).ToDictionary(f => f.FolderId);

        Assert.Equal("POP3 delivery folder for sales@old.example, info@old.example (their mail arrives together and cannot be told apart)", folders["IN"].Note);
        Assert.Equal("POP3 delivery folder for sales@old.example", folders["X1"].Note);   // falls back to the account's own address
        Assert.Null(folders["SENT"].Note);
    }

    [Fact]
    public async Task A_connection_test_shows_the_helpers_warnings_and_refreshes_the_delivery_folders()
    {
        SeedFolders();
        _fake.Stores[0].DeliveryAccounts = ["sales@old.example", "info@old.example"];
        _fake.Stores[0].SharedByMultipleAccounts = true;
        _fake.Stores[0].DeliveryFolders = [new DeliveryFolderDto { FolderId = "IN", Accounts = ["sales@old.example", "info@old.example"] }];
        _fake.Stores[0].Warnings = ["The folder marked as delivery folder is the Inbox of the data file."];
        _fake.StoreListWarnings.Add("Account 3 could not be read completely (0x80040154); its data file is shown without it.");
        _fake.FolderListWarnings.Add("For 2 mail folder(s) it could not be determined whether they exist only on this computer; they are not marked.");
        var (connector, _) = Create();   // configured before delivery folders were recorded

        Assert.Null((await connector.ListFoldersAsync(CancellationToken.None)).Single(f => f.FolderId == "IN").Note);
        var result = await connector.TestAsync(CancellationToken.None);

        Assert.True(result.Ok, result.Message);
        Assert.Contains(result.Warnings, w => w.Contains("Inbox of the data file"));
        Assert.Contains(result.Warnings, w => w.Contains("Account 3 could not be read"));
        Assert.Contains(result.Warnings, w => w.Contains("could not be determined whether they exist only on this computer"));
        Assert.Equal(result.Warnings, connector.Capabilities.Warnings);
        var inbox = (await connector.ListFoldersAsync(CancellationToken.None)).Single(f => f.FolderId == "IN");
        Assert.Contains("POP3 delivery folder for sales@old.example, info@old.example", inbox.Note);
    }

    [Fact]
    public async Task Folders_of_an_imap_account_that_exist_only_on_this_computer_are_marked()
    {
        _fake.Folders.AddRange(
        [
            new FolderDto { FolderId = "IN", Name = "Inbox", DefaultFolder = DefaultFolders.Inbox, LocalOnly = false },
            new FolderDto { FolderId = "SENT", Name = "Sent Items", DefaultFolder = DefaultFolders.Sent, LocalOnly = true },
            new FolderDto { FolderId = "CAL", Name = "Calendar", MailFolder = false, LocalOnly = true },
            new FolderDto { FolderId = "ARCH", Name = "Archive" },   // not determined: no claim either way
        ]);
        var (connector, _) = Create();

        var folders = (await connector.ListFoldersAsync(CancellationToken.None)).ToDictionary(f => f.FolderId);

        Assert.Null(folders["IN"].Note);
        Assert.Equal(OutlookSourceConnector.LocalOnlyNote, folders["SENT"].Note);
        Assert.True(folders["SENT"].Selectable);
        Assert.Contains("Only on this computer", folders["CAL"].Note);
        Assert.Contains("Not a mail folder", folders["CAL"].Note);
        Assert.Null(folders["ARCH"].Note);
    }

    [Fact]
    public async Task Change_hints_for_this_store_reach_the_engine()
    {
        var (connector, client) = Create();
        var hints = new ConcurrentQueue<string?>();
        connector.ChangeHint += hints.Enqueue;
        await connector.SubscribeAsync(["IN", "SENT"], CancellationToken.None);

        var subscribe = OutlookProtocol.FromElement<SubscribeArgs>(_fake.RequestsOf(Ops.Subscribe).Single().Args)!;
        Assert.Equal(["IN", "SENT"], subscribe.FolderIds.Order());
        Assert.Equal(_fake.StoreId, subscribe.StoreId);

        var process = _fake.Current!;
        process.Emit(OutlookProtocol.EventLine(Events.ChangeHint, new ChangeHintData { StoreId = "ANOTHER-STORE", FolderId = "ZZ" }));
        process.Emit(OutlookProtocol.EventLine(Events.ChangeHint, new ChangeHintData { StoreId = _fake.StoreId.ToLowerInvariant(), FolderId = "IN" }));
        process.Emit(OutlookProtocol.EventLine(Events.ChangeHint, new ChangeHintData { StoreId = _fake.StoreId, FolderId = null }));
        await Eventually(() => hints.Count >= 2, "two hints");
        await client.PingAsync(CancellationToken.None); // everything emitted before this answer has been dispatched

        Assert.Equal(new string?[] { "IN", null }, hints.ToList()); // the other store's hint is not ours
    }

    [Fact]
    public async Task Outlook_coming_back_asks_the_engine_to_rediscover()
    {
        var (connector, client) = Create();
        var hints = new ConcurrentQueue<string?>();
        connector.ChangeHint += hints.Enqueue;
        await client.PingAsync(CancellationToken.None);

        _fake.Current!.Emit(OutlookProtocol.EventLine(Events.OutlookClosed));
        _fake.Current.Emit(OutlookProtocol.EventLine(Events.OutlookAvailable, new OutlookAvailableData { ProfileName = "Outlook" }));

        await Eventually(() => hints.Count == 1, "a rediscover hint");
        Assert.Null(hints.Single());
    }

    [Fact]
    public async Task After_a_helper_restart_the_connector_subscribes_again_and_asks_for_a_rescan()
    {
        var (connector, client) = Create();
        var hints = new ConcurrentQueue<string?>();
        connector.ChangeHint += hints.Enqueue;
        await connector.SubscribeAsync(["IN"], CancellationToken.None);

        _fake.Current!.Crash();
        await AfterBackoff(() => client.PingAsync(CancellationToken.None));

        await Eventually(() => _fake.RequestsOf(Ops.Subscribe).Count() == 2, "the subscription to be renewed");
        Assert.Equal(2, _fake.Starts);
        var renewed = OutlookProtocol.FromElement<SubscribeArgs>(_fake.RequestsOf(Ops.Subscribe).Last().Args)!;
        Assert.Equal(["IN"], renewed.FolderIds);
        await Eventually(() => hints.Contains(null), "a rediscover hint, because hints were lost while the helper was down");
    }

    [Fact]
    public async Task A_disposed_connector_no_longer_raises_hints()
    {
        var client = new OutlookHelperClient(_fake, FastOptions());
        _cleanup.Add(client);
        var connector = new OutlookSourceConnector(Account(), client, _temp);
        var hints = new ConcurrentQueue<string?>();
        connector.ChangeHint += hints.Enqueue;
        await client.PingAsync(CancellationToken.None);
        await connector.DisposeAsync();

        _fake.Current!.Emit(OutlookProtocol.EventLine(Events.ChangeHint, new ChangeHintData { StoreId = _fake.StoreId, FolderId = "IN" }));
        await client.PingAsync(CancellationToken.None);
        await Task.Delay(50);

        Assert.Empty(hints);
        Assert.False(_fake.Current.Killed); // the connector did not own the client
    }

    [Fact]
    public async Task Outlook_not_running_is_provider_unavailable_everywhere()
    {
        _fake.OutlookRunning = false;
        _fake.Items["IN"] = [new FakeItem { Id = "AA" }];
        var (connector, _) = Create();

        await Assert.ThrowsAsync<ProviderUnavailableException>(() => connector.ListFoldersAsync(CancellationToken.None));
        await Assert.ThrowsAsync<ProviderUnavailableException>(() => connector.ListItemsAsync("IN", CancellationToken.None));
        await Assert.ThrowsAsync<ProviderUnavailableException>(() => connector.FetchMetadataAsync("IN", ["AA"], CancellationToken.None));
        await Assert.ThrowsAsync<ProviderUnavailableException>(() => connector.FetchMimeAsync("IN", "AA", CancellationToken.None));
        await Assert.ThrowsAsync<ProviderUnavailableException>(() => connector.SubscribeAsync(["IN"], CancellationToken.None));
        Assert.Empty(Directory.Exists(_temp) ? Directory.GetFiles(_temp) : []);

        var test = await connector.TestAsync(CancellationToken.None);
        Assert.False(test.Ok);
        Assert.Contains("not running", test.Message);
        Assert.Contains("never starts Outlook", test.Message);
    }

    [Fact]
    public async Task Store_and_folder_problems_are_provider_unavailable_and_never_look_like_an_empty_folder()
    {
        var (connector, _) = Create(Account(s => s["storeFile"] = @"C:\Mail\closed.pst", storeId: "A-STORE-THAT-IS-CLOSED"));
        var store = await Assert.ThrowsAsync<ProviderUnavailableException>(() => connector.ListItemsAsync("IN", CancellationToken.None));
        Assert.Equal(ErrorCodes.StoreUnavailable, OutlookHelperClient.ErrorCodeOf(store));

        var (second, _) = Create();
        var folder = await Assert.ThrowsAsync<ProviderUnavailableException>(() => second.ListItemsAsync("NO-SUCH-FOLDER", CancellationToken.None));
        Assert.Equal(ErrorCodes.FolderNotFound, OutlookHelperClient.ErrorCodeOf(folder));
    }

    [Fact]
    public async Task A_denied_security_prompt_is_a_permission_problem()
    {
        _fake.FailWith[Ops.FetchMime] = ErrorCodes.SecurityPromptDenied;
        _fake.Items["IN"] = [new FakeItem { Id = "AA" }];
        var (connector, _) = Create();

        var ex = await Assert.ThrowsAsync<UnauthorizedAccessException>(() => connector.FetchMimeAsync("IN", "AA", CancellationToken.None));
        Assert.Equal(ErrorClass.Permission, ErrorClass.Classify(ex));
    }

    [Fact]
    public async Task Test_reports_success_with_the_warnings_an_engineer_needs()
    {
        _fake.ConverterAvailable = false;
        _fake.Stores[0].SharedByMultipleAccounts = true;
        _fake.Stores[0].DeliveryAccounts = ["sales@old.example", "info@old.example"];
        var (connector, _) = Create();

        var result = await connector.TestAsync(CancellationToken.None);

        Assert.True(result.Ok, result.Message);
        Assert.Contains("Old mail", result.Message);
        Assert.Contains(result.Warnings, w => w.Contains("converter is not available"));
        Assert.Contains(result.Warnings, w => w.Contains("info@old.example") && w.Contains("cannot be told apart"));
        Assert.Equal(result.Warnings, connector.Capabilities.Warnings);
    }

    [Fact]
    public async Task Test_refuses_a_different_outlook_profile_and_a_missing_store()
    {
        _fake.Profile = "Second profile";
        var (connector, _) = Create();
        var wrongProfile = await connector.TestAsync(CancellationToken.None);
        Assert.False(wrongProfile.Ok);
        Assert.Contains("'Second profile'", wrongProfile.Message);
        Assert.Contains("one profile at a time", wrongProfile.Message);
        // ...and ordinary requests are refused by the helper too.
        var ex = await Assert.ThrowsAsync<ProviderUnavailableException>(() => connector.ListFoldersAsync(CancellationToken.None));
        Assert.Equal(ErrorCodes.ProfileChanged, OutlookHelperClient.ErrorCodeOf(ex));

        _fake.Profile = "Outlook";
        var (other, _) = Create(Account(s => s["storeFile"] = @"D:\elsewhere.pst", storeId: "UNKNOWN"));
        var missing = await other.TestAsync(CancellationToken.None);
        Assert.False(missing.Ok);
        Assert.Contains("not open", missing.Message);
    }

    [Fact]
    public async Task A_store_whose_id_has_changed_is_found_again_by_its_file()
    {
        _fake.StoreId = "NEW-ID";
        _fake.Stores[0].StoreId = "NEW-ID";
        _fake.Folders.Add(new FolderDto { FolderId = "IN", Name = "Inbox" });
        var (connector, _) = Create(Account(s => s["storeFile"] = "c:/mail/OLD.pst", storeId: "OLD-ID"));

        Assert.True((await connector.TestAsync(CancellationToken.None)).Ok);
        Assert.Single(await connector.ListFoldersAsync(CancellationToken.None));
    }

    [Fact]
    public async Task Change_token_expires_so_a_full_listing_is_forced_periodically()
    {
        var clock = new ManualClock();
        var (connector, _) = Create(time: clock);
        Assert.Null(await connector.GetChangeTokenAsync("IN", CancellationToken.None)); // the store offers none: unknown, never "unchanged"

        _fake.Tokens["IN"] = "12:3:638000000000000000:7";
        var first = await connector.GetChangeTokenAsync("IN", CancellationToken.None);
        var again = await connector.GetChangeTokenAsync("IN", CancellationToken.None);
        Assert.NotNull(first);
        Assert.StartsWith("12:3:638000000000000000:7|", first);
        Assert.Equal(first, again);

        _fake.Tokens["IN"] = "13:3:638000000000000001:7";
        Assert.NotEqual(first, await connector.GetChangeTokenAsync("IN", CancellationToken.None));

        _fake.Tokens["IN"] = "12:3:638000000000000000:7";
        clock.Advance(OutlookSourceConnector.ChangeTokenLifetime + TimeSpan.FromSeconds(1));
        Assert.NotEqual(first, await connector.GetChangeTokenAsync("IN", CancellationToken.None)); // same store state, later window

        var (off, _) = Create(Account(s => s["changeToken"] = "off"));
        Assert.Null(await off.GetChangeTokenAsync("IN", CancellationToken.None));
    }

    [Fact]
    public void An_account_without_store_identity_is_rejected()
    {
        var account = new SourceAccount { Id = "x", Name = "Broken", Kind = SourceKind.Outlook };
        Assert.Throws<ArgumentException>(() => new OutlookSourceConnector(account, new OutlookHelperClient(_fake, FastOptions())));
    }

    [Fact]
    public async Task The_factory_shares_one_helper_between_accounts()
    {
        var factory = new OutlookSourceConnectorFactory(Path.Combine(_temp, "x64", OutlookEnvironment.HelperFileName), _temp, FastOptions());
        await using var a = factory.Create(Account());
        await using var b = factory.Create(Account());
        Assert.Equal(SourceKind.Outlook, a.Kind);
        // No helper executable exists here: both fail the same, clean way.
        await Assert.ThrowsAsync<ProviderUnavailableException>(() => a.ListFoldersAsync(CancellationToken.None));
        await Assert.ThrowsAsync<ProviderUnavailableException>(() => b.ListFoldersAsync(CancellationToken.None));
        Assert.Throws<ArgumentException>(() => factory.Create(new SourceAccount { Id = "i", Name = "Imap", Kind = SourceKind.Imap }));
    }
}
