using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using MailBridge.Core;
using MailBridge.Engine;
using MailBridge.Reporting;
using MailBridge.Testing;

namespace MailBridge.Reporting.Tests;

[CollectionDefinition("engagement")]
public class EngagementCollection : ICollectionFixture<EngagementFixture>;

[Collection("engagement")]
public class ReportModelTests(EngagementFixture fx)
{
    private ReportModel M => fx.Full;

    [Fact]
    public void Header_identifies_product_job_device_and_time()
    {
        Assert.Equal("SnelsonServer MailBridge", M.Product);
        Assert.Equal("Microsoft 365 Email Migration", M.Subtitle);
        Assert.Equal(MigrationEngine.Version, M.Version);
        Assert.Equal(ReportModel.CurrentSchemaVersion, M.SchemaVersion);
        Assert.Equal(("Harbour & Vale Ltd", "Priya Nair", "HV-2026/014"), (M.Customer, M.Engineer, M.Reference));
        Assert.Equal((EngagementFixture.Device, EngagementFixture.WindowsUser), (M.DeviceName, M.WindowsUser));
        Assert.Equal(fx.Rig.Time.GetUtcNow(), M.GeneratedAtUtc);
        Assert.Equal(TimeSpan.Zero, M.GeneratedAtUtc.Offset);
        Assert.Equal(M.GeneratedAtUtc, M.GeneratedAtLocal);                      // same instant…
        Assert.Equal(TimeSpan.FromHours(-5), M.GeneratedAtLocal.Offset);          // …with the explicit local offset
    }

    [Fact]
    public void Defaults_take_device_and_user_from_the_environment()
    {
        var m = ReportBuilder.Build(fx.Rig.Store, fx.Status, fx.Verification, null);
        Assert.Equal(Environment.MachineName, m.DeviceName);
        Assert.Equal(Environment.UserName, m.WindowsUser);
    }

    [Fact]
    public void Folder_evidence_equals_ground_truth()
    {
        FolderEvidence F(string set, string path) => M.Folders.Single(f => f.SetId == set && f.SourcePath == path);

        var inbox = F("sales", "Inbox");
        Assert.Equal((3, 2, 1), (inbox.SourcePresent, inbox.Migrated, inbox.MatchedExisting));   // duplicate matched, not uploaded
        Assert.Equal(("sales@old.example", "sales@new.example", "INBOX"), (inbox.SourceAccount, inbox.TargetMailbox, inbox.TargetPath));
        Assert.True(inbox.Clean);

        var abc = F("sales", "Customers/ABC Ltd");
        Assert.Equal((1, 0, 1), (abc.SourcePresent, abc.Migrated, abc.DestinationChanged));       // deleted in Microsoft 365 by the user
        Assert.False(abc.Clean);
        Assert.NotEmpty(abc.Discrepancies);

        var zephyr = F("sales", "Customers/Zephyr Holdings");
        Assert.Equal((1, 1), (zephyr.SourcePresent, zephyr.Migrated));                           // the intentional copy

        var accounts = F("accounts", "Inbox");
        Assert.Equal((6, 5, 1), (accounts.SourcePresent, accounts.Migrated, accounts.Failed));    // the oversized item failed
        Assert.Equal("Legacy Accounts/Imported Mail", accounts.TargetPath);
        Assert.False(accounts.Clean);

        var archive = F("accounts", "Archive/2019 Invoices");
        Assert.Equal((2, 2, "Legacy Accounts/Archive/2019 Invoices"), (archive.SourcePresent, archive.Migrated, archive.TargetPath));
        Assert.NotNull(archive.LastCompleteScanUtc);

        // The model carries exactly what verification reported, folder for folder.
        Assert.Equal(fx.Verification.Folders.Count, M.Folders.Count);
        foreach (var (v, e) in fx.Verification.Folders.Zip(M.Folders))
        {
            Assert.Equal((v.SetId, v.SourcePath, v.SourcePresent, v.Migrated, v.MatchedExisting, v.Missing, v.Pending, v.Failed, v.Excluded, v.Unverified),
                (e.SetId, e.SourcePath, e.SourcePresent, e.Migrated, e.MatchedExisting, e.Missing, e.Pending, e.Failed, e.Excluded, e.Unverified));
            Assert.Equal((v.StaleLocation, v.DestinationChanged, v.ExtraOwned, v.AwaitingDecision, v.DeepChecked, v.DeepMismatch, v.Bytes, v.LastCompleteScan, v.ScanCurrent, v.Clean),
                (e.StaleLocation, e.DestinationChanged, e.ExtraOwnedRetained, e.AwaitingDecision, e.DeepChecked, e.DeepMismatch, e.Bytes, e.LastCompleteScanUtc, e.ScanCurrent, e.Clean));
            Assert.Equal(v.Discrepancies, e.Discrepancies);
        }
    }

