using System.Diagnostics;
using System.IO.Compression;
using System.Text;
using System.Text.RegularExpressions;
using MailBridge.Core;
using MailBridge.Engine;
using MailBridge.Reporting;
using MailBridge.Testing;

namespace MailBridge.Reporting.Tests;

/// <summary>
/// A realistic engagement on the synthetic rig: two sources, two mailboxes, a followed move, an intentional
/// copy, a pre-existing duplicate, an oversized item that fails and is acknowledged, and a destination copy
/// deleted by the user (an open conflict found by verification).
/// </summary>
public sealed class EngagementFixture : IAsyncLifetime
{
    public static readonly string[] Addresses = ["sales@old.example", "accounts@old.example", "sales@new.example", "finance@new.example"];
    public static readonly string[] DeepFolderNames = ["ABC Ltd", "Zephyr Holdings", "2019 Invoices", "Imported Mail"];
    public static readonly string[] Subjects =
    [
        "Quarterly figures QF-7781", "Delivery schedule DS-4410", "Renewal quote RQ-9034", "Welcome pack WP-1200",
        "Scanned contract bundle SCB-5512", "Unrelated newsletter UN-0001", "Ledger export LE-",
    ];
    public const string DuplicateMessageId = "dup-wp-1200@old.example";
    public const string Device = "WS-FRONTDESK-07";
    public const string WindowsUser = "j.mason";
    public const string AckReason = "Customer confirmed the oversized scan is held on paper and is not needed";
    public const string FormulaFolder = "=SUM(1+1)";

    public Rig Rig { get; private set; } = null!;
    public VerificationReport Verification { get; private set; } = null!;
    public EngineStatus Status { get; private set; } = null!;
    public ReportModel Full { get; private set; } = null!;
    public ReportModel Redacted { get; private set; } = null!;

    public static ReportOptions Options(bool redact = false, bool folderDetail = true) => new()
    {
        Redact = redact, IncludeFolderDetail = folderDetail, DeviceName = Device, WindowsUser = WindowsUser,
        LocalZone = TimeZoneInfo.CreateCustomTimeZone("test-minus-five", TimeSpan.FromHours(-5), "Test (UTC-05:00)", "Test"),
    };

