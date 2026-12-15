using MailBridge.Connectors.Imap;
using MailBridge.Core;
using MailBridge.Engine;
using MailBridge.ExchangeOnline;
using MailBridge.Storage;
using MailBridge.Testing;
using MailKit;
using MailKit.Net.Imap;
using MimeKit;

namespace MailBridge.IntegrationTests;

/// <summary>
/// The whole engine (scan, correlation, SQLite ledger, journalled executor) over the real IMAP and POP3
/// connectors against Dovecot. This proves the protocol path end to end on a genuine server. It is not a
/// substitute for the Outlook and Exchange Online gates, which need Windows and a test tenant.
/// </summary>
public sealed class RealRig : IAsyncDisposable
{
    private sealed class Factory(DovecotFixture dovecot, string tmp, int? destinationPort) : ISourceConnectorFactory, IDestinationFactory
    {
        public ISourceConnector Create(SourceAccount a) => a.Kind == SourceKind.Pop3
            ? new Pop3SourceConnector(int.TryParse(a.Setting("port"), out var port) ? dovecot.Pop3 with { Port = port } : dovecot.Pop3, dovecot.Auth(a.Address), tmp)
            : new ImapSourceConnector(dovecot.Imap, dovecot.Auth(a.Address), tmp);
        public IDestinationMailbox Create(TargetMailbox m) =>
            new ImapDestination(destinationPort is { } port ? dovecot.Imap with { Port = port } : dovecot.Imap, dovecot.Auth(m.MailboxAddress), m.MailboxAddress);
    }

    private readonly DovecotFixture _dovecot;
    private readonly int? _destinationPort;
    public string Dir { get; } = Path.Combine(Path.GetTempPath(), "mailbridge-e2e", Guid.NewGuid().ToString("N"));
    public ManualTime Time { get; } = new();
    public Store Store { get; private set; }
    public MigrationEngine Engine { get; private set; }

    /// <param name="destinationPort">Port the destination connects to instead of the server's own: a relay that watches the traffic.</param>
    public RealRig(DovecotFixture dovecot, int? destinationPort = null)
    {
        _dovecot = dovecot;
        _destinationPort = destinationPort;
        Directory.CreateDirectory(Dir);
        (Store, Engine) = Open();
    }

    private (Store, MigrationEngine) Open()
    {
        var store = new Store(Path.Combine(Dir, "state.db"), Time);
        var factory = new Factory(_dovecot, Path.Combine(Dir, "tmp"), _destinationPort);
        var engine = new MigrationEngine(store, factory, factory, Path.Combine(Dir, "tmp"), Time);
        engine.Recover();
        return (store, engine);
    }

    public async Task RestartAsync()
    {
        await Engine.DisposeAsync();
        Store.Dispose();
        (Store, Engine) = Open();
    }

    public string AddSource(string prefix, SourceKind kind = SourceKind.Imap, int? port = null)
    {
        var user = DovecotFixture.NewUser(prefix);
        var account = new SourceAccount { Id = user, Name = user, Kind = kind, Address = user, Settings = { ["host"] = "localhost", ["user"] = user } };
        if (port != null) account.Settings["port"] = port.Value.ToString();
        Store.Save(account);
        return user;
    }

    public string AddMailbox(string prefix)
    {
        var user = DovecotFixture.NewUser(prefix);
        Store.Save(new TargetMailbox { Id = user, Name = user, MailboxAddress = user, SignedInIdentity = user, TenantId = "dovecot" });
        return user;
    }

    public void AddSet(string id, ReplicationPolicy policy = ReplicationPolicy.MirrorMoves) => Store.Save(new ReplicationSet { Id = id, Name = id, Policy = policy });

    public void Map(string setId, string source, string folderId, string mailbox, string targetPath, bool children = false)
    {
        var m = new Mapping
        {
            Id = $"{setId}:{source}:{folderId}", SetId = setId, SourceAccountId = source, SourceFolderId = folderId, SourcePath = folderId == "INBOX" ? "Inbox" : folderId,
            IncludeChildren = children, TargetMailboxId = mailbox, TargetPath = targetPath,
        };
        var all = Store.Mappings().Where(x => x.SetId == setId && x.Id != m.Id).Append(m).ToList();
        Store.SaveSetWithMappings(Store.Set(setId)!, all, "test", "test");
        Engine.ConfigurationChanged();
    }

    public Task SyncAsync() => Engine.RunUntilIdleAsync(true, CancellationToken.None);
    public async Task SettleAsync() { Time.AdvanceSeconds(125); await SyncAsync(); }
    public long Count(string sql, params object?[] args) => Store.Db.Scalar<long>(sql, args);

