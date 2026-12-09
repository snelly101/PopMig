using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using MailBridge.Reporting;

namespace MailBridge.Reporting.Tests;

[Collection("engagement")]
public class CsvTests(EngagementFixture fx)
{
    private static readonly string[] NumericColumns =
    [
        "sourcePresent", "migrated", "matchedExisting", "missing", "pending", "failed", "excluded", "unverified", "staleLocation", "destinationChanged",
        "extraOwnedRetained", "awaitingDecision", "deepChecked", "deepMismatch", "bytes",
    ];

    [Fact]
    public void Csv_is_rfc4180_with_bom_and_crlf_and_carries_the_evidence()
    {
        var bytes = CsvReportWriter.ToBytes(fx.Full);
        var (header, rows) = Rfc4180.ParseReport(bytes);
        Assert.Equal(CsvReportWriter.Columns, header);
        Assert.Equal("recordType", header[0]);

        var folders = rows.Where(r => r["recordType"] == "folder").ToList();
        Assert.Equal(fx.Full.Folders.Count, folders.Count);
        foreach (var (row, f) in folders.Zip(fx.Full.Folders))
        {
            Assert.Equal(f.SourceAccount, row["sourceAccount"]);
            Assert.Equal(f.TargetMailbox, row["targetMailbox"]);
            Assert.Equal(f.SourcePresent, long.Parse(row["sourcePresent"], CultureInfo.InvariantCulture));
            Assert.Equal(f.Migrated, long.Parse(row["migrated"], CultureInfo.InvariantCulture));
            Assert.Equal(f.Bytes, long.Parse(row["bytes"], CultureInfo.InvariantCulture));
            Assert.Equal(f.Clean ? "true" : "false", row["clean"]);
            foreach (var c in NumericColumns) Assert.Matches(@"^\d+$", row[c]);            // numbers stay plain numbers
        }
        var inbox = folders.Single(r => r["set"] == "accounts" && r["sourcePath"] == "Inbox");
        Assert.Equal(("6", "5", "1"), (inbox["sourcePresent"], inbox["migrated"], inbox["failed"]));
        Assert.Matches(@"^2026-03-02T\d\d:\d\d:\d\dZ$", inbox["lastCompleteScanUtc"]);

        var total = rows.Single(r => r["recordType"] == "total");
        Assert.Equal(("13", "10", "1", "1", "1"), (total["sourcePresent"], total["migrated"], total["matchedExisting"], total["failed"], total["destinationChanged"]));
        Assert.Equal("Not ready", total["status"]);

        var conflict = rows.Single(r => r["recordType"] == "conflict");
        Assert.Equal(("DestinationChanged", "Open", "Customers/ABC Ltd"), (conflict["kind"], conflict["status"], conflict["sourcePath"]));

        var accepted = rows.Single(r => r["recordType"] == "acceptedException");
        Assert.Equal(("item-rejected", EngagementFixture.AckReason, EngagementFixture.WindowsUser), (accepted["kind"], accepted["reason"], accepted["acknowledgedBy"]));
        Assert.Equal("Accepted exception (not a success)", accepted["status"]);
        Assert.Matches(@"^2026-03-02T\d\d:\d\d:\d\dZ$", accepted["acknowledgedAtUtc"]);

        var failure = rows.Single(r => r["recordType"] == "failure");
        Assert.Equal(("1", "1"), (failure["count"], failure["acknowledgedCount"]));
    }

    private static readonly string[] ReportColumns =
    [
        "customer", "engineer", "reference", "device", "windowsUser", "generatedAtUtc", "generatedAtLocal", "productVersion", "redacted",
        "itemsTracked", "copiesCreated", "bytesCopied", "movesPerformed", "intentionalCopies", "duplicatesSkipped",
    ];