    public async Task InitializeAsync()
    {
        var rig = Rig = new Rig();
        rig.Store.Job = new JobDetails { Customer = "Harbour & Vale Ltd", Engineer = "Priya Nair", Reference = "HV-2026/014" };
        var sales = rig.AddSource("sales@old.example", kind: SourceKind.Outlook);
        var accounts = rig.AddSource("accounts@old.example");
        var salesNew = rig.AddMailbox("sales@new.example");
        rig.AddMailbox("finance@new.example", "tenant-b");
        // The finance mailbox refuses anything over 8 kB, so one message below cannot be migrated.
        rig.Store.Save(rig.Store.TargetMailbox("finance@new.example")! with { Settings = new(StringComparer.OrdinalIgnoreCase) { ["maxMessageBytes"] = "8000" } });
        rig.AddSet("sales");
        rig.AddSet("accounts", ReplicationPolicy.CopyOnly);

        foreach (var f in new[] { "Inbox", "Customers", "Customers/ABC Ltd", "Customers/Zephyr Holdings", FormulaFolder }) sales.Folder(f);
        foreach (var f in new[] { "Inbox", "Archive", "Archive/2019 Invoices" }) accounts.Folder(f);
        rig.Map("sales", "sales@old.example", "Inbox", "sales@new.example", "INBOX");
        rig.Map("sales", "sales@old.example", "Customers", "sales@new.example", "Customers", children: true);
        rig.Map("sales", "sales@old.example", FormulaFolder, "sales@new.example", "+Imported");
        rig.Map("accounts", "accounts@old.example", "Inbox", "finance@new.example", "Legacy Accounts/Imported Mail");
        rig.Map("accounts", "accounts@old.example", "Archive", "finance@new.example", "Legacy Accounts/Archive", children: true);

        // Already in Microsoft 365 before the migration: one unrelated message and one true duplicate.
        salesNew.UserAdd("INBOX", Mime.Build("Unrelated newsletter UN-0001", messageId: "unrelated-un-0001@new.example"));
        var duplicate = Mime.Build("Welcome pack WP-1200", messageId: DuplicateMessageId);
        salesNew.UserAdd("INBOX", duplicate);
        sales.Deliver("Inbox", duplicate);

        var moved = sales.Deliver("Inbox", Mime.Build("Quarterly figures QF-7781"));
        var copied = sales.Deliver("Inbox", Mime.Build("Delivery schedule DS-4410"));
        sales.Deliver("Inbox", Mime.Build("Renewal quote RQ-9034"));
        for (var i = 0; i < 5; i++) accounts.Deliver("Inbox", Mime.Build($"Ledger export LE-{i}", to: "accounts@old.example"));
        for (var i = 5; i < 7; i++) accounts.Deliver("Archive/2019 Invoices", Mime.Build($"Ledger export LE-{i}", to: "accounts@old.example"));
        accounts.Deliver("Inbox", Mime.Build("Scanned contract bundle SCB-5512", to: "accounts@old.example", body: new string('x', 20000)));
        await rig.SyncAsync();

        sales.Move("Inbox", moved, "Customers/ABC Ltd");
        await rig.SyncAsync();
        sales.Copy(copied, "Customers/Zephyr Holdings");
        await rig.SyncAsync();
        await rig.SettleAsync();

        // The engineer accepts the oversized item as an exception.
        var rejected = rig.Store.Issues().Single(i => i.Code == "item-rejected");
        rig.Time.AdvanceSeconds(30);
        rig.Store.AcknowledgeIssue(rejected.Id, AckReason, WindowsUser);

        // Someone deletes the moved copy in Microsoft 365; verification must notice and must not repair it.
        var uid = salesNew.Folders["Customers/ABC Ltd"].Messages.Single().Uid;
        salesNew.UserDelete("Customers/ABC Ltd", uid);

        rig.Time.AdvanceSeconds(30);
        Verification = await rig.Engine.VerifyAsync(VerifyLevel.Standard, CancellationToken.None);
        Status = rig.Engine.Status();
        rig.Time.AdvanceSeconds(90);
        Full = ReportBuilder.Build(rig.Store, Status, Verification, null, Options());
        Redacted = ReportBuilder.Build(rig.Store, Status, Verification, null, Options(redact: true));
    }

    public async Task DisposeAsync() => await Rig.DisposeAsync();
}

/// <summary>A small RFC 4180 reader: comma separated, CRLF records, quoted fields with doubled quotes.</summary>
public static class Rfc4180
{
    public static List<List<string>> Parse(string text)
    {
        var records = new List<List<string>>();
        var record = new List<string>();
        var field = new StringBuilder();
        var i = 0;
        while (i < text.Length)
        {
            if (text[i] == '"')
            {
                Assert.True(field.Length == 0, "A quote may only open a field.");
                i++;
                while (true)
                {
                    Assert.True(i < text.Length, "Unterminated quoted field.");
                    if (text[i] == '"')
                    {
                        if (i + 1 < text.Length && text[i + 1] == '"') { field.Append('"'); i += 2; continue; }
                        i++;
                        break;
                    }
                    field.Append(text[i++]);
                }
                Assert.True(i == text.Length || text[i] == ',' || text[i] == '\r', "Text after a closing quote.");
                continue;
            }
            if (text[i] == ',') { record.Add(field.ToString()); field.Clear(); i++; continue; }
            if (text[i] == '\r')
            {
                Assert.True(i + 1 < text.Length && text[i + 1] == '\n', "A bare CR outside quotes is not RFC 4180.");
                record.Add(field.ToString()); field.Clear();
                records.Add(record); record = [];
                i += 2;
                continue;
            }
            Assert.True(text[i] != '\n', "A bare LF outside quotes is not RFC 4180.");
            field.Append(text[i++]);
        }
        Assert.True(field.Length == 0 && record.Count == 0, "The last record must end with CRLF.");
        return records;
    }