    public async ValueTask DisposeAsync()
    {
        await Engine.DisposeAsync();
        Store.Dispose();
        try { Directory.Delete(Dir, true); } catch { /* best effort */ }
    }
}

[Collection("dovecot")]
public class EndToEndTests(DovecotFixture dovecot)
{
    private void Require() => Assert.True(dovecot.Available, dovecot.UnavailableReason);

    private static async Task<UniqueId> DeliverAsync(ImapClient mua, string folder, byte[] mime, MessageFlags flags = MessageFlags.None, DateTimeOffset? received = null)
    {
        var f = folder == "INBOX" ? mua.Inbox : await mua.GetFolderAsync(folder);
        var uid = await f.AppendAsync(new AppendRequest(MimeMessage.Load(new MemoryStream(mime)), flags, received ?? new DateTimeOffset(2025, 6, 1, 8, 0, 0, TimeSpan.Zero)));
        return uid!.Value;
    }

    private static async Task CreateAsync(ImapClient mua, params string[] folders)
    {
        foreach (var path in folders)
        {
            var parent = mua.GetFolder(mua.PersonalNamespaces[0]);
            foreach (var segment in path.Split('/'))
            {
                IMailFolder? next = null;
                try { next = await parent.GetSubfolderAsync(segment); } catch (FolderNotFoundException) { }
                parent = next ?? (await parent.CreateAsync(segment, true))!;
            }
        }
    }

    private async Task<List<string>> SubjectsAsync(string user, string folder)
    {
        using var mua = await dovecot.UserClientAsync(user);
        IMailFolder f;
        try { f = folder == "INBOX" ? mua.Inbox : await mua.GetFolderAsync(folder); }
        catch (FolderNotFoundException) { return []; }
        await f.OpenAsync(FolderAccess.ReadOnly);
        if (f.Count == 0) return [];
        return (await f.FetchAsync(0, -1, MessageSummaryItems.Envelope)).Select(s => s.Envelope!.Subject ?? "").Order().ToList();
    }

    private static async Task MoveAsync(ImapClient mua, string from, UniqueId uid, string to)
    {
        var f = from == "INBOX" ? mua.Inbox : await mua.GetFolderAsync(from);
        await f.OpenAsync(FolderAccess.ReadWrite);
        await f.MoveToAsync(uid, await mua.GetFolderAsync(to));
        await f.CloseAsync();
    }