    [Fact]
    public void Csv_identifies_the_job_and_carries_moves_intentional_copies_and_duplicate_skips_like_the_pdf_and_json()
    {
        var (header, rows) = Rfc4180.ParseReport(CsvReportWriter.ToBytes(fx.Full));
        // Columns are only ever appended: the identification columns follow everything that was there before.
        Assert.Equal(ReportColumns, header.Skip(header.IndexOf("message") + 1));

        Assert.Equal("report", rows[0]["recordType"]);                                   // first data row
        var report = rows.Single(r => r["recordType"] == "report");
        Assert.Equal(("Harbour & Vale Ltd", "Priya Nair", "HV-2026/014"), (report["customer"], report["engineer"], report["reference"]));
        Assert.Equal((EngagementFixture.Device, EngagementFixture.WindowsUser), (report["device"], report["windowsUser"]));
        Assert.Equal(fx.Full.GeneratedAtUtc.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture), report["generatedAtUtc"]);
        Assert.Matches(@"^\d{4}-\d\d-\d\dT\d\d:\d\d:\d\d-05:00$", report["generatedAtLocal"]);   // local time with its explicit offset
        Assert.Equal(fx.Full.GeneratedAtUtc, DateTimeOffset.Parse(report["generatedAtLocal"], CultureInfo.InvariantCulture));
        Assert.Equal((fx.Full.Version, "false", "Not ready"), (report["productVersion"], report["redacted"], report["status"]));

        // The scenario made exactly one move, one intentional copy and one duplicate skip; the figures are the model's.
        var t = fx.Full.Totals;
        Assert.Equal((1L, 1L, 1L), (t.MovesPerformed, t.IntentionalCopies, t.DuplicatesSkipped));
        Assert.Equal(("1", "1", "1"), (report["movesPerformed"], report["intentionalCopies"], report["duplicatesSkipped"]));
        Assert.Equal(t.ItemsTracked, long.Parse(report["itemsTracked"], CultureInfo.InvariantCulture));
        Assert.Equal(t.CopiesCreated, long.Parse(report["copiesCreated"], CultureInfo.InvariantCulture));
        Assert.Equal(t.BytesCopied, long.Parse(report["bytesCopied"], CultureInfo.InvariantCulture));
        Assert.True(t.CopiesCreated > 0 && t.BytesCopied > 0);

        // The same facts as the JSON carries.
        var json = JsonReportWriter.Read(JsonReportWriter.ToJson(fx.Full));
        Assert.Equal((json.Customer, json.Engineer, json.Reference, json.DeviceName, json.WindowsUser), (report["customer"], report["engineer"], report["reference"], report["device"], report["windowsUser"]));
        Assert.Equal(json.Totals.MovesPerformed.ToString(CultureInfo.InvariantCulture), report["movesPerformed"]);