    [Fact]
    public void Totals_equal_ground_truth()
    {
        var t = M.Totals;
        Assert.Equal(13, t.SourcePresent);
        Assert.Equal(10, t.Migrated);
        Assert.Equal(1, t.MatchedExisting);
        Assert.Equal(1, t.FailedItems);
        Assert.Equal(1, t.DestinationChanged);
        Assert.Equal(0, t.Missing + t.Pending + t.Unverified + t.Excluded + t.AwaitingDecision);
        Assert.Equal(13, t.Migrated + t.MatchedExisting + t.FailedItems + t.DestinationChanged);   // every occurrence is accounted for exactly once
        Assert.Equal(fx.Verification.Folders.Sum(f => f.Bytes), t.VerifiedBytes);
        Assert.True(t.VerifiedBytes > 0);
        Assert.Equal(M.Folders.Count, t.FoldersVerified);

        Assert.Equal(1, t.MovesPerformed);
        Assert.Equal(1, t.IntentionalCopies);
        Assert.Equal(1, t.DuplicatesSkipped);
        Assert.Equal(11, t.CopiesCreated);                       // 4 for sales (one since deleted by the user) + 7 for accounts
        Assert.Equal(1, t.FailedOperations);
        Assert.Equal(1, t.FailedOperationsAcknowledged);
        Assert.Equal(13, t.ItemsTracked);

        // …and agree with the mailboxes themselves.
        Assert.Equal(1, fx.Rig.Mailboxes["sales@new.example"].MoveCalls);
        Assert.Equal(t.CopiesCreated, fx.Rig.Mailboxes.Values.Sum(m => m.AppendCalls));
        Assert.Equal(fx.Status.BytesCopied, t.BytesCopied);
    }