    [DovecotFact]
    public async Task Opening_scenario_over_real_imap_copy_then_move_then_copy_and_a_second_independent_mapping()
    {
        Require();
        await using var rig = new RealRig(dovecot);
        var sales = rig.AddSource("sales");
        var accounts = rig.AddSource("accts");
        var dest = rig.AddMailbox("m365a");
        var dest2 = rig.AddMailbox("m365b");

        using var salesMua = await dovecot.UserClientAsync(sales);
        using var accountsMua = await dovecot.UserClientAsync(accounts);
        await CreateAsync(salesMua, "Customers/ABC Ltd");
        await CreateAsync(accountsMua, "Invoices");
        // Mail that already lives in the destination and must never be touched.
        using (var destMua = await dovecot.UserClientAsync(dest))
            await DeliverAsync(destMua, "INBOX", Mime.Build("Already in Microsoft 365", messageId: "pre@new.example"));

        rig.AddSet("sales");
        rig.Map("sales", sales, "INBOX", dest, "INBOX");
        rig.Map("sales", sales, "Sent Items", dest, "Sent Items");
        rig.Map("sales", sales, "Customers", dest, "Customers", children: true);
        rig.AddSet("accounts");
        rig.Map("accounts", accounts, "INBOX", dest2, "Migrated/Accounts Inbox");
        rig.Map("accounts", accounts, "Invoices", dest2, "Migrated/Invoices");

        var order = await DeliverAsync(salesMua, "INBOX", Mime.Build("Order 1001 from ABC Ltd", html: "<p>Order <b>1001</b> — £250</p>", attachments: [("order.pdf", new byte[30000])]), MessageFlags.Seen);
        await DeliverAsync(salesMua, "Sent Items", Mime.Build("Re: Order 1001", from: "sales@old.example", to: "buyer@abc.example", bcc: "archive@old.example"), MessageFlags.Seen);
        var invoice = await DeliverAsync(accountsMua, "INBOX", Mime.Build("Invoice 77"));
        await rig.SyncAsync();

        Assert.Equal(["Already in Microsoft 365", "Order 1001 from ABC Ltd"], await SubjectsAsync(dest, "INBOX"));
        Assert.Equal(["Re: Order 1001"], await SubjectsAsync(dest, "Sent Items"));
        Assert.Equal(["Invoice 77"], await SubjectsAsync(dest2, "Migrated/Accounts Inbox"));

        // The users file their mail with a real server-side move.
        await MoveAsync(salesMua, "INBOX", order, "Customers/ABC Ltd");
        await MoveAsync(accountsMua, "INBOX", invoice, "Invoices");
        await rig.SyncAsync();
        await rig.SettleAsync();

        Assert.Equal(["Order 1001 from ABC Ltd"], await SubjectsAsync(dest, "Customers/ABC Ltd"));
        Assert.Equal(["Already in Microsoft 365"], await SubjectsAsync(dest, "INBOX"));
        Assert.Equal(["Invoice 77"], await SubjectsAsync(dest2, "Migrated/Invoices"));
        Assert.Empty(await SubjectsAsync(dest2, "Migrated/Accounts Inbox"));
        Assert.Equal(3, rig.Count("SELECT COUNT(*) FROM operation WHERE kind=? AND state=?", OperationKind.Upload, OperationState.Verified));
        Assert.Equal(2, rig.Count("SELECT COUNT(*) FROM operation WHERE kind=? AND state=?", OperationKind.Move, OperationState.Verified));

        // A copy that leaves the original where it is ends up in both places.
        var filed = (await SearchAllAsync(salesMua, "Customers/ABC Ltd")).Single();
        var customers = await salesMua.GetFolderAsync("Customers/ABC Ltd");
        await customers.OpenAsync(FolderAccess.ReadWrite);
        await customers.CopyToAsync(filed, salesMua.Inbox);
        await customers.CloseAsync();
        await rig.SyncAsync();
        await rig.SettleAsync();
        Assert.Equal(["Already in Microsoft 365", "Order 1001 from ABC Ltd"], await SubjectsAsync(dest, "INBOX"));
        Assert.Equal(["Order 1001 from ABC Ltd"], await SubjectsAsync(dest, "Customers/ABC Ltd"));

        // Fidelity of the migrated copy: flags, delivery time and a byte-identical message.
        using var check = await dovecot.UserClientAsync(dest);
        var folder = await check.GetFolderAsync("Customers/ABC Ltd");
        await folder.OpenAsync(FolderAccess.ReadOnly);
        var summary = (await folder.FetchAsync(0, -1, MessageSummaryItems.Flags | MessageSummaryItems.InternalDate | MessageSummaryItems.UniqueId)).Single();
        Assert.True(summary.Flags!.Value.HasFlag(MessageFlags.Seen));
        Assert.False(summary.Flags!.Value.HasFlag(MessageFlags.Draft));
        Assert.Equal(new DateTimeOffset(2025, 6, 1, 8, 0, 0, TimeSpan.Zero), summary.InternalDate);
        Assert.Equal(await RawAsync(customers, filed), await RawAsync(folder, summary.UniqueId));

        // The source was only ever examined: nothing there changed because of the migration.
        Assert.Equal(["Re: Order 1001"], await SubjectsAsync(sales, "Sent Items"));
        Assert.Equal(0, rig.Count("SELECT COUNT(*) FROM conflict WHERE status=0"));
    }

    private static async Task<IList<UniqueId>> SearchAllAsync(ImapClient mua, string folder)
    {
        var f = await mua.GetFolderAsync(folder);
        await f.OpenAsync(FolderAccess.ReadOnly);
        var uids = await f.SearchAsync(MailKit.Search.SearchQuery.All);
        await f.CloseAsync();
        return uids;
    }

    private static async Task<byte[]> RawAsync(IMailFolder folder, UniqueId uid)
    {
        if (!folder.IsOpen) await folder.OpenAsync(FolderAccess.ReadOnly);
        using var s = await folder.GetStreamAsync(uid, string.Empty);
        using var ms = new MemoryStream();
        await s.CopyToAsync(ms);
        return ms.ToArray();
    }