        // Only the report row uses the identification columns.
        foreach (var row in rows.Where(r => r["recordType"] != "report"))
            foreach (var c in ReportColumns) Assert.Equal("", row[c]);
    }

    [Fact]
    public void Redacted_csv_keeps_the_job_details_and_counts_but_not_the_device_or_the_windows_user()
    {
        var (_, rows) = Rfc4180.ParseReport(CsvReportWriter.ToBytes(fx.Redacted));
        var report = rows.Single(r => r["recordType"] == "report");
        Assert.Equal(("Harbour & Vale Ltd", "Priya Nair", "HV-2026/014", "true"), (report["customer"], report["engineer"], report["reference"], report["redacted"]));
        Assert.Matches(@"^Device-[0-9A-F]{8}$", report["device"]);
        Assert.Matches(@"^User-[0-9A-F]{8}$", report["windowsUser"]);
        var full = Rfc4180.ParseReport(CsvReportWriter.ToBytes(fx.Full)).Rows.Single(r => r["recordType"] == "report");
        foreach (var c in new[] { "itemsTracked", "copiesCreated", "bytesCopied", "movesPerformed", "intentionalCopies", "duplicatesSkipped", "generatedAtUtc" })
            Assert.Equal(full[c], report[c]);
        var text = Encoding.UTF8.GetString(CsvReportWriter.ToBytes(fx.Redacted));
        Assert.DoesNotContain(EngagementFixture.Device, text);
        Assert.DoesNotContain(EngagementFixture.WindowsUser, text);
    }

    [Fact]
    public void A_folder_named_like_a_formula_is_neutralised_in_the_real_report()
    {
        var (_, rows) = Rfc4180.ParseReport(CsvReportWriter.ToBytes(fx.Full));
        var row = rows.Single(r => r["sourcePath"].Contains("SUM"));
        Assert.Equal("'=SUM(1+1)", row["sourcePath"]);
        Assert.Equal("'+Imported", row["targetPath"]);
        AssertNoFormulaCells(rows);
    }

    [Theory]
    [InlineData("=1+1", "'=1+1")]
    [InlineData("+1+1", "'+1+1")]
    [InlineData("-1+1", "'-1+1")]
    [InlineData("@SUM(A1:A2)", "'@SUM(A1:A2)")]
    [InlineData("\t=1+1", "'\t=1+1")]
    [InlineData("\tplain after tab", "'\tplain after tab")]
    [InlineData("   =1+1", "'   =1+1")]
    [InlineData(" padded ", "\" padded \"")]
    [InlineData("\u00A0\u00A0@cmd", "'\u00A0\u00A0@cmd")]
    [InlineData("-42", "'-42")]
    [InlineData("=HYPERLINK(\"http://evil.example\",\"x\")", "\"'=HYPERLINK(\"\"http://evil.example\"\",\"\"x\"\")\"")]
    [InlineData("\r=1+1", "\"'\r=1+1\"")]
    [InlineData("\n=1+1", "\"'\n=1+1\"")]
    [InlineData("plain text", "plain text")]
    [InlineData("a-b=c+d@e", "a-b=c+d@e")]
    [InlineData("2026-03-02T09:00:00Z", "2026-03-02T09:00:00Z")]
    [InlineData("12", "12")]
    [InlineData("", "")]
    [InlineData("comma, here", "\"comma, here\"")]
    [InlineData("say \"hi\"", "\"say \"\"hi\"\"\"")]
    [InlineData("two\r\nlines", "\"two\r\nlines\"")]
    public void Text_cells_are_neutralised_then_quoted(string input, string expected) => Assert.Equal(expected, CsvReportWriter.FormatText(input));

    [Fact]
    public void Numbers_the_report_generates_stay_numeric_even_when_negative()
    {
        Assert.Equal("-42", CsvReportWriter.FormatNumber(-42));
        Assert.Equal("-42", CsvCell.Number(-42).Format());
        Assert.Equal("'-42", CsvCell.Text("-42").Format());                 // the same characters as text are not trusted

        using var ms = new MemoryStream();
        CsvReportWriter.WriteRows(ms, [["name", "delta"], [CsvCell.Text("-7"), CsvCell.Number(-7)], [CsvCell.Text("=A1"), CsvCell.Number(long.MinValue)], ["ok", 0]]);
        var bytes = ms.ToArray();
        Assert.Equal(new byte[] { 0xEF, 0xBB, 0xBF }, bytes[..3]);
        var text = Encoding.UTF8.GetString(bytes, 3, bytes.Length - 3);
        Assert.Equal("name,delta\r\n'-7,-7\r\n'=A1,-9223372036854775808\r\nok,0\r\n", text);
        var rows = Rfc4180.Parse(text);
        Assert.Equal(-7, long.Parse(rows[1][1], CultureInfo.InvariantCulture));
        Assert.Equal("'-7", rows[1][0]);
    }

    [Fact]
    public void Hostile_values_anywhere_in_the_model_cannot_become_formulas_and_still_parse()
    {
        string[] attacks = ["=cmd|' /C calc'!A0", "+1+1", "-2+3", "@SUM(1)", "\t=1+1", "\r=1+1", "  =1+1", "=1,2\r\n\"q\""];
        var f = fx.Full.Folders[0];
        var model = fx.Full with
        {
            Folders = attacks.Select((a, i) => f with
            {
                SetName = a, SourceAccount = a, SourcePath = a, TargetMailbox = a, TargetPath = a, Policy = a, Scope = a,
                Discrepancies = [a, "second"], Bytes = i,
            }).ToList(),
            Conflicts = fx.Full.Conflicts with { Items = attacks.Select(a => fx.Full.Conflicts.Items[0] with { Set = a, SourceFolder = a, Summary = a, Reason = a, Kind = a }).ToList() },
            AcceptedExceptions = attacks.Select(a => fx.Full.AcceptedExceptions[0] with { Code = a, Reason = a, Message = a, AcknowledgedBy = a, SourceFolder = a, Severity = a }).ToList(),
            OpenIssues = attacks.Select(a => new IssueGroup { Code = a, Severity = a, ExampleMessage = a, Count = 1, Occurrences = 2 }).ToList(),
            Failures = attacks.Select(a => new FailureGroup(a, a, 1, 0)).ToList(),
            ReadinessText = "=Ready",
            Customer = "=cmd|' /C calc'!A0", Engineer = "+Priya", Reference = "-HV,\"14\"", DeviceName = "@WS-07", WindowsUser = "\t=j.mason", Version = "=0.1.0",
        };
        var (_, rows) = Rfc4180.ParseReport(CsvReportWriter.ToBytes(model));
        Assert.Equal(attacks.Length * 5 + 2, rows.Count);                 // five record types per attack, plus the report row and the total row
        AssertNoFormulaCells(rows);
        // Job details typed by a person are text like any other: neutralised, and intact behind the apostrophe.
        var report = rows.Single(r => r["recordType"] == "report");
        Assert.Equal(("'=cmd|' /C calc'!A0", "'+Priya", "'-HV,\"14\"", "'@WS-07", "'\t=j.mason", "'=0.1.0"),
            (report["customer"], report["engineer"], report["reference"], report["device"], report["windowsUser"], report["productVersion"]));
        foreach (var c in new[] { "itemsTracked", "copiesCreated", "bytesCopied", "movesPerformed", "intentionalCopies", "duplicatesSkipped" }) Assert.Matches(@"^\d+$", report[c]);
        // Values survive intact behind the apostrophe, including commas, quotes and line breaks.
        Assert.Contains(rows, r => r["sourcePath"] == "'=1,2\r\n\"q\"");
        Assert.Contains(rows, r => r["reason"] == "'\t=1+1");
        Assert.Contains(rows, r => r["sourcePath"] == "'  =1+1");
        foreach (var row in rows.Where(r => r["recordType"] == "folder"))
            foreach (var c in NumericColumns) Assert.Matches(@"^\d+$", row[c]);
    }

    private static void AssertNoFormulaCells(List<Dictionary<string, string>> rows)
    {
        foreach (var row in rows)
            foreach (var (column, value) in row)
            {
                if (value.Length == 0) continue;
                if (Regex.IsMatch(value, @"^-?\d+$")) continue;                // a number the report generated
                Assert.False(value[0] is '\t' or '\r', $"{column}: starts with a control character");
                var first = value.TrimStart()[0];
                Assert.False(first is '=' or '+' or '-' or '@', $"{column}: '{value}' would be read as a formula");
            }
    }
}