    public static (List<string> Header, List<Dictionary<string, string>> Rows) ParseReport(byte[] csv)
    {
        Assert.True(csv.Length > 3 && csv[0] == 0xEF && csv[1] == 0xBB && csv[2] == 0xBF, "The CSV must start with a UTF-8 BOM.");
        var records = Parse(new UTF8Encoding(false, true).GetString(csv, 3, csv.Length - 3));
        var header = records[0];
        Assert.All(records, r => Assert.Equal(header.Count, r.Count));
        return (header, records.Skip(1).Select(r => header.Zip(r).ToDictionary(p => p.First, p => p.Second)).ToList());
    }
}

/// <summary>Structural checks on a PDF file, independent of the writer under test.</summary>
public sealed class PdfInspector
{
    private readonly byte[] _bytes;
    private readonly string _latin;

    public Dictionary<int, long> Offsets { get; } = [];
    public List<string> PageTexts { get; } = [];
    public int PageObjects { get; }
    public int DeclaredPageCount { get; }
    public string AllText => string.Join("\n", PageTexts);

    public PdfInspector(byte[] bytes)
    {
        _bytes = bytes;
        _latin = Encoding.Latin1.GetString(bytes);

        Assert.StartsWith("%PDF-1.4\n", _latin);
        Assert.EndsWith("%%EOF", _latin.TrimEnd('\n', '\r'));

        // startxref points at the cross-reference table.
        var sx = Regex.Match(_latin, @"startxref\n(\d+)\n%%EOF\n?$");
        Assert.True(sx.Success, "startxref/%%EOF trailer not found");
        var xref = int.Parse(sx.Groups[1].Value);
        Assert.Equal("xref\n", _latin.Substring(xref, 5));
        var head = Regex.Match(_latin[(xref + 5)..], @"^0 (\d+)\n");
        Assert.True(head.Success, "xref subsection header not found");
        var size = int.Parse(head.Groups[1].Value);
        var pos = xref + 5 + head.Length;
        for (var n = 0; n < size; n++)
        {
            var entry = _latin.Substring(pos + n * 20, 20);   // every entry is exactly 20 bytes
            Assert.Matches(@"^\d{10} \d{5} [nf] \n$", entry);
            if (n == 0) { Assert.Equal("0000000000 65535 f \n", entry); continue; }
            Assert.Equal('n', entry[17]);
            var offset = long.Parse(entry[..10]);
            Offsets[n] = offset;
            var expected = $"{n} 0 obj\n";
            Assert.Equal(expected, _latin.Substring((int)offset, expected.Length));
        }
        var trailer = _latin[(pos + size * 20)..];
        Assert.StartsWith("trailer\n", trailer);
        Assert.Contains($"/Size {size}", trailer);
        Assert.Contains("/Root 1 0 R", trailer);
        // Every object in the file is in the table.
        Assert.Equal(size - 1, Regex.Matches(_latin, @"(?<=\n)\d+ 0 obj\n").Count);

        var objects = Offsets.OrderBy(o => o.Value).Select(o => o.Key).ToList();
        var pages = Regex.Match(Body(2), @"/Type /Pages /Kids \[([^\]]*)\] /Count (\d+)");
        Assert.True(pages.Success, "page tree not found");
        DeclaredPageCount = int.Parse(pages.Groups[2].Value);
        var kids = Regex.Matches(pages.Groups[1].Value, @"(\d+) 0 R").Select(m => int.Parse(m.Groups[1].Value)).ToList();
        PageObjects = objects.Count(o => Regex.IsMatch(Dictionary(o), @"/Type /Page\b(?!s)"));
        Assert.Equal(DeclaredPageCount, PageObjects);
        Assert.Equal(DeclaredPageCount, kids.Count);

        foreach (var kid in kids)
        {
            var dict = Dictionary(kid);
            Assert.Contains("/MediaBox [0 0 595.28 841.89]", dict);   // A4 portrait
            Assert.Contains("/Parent 2 0 R", dict);
            var contents = int.Parse(Regex.Match(dict, @"/Contents (\d+) 0 R").Groups[1].Value);
            PageTexts.Add(ExtractText(Encoding.Latin1.GetString(Stream(contents))));
        }
        foreach (var font in new[] { 3, 4 })
        {
            Assert.Contains("/Subtype /Type1", Body(font));
            Assert.Contains("/Encoding /WinAnsiEncoding", Body(font));
        }
        Assert.Contains("/BaseFont /Helvetica ", Body(3));
        Assert.Contains("/BaseFont /Helvetica-Bold ", Body(4));
    }