    [DovecotFact]
    public async Task Restart_between_scan_and_upload_and_between_move_detection_and_move_loses_and_duplicates_nothing()
    {
        Require();
        await using var rig = new RealRig(dovecot);
        var src = rig.AddSource("src");
        var dest = rig.AddMailbox("dst");
        using var mua = await dovecot.UserClientAsync(src);
        await CreateAsync(mua, "Filed");
        rig.AddSet("s");
        rig.Map("s", src, "INBOX", dest, "INBOX");
        rig.Map("s", src, "Filed", dest, "Filed");

        var uids = new List<UniqueId>();
        for (var i = 0; i < 12; i++) uids.Add(await DeliverAsync(mua, "INBOX", Mime.Build($"Message {i:00}")));

        // Scan and plan only, then "crash" before anything was uploaded.
        foreach (var a in rig.Store.SourceAccounts()) await rig.Engine.AccountCycleAsync(a, true, default);
        await rig.Engine.CorrelateAsync(default);
        await rig.RestartAsync();
        await rig.SyncAsync();
        Assert.Equal(12, (await SubjectsAsync(dest, "INBOX")).Count);

        // Half are filed while the application is not running at all.
        await rig.Engine.DisposeAsync();
        foreach (var uid in uids.Take(6)) await MoveAsync(mua, "INBOX", uid, "Filed");
        await rig.RestartAsync();
        await rig.SyncAsync();
        await rig.SettleAsync();

        Assert.Equal(6, (await SubjectsAsync(dest, "INBOX")).Count);
        Assert.Equal(6, (await SubjectsAsync(dest, "Filed")).Count);
        Assert.Equal(12, rig.Count("SELECT COUNT(*) FROM operation WHERE kind=? AND state=?", OperationKind.Upload, OperationState.Verified));
        Assert.Equal(6, rig.Count("SELECT COUNT(*) FROM operation WHERE kind=? AND state=?", OperationKind.Move, OperationState.Verified));

        // A further restart and full pass is a no-op.
        await rig.RestartAsync();
        await rig.SyncAsync();
        Assert.Equal(12, rig.Count("SELECT COUNT(*) FROM operation WHERE kind=?", OperationKind.Upload));
        var report = await rig.Engine.VerifyAsync(VerifyLevel.Deep, default);
        Assert.True(report.Clean, System.Text.Json.JsonSerializer.Serialize(report.Folders.Where(f => !f.Clean)));
    }

    [DovecotFact]
    public async Task Pop3_source_is_migrated_once_and_the_server_keeps_every_message()
    {
        Require();
        await using var rig = new RealRig(dovecot);
        var src = rig.AddSource("pop", SourceKind.Pop3);
        var dest = rig.AddMailbox("dst");
        using (var mua = await dovecot.UserClientAsync(src))
            for (var i = 0; i < 4; i++) await DeliverAsync(mua, "INBOX", Mime.Build($"POP message {i}"));
        rig.AddSet("s");
        rig.Map("s", src, Pop3SourceConnector.InboxId, dest, "Migrated/POP Inbox");

        await rig.SyncAsync();
        await rig.SyncAsync();
        Assert.Equal(4, (await SubjectsAsync(dest, "Migrated/POP Inbox")).Count);
        Assert.Equal(4, (await SubjectsAsync(src, "INBOX")).Count);

        // Another client downloads and removes two messages. POP3 disappearance is not a deletion signal.
        using (var mua = await dovecot.UserClientAsync(src))
        {
            await mua.Inbox.OpenAsync(FolderAccess.ReadWrite);
            await mua.Inbox.AddFlagsAsync(new[] { 0, 1 }, MessageFlags.Deleted, true);
            await mua.Inbox.ExpungeAsync();
        }
        await rig.SyncAsync();
        await rig.SettleAsync();
        Assert.Equal(4, (await SubjectsAsync(dest, "Migrated/POP Inbox")).Count);
        Assert.Equal(0, rig.Count("SELECT COUNT(*) FROM operation WHERE kind=?", OperationKind.SoftDelete));
    }