[Collection("engagement")]
public class PdfTests(EngagementFixture fx)
{
    private static ReportModel WithManyFolders(ReportModel model, int count)
    {
        var template = model.Folders[0];
        var folders = Enumerable.Range(0, count).Select(i => template with
        {
            SourcePath = i % 7 == 0
                ? $"Archive/Projects and Tenders/{2000 + i} Regional Framework Agreement Correspondence/Sub-contractor Queries and Clarifications/Batch {i:D4}"
                : $"Archive/Client {i:D4}",
            TargetPath = $"Legacy/Archive/Client {i:D4}",
            SourcePresent = i, Migrated = i, Bytes = i * 1500L,
            Discrepancies = i % 50 == 3 ? ["2 in-scope message(s) have no destination copy and nothing queued."] : [],
        }).ToList();
        return model with { Folders = folders };
    }

    [Fact]
    public void Pdf_is_structurally_valid_and_contains_every_section()
    {
        var bytes = PdfReportWriter.ToBytes(fx.Full);
        var pdf = new PdfInspector(bytes);     // header, %%EOF, xref offsets, /Count, /Length, fonts, A4
        Assert.True(pdf.DeclaredPageCount >= 3);

        var text = pdf.AllText;
        foreach (var section in new[] { "Summary", "Readiness and reasons", "Accounts", "Mappings and coverage", "Per-folder evidence", "Moves, copies and duplicates",
                     "Failures and conflicts", "Accepted exceptions", "Method notes" })
            Assert.Contains(section + "\n", text);
        Assert.Contains("CUTOVER READINESS: NOT READY", text);       // the state is in words, not only in colour
        Assert.Contains("Harbour & Vale Ltd", text);
        Assert.Contains("Priya Nair", text);
        Assert.Contains("HV-2026/014", text);
        Assert.Contains(EngagementFixture.AckReason[..40], text.Replace("\n", " "));
        Assert.Contains("MailBridge never deletes.", text.Replace("\n", " "));
        Assert.Contains("per tracked occurrence", text.Replace("\n", " "));
        Assert.Contains("Unrelated mail", text.Replace("\n", " "));
        Assert.Contains("-05:00", text);                              // local time with explicit offset

        // Every page: title band, subtitle, footer with page n of m, timestamp and reference.
        for (var i = 0; i < pdf.PageTexts.Count; i++)
        {
            var page = pdf.PageTexts[i];
            Assert.StartsWith("SnelsonServer MailBridge\nMicrosoft 365 Email Migration\n", page);
            Assert.Contains($"Page {i + 1} of {pdf.PageTexts.Count}\n", page);
            Assert.Contains($"Generated {fx.Full.GeneratedAtUtc:yyyy-MM-dd HH:mm:ss} UTC\n", page);
            Assert.Contains("Reference: HV-2026/014\n", page);
        }
    }

