using MailBridge.Core;
using MailBridge.Engine;
using MailBridge.Testing;
using MimeKit;

namespace MailBridge.Tests;

/// <summary>
/// Mapping scope, validation, duplicate policies and the ways a message is recognised again.
/// Synthetic accounts; simulation, not live proof.
/// </summary>
public class MappingAndMatchingTests
{
    private const string S = Rigs.S, D = Rigs.D;

    private static IReadOnlyList<Core.Mappings.MappingFinding> Validate(Rig rig) =>
        rig.Engine.Context.Mapping.Validate(rig.Store.Sets(), rig.Store.SourceAccounts(), rig.Store.TargetMailboxes(), rig.Store.Folders().Select(EngineContext.ToRef).ToList());

    // ---- validation ----------------------------------------------------------------------------------------

    [Fact]
    public async Task Same_source_folder_into_the_same_target_folder_through_two_sets_is_a_blocking_error()
    {
        await using var rig = new Rig();
        var src = rig.AddSource(S);
        rig.AddMailbox(D);
        src.Folder("Inbox"); src.Folder("Sent Items");
        rig.AddSet("a"); rig.AddSet("b");
        rig.Map("a", S, "Inbox", D, "INBOX");
        rig.Map("b", S, "Inbox", D, "inbox");                    // the same Exchange folder, spelt differently
        rig.Map("b", S, "Sent Items", D, "Sent Items");
        await rig.Engine.Scanner.DiscoverAsync(rig.Store.SourceAccounts().Single(), default);

        var finding = Assert.Single(Validate(rig), f => f.Code == "duplicate-target");
        Assert.True(finding.Blocks);
        Assert.Equal(2, finding.MappingIds.Count);
        Assert.Contains("uploaded once per set", finding.Message);

        // A second set with a target of its own is the supported way to copy one folder twice.
        rig.Map("b", S, "Inbox", D, "Archive copy");
        Assert.DoesNotContain(Validate(rig), f => f.Blocks);
    }

    // ---- subfolders with automatic discovery switched off ----------------------------------------------------

    [Fact]
    public async Task With_discovery_off_existing_subfolders_are_migrated_and_one_created_later_is_not()
    {
        await using var rig = new Rig();
        var src = rig.AddSource(S);
        var dst = rig.AddMailbox(D);
        src.Folder("Inbox"); src.Folder("Customers"); src.Folder("Customers/ABC Ltd");
        rig.AddSet("s");
        rig.Map("s", S, "Inbox", D, "INBOX");
        await rig.Engine.Scanner.DiscoverAsync(rig.Store.SourceAccounts().Single(), default);
        // Saved the way the mapping editor saves it: the subfolders that exist now are written into the mapping.
        var mapping = rig.Map("s", S, "Customers", D, "Customers", children: true, customise: m => rig.Engine.Context.Mapping.WithKnownChildren(m with { DiscoverNewChildren = false }));
        Assert.Equal([src.Folder("Customers/ABC Ltd").Id], mapping.KnownChildFolderIds);

        src.Deliver("Customers/ABC Ltd", Mime.Build("existing customer"));
        var filed = src.Deliver("Inbox", Mime.Build("filed into a later folder"));
        await rig.SyncAsync();
        src.Folder("Customers/New Co");                          // created after the mapping was saved
        src.Deliver("Customers/New Co", Mime.Build("new customer"));
        src.Move("Inbox", filed, "Customers/New Co");
        await rig.SyncAsync();
        await rig.SettleAsync();

        Assert.Equal(["existing customer"], dst.Subjects("Customers/ABC Ltd"));
        Assert.False(dst.Folders.ContainsKey("Customers/New Co"));               // out of scope: not created, nothing uploaded
        Assert.Equal(["filed into a later folder"], dst.Subjects("INBOX"));      // moved out of scope: the copy is retained
        Assert.Equal(2, dst.Total);
        Assert.Equal(0, src.Folder("Customers/New Co").Listings);
        var folders = rig.Store.Folders().Select(EngineContext.ToRef).ToList();
        var preview = rig.Engine.Context.Mapping.Preview(rig.Store.Sets(), rig.Store.SourceAccounts(), rig.Store.TargetMailboxes(), folders);
        Assert.Contains(preview, p => p.SourcePath == "Customers/ABC Ltd");
        Assert.DoesNotContain(preview, p => p.SourcePath == "Customers/New Co");
        Assert.Contains(Validate(rig), f => f.Code == "children-fixed" && !f.Blocks && f.Message.Contains("1 other subfolder"));
        Assert.True(rig.Engine.Status().UpToDate);

        // Saving the mapping again takes in the subfolders that exist by then.
        rig.Map("s", S, "Customers", D, "Customers", children: true, customise: m => rig.Engine.Context.Mapping.WithKnownChildren(m with { DiscoverNewChildren = false }));
        await rig.SyncAsync();
        await rig.SettleAsync();
        Assert.Contains("new customer", dst.Subjects("Customers/New Co"));
    }