    [DovecotFact]
    public async Task Source_folder_rebuilt_between_listing_and_upload_never_uploads_the_wrong_message()
    {
        Require();
        await using var rig = new RealRig(dovecot);
        var src = rig.AddSource("rebuilt");
        var dest = rig.AddMailbox("dst");
        using var mua = await dovecot.UserClientAsync(src);
        await CreateAsync(mua, "Projects");
        rig.AddSet("s");
        rig.Map("s", src, "Projects", dest, "Projects");
        var alpha = Mime.Build("Alpha", body: "alpha body");
        var bravo = Mime.Build("Bravo", body: "bravo body");
        var charlie = Mime.Build("Charlie", body: "charlie body");
        foreach (var m in new[] { alpha, bravo, charlie }) await DeliverAsync(mua, "Projects", m);

        // Listed and planned, but nothing uploaded yet.
        foreach (var a in rig.Store.SourceAccounts()) await rig.Engine.AccountCycleAsync(a, true, default);
        await rig.Engine.CorrelateAsync(default);

        // The folder is deleted and recreated: new UIDVALIDITY, and the same UIDs now name other messages.
        var folder = await mua.GetFolderAsync("Projects");
        await folder.DeleteAsync();
        using (var again = await dovecot.UserClientAsync(src))
        {
            await CreateAsync(again, "Projects");
            foreach (var m in new[] { charlie, alpha, bravo }) await DeliverAsync(again, "Projects", m);
        }

        // The upload workers run before the next scan has noticed: this is the dangerous moment.
        foreach (var mailbox in rig.Store.TargetMailboxes())
            while (await rig.Engine.Executor.ExecuteNextAsync(mailbox, default)) { }
        Assert.Empty(await SubjectsAsync(dest, "Projects"));   // nothing may be uploaded on a stale identifier

        await rig.SyncAsync();
        await rig.SettleAsync();
        await rig.SyncAsync();
        var subjects = await SubjectsAsync(dest, "Projects");
        Assert.Equal(new[] { "Alpha", "Bravo", "Charlie" }, subjects.Order().ToArray());   // each exactly once, none doubled or missing
        var report = await rig.Engine.VerifyAsync(VerifyLevel.Deep, default);
        Assert.True(report.Clean, string.Join("; ", report.Folders.SelectMany(f => f.Discrepancies)));
    }

    [DovecotFact]
    public async Task Pop3_server_without_uidl_is_migrated_once_keeps_identical_messages_apart_and_never_deletes()
    {
        Require();
        await using var proxy = new NoUidlPop3Proxy(dovecot);
        await using var rig = new RealRig(dovecot);
        var src = rig.AddSource("nouidl", SourceKind.Pop3, proxy.Port);
        var dest = rig.AddMailbox("dst");
        var twin = Mime.Build("Twin message", messageId: "");
        using (var mua = await dovecot.UserClientAsync(src))
        {
            await DeliverAsync(mua, "INBOX", Mime.Build("First"));
            await DeliverAsync(mua, "INBOX", twin);
            await DeliverAsync(mua, "INBOX", twin);          // byte-identical, no Message-ID
            await DeliverAsync(mua, "INBOX", Mime.Build("Last"));
        }
        rig.AddSet("s");
        rig.Map("s", src, Pop3SourceConnector.InboxId, dest, "Migrated/No UIDL");

        await rig.SyncAsync();
        await rig.SyncAsync();
        Assert.True(proxy.UidlRefused > 0, "the proxy never saw a UIDL command, so the fallback was not exercised");
        var subjects = await SubjectsAsync(dest, "Migrated/No UIDL");
        Assert.Equal(4, subjects.Count);
        Assert.Equal(2, subjects.Count(x => x == "Twin message"));

        // Restart and further passes: nothing is uploaded twice although there are no server identifiers.
        await rig.RestartAsync();
        await rig.SyncAsync();
        Assert.Equal(4, (await SubjectsAsync(dest, "Migrated/No UIDL")).Count);

        // Another client removes the first message, which renumbers everything. Nothing is deleted or duplicated.
        using (var mua = await dovecot.UserClientAsync(src))
        {
            await mua.Inbox.OpenAsync(FolderAccess.ReadWrite);
            await mua.Inbox.AddFlagsAsync(new[] { 0 }, MessageFlags.Deleted, true);
            await mua.Inbox.ExpungeAsync();
            await DeliverAsync(mua, "INBOX", Mime.Build("Arrived later"));
        }
        await rig.SyncAsync();
        await rig.SettleAsync();
        subjects = await SubjectsAsync(dest, "Migrated/No UIDL");
        Assert.Equal(5, subjects.Count);
        Assert.Contains("Arrived later", subjects);
        Assert.Contains("First", subjects);
        Assert.Equal(0, rig.Count("SELECT COUNT(*) FROM operation WHERE kind=?", OperationKind.SoftDelete));
    }