    [Fact]
    public void Pdf_uses_the_brand_colours_and_a_state_coloured_banner()
    {
        var content = Encoding.ASCII.GetString(new PdfInspector(PdfReportWriter.ToBytes(fx.Full, new PdfOptions { Compress = false })).Stream(7));
        Assert.StartsWith("0.043 0.122 0.227 rg\n0 785.89 595.28 56 re f\n", content);     // navy #0B1F3A band across the top
        Assert.Contains("0.118 0.42 1 rg\n0 782.89 595.28 3 re f\n", content);                // electric blue #1E6BFF rule
        Assert.Contains("BT 1 1 1 rg /F2 16 Tf 40 814.89 Td (SnelsonServer MailBridge) Tj ET", content);   // white bold title
        Assert.Contains("0.702 0.149 0.118 rg", content);                                      // red banner for Not ready

        string Banner(ReadinessState s) => Encoding.ASCII.GetString(new PdfInspector(PdfReportWriter.ToBytes(
            fx.Full with { Readiness = s, ReadinessText = ReportBuilder.ReadinessText(s) }, new PdfOptions { Compress = false })).Stream(7));
        var ready = Banner(ReadinessState.Ready);
        Assert.Contains("0.106 0.478 0.239 rg", ready);                                        // green
        Assert.Contains("(CUTOVER READINESS: READY) Tj", ready);
        var amber = Banner(ReadinessState.ReadyWithAcknowledgedExceptions);
        Assert.Contains("0.659 0.373 0 rg", amber);
        Assert.Contains("(CUTOVER READINESS: READY WITH ACKNOWLEDGED EXCEPTIONS) Tj", amber);
    }

    [Fact]
    public void Compression_is_optional_and_does_not_change_the_content()
    {
        var packed = PdfReportWriter.ToBytes(fx.Full);
        var plain = PdfReportWriter.ToBytes(fx.Full, new PdfOptions { Compress = false });
        Assert.True(packed.Length < plain.Length);
        Assert.Contains("/Filter /FlateDecode", Encoding.Latin1.GetString(packed));
        Assert.DoesNotContain("/FlateDecode", Encoding.Latin1.GetString(plain));
        Assert.Equal(new PdfInspector(plain).PageTexts, new PdfInspector(packed).PageTexts);
    }