    [Fact]
    public async Task With_discovery_on_a_subfolder_created_later_is_migrated()
    {
        await using var rig = new Rig();
        var src = rig.AddSource(S);
        var dst = rig.AddMailbox(D);
        src.Folder("Customers"); src.Folder("Customers/ABC Ltd");
        rig.AddSet("s");
        var mapping = rig.Map("s", S, "Customers", D, "Customers", children: true);
        Assert.True(mapping.DiscoverNewChildren);                // the default
        Assert.Empty(mapping.KnownChildFolderIds);
        src.Deliver("Customers/ABC Ltd", Mime.Build("existing customer"));
        await rig.SyncAsync();
        src.Folder("Customers/New Co");
        src.Deliver("Customers/New Co", Mime.Build("new customer"));
        await rig.SyncAsync();
        Assert.Equal(["existing customer"], dst.Subjects("Customers/ABC Ltd"));
        Assert.Equal(["new customer"], dst.Subjects("Customers/New Co"));
        Assert.DoesNotContain(Validate(rig), f => f.Code == "children-fixed");
    }

    [Fact]
    public async Task Flattened_subfolders_share_one_target_and_a_move_between_them_needs_no_transfer()
    {
        await using var rig = new Rig();
        var src = rig.AddSource(S);
        var dst = rig.AddMailbox(D);
        src.Folder("Customers"); src.Folder("Customers/X"); src.Folder("Customers/Y");
        rig.AddSet("s");
        rig.Map("s", S, "Customers", D, "Flat", children: true, customise: m => m with { Flatten = true });
        var m = src.Deliver("Customers/X", Mime.Build("flat one"));
        src.Deliver("Customers/Y", Mime.Build("flat two"));
        await rig.SyncAsync();
        Assert.Equal(["flat one", "flat two"], dst.Subjects("Flat"));
        Assert.False(dst.Folders.ContainsKey("Flat/X"));

        src.Move("Customers/X", m, "Customers/Y");
        await rig.SyncAsync();
        await rig.SettleAsync();
        Assert.Equal(2, dst.Total);
        Assert.Equal(0, dst.MoveCalls);                          // same destination folder: provenance only
        Assert.Equal(2, dst.AppendCalls);
        Assert.Equal(1, rig.Count("SELECT COUNT(*) FROM evidence WHERE kind='provenance'"));
        Assert.True((await rig.Engine.VerifyAsync(VerifyLevel.Standard, default)).Clean);
    }

    // ---- duplicate policies ------------------------------------------------------------------------------------

    [Fact]
    public async Task Default_policy_never_skips_a_message_without_message_id_on_headers_alone()
    {
        var (rig, src, dst) = Rigs.Abc();
        await using var _ = rig;
        var date = new DateTimeOffset(2026, 1, 5, 9, 0, 0, TimeSpan.Zero);
        dst.UserAdd("INBOX", Mime.Build("Scan from copier", messageId: "", date: date, body: "page 1 of the contract"));
        src.Deliver("Inbox", Mime.Build("Scan from copier", messageId: "", date: date, body: "a completely different scan"));
        await rig.SyncAsync();
        Assert.Equal(2, dst.Count("INBOX"));                     // same date, participants and subject, but another message
        Assert.Equal(1, dst.AppendCalls);
        Assert.Equal(0, rig.Bindings(Ownership.MatchedExisting));
        Assert.Equal(1, rig.Bindings(Ownership.Created));
    }