    [DovecotFact]
    public async Task Fidelity_html_unicode_inline_image_bcc_attached_email_and_large_attachment_arrive_byte_identical()
    {
        Require();
        await using var rig = new RealRig(dovecot);
        var src = rig.AddSource("fid");
        var dest = rig.AddMailbox("fidd");
        rig.AddSet("s");
        rig.Map("s", src, "Sent Items", dest, "Sent Items");

        var inner = new MimeMessage();
        inner.From.Add(new MailboxAddress("Zoë Müller", "zoe@abc.example"));
        inner.To.Add(new MailboxAddress("Sales", "sales@old.example"));
        inner.Subject = "Originalnachricht – 見積もり";
        inner.Body = new TextPart("plain") { Text = "Grüße aus Köln. 日本語のテキスト。" };

        var message = new MimeMessage();
        message.From.Add(new MailboxAddress("Sales", "sales@old.example"));
        message.To.Add(new MailboxAddress("Żaneta Łukasiewicz", "zaneta@abc.example"));
        message.Cc.Add(new MailboxAddress("Accounts", "accounts@old.example"));
        message.Bcc.Add(new MailboxAddress("Archive", "archive@old.example"));
        message.ReplyTo.Add(new MailboxAddress("Sales desk", "desk@old.example"));
        message.Subject = "Quotation № 42 — £1,250 (naïve café) 🚀";
        message.Date = new DateTimeOffset(2023, 7, 14, 16, 5, 9, TimeSpan.FromHours(1));
        message.MessageId = "fidelity-1@old.example";
        message.InReplyTo = "enquiry-9@abc.example";
        message.References.Add("enquiry-9@abc.example");
        message.Importance = MessageImportance.High;
        var builder = new BodyBuilder { TextBody = "Plain alternative – £1,250", HtmlBody = "<html><body><p>Total: <b>£1,250</b> ✓</p><img src=\"cid:logo@old.example\"></body></html>" };
        var logo = builder.LinkedResources.Add("logo.png", Enumerable.Range(0, 2048).Select(i => (byte)(i * 7)).ToArray(), new ContentType("image", "png"));
        logo.ContentId = "logo@old.example";
        var large = new byte[9 * 1024 * 1024];
        new Random(42).NextBytes(large);
        builder.Attachments.Add("drawings.zip", large);
        builder.Attachments.Add(new MessagePart("rfc822") { Message = inner });
        message.Body = builder.ToMessageBody();

        var sent = new DateTimeOffset(2023, 7, 14, 15, 5, 30, TimeSpan.Zero);
        using var mua = await dovecot.UserClientAsync(src);
        var sentFolder = await mua.GetFolderAsync("Sent Items");
        var uid = (await sentFolder.AppendAsync(new AppendRequest(message, MessageFlags.Seen | MessageFlags.Answered, sent)))!.Value;
        var original = await RawAsync(sentFolder, uid);
        Assert.True(original.Length > 12_000_000);          // base64 of 9 MiB: streamed in ranges, never held in one buffer by the connector

        await rig.SyncAsync();

        using var check = await dovecot.UserClientAsync(dest);
        var folder = await check.GetFolderAsync("Sent Items");
        await folder.OpenAsync(FolderAccess.ReadOnly);
        var summary = (await folder.FetchAsync(0, -1, MessageSummaryItems.Flags | MessageSummaryItems.InternalDate | MessageSummaryItems.UniqueId)).Single();
        Assert.Equal(original, await RawAsync(folder, summary.UniqueId));                     // every header (BCC, threading), part and byte
        Assert.Equal(sent, summary.InternalDate);                                              // received time kept apart from the Date header
        Assert.Equal(MessageFlags.Seen | MessageFlags.Answered, summary.Flags!.Value & (MessageFlags.Seen | MessageFlags.Answered | MessageFlags.Draft));

        var parsed = MimeMessage.Load(new MemoryStream(await RawAsync(folder, summary.UniqueId)));
        Assert.Equal("archive@old.example", parsed.Bcc.Mailboxes.Single().Address);
        Assert.Equal("Quotation № 42 — £1,250 (naïve café) 🚀", parsed.Subject);
        Assert.Contains("cid:logo@old.example", parsed.HtmlBody);
        Assert.Contains(parsed.BodyParts.OfType<MimePart>(), a => a.FileName == "drawings.zip");
        Assert.Equal("Originalnachricht – 見積もり", parsed.BodyParts.OfType<MessagePart>().Single().Message!.Subject);

        var report = await rig.Engine.VerifyAsync(VerifyLevel.Deep, default);
        Assert.True(report.Clean);
        Assert.Equal(1, report.Folders.Sum(f => f.DeepChecked));
    }

    // ---- cost of a bulk upload, counted on the wire --------------------------------------------------

    /// <summary>Commands the destination connection sent for the messages uploaded between two points in time.</summary>
    private static Dictionary<string, int> Histogram(IEnumerable<string> commands) =>
        commands.GroupBy(c => c).ToDictionary(g => g.Key, g => g.Count());