    [Fact]
    public void Many_folders_paginate_with_repeated_headers_and_long_names_wrap()
    {
        var few = new PdfInspector(PdfReportWriter.ToBytes(WithManyFolders(fx.Full, 5)));
        var many = new PdfInspector(PdfReportWriter.ToBytes(WithManyFolders(fx.Full, 300)));
        Assert.True(many.DeclaredPageCount >= few.DeclaredPageCount + 8, $"{few.DeclaredPageCount} -> {many.DeclaredPageCount} pages");
        Assert.Equal(many.DeclaredPageCount, many.PageTexts.Count);

        // Every folder is there, in order, and nothing was dropped at a page break.
        var all = many.AllText;
        for (var i = 0; i < 300; i++)
            if (i % 7 != 0) Assert.Contains($"Archive/Client {i:D4}\n", all);
        Assert.True(all.IndexOf("Client 0001\n", StringComparison.Ordinal) < all.IndexOf("Client 0299\n", StringComparison.Ordinal));
        Assert.Contains("Total for 300 folder(s)\n", all);

        // The table header is repeated on each page the folder table occupies.
        var tablePages = many.PageTexts.Where(p => p.Contains("Legacy/Archive/Client")).ToList();
        Assert.True(tablePages.Count >= 9);
        Assert.All(tablePages, p => Assert.Contains("Source folder -> destination\nPresent\nMigr.\nMatch\n", p));
        Assert.All(many.PageTexts, p => Assert.Matches(@"Page \d+ of " + many.DeclaredPageCount + "\n", p));

        // The long path is wrapped over several lines inside its column, not cut off.
        Assert.Contains("Sub-contractor Queries and Clarifications/Batch 0007", all.Replace("\n", " ").Replace("/ ", "/"));
        var content = Encoding.ASCII.GetString(new PdfInspector(PdfReportWriter.ToBytes(WithManyFolders(fx.Full, 300), new PdfOptions { Compress = false })).Stream(7 + 2 * (many.PageTexts.IndexOf(tablePages[1]))));
        AssertTextStaysOnThePage(content);
    }

    /// <summary>No text may start left of the margin or run past the right margin, measured with independent arithmetic on the AFM widths.</summary>
    private static void AssertTextStaysOnThePage(string content)
    {
        var n = 0;
        foreach (Match m in Regex.Matches(content, @"/F([12]) ([\d.]+) Tf ([\d.]+) ([\d.]+) Td \(((?:\\.|[^\\()])*)\) Tj"))
        {
            var bold = m.Groups[1].Value == "2";
            var size = double.Parse(m.Groups[2].Value, CultureInfo.InvariantCulture);
            var x = double.Parse(m.Groups[3].Value, CultureInfo.InvariantCulture);
            var y = double.Parse(m.Groups[4].Value, CultureInfo.InvariantCulture);
            var text = PdfInspector.ExtractText(m.Value).TrimEnd('\n');
            var width = text.Sum(c => PdfText.GlyphWidth((byte)c, bold)) * size / 1000.0;
            Assert.True(x >= 39.9, $"'{text}' starts at {x}");
            Assert.True(x + width <= 555.4, $"'{text}' ends at {x + width}");
            Assert.InRange(y, 30, 830);
            n++;
        }
        Assert.True(n > 50);
    }

    [Fact]
    public void Unbreakable_over_long_tokens_are_truncated_with_an_ellipsis()
    {
        var token = new string('W', 400);
        var model = fx.Full with { Folders = [fx.Full.Folders[0] with { SourcePath = token, TargetPath = "x" }] };
        var pdf = new PdfInspector(PdfReportWriter.ToBytes(model));
        var line = pdf.AllText.Split('\n').Single(l => l.Contains("WWWWWWWW"));
        Assert.EndsWith("\u0085", line);                          // WinAnsi ellipsis
        Assert.True(line.Length < 60);
        AssertTextStaysOnThePage(Encoding.ASCII.GetString(new PdfInspector(PdfReportWriter.ToBytes(model, new PdfOptions { Compress = false })).Stream(7)));

        Assert.Equal("WWW\u2026", PdfText.Truncate("WWWWWWWWWW", PdfText.Width("WWW\u2026", false, 10) + 0.01, false, 10));
        Assert.Equal("short", PdfText.Truncate("short", 500, false, 10));
        var wrapped = PdfText.Wrap("alpha beta gamma delta epsilon zeta eta theta", 60, false, 10);
        Assert.True(wrapped.Count > 2);
        Assert.All(wrapped, l => Assert.True(PdfText.Width(l, false, 10) <= 60));
        Assert.Equal("alpha beta gamma delta epsilon zeta eta theta", string.Join(" ", wrapped));
        var capped = PdfText.Wrap("alpha beta gamma delta epsilon zeta eta theta", 60, false, 10, 2);
        Assert.Equal(2, capped.Count);
        Assert.EndsWith("\u2026", capped[1]);
        Assert.True(PdfText.Width(capped[1], false, 10) <= 60);
    }