    [Fact]
    public async Task Default_policy_skips_a_message_without_message_id_when_its_content_is_identical()
    {
        var (rig, src, dst) = Rigs.Abc();
        await using var _ = rig;
        var bytes = Mime.Build("Scan from copier", messageId: "", body: "page 1 of the contract");
        dst.UserAdd("INBOX", bytes);
        src.Deliver("Inbox", bytes);
        await rig.SyncAsync();
        Assert.Equal(1, dst.Count("INBOX"));
        Assert.Equal(0, dst.AppendCalls);
        Assert.Equal(1, rig.Count("SELECT COUNT(*) FROM binding WHERE ownership=? AND verification=?", Ownership.MatchedExisting, VerificationLevel.Deep));
    }

    [Theory]
    [InlineData(DuplicatePolicy.SkipExisting, 2, 0)]   // both carry the Message-ID of mail that is already there: skipped
    [InlineData(DuplicatePolicy.Strict, 3, 1)]         // only the identical one is skipped; the one with another body is uploaded
    [InlineData(DuplicatePolicy.CopyAll, 4, 2)]        // nothing is matched; every source occurrence is uploaded
    public async Task Duplicate_policies_decide_what_counts_as_already_there_and_stay_safe_across_a_lost_acknowledgement(DuplicatePolicy policy, int expectedInFolder, int expectedAppends)
    {
        var (rig, src, dst) = Rigs.Abc(map: m => m with { Duplicates = policy });
        await using var _ = rig;
        var when = new DateTimeOffset(2026, 1, 5, 9, 0, 0, TimeSpan.Zero);
        var same = Mime.Build("same message", messageId: "same@x.example", body: "identical body");
        dst.UserAdd("INBOX", same);
        dst.UserAdd("INBOX", Mime.Build("lookalike", messageId: "look@x.example", date: when, body: "the ORIGINAL body"));
        src.Deliver("Inbox", same);
        src.Deliver("Inbox", Mime.Build("lookalike", messageId: "look@x.example", date: when, body: "a DIFFERENT body"));
        dst.NextAppend = Fault.FailAfter;                        // the first upload is stored, its acknowledgement is lost
        await rig.SyncAsync();
        rig.Time.Advance(TimeSpan.FromMinutes(40));
        await rig.SyncAsync();

        Assert.Equal(expectedInFolder, dst.Count("INBOX"));
        Assert.Equal(expectedAppends, dst.AppendCalls);          // a retry never added a second copy
        Assert.Equal(2, rig.Count("SELECT COUNT(*) FROM binding"));
        Assert.Equal(expectedAppends, rig.Bindings(Ownership.Created));
        Assert.Equal(0, rig.Ops(OperationKind.Upload, OperationState.Blocked));
        Assert.True((await rig.Engine.VerifyAsync(VerifyLevel.Standard, default)).Clean);
    }

    // ---- recognising a message again -------------------------------------------------------------------------

    [Fact]
    public async Task Message_moved_twice_before_its_upload_is_uploaded_once_to_its_latest_folder()
    {
        var (rig, src, dst) = Rigs.Abc();
        await using var _ = rig;
        var m = src.Deliver("A", Mime.Build("never uploaded yet"));
        await rig.ScanAndCorrelateAsync();
        m = src.Move("A", m, "B");
        await rig.ScanAndCorrelateAsync();
        src.Move("B", m, "C");
        await rig.SyncAsync();
        await rig.SettleAsync();
        Assert.Equal(["never uploaded yet"], dst.Subjects("C"));
        Assert.Equal(1, dst.Total);
        Assert.Equal(1, dst.AppendCalls);
        Assert.Equal(0, dst.MoveCalls);
    }