    [DovecotFact]
    public async Task Bulk_upload_into_one_nested_folder_costs_one_status_and_one_append_per_message()
    {
        Require();
        await using var proxy = new ImapSpyProxy(dovecot);
        await using var rig = new RealRig(dovecot, proxy.Port);
        var src = rig.AddSource("bulk-src");
        var dst = rig.AddMailbox("bulk-dst");
        rig.AddSet("set");
        const int warmUp = 3, counted = 40;
        using (var mua = await dovecot.UserClientAsync(src))
            for (var i = 0; i < warmUp; i++) await DeliverAsync(mua, "INBOX", Mime.Build($"warm {i}", messageId: $"<warm-{i}@bulk.example>"));
        rig.Map("set", src, "INBOX", dst, "Archive/Old POP account/Inbox");
        await rig.SyncAsync();
        await rig.SettleAsync();
        Assert.Equal(warmUp, (await SubjectsAsync(dst, "Archive/Old POP account/Inbox")).Count);

        using (var mua = await dovecot.UserClientAsync(src))
            for (var i = 0; i < counted; i++) await DeliverAsync(mua, "INBOX", Mime.Build($"bulk {i}", messageId: $"<bulk-{i}@bulk.example>"));
        while (proxy.Commands.TryDequeue(out _)) { }
        await rig.SyncAsync();
        await rig.SettleAsync();

        var seen = Histogram(proxy.Commands);
        var summary = string.Join(", ", seen.OrderBy(p => p.Key).Select(p => $"{p.Key}×{p.Value}"));
        Assert.Equal(warmUp + counted, (await SubjectsAsync(dst, "Archive/Old POP account/Inbox")).Count);
        Assert.Equal(counted, seen.GetValueOrDefault("APPEND"));
        // One look at the folder before every write, and that look is a STATUS. A handful more are allowed for
        // the passes that find nothing to do; what must not happen is a number that grows with the messages.
        Assert.InRange(seen.GetValueOrDefault("STATUS"), counted, counted + 10);
        // The folder is neither located again (three LISTs for a path this deep) nor opened and read for each message.
        Assert.True(seen.GetValueOrDefault("LIST") + seen.GetValueOrDefault("LSUB") + seen.GetValueOrDefault("XLIST") <= 12, summary);
        Assert.True(seen.GetValueOrDefault("EXAMINE") + seen.GetValueOrDefault("SELECT") <= 4, summary);
        Assert.True(seen.GetValueOrDefault("UID FETCH") + seen.GetValueOrDefault("FETCH") <= 4, summary);
        Assert.Equal(0, rig.Count("SELECT COUNT(*) FROM operation WHERE state NOT IN (3,7)"));   // everything verified (or cancelled), nothing left over
        Assert.Equal(warmUp + counted, rig.Count("SELECT COUNT(*) FROM binding WHERE ownership=0 AND state=0"));
    }

    [DovecotFact]
    public async Task Mail_that_someone_else_puts_in_the_destination_during_a_bulk_upload_is_still_seen_before_the_next_write()
    {
        Require();
        await using var rig = new RealRig(dovecot);
        var src = rig.AddSource("mid-src");
        var dst = rig.AddMailbox("mid-dst");
        rig.AddSet("set");
        var twin = Mime.Build("arrives twice", messageId: "<twin@mid.example>");
        using (var mua = await dovecot.UserClientAsync(src))
            for (var i = 0; i < 5; i++) await DeliverAsync(mua, "INBOX", Mime.Build($"first {i}", messageId: $"<first-{i}@mid.example>"));
        rig.Map("set", src, "INBOX", dst, "Migrated");
        await rig.SyncAsync();
        await rig.SettleAsync();
        Assert.Equal(5, (await SubjectsAsync(dst, "Migrated")).Count);

        // The same message reaches Microsoft 365 directly (dual delivery during coexistence) and, a moment later,
        // the old account. The index of the destination folder was up to date before it arrived.
        using (var owner = await dovecot.UserClientAsync(dst)) await DeliverAsync(owner, "Migrated", twin);
        using (var mua = await dovecot.UserClientAsync(src))
        {
            await DeliverAsync(mua, "INBOX", twin);
            await DeliverAsync(mua, "INBOX", Mime.Build("after", messageId: "<after@mid.example>"));
        }
        await rig.SyncAsync();
        await rig.SettleAsync();

        var subjects = await SubjectsAsync(dst, "Migrated");
        Assert.Single(subjects, s => s == "arrives twice");                                       // recognised, not uploaded a second time
        Assert.Contains("after", subjects);
        Assert.Equal(7, subjects.Count);
        Assert.Equal(1, rig.Count("SELECT COUNT(*) FROM binding WHERE ownership=?", Ownership.MatchedExisting));
    }