    [Fact]
    public void Text_outside_WinAnsi_and_pdf_special_characters_never_corrupt_the_file()
    {
        var f = fx.Full.Folders[0];
        var model = fx.Full with
        {
            Customer = "Café Ünïcode \u2014 \u201Cquoted\u201D \u20AC5 (Zürich) \\\\server\\share",
            Engineer = "\u7530\u4E2D \u592A\u90CE / Łukasz \u017B\u00F3\u0142\u0107",
            Reference = "REF-(1)\\2",
            Folders =
            [
                f with { SourcePath = "\u53D7\u4FE1\u30C8\u30EC\u30A4/\u8ACB\u6C42\u66F8", TargetPath = "Inbox/\U0001F680 Launch \U0001F469\u200D\U0001F4BB (draft) \\ back)slash((" },
                f with { SourcePath = "Unbalanced ) ( \\) \\( ((( name", TargetPath = "Tab\there\r\nnewline \u0000 nul \u001B esc" },
                f with { SourcePath = "\uD83D lone surrogate \uDE80", TargetPath = "e\u0301 combining, \u2192 arrow, \u2265 ge" },
            ],
        };
        foreach (var compress in new[] { true, false })
        {
            var bytes = PdfReportWriter.ToBytes(model, new PdfOptions { Compress = compress });
            var pdf = new PdfInspector(bytes);          // structure intact; content streams are pure ASCII
            var text = pdf.AllText.Replace("\n", " ");
            Assert.Contains("Caf\u00E9 \u00DCn\u00EFcode \u0097 \u0093quoted\u0094 \u00805 (Z\u00FCrich) \\\\server\\share", text);   // WinAnsi codes for dash, quotes, euro
            Assert.Contains("?? ?? / Lukasz Z\u00F3lc", text);                       // CJK -> ?, Polish letters transliterated
            Assert.Contains("REF-(1)\\2", text);
            Assert.Contains("????/???", text);                                       // Japanese folder name: one ? per character
            Assert.Contains("? Launch ?? (draft) \\ back)slash((", text);            // emoji -> ?, ZWJ dropped, parentheses and backslash intact
            Assert.Contains("Unbalanced ) ( \\) \\( ((( name", text);
            Assert.Contains("Tab here", text);
            Assert.Contains("e combining, -> arrow, >= ge", text);
            Assert.Contains("? lone surrogate ?", text);
            Assert.DoesNotContain(pdf.AllText, c => c < 32 && c != '\n');
        }

        // JSON and CSV keep the real characters.
        Assert.Contains("\u53D7\u4FE1\u30C8\u30EC\u30A4/\u8ACB\u6C42\u66F8", JsonReportWriter.ToJson(model));
        var (_, rows) = Rfc4180.ParseReport(CsvReportWriter.ToBytes(model));
        Assert.Contains(rows, r => r["targetPath"].Contains("\U0001F680 Launch"));
    }