    [Theory]
    [InlineData(false)]   // the mapping of the folder that holds the twin was removed
    [InlineData(true)]    // it is paused
    public async Task Message_whose_twin_is_in_a_folder_that_is_not_read_any_more_is_migrated_on_its_own_after_the_settlement_window(bool paused)
    {
        var (rig, src, dst) = Rigs.Abc();
        await using var _ = rig;
        var bytes = Mime.Build("in two folders");
        src.Deliver("A", bytes);
        await rig.SyncAsync();
        Assert.Equal(1, dst.Count("A"));
        if (paused) rig.Engine.Pause("engineer", mappingId: $"s:{S}:A");
        else
        {
            var without = rig.Store.Mappings().Where(x => x.SetId == "s" && x.SourcePath != "A").ToList();
            rig.Store.SaveSetWithMappings(rig.Store.Set("s")!, without, "edit", "engineer");
            rig.Engine.ConfigurationChanged();
        }

        src.Deliver("Inbox", bytes);                             // copied into the Inbox, or moved there: with A unread, MailBridge cannot tell which
        await rig.SyncAsync();
        Assert.Equal(0, dst.Count("INBOX"));                     // not before the settlement window has passed
        Assert.StartsWith("Deferred: The folder that held the same message is not read any more",
            rig.Store.Db.Scalar<string>("SELECT decision || ': ' || reason FROM tracked_item WHERE classified=0"));
        Assert.Equal(0, rig.Count("SELECT COUNT(*) FROM source_folder WHERE hint=1"));   // no scan is asked for that cannot happen

        await rig.SettleAsync();
        Assert.Equal(["in two folders"], dst.Subjects("INBOX"));   // it does not wait for ever
        Assert.Equal(["in two folders"], dst.Subjects("A"));       // and the earlier copy is not touched: no move was inferred
        Assert.Equal(0, dst.MoveCalls);
        Assert.Equal(Core.Correlation.Correlator.UnknownPeer, rig.Store.Db.Scalar<string>("SELECT reason FROM tracked_item WHERE decision='Copy'"));   // why is on record
        Assert.Equal(0, rig.Engine.Status().AwaitingCorrelation);
    }

    [Fact]
    public async Task Twin_in_a_folder_that_is_still_read_is_waited_for_however_long_the_scan_takes()
    {
        var (rig, src, dst) = Rigs.Abc();
        await using var _ = rig;
        var bytes = Mime.Build("moved, and the old folder is slow to answer");
        var m = src.Deliver("A", bytes);
        await rig.SyncAsync();
        src.Move("A", m, "Inbox");
        var account = rig.Store.SourceAccounts().Single();
        // Only the Inbox has been listed since; A is mapped and running, so its scan is what decides.
        await rig.Engine.Scanner.ScanFolderAsync(account, rig.Store.Folders().Single(f => f.Path == "Inbox"), "test", default);
        rig.Time.Advance(TimeSpan.FromHours(1));                 // far beyond the settlement window
        await rig.Engine.CorrelateAsync(default);
        await rig.ExecuteAsync(D);
        Assert.Equal(1, dst.AppendCalls);                        // nothing was uploaded on half the evidence
        Assert.Equal(1, rig.Count("SELECT COUNT(*) FROM source_folder WHERE hint=1 AND path='A'"));

        await rig.SyncAsync();
        await rig.SettleAsync();
        Assert.Equal(["moved, and the old folder is slow to answer"], dst.Subjects("INBOX"));
        Assert.Empty(dst.Subjects("A"));
        Assert.Equal(1, dst.AppendCalls);
        Assert.Equal(1, dst.MoveCalls);
    }

    [Fact]
    public async Task One_of_two_identical_messages_reappearing_elsewhere_is_held_as_ambiguous_and_nothing_is_moved()
    {
        var (rig, src, dst) = Rigs.Abc();
        await using var _ = rig;
        var bytes = Mime.Build("twin", messageId: "twin@x.example");
        var a = src.Deliver("A", bytes);
        var b = src.Deliver("B", bytes);
        await rig.SyncAsync();
        src.Delete("A", a);
        src.Delete("B", b);
        src.Deliver("C", bytes);                                 // which of the two moved here cannot be known
        await rig.SyncAsync();
        await rig.SettleAsync();

        Assert.Equal(0, dst.MoveCalls);
        Assert.Equal(1, dst.Count("A")); Assert.Equal(1, dst.Count("B")); Assert.Equal(0, dst.Count("C"));
        Assert.Equal(1, rig.OpenConflicts(ConflictKind.AmbiguousMove));
        Assert.Equal(1, rig.Engine.Status().Ambiguous);
        Assert.NotEqual("Ready", rig.Engine.Status().CutoverReadiness);

        // The engineer decides: an independent copy. Still nothing is moved.
        rig.Engine.Correlation.ResolveAmbiguousAsCopy(rig.Store.Conflicts().Single().Id, "engineer", "treat as a copy");
        await rig.SyncAsync();
        Assert.Equal(["twin"], dst.Subjects("C"));
        Assert.Equal(3, dst.Total);
        Assert.Equal(0, dst.MoveCalls);
    }