    [Fact]
    public void Readiness_is_not_ready_and_says_why()
    {
        Assert.Equal(ReadinessState.NotReady, M.Readiness);
        Assert.Equal("Not ready", M.ReadinessText);
        Assert.Equal(fx.Status.CutoverReasons, M.ReadinessReasons);
        Assert.Contains(M.ReadinessReasons, r => r.Contains("conflict", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void Verification_level_times_and_source_activity_are_stated()
    {
        var v = M.Verification;
        Assert.Equal("Standard", v.Level);
        Assert.Contains("server identity", v.LevelMeaning);
        Assert.Equal((fx.Verification.RunId, fx.Verification.Started, fx.Verification.Finished), (v.RunId, v.StartedUtc, v.FinishedUtc));
        Assert.False(v.Clean);
        Assert.True(v.SourceStillActive);                         // the mappings still monitor their sources
        Assert.Contains(v.Statements, s => s.Contains("The source is still active") && s.Contains("2026-03-02"));
        Assert.Null(v.MonitoringGapFromUtc);
        Assert.False(v.UnresolvedGap);
    }

    [Fact]
    public void Sets_mappings_and_coverage_are_described()
    {
        Assert.Equal(["accounts", "sales"], M.Sets.Select(s => s.Id));
        var sales = M.Sets.Single(s => s.Id == "sales");
        Assert.Equal("MirrorMoves", sales.Policy);
        Assert.True(sales.Switches.ItemMoves);
        Assert.False(sales.Switches.DeletionHandling);
        Assert.Equal("CopyOnly", M.Sets.Single(s => s.Id == "accounts").Policy);

        var customers = sales.Mappings.Single(m => m.SourcePath == "Customers");
        Assert.Equal(("sales@old.example", "sales@new.example", "Customers"), (customers.SourceAccount, customers.TargetMailbox, customers.TargetPath));
        Assert.True(customers.IncludeChildren);
        Assert.Equal(3, customers.FoldersCovered);                // Customers and its two subfolders
        Assert.Equal(0, customers.FoldersNeverScanned);
        Assert.Equal("Full history + monitoring", customers.Scope);
        Assert.True(customers.Monitoring);
        Assert.False(customers.Paused);
        Assert.NotNull(customers.OldestCompleteScanUtc);
        Assert.Equal(2, customers.InScope);

        Assert.Equal(2, M.Sources.Count);
        Assert.Equal(2, M.Targets.Count);
        Assert.Equal("Outlook", M.Sources.Single(a => a.Address == "sales@old.example").Kind);
    }

    [Fact]
    public void Conflicts_failures_and_issues_are_grouped()
    {
        Assert.Equal((1, 0, 0), (M.Conflicts.Open, M.Conflicts.Resolved, M.Conflicts.Acknowledged));
        Assert.Equal(new KindCount("DestinationChanged", 1, 0, 0), Assert.Single(M.Conflicts.ByKind));
        var conflict = Assert.Single(M.Conflicts.Items);
        Assert.Equal(("DestinationChanged", "Open", "sales", "Customers/ABC Ltd"), (conflict.Kind, conflict.Status, conflict.Set, conflict.SourceFolder));

        var failure = Assert.Single(M.Failures);
        Assert.Equal(("Upload", 1L, 1L), (failure.Operation, failure.Count, failure.Acknowledged));

        // The only error was acknowledged, so it is no longer an open issue; it is an accepted exception instead.
        Assert.DoesNotContain(M.OpenIssues, g => g.Code == "item-rejected");
        Assert.Equal(fx.Status.OpenErrors, M.Totals.OpenErrors);
    }

    [Fact]
    public void Open_issues_are_grouped_by_cause_code()
    {
        var store = fx.Rig.Store;
        try
        {
            store.RaiseIssue(IssueSeverity.Warning, "fidelity", "item", "Calendar item converted to a plain message.", "Compare if it matters.", itemId: 1);
            store.RaiseIssue(IssueSeverity.Warning, "fidelity", "item", "Calendar item converted to a plain message.", "Compare if it matters.", itemId: 2);
            store.RaiseIssue(IssueSeverity.Warning, "fidelity", "item", "Calendar item converted to a plain message.", "Compare if it matters.", itemId: 2);
            store.RaiseIssue(IssueSeverity.Error, "disk", "local", "The local disk is full.");
            var m = ReportBuilder.Build(store, fx.Rig.Engine.Status(), fx.Verification, null, EngagementFixture.Options());
            Assert.Equal(["disk", "fidelity"], m.OpenIssues.Select(g => g.Code));          // errors first
            var fidelity = m.OpenIssues[1];
            Assert.Equal(("Warning", 2L, 3L), (fidelity.Severity, fidelity.Count, fidelity.Occurrences));
            Assert.Equal("Compare if it matters.", fidelity.Remediation);
        }
        finally
        {
            store.ResolveIssues("fidelity", "item");
            store.ResolveIssues("disk", "local");
        }
    }

    [Fact]
    public void Accepted_exception_carries_reason_time_and_person_and_is_never_a_success()
    {
        var e = Assert.Single(M.AcceptedExceptions);
        Assert.Equal(("Issue", "item-rejected", "Error"), (e.Type, e.Code, e.Severity));
        Assert.Equal(EngagementFixture.AckReason, e.Reason);
        Assert.Equal(EngagementFixture.WindowsUser, e.AcknowledgedBy);
        Assert.NotNull(e.AcknowledgedAtUtc);
        Assert.True(e.AcknowledgedAtUtc > e.FirstSeenUtc);
        Assert.True(e.FailedItem);
        Assert.Equal("Inbox", e.SourceFolder);
        Assert.Contains("not a success", e.Outcome);
        // Still counted as failed, never as migrated.
        Assert.Equal(1, M.Totals.FailedItems);
        Assert.Equal(1, M.Folders.Single(f => f.SetId == "accounts" && f.SourcePath == "Inbox").Failed);
    }

    [Fact]
    public void Folder_detail_can_be_left_out_without_changing_totals()
    {
        var m = ReportBuilder.Build(fx.Rig.Store, fx.Status, fx.Verification, null, EngagementFixture.Options(folderDetail: false));
        Assert.Empty(m.Folders);
        Assert.False(m.FolderDetailIncluded);
        Assert.Equal(M.Totals, m.Totals);
        Assert.Contains("left out", new PdfInspector(PdfReportWriter.ToBytes(m)).AllText);
    }

    [Fact]
    public void Verification_is_read_back_from_the_store_when_not_supplied()
    {
        var m = ReportBuilder.Build(fx.Rig.Store, fx.Status, null, null, EngagementFixture.Options());
        Assert.True(m.Verification.LoadedFromStore);
        Assert.Equal(M.Totals, m.Totals);
        Assert.Equal(M.Folders.Select(f => (f.SetId, f.SourcePath, f.Migrated)), m.Folders.Select(f => (f.SetId, f.SourcePath, f.Migrated)));
    }

    [Fact]
    public void Model_and_all_formats_are_deterministic_for_a_fixed_clock()
    {
        var again = ReportBuilder.Build(fx.Rig.Store, fx.Status, fx.Verification, null, EngagementFixture.Options());
        Assert.Equal(JsonReportWriter.ToJson(M), JsonReportWriter.ToJson(again));
        Assert.Equal(PdfReportWriter.ToBytes(M), PdfReportWriter.ToBytes(again));
        Assert.Equal(CsvReportWriter.ToBytes(M), CsvReportWriter.ToBytes(again));
    }

    [Fact]
    public void No_format_contains_subjects_or_message_ids()
    {
        var pdf = new PdfInspector(PdfReportWriter.ToBytes(M)).AllText;
        var texts = new[] { JsonReportWriter.ToJson(M), Encoding.UTF8.GetString(CsvReportWriter.ToBytes(M)), pdf };
        var messageIds = fx.Rig.Store.Db.Query("SELECT message_id FROM tracked_item WHERE message_id IS NOT NULL", r => r.S(0));
        Assert.Equal(13, messageIds.Count);
        foreach (var text in texts)
        {
            foreach (var subject in EngagementFixture.Subjects) Assert.DoesNotContain(subject, text, StringComparison.OrdinalIgnoreCase);
            foreach (var id in messageIds) Assert.DoesNotContain(id.Trim('<', '>'), text, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain(EngagementFixture.DuplicateMessageId, text);
            Assert.DoesNotContain("synthetic-", text);
            Assert.DoesNotContain("Synthetic body", text);
        }
    }

    [Fact]
    public void Free_text_never_carries_a_message_id_or_the_items_subject()
    {
        var store = fx.Rig.Store;
        var item = store.Db.QueryOne("SELECT id, message_id FROM tracked_item WHERE message_id IS NOT NULL ORDER BY id LIMIT 1", r => new { Id = r.L(0), MessageId = r.S(1) })!;
        store.Db.Exec("UPDATE tracked_item SET subject='Private subject PS-1' WHERE id=?", item.Id);
        try
        {
            store.RaiseIssue(IssueSeverity.Warning, "connector-note", "item", $"Server refused <{item.MessageId}> 'Private subject PS-1' and also <other-id-77@host.example>", null, item.Id);
            var m = ReportBuilder.Build(store, fx.Rig.Engine.Status(), fx.Verification, null, EngagementFixture.Options());
            var json = JsonReportWriter.ToJson(m);
            Assert.Contains("connector-note", json);
            Assert.DoesNotContain("Private subject", json);
            Assert.DoesNotContain(item.MessageId, json);
            Assert.DoesNotContain("other-id-77", json);
        }
        finally
        {
            store.ResolveIssues("connector-note", "item");
            store.Db.Exec("UPDATE tracked_item SET subject=NULL WHERE id=?", item.Id);
        }
    }

    // ---- JSON --------------------------------------------------------------------------------------------

    [Fact]
    public void Json_round_trips_with_stable_camel_case_names_and_a_schema_version()
    {
        var json = JsonReportWriter.ToJson(M);
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        Assert.Equal(1, root.GetProperty("schemaVersion").GetInt32());
        Assert.Equal("SnelsonServer MailBridge", root.GetProperty("product").GetString());
        Assert.Equal("NotReady", root.GetProperty("readiness").GetString());
        Assert.Equal("Not ready", root.GetProperty("readinessText").GetString());
        Assert.Equal("2026-03-02T09:04:35+00:00", root.GetProperty("generatedAtUtc").GetString());
        Assert.Equal("2026-03-02T04:04:35-05:00", root.GetProperty("generatedAtLocal").GetString());
        Assert.Equal(10, root.GetProperty("totals").GetProperty("migrated").GetInt64());
        Assert.Equal(1, root.GetProperty("totals").GetProperty("movesPerformed").GetInt64());
        Assert.Equal("Standard", root.GetProperty("verification").GetProperty("level").GetString());
        Assert.Equal(EngagementFixture.AckReason, root.GetProperty("acceptedExceptions")[0].GetProperty("reason").GetString());
        var folder = root.GetProperty("folders")[0];
        foreach (var name in new[] { "sourceAccount", "sourcePath", "targetMailbox", "targetPath", "sourcePresent", "migrated", "matchedExisting", "missing", "pending", "failed",
                     "excluded", "unverified", "staleLocation", "destinationChanged", "extraOwnedRetained", "deepChecked", "deepMismatch", "bytes", "lastCompleteScanUtc", "discrepancies" })
            Assert.True(folder.TryGetProperty(name, out _), name);
        AssertCamelCase(root);

        Assert.Contains("\n  \"schemaVersion\": 1,", json);          // indented
        var back = JsonReportWriter.Read(json);
        Assert.Equal(json, JsonReportWriter.ToJson(back));
        Assert.Equal(M.Totals, back.Totals);
        Assert.Equal(M.Folders.Count, back.Folders.Count);
        Assert.Throws<FormatException>(() => JsonReportWriter.Read(json.Replace("\"schemaVersion\": 1", "\"schemaVersion\": 99")));

        using var ms = new MemoryStream();
        JsonReportWriter.Write(M, ms);
        Assert.Equal((byte)'{', ms.ToArray()[0]);                       // no BOM
    }

    private static void AssertCamelCase(JsonElement e)
    {
        if (e.ValueKind == JsonValueKind.Object)
            foreach (var p in e.EnumerateObject())
            {
                Assert.Matches("^[a-z][A-Za-z0-9]*$", p.Name);
                AssertCamelCase(p.Value);
            }
        else if (e.ValueKind == JsonValueKind.Array)
            foreach (var x in e.EnumerateArray()) AssertCamelCase(x);
    }

    // ---- redaction ---------------------------------------------------------------------------------------

    [Fact]
    public void Redaction_removes_every_address_deep_folder_name_device_and_user_from_all_formats()
    {
        var r = fx.Redacted;
        Assert.True(r.Redacted);
        var json = JsonReportWriter.ToJson(r);
        var csv = Encoding.UTF8.GetString(CsvReportWriter.ToBytes(r));
        var inspector = new PdfInspector(PdfReportWriter.ToBytes(r));
        // The PDF wraps text, so search it both line by line and with line breaks removed.
        var pdf = inspector.AllText + "\n" + inspector.AllText.Replace("\n", "") + "\n" + inspector.AllText.Replace("\n", " ");
        var forbidden = EngagementFixture.Addresses.Concat(EngagementFixture.DeepFolderNames).Append(EngagementFixture.Device).Append(EngagementFixture.WindowsUser).ToList();

        foreach (var (name, text) in new[] { ("json", json), ("csv", csv), ("pdf", pdf) })
        {
            foreach (var secret in forbidden)
                Assert.False(text.Contains(secret, StringComparison.OrdinalIgnoreCase), $"'{secret}' survived redaction in the {name} report");
            Assert.DoesNotMatch(@"(?i)\b(sales|accounts|finance)@", text);
            if (name == "csv") continue;
            Assert.Contains("Harbour & Vale Ltd", text);                  // customer and engineer names are kept
            Assert.Contains("Priya Nair", text);
        }
        Assert.Contains("REDACTED COPY", inspector.AllText);

        // The unredacted report does contain them: the check above is not vacuous.
        var fullJson = JsonReportWriter.ToJson(fx.Full);
        var fullPdf = new PdfInspector(PdfReportWriter.ToBytes(fx.Full)).AllText.Replace("\n", " ");
        var fullCsv = Encoding.UTF8.GetString(CsvReportWriter.ToBytes(fx.Full));
        foreach (var secret in forbidden)
        {
            Assert.Contains(secret, fullJson);
            Assert.Contains(secret, fullPdf);
        }
        foreach (var secret in EngagementFixture.Addresses.Concat(EngagementFixture.DeepFolderNames)) Assert.Contains(secret, fullCsv);
    }

    [Fact]
    public void Redaction_keeps_domains_and_first_segments_and_uses_stable_tokens()
    {
        var r = fx.Redacted;
        var abc = r.Folders.Single(f => f.SetId == "sales" && f.Migrated == 0 && f.DestinationChanged == 1);
        Assert.Matches(@"^user-[0-9a-f]{8}@old\.example$", abc.SourceAccount);
        Assert.Matches(@"^user-[0-9a-f]{8}@new\.example$", abc.TargetMailbox);
        Assert.Matches(@"^Customers/Folder-[0-9A-F]{8}$", abc.SourcePath);
        Assert.Matches(@"^Customers/Folder-[0-9A-F]{8}$", abc.TargetPath);
        Assert.Contains(r.Folders, f => f.SourcePath == "Inbox" && f.TargetPath == "INBOX");      // first segments are kept
        Assert.Matches(@"^Legacy Accounts/Folder-[0-9A-F]{8}/Folder-[0-9A-F]{8}$", r.Folders.Single(f => f.SourcePath.StartsWith("Archive/")).TargetPath);
        Assert.Matches(@"^Device-[0-9A-F]{8}$", r.DeviceName);
        Assert.Matches(@"^User-[0-9A-F]{8}$", r.WindowsUser);
        Assert.Equal(r.WindowsUser, Assert.Single(r.AcceptedExceptions).AcknowledgedBy);            // same person, same token

        // Distinct inputs stay distinct, equal inputs stay equal, and the numbers are untouched.
        Assert.Equal(4, r.Sources.Concat(r.Targets).Select(a => a.Address).Distinct().Count());
        Assert.Equal(fx.Full.Folders.Count, r.Folders.Select(f => (f.SetId, f.SourceAccount, f.SourcePath)).Distinct().Count());
        Assert.Equal(abc.SourceAccount, r.Sources.Single(a => a.Kind == "Outlook").Address);
        Assert.Equal(fx.Full.Totals, r.Totals);

        // Free text: the conflict summary named the deep folder; it now names its token.
        var conflict = Assert.Single(r.Conflicts.Items);
        Assert.Contains("Customers/Folder-", conflict.Summary);
        Assert.Equal(abc.SourcePath, conflict.SourceFolder);

        // Stable: a second redacted report from the same database uses the same tokens.
        var again = ReportBuilder.Build(fx.Rig.Store, fx.Status, fx.Verification, null, EngagementFixture.Options(redact: true));
        Assert.Equal(JsonReportWriter.ToJson(r), JsonReportWriter.ToJson(again));
    }

    [Fact]
    public void Redactor_masks_addresses_and_paths_in_free_text()
    {
        var r = new Redactor(true, "key");
        r.AddLiteral("Projects/Secret Merger", r.Path("Projects/Secret Merger"));
        var text = r.Text("Could not open 'Projects/Secret Merger' for Jane.Doe+x@contoso.example (see <abc123@mail.contoso.example>)");
        Assert.DoesNotContain("Secret Merger", text);
        Assert.DoesNotContain("Jane.Doe", text);
        Assert.DoesNotContain("abc123", text);
        Assert.Contains("@contoso.example", text);
        Assert.Contains("Projects/Folder-", text);
        Assert.Equal(r.Address("A@B.example"), r.Address("a@b.EXAMPLE"));
        Assert.NotEqual(new Redactor(true, "other").Address("a@b.example"), r.Address("a@b.example"));

        var off = new Redactor(false, "key");
        Assert.Equal("a@b.example in Projects/Secret Merger", off.Text("a@b.example in Projects/Secret Merger"));
        Assert.Equal("see [message id removed]", off.Text("see <abc123@mail.contoso.example>"));   // message ids go regardless
    }

    // ---- readiness states and gaps -------------------------------------------------------------------------

    [Fact]
    public async Task Acknowledged_failure_gives_ready_with_exceptions_and_is_reported_as_a_shortfall()
    {
        await using var rig = new Rig();
        rig.Store.Job = new JobDetails { Customer = "Small Co" };
        var src = rig.AddSource("info@old.example");
        rig.AddMailbox("info@new.example");
        rig.Store.Save(rig.Store.TargetMailbox("info@new.example")! with { Settings = new(StringComparer.OrdinalIgnoreCase) { ["maxMessageBytes"] = "8000" } });
        rig.AddSet("info");
        src.Folder("Inbox");
        rig.Map("info", "info@old.example", "Inbox", "info@new.example", "INBOX");
        src.Deliver("Inbox", Mime.Build("Small one"));
        src.Deliver("Inbox", Mime.Build("Huge one", body: new string('y', 30000)));
        await rig.SyncAsync();

        var before = ReportBuilder.Build(rig.Store, rig.Engine.Status(), await rig.Engine.VerifyAsync(VerifyLevel.Standard, CancellationToken.None), null);
        Assert.Equal(ReadinessState.NotReady, before.Readiness);
        Assert.Single(before.OpenIssues);

        rig.Store.AcknowledgeIssue(rig.Store.Issues().Single().Id, "Too large; customer keeps the original", "engineer");
        var verification = await rig.Engine.VerifyAsync(VerifyLevel.Standard, CancellationToken.None);
        var m = ReportBuilder.Build(rig.Store, rig.Engine.Status(), verification, null);

        Assert.Equal(ReadinessState.ReadyWithAcknowledgedExceptions, m.Readiness);
        Assert.Equal("Ready with acknowledged exceptions", m.ReadinessText);
        Assert.NotEmpty(m.ReadinessReasons);
        Assert.Equal((1L, 1L), (m.Totals.Migrated, m.Totals.FailedItems));      // the failure stays a failure
        Assert.False(m.Verification.Clean);
        Assert.True(Assert.Single(m.AcceptedExceptions).FailedItem);
        Assert.Empty(m.OpenIssues);

        var pdf = new PdfInspector(PdfReportWriter.ToBytes(m)).AllText.Replace("\n", " ");
        Assert.Contains("CUTOVER READINESS: READY WITH ACKNOWLEDGED EXCEPTIONS", pdf);
        Assert.Contains("Item NOT migrated", pdf);
        Assert.Contains("Too large; customer keeps the original", pdf);
        Assert.Contains("Accepted exception (not a success)", pdf);
        Assert.Equal("MailBridge-Report-Small-Co-" + m.GeneratedAtLocal.ToString("yyyyMMdd-HHmmss"), ReportExporter.FileStem(m));
    }

    [Fact]
    public async Task Clean_migration_is_ready_and_a_monitoring_gap_is_stated_explicitly()
    {
        await using var rig = new Rig();
        var src = rig.AddSource("info@old.example");
        rig.AddMailbox("info@new.example");
        rig.AddSet("info");
        src.Folder("Inbox");
        rig.Map("info", "info@old.example", "Inbox", "info@new.example", "INBOX");
        src.Deliver("Inbox", Mime.Build("Only one"));
        await rig.SyncAsync();
        rig.Time.AdvanceSeconds(5);
        var verification = await rig.Engine.VerifyAsync(VerifyLevel.Standard, CancellationToken.None);
        var cutover = new CutoverReport("Ready", [], verification.Started, verification.Finished, false, 0, verification);

        var ready = ReportBuilder.Build(rig.Store, rig.Engine.Status(), null, cutover);
        Assert.Equal(ReadinessState.Ready, ready.Readiness);
        Assert.Equal("Ready", rig.Engine.Status().CutoverReadiness);
        Assert.Empty(ready.ReadinessReasons);
        Assert.Equal(verification.Finished, ready.Verification.CutoverVerifiedUtc);
        Assert.Equal(0, ready.Verification.LateArrivals);
        Assert.False(ready.Verification.UnresolvedGap);
        Assert.Contains("CUTOVER READINESS: READY", new PdfInspector(PdfReportWriter.ToBytes(ready)).AllText);

        // The agent was off for an hour after the last complete scan.
        var from = rig.Time.GetUtcNow().AddMinutes(10);
        var to = from.AddHours(1);
        rig.Store.SetMeta("monitoringGap", $"{from.ToUnixTimeMilliseconds()}|{to.ToUnixTimeMilliseconds()}");
        rig.Time.Advance(TimeSpan.FromMinutes(75));
        var status = rig.Engine.Status();
        Assert.Equal(from, status.MonitoringGapFrom);
        var gap = ReportBuilder.Build(rig.Store, status, verification, null);
        Assert.Equal((from, to), (gap.Verification.MonitoringGapFromUtc!.Value, gap.Verification.MonitoringGapToUtc!.Value));
        Assert.Equal(1, gap.Verification.FoldersNotRescannedSinceGap);
        Assert.True(gap.Verification.UnresolvedGap);
        Assert.Contains(gap.Verification.Statements, s => s.StartsWith("Unresolved gap: 1 monitored folder"));
        Assert.Contains(gap.Verification.Statements, s => s.Contains("Monitoring was not running between"));
        var text = new PdfInspector(PdfReportWriter.ToBytes(gap)).AllText.Replace("\n", " ");
        Assert.Contains("Unresolved gap: 1 monitored folder", text);

        // Once the folder has been scanned again the gap is closed.
        await rig.SyncAsync();
        var closed = ReportBuilder.Build(rig.Store, rig.Engine.Status(), await rig.Engine.VerifyAsync(VerifyLevel.Standard, CancellationToken.None), null);
        Assert.Equal(0, closed.Verification.FoldersNotRescannedSinceGap);
        // The engine removes the gap record once every monitored folder has been listed again (the activity log keeps it).
        Assert.Null(closed.Verification.MonitoringGapFromUtc);
        Assert.DoesNotContain(closed.Verification.Statements, s => s.Contains("Unresolved gap"));
    }

    [Fact]
    public void Unknown_readiness_is_never_shown_as_ready()
    {
        var m = ReportBuilder.Build(fx.Rig.Store, fx.Status with { CutoverReadiness = "Splendid", CutoverReasons = [] }, fx.Verification, null, EngagementFixture.Options());
        Assert.Equal(ReadinessState.NotReady, m.Readiness);
        Assert.NotEmpty(m.ReadinessReasons);
    }

    // ---- export ------------------------------------------------------------------------------------------

    [Fact]
    public void Export_writes_three_files_atomically_with_sanitised_names()
    {
        var dir = Path.Combine(fx.Rig.Dir, "reports", Guid.NewGuid().ToString("N"));
        var paths = ReportExporter.Export(fx.Full, dir, ReportFormats.All);
        Assert.Equal(["MailBridge-Report-HV-2026-014-20260302-040435.pdf", "MailBridge-Report-HV-2026-014-20260302-040435.csv", "MailBridge-Report-HV-2026-014-20260302-040435.json"],
            paths.Select(Path.GetFileName));
        Assert.All(paths, p => Assert.Equal(dir, Path.GetDirectoryName(p)));
        Assert.Equal(3, Directory.GetFiles(dir).Length);                  // nothing temporary is left behind
        Assert.Equal(PdfReportWriter.ToBytes(fx.Full), File.ReadAllBytes(paths[0]));
        Assert.Equal(CsvReportWriter.ToBytes(fx.Full), File.ReadAllBytes(paths[1]));
        Assert.Equal(JsonReportWriter.ToJson(fx.Full), File.ReadAllText(paths[2]));

        // Writing again replaces the files; a redacted export never overwrites the full one.
        ReportExporter.Export(fx.Full, dir, ReportFormats.Json);
        var redacted = ReportExporter.Export(fx.Redacted, dir, ReportFormats.Pdf | ReportFormats.Json);
        Assert.Equal(["MailBridge-Report-HV-2026-014-20260302-040435-redacted.pdf", "MailBridge-Report-HV-2026-014-20260302-040435-redacted.json"], redacted.Select(Path.GetFileName));
        Assert.Equal(5, Directory.GetFiles(dir).Length);
        Assert.Empty(ReportExporter.Export(fx.Full, dir, ReportFormats.None));
    }

    [Theory]
    [InlineData("HV-2026/014", "HV-2026-014")]
    [InlineData("..\\..\\Windows\\System32\\evil", "Windows-System32-evil")]
    [InlineData("../../etc/passwd", "etc-passwd")]
    [InlineData("  Müller & Söhne GmbH  ", "Muller-Sohne-GmbH")]
    [InlineData("CON", "Ref-CON")]
    [InlineData("com1", "Ref-com1")]
    [InlineData("a:b*c?d\"e<f>g|h", "a-b-c-d-e-f-g-h")]
    [InlineData("", "Unnamed")]
    [InlineData("///", "Unnamed")]
    [InlineData("請求書", "Unnamed")]
    public void File_name_parts_are_sanitised(string input, string expected) => Assert.Equal(expected, ReportExporter.SanitiseFileName(input));

    [Fact]
    public void File_name_falls_back_to_the_customer_and_is_bounded()
    {
        var m = fx.Full with { Reference = "  ", Customer = new string('x', 300) + "/y" };
        var stem = ReportExporter.FileStem(m);
        Assert.Matches(@"^MailBridge-Report-x{48}-\d{8}-\d{6}$", stem);
        Assert.Equal(-1, stem.IndexOfAny(Path.GetInvalidFileNameChars()));
    }

    [Fact]
    public async Task A_recorded_write_test_is_shown_for_its_mailbox_and_its_folder_is_redacted_like_any_other()
    {
        await using var rig = new Rig();
        rig.AddMailbox("sales@new.example");
        rig.AddMailbox("finance@new.example");
        Assert.All(ReportBuilder.Build(rig.Store, rig.Engine.Status(), null, null, EngagementFixture.Options()).Targets, t => Assert.Null(t.WriteTest));   // none run: nothing claimed

        var at = new DateTimeOffset(2026, 3, 2, 9, 30, 0, TimeSpan.Zero);
        var result = new DestinationProbeResult
        {
            FolderCreated = true, Appended = true, AppendIdentityReturned = true, FlagsPreserved = true, InternalDatePreserved = true, BytesIdentical = true, FlagsChangeable = true,
            ServerSideMove = true, TestFolderPath = "Checks/Probe Folder",
        };
        new WriteProbeRecord(at, result).Save(rig.Store, "sales@new.example");
        new WriteProbeRecord(at, result with { ServerSideMove = false, FlagsChangeable = null }).Save(rig.Store, "finance@new.example");

        var full = ReportBuilder.Build(rig.Store, rig.Engine.Status(), null, null, EngagementFixture.Options());
        var sales = full.Targets.Single(t => t.Address == "sales@new.example").WriteTest!;
        Assert.Equal("Passed 2026-03-02 09:30 UTC in 'Checks/Probe Folder': create folder yes; append yes; identity of the new message returned yes; flags kept yes; date kept yes; " +
                     "content identical yes; flags changeable yes; server-side move yes", sales);
        var finance = full.Targets.Single(t => t.Address == "finance@new.example").WriteTest!;
        Assert.StartsWith("Not passed ", finance);                                // one failed step is never a pass
        Assert.Contains("flags changeable not tested; server-side move NO", finance);
        Assert.All(full.Sources, s => Assert.Null(s.WriteTest));

        var pdf = new PdfInspector(PdfReportWriter.ToBytes(full)).AllText.Replace("\n", " ");
        Assert.Contains("Write test: Passed 2026-03-02 09:30 UTC", pdf);
        Assert.Contains("server-side move NO", pdf);
        Assert.Contains("\"writeTest\": \"Passed 2026-03-02", JsonReportWriter.ToJson(full));

        var redacted = ReportBuilder.Build(rig.Store, rig.Engine.Status(), null, null, EngagementFixture.Options(redact: true));
        var shown = redacted.Targets.First(t => t.WriteTest!.StartsWith("Passed")).WriteTest!;
        Assert.DoesNotContain("Probe Folder", shown);
        Assert.Matches(@"in 'Checks/Folder-[0-9A-F]{8}'", shown);

        // Deleting the record (the mailbox was removed) removes the claim.
        WriteProbeRecord.Delete(rig.Store, "sales@new.example");
        Assert.Null(WriteProbeRecord.Read(rig.Store, "sales@new.example"));
        Assert.NotNull(WriteProbeRecord.Read(rig.Store, "finance@new.example"));
    }

    [Fact]
    public void Reporting_assembly_has_no_network_or_third_party_dependencies()
    {
        var references = typeof(ReportBuilder).Assembly.GetReferencedAssemblies().Select(a => a.Name!).ToList();
        Assert.DoesNotContain(references, n => n.StartsWith("System.Net", StringComparison.Ordinal));
        Assert.All(references, n => Assert.True(n.StartsWith("System.", StringComparison.Ordinal) || n.StartsWith("MailBridge.", StringComparison.Ordinal) || n is "netstandard" or "mscorlib", n));
    }
}