    [Fact]
    public void Literal_strings_escape_parentheses_backslashes_and_non_ascii()
    {
        Assert.Equal(@"(a\(b\)c\\d)", PdfText.Literal("a(b)c\\d"));
        Assert.Equal(@"(caf\351 \200 \205)", PdfText.Literal("caf\u00E9 \u20AC \u2026"));
        Assert.Equal("(?)", PdfText.Literal("\u65E5"));                 // never an invalid byte, even if a caller skips Sanitise
        Assert.Equal("(?)", PdfText.Literal("\n"));
        Assert.Equal("Zazolc gesla jazn", PdfText.Sanitise("Za\u017C\u00F3\u0142\u0107 g\u0119\u015Bl\u0105 ja\u017A\u0144").Replace("\u00F3", "o"));
        Assert.Equal("a b", PdfText.Sanitise("a\tb"));
        Assert.Equal("", PdfText.Sanitise(null));
    }

    [Fact]
    public void Helvetica_metrics_match_the_adobe_afm_files()
    {
        // Spot checks against Helvetica.afm / Helvetica-Bold.afm (WX values).
        (char C, int Regular, int Bold)[] expected =
        [
            (' ', 278, 278), ('!', 278, 333), ('"', 355, 474), ('\'', 191, 238), ('0', 556, 556), (':', 278, 333), ('?', 556, 611), ('@', 1015, 975),
            ('A', 667, 722), ('I', 278, 278), ('J', 500, 556), ('M', 833, 833), ('W', 944, 944), ('a', 556, 556), ('b', 556, 611), ('f', 278, 333),
            ('i', 222, 278), ('m', 833, 889), ('r', 333, 389), ('t', 278, 333), ('w', 722, 778), ('z', 500, 500), ('{', 334, 389), ('|', 260, 280), ('~', 584, 584),
            ('\u20AC', 556, 556), ('\u2026', 1000, 1000), ('\u2013', 556, 556), ('\u2014', 1000, 1000), ('\u2022', 350, 350), ('\u2018', 222, 278), ('\u201C', 333, 500),
            ('\u00A3', 556, 556), ('\u00A9', 737, 737), ('\u00C6', 1000, 1000), ('\u00E9', 556, 556), ('\u00DF', 611, 611), ('\u00F8', 611, 611), ('\u00FF', 500, 556),
        ];
        foreach (var (c, regular, bold) in expected)
        {
            Assert.True(PdfText.TryEncode(c, out var code), $"U+{(int)c:X4}");
            Assert.Equal(regular, PdfText.GlyphWidth(code, false));
            Assert.Equal(bold, PdfText.GlyphWidth(code, true));
        }
        // Every code 32..255 has a width, and the digits are tabular in both faces.
        for (var code = 32; code <= 255; code++)
        {
            Assert.InRange(PdfText.GlyphWidth((byte)code, false), 191, 1015);
            Assert.InRange(PdfText.GlyphWidth((byte)code, true), 238, 1000);
        }
        Assert.Equal((667 + 611 + 556 + 278 + 556 + 611 + 611 + 667 + 556 + 389 + 556 + 556 + 389 + 278 + 833 + 556 + 278 + 278 + 722 + 389 + 278 + 611 + 611 + 556) * 16 / 1000.0, PdfText.Width("SnelsonServer MailBridge", true, 16), 6);
        Assert.Equal((722 + 556 + 222 + 222 + 556) * 12 / 1000.0, PdfText.Width("Hello", false, 12), 6);
    }

    [Fact]
    public void Pdf_passes_external_tools_when_they_are_installed()
    {
        var model = WithManyFolders(fx.Full, 120);
        var bytes = PdfReportWriter.ToBytes(model);
        var text = PdfInspector.PdfToText(bytes);
        if (text == null) return;     // pdftotext is not on this host: the structural checks above stand alone
        Assert.Contains("SnelsonServer MailBridge", text);
        Assert.Contains("Microsoft 365 Email Migration", text);
        Assert.Contains("CUTOVER READINESS: NOT READY", text);
        Assert.Contains("Harbour & Vale Ltd", text);
        Assert.Contains("Archive/Client 0119", text);
        var pages = new PdfInspector(bytes).DeclaredPageCount;
        Assert.Contains($"Page {pages} of {pages}", text);
        Assert.Equal(pages, text.Count(c => c == '\f'));         // one form feed per page
    }
}