    [DovecotFact]
    public async Task Destination_folder_removed_or_recreated_behind_a_connection_that_located_it_is_noticed()
    {
        Require();
        var user = DovecotFixture.NewUser("gone");
        await using var dest = new ImapDestination(dovecot.Imap, dovecot.Auth(user), user);
        await dest.ConnectAsync(default);
        var received = new DateTimeOffset(2024, 11, 5, 14, 30, 12, TimeSpan.Zero);

        var first = await dest.EnsureFolderAsync("Projects/Alpha", default);
        Assert.True(first.CreatedNow);
        Assert.NotNull((await dest.AppendAsync("Projects/Alpha", new MemoryStream(Mime.Build("one")), MailFlags.None, received, default)).Uid);
        Assert.Equal(2u, (await dest.GetFolderAsync("Projects/Alpha", default))!.UidNext);

        // The owner removes the folder in their own mail program.
        using (var owner = await dovecot.UserClientAsync(user)) await (await owner.GetFolderAsync("Projects/Alpha")).DeleteAsync();

        Assert.Null(await dest.GetFolderAsync("Projects/Alpha", default));                       // not "still there" from memory
        Assert.Null(await dest.FetchOneAsync("Projects/Alpha", 1, default));
        Assert.Null(await dest.FetchMimeAsync("Projects/Alpha", 1, default));
        Assert.Empty(await dest.ListUidsAsync("Projects/Alpha", default));
        var missing = await Assert.ThrowsAnyAsync<Exception>(() => dest.AppendAsync("Projects/Alpha", new MemoryStream(Mime.Build("two")), MailFlags.None, received, default));
        Assert.Contains("does not exist", missing.Message);
        await Assert.ThrowsAnyAsync<Exception>(() => dest.FetchIndexAsync("Projects/Alpha", 1, default));

        var again = await dest.EnsureFolderAsync("Projects/Alpha", default);                      // created afresh, and said so
        Assert.True(again.CreatedNow);
        var appended = await dest.AppendAsync("Projects/Alpha", new MemoryStream(Mime.Build("three")), MailFlags.None, received, default);
        Assert.NotNull(appended.Uid);
        Assert.Equal(again.UidValidity, appended.UidValidity);

        // Removed while this connection has it remembered and the next thing asked for is an upload.
        using (var owner = await dovecot.UserClientAsync(user)) await (await owner.GetFolderAsync("Projects/Alpha")).DeleteAsync();
        missing = await Assert.ThrowsAnyAsync<Exception>(() => dest.AppendAsync("Projects/Alpha", new MemoryStream(Mime.Build("four")), MailFlags.None, received, default));
        Assert.Contains("does not exist", missing.Message);

        // Removed while this connection has it remembered, and open, and the next thing asked for is a read.
        await dest.EnsureFolderAsync("Projects/Alpha", default);
        var kept = await dest.AppendAsync("Projects/Alpha", new MemoryStream(Mime.Build("five")), MailFlags.None, received, default);
        Assert.NotNull(await dest.FetchOneAsync("Projects/Alpha", kept.Uid!.Value, default));    // found, and the folder is now open on this connection
        Assert.Single(await dest.ListUidsAsync("Projects/Alpha", default));
        await using (var read = await dest.FetchMimeAsync("Projects/Alpha", kept.Uid!.Value, default)) Assert.NotNull(read);
        await dest.EnsureFolderAsync("Projects/Beta", default);
        await dest.FetchIndexAsync("Projects/Beta", 1, default);                                  // another folder is selected meanwhile
        using (var owner = await dovecot.UserClientAsync(user)) await (await owner.GetFolderAsync("Projects/Alpha")).DeleteAsync();
        Assert.Null(await dest.FetchOneAsync("Projects/Alpha", kept.Uid!.Value, default));
        Assert.Empty(await dest.ListUidsAsync("Projects/Alpha", default));
        Assert.Null(await dest.FetchMimeAsync("Projects/Alpha", kept.Uid!.Value, default));

        // Removed and created again by the owner: the folder of that name is a different folder now.
        var before = await dest.EnsureFolderAsync("Projects/Alpha", default);
        using (var owner = await dovecot.UserClientAsync(user))
        {
            await (await owner.GetFolderAsync("Projects/Alpha")).DeleteAsync();
            await (await owner.GetFolderAsync("Projects")).CreateAsync("Alpha", true);
        }
        var after = await dest.GetFolderAsync("Projects/Alpha", default);
        Assert.NotNull(after);
        Assert.Equal(1u, after!.UidNext);
        using (var owner = await dovecot.UserClientAsync(user)) Assert.Empty(await SearchAllAsync(owner, "Projects/Alpha"));   // nothing was written into it meanwhile
        _ = before;
    }
}