    private string Body(int number)
    {
        var start = (int)Offsets[number];
        var end = _latin.IndexOf("endobj", start, StringComparison.Ordinal);
        return _latin[start..end];
    }

    /// <summary>The object's dictionary only (never stream data, which may contain anything).</summary>
    private string Dictionary(int number)
    {
        var start = (int)Offsets[number];
        var stream = _latin.IndexOf(">>\nstream\n", start, StringComparison.Ordinal);
        var end = _latin.IndexOf("endobj", start, StringComparison.Ordinal);
        var next = Offsets.Values.Where(o => o > start).DefaultIfEmpty(_latin.Length).Min();
        return stream >= 0 && stream < next ? _latin[start..(stream + 2)] : _latin[start..end];
    }

    /// <summary>Decoded stream of an object, checking that /Length is exactly the stream's size.</summary>
    public byte[] Stream(int number)
    {
        var start = (int)Offsets[number];
        var m = Regex.Match(_latin[start..], @"^\d+ 0 obj\n<< /Length (\d+)( /Filter /FlateDecode)? >>\nstream\n");
        Assert.True(m.Success, $"object {number} is not a stream with a direct /Length");
        var length = int.Parse(m.Groups[1].Value);
        var data = start + m.Length;
        Assert.Equal("\nendstream\nendobj\n", _latin.Substring(data + length, 18));
        var raw = _bytes.AsSpan(data, length).ToArray();
        if (!m.Groups[2].Success) return raw;
        using var z = new ZLibStream(new MemoryStream(raw), CompressionMode.Decompress);
        using var outp = new MemoryStream();
        z.CopyTo(outp);
        return outp.ToArray();
    }

    /// <summary>Text shown by Tj operators, one line per operator, with PDF string escapes undone.</summary>
    public static string ExtractText(string content)
    {
        Assert.DoesNotContain(content, c => c > 126 || (c < 32 && c != '\n'));   // operators are pure ASCII
        var sb = new StringBuilder();
        foreach (Match m in Regex.Matches(content, @"\(((?:\\.|[^\\()])*)\) Tj"))
        {
            var s = m.Groups[1].Value;
            for (var i = 0; i < s.Length; i++)
            {
                if (s[i] != '\\') { sb.Append(s[i]); continue; }
                i++;
                if (s[i] is >= '0' and <= '7')
                {
                    sb.Append((char)Convert.ToInt32(s.Substring(i, 3), 8));
                    i += 2;
                }
                else
                {
                    Assert.Contains(s[i], "()\\");
                    sb.Append(s[i]);
                }
            }
            sb.Append('\n');
        }
        // Balanced: every text object opened is closed, and each shows exactly one string.
        Assert.Equal(Regex.Matches(content, @"(?m)^BT ").Count, Regex.Matches(content, @" Tj ET\n").Count);
        return sb.ToString();
    }

    /// <summary>Run pdftotext if the host has it; returns null when it does not.</summary>
    public static string? PdfToText(byte[] pdf)
    {
        var path = Path.Combine(Path.GetTempPath(), "mailbridge-report-" + Guid.NewGuid().ToString("N") + ".pdf");
        try
        {
            File.WriteAllBytes(path, pdf);
            var psi = new ProcessStartInfo("pdftotext", $"-layout \"{path}\" -") { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
            using var p = Process.Start(psi);
            if (p == null) return null;
            var stderr = p.StandardError.ReadToEndAsync();
            var stdout = p.StandardOutput.ReadToEnd();
            p.WaitForExit();
            Assert.True(p.ExitCode == 0, $"pdftotext failed: {stderr.Result}");
            Assert.DoesNotContain("Error", stderr.Result);
            return stdout;
        }
        catch (System.ComponentModel.Win32Exception) { return null; }   // not installed
        finally { try { File.Delete(path); } catch (IOException) { } }
    }
}