    [Fact]
    public async Task Source_identifier_reset_does_not_duplicate_mail_and_moves_are_still_followed_afterwards()
    {
        var (rig, src, dst) = Rigs.Abc();
        await using var _ = rig;
        var twin = Mime.Build("twin", messageId: "twin@x.example");
        src.Deliver("Inbox", twin); src.Deliver("Inbox", twin);
        for (var i = 0; i < 5; i++) src.Deliver("Inbox", Mime.Build($"epoch {i}"));
        await rig.SyncAsync();
        src.ResetEpoch("Inbox");                                 // UIDVALIDITY changed: every identifier of the folder is new
        await rig.SyncAsync();
        await rig.SettleAsync();
        Assert.Equal(7, dst.AppendCalls);                        // nothing was taken for new mail
        Assert.Equal(1, rig.Count("SELECT COUNT(*) FROM observation WHERE kind='epoch-reset'"));
        Assert.Equal(7, rig.Count("SELECT COUNT(*) FROM tracked_item WHERE state=0"));

        var one = src.Folder("Inbox").Items.First(i => MimeMessage.Load(new MemoryStream(i.Data)).Subject == "epoch 3");
        src.Move("Inbox", one, "A");
        await rig.SyncAsync();
        await rig.SettleAsync();
        Assert.Equal(["epoch 3"], dst.Subjects("A"));
        Assert.Equal(7, dst.Total);
        Assert.Equal(7, dst.AppendCalls);
        Assert.Equal(1, dst.MoveCalls);
        Assert.Equal(2, dst.Subjects("INBOX").Count(s => s == "twin"));   // multiplicity kept
    }

    // ---- fidelity ------------------------------------------------------------------------------------------------

    [Fact]
    public async Task Message_with_a_winmail_dat_part_is_uploaded_unchanged_and_reported_as_a_fidelity_exception()
    {
        var (rig, src, dst) = Rigs.Single();
        await using var _ = rig;
        var message = new MimeMessage();
        message.From.Add(MailboxAddress.Parse("outlook.user@old.example"));
        message.To.Add(MailboxAddress.Parse("sales@old.example"));
        message.Subject = "Rich text from Outlook";
        message.Date = new DateTimeOffset(2026, 2, 3, 8, 0, 0, TimeSpan.Zero);
        message.MessageId = "tnef@old.example";
        var tnef = new MimePart("application", "ms-tnef")
        {
            Content = new MimeContent(new MemoryStream([0x78, 0x9F, 0x3E, 0x22, 0x01, 0x00, 0x00, 0x00])), FileName = "winmail.dat",
            ContentTransferEncoding = ContentEncoding.Base64, ContentDisposition = new ContentDisposition(ContentDisposition.Attachment),
        };
        message.Body = new Multipart("mixed") { new TextPart("plain") { Text = "See the formatted version." }, tnef };
        using var raw = new MemoryStream();
        var format = FormatOptions.Default.Clone();
        format.NewLineFormat = NewLineFormat.Dos;
        message.WriteTo(format, raw);
        src.Deliver("Inbox", raw.ToArray());
        src.Deliver("Inbox", Mime.Build("plain message"));
        await rig.SyncAsync();

        var uploaded = dst.Folders["INBOX"].Messages.Single(x => Rigs.Subject(x) == "Rich text from Outlook");
        Assert.Equal(raw.ToArray(), uploaded.Data);              // not altered in any way
        var issue = Assert.Single(rig.Store.Issues(), i => i.Code == "fidelity-tnef");
        Assert.Equal(IssueSeverity.Warning, issue.Severity);
        Assert.NotNull(issue.ItemId);                            // per item
        Assert.Contains("uploaded unchanged", issue.Message);
        Assert.Contains("winmail.dat", issue.Message);
        Assert.True((await rig.Engine.VerifyAsync(VerifyLevel.Deep, default)).Clean);
    }
}
