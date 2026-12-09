using System.Text;
using MailBridge.Connectors.Pst;
using MailBridge.Core;
using MimeKit;

namespace MailBridge.Pst.Tests;

public class MimeTests
{
    private static readonly byte[] Png = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 1, 2, 3, 4, 5, 6, 7, 8, 9];

    static MimeTests() => Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);

    /// <summary>MimeKit hands decoded text back with the local platform's line endings; compare independently of that.</summary>
    private static string Lf(string? text) => (text ?? "").Replace("\r\n", "\n");

    private static byte[] Pattern(int length)
    {
        var bytes = new byte[length];
        for (var i = 0; i < length; i++) bytes[i] = (byte)(i * 31 + (i >> 8));
        return bytes;
    }

    [Fact]
    public async Task Rich_message_is_reconstructed_as_mime()
    {
        using var sb = new PstSandbox();
        var f = SampleStore.Build();
        var pdf = Pattern(3 * 1024 * 1024); // larger than the in-memory limit: must be spooled to disk
        const string html = "<html><head><meta charset=\"windows-1252\"></head><body><p>Caf\u00e9 cr\u00e8me \u20ac5 <img src=\"cid:logo@mailbridge.test\"></p></body></html>";
        var inner = new FakeMessage(0)
            .With(PstTag.Subject, "Inner \u00e4ttachment")
            .With(PstTag.InternetMessageId, "<inner@example.com>")
            .With(PstTag.ClientSubmitTime, new DateTime(2020, 1, 2, 3, 4, 5, DateTimeKind.Utc))
            .With(PstTag.SenderName, "Dave")
            .With(PstTag.SenderSmtpAddress, "dave@example.com")
            .With(PstTag.Body, "inner body")
            .To("Bob", "bob@example.org")
            .Attach(FakeAttachment.File("nested.txt", "nested content"u8.ToArray(), "text/plain"));
        var pdfAttachment = FakeAttachment.File("Bericht M\u00e4rz 2021.pdf", pdf, "application/pdf");
        var message = SampleStore.SentMessage(0x200044)
            .With(PstTag.Html, Encoding.GetEncoding(1252).GetBytes(html))
            .With(PstTag.InternetCodepage, 1252)
            .With(PstTag.Body, "Caf\u00e9 cr\u00e8me \u20ac5")
            .With(PstTag.InReplyTo, "<question@example.net>")
            .With(PstTag.InternetReferences, "<root@example.net> <question@example.net>")
            .Attach(FakeAttachment.File("logo.png", Png, "image/png", "logo@mailbridge.test", renderedInBody: true))
            .Attach(pdfAttachment)
            .Attach(FakeAttachment.Message("Forwarded item", inner));
        message.Categories = ["Kunden", "Wichtig"];
        f.Folder(SampleStore.Sent).Add(message);
        await using var c = new PstSourceConnector(sb.PstPath, sb.TempDir, f);

        using var fetched = await c.FetchMimeAsync("8082", "200044", default);
        Assert.NotNull(fetched);
        Assert.False(fetched.OriginalBytes);
        Assert.Empty(fetched.FidelityNotes);
        Assert.True(fetched.Mime.CanSeek);
        Assert.Equal(0, fetched.Mime.Position);
        Assert.IsType<FileStream>(fetched.Mime);
        Assert.Single(sb.SpoolFiles()); // only the result; attachment spool files are already gone
        Assert.True(pdfAttachment.MaxWriteChunk <= 8192);

        var raw = fetched.Mime.ReadAllBytes();
        for (var i = 0; i < raw.Length; i++)
            if (raw[i] == (byte)'\n') Assert.True(i > 0 && raw[i - 1] == (byte)'\r', "bare LF in output");
        fetched.Mime.Position = 0;
        var mime = MimeMessage.Load(fetched.Mime);

        // Headers
        Assert.Equal("Gr\u00fc\u00dfe aus Z\u00fcrich \u2013 \u65e5\u672c\u8a9e", mime.Subject);
        var from = Assert.Single(mime.From.Mailboxes);
        Assert.NotNull(fetched);
        Assert.Equal("bob@example.org", from.Address);
        Assert.Equal("Bob Sender", from.Name);
        Assert.Null(mime.Sender);
        Assert.Equal(["alice@example.net"], mime.To.Mailboxes.Select(m => m.Address));
        Assert.Equal(["carol@example.org"], mime.Cc.Mailboxes.Select(m => m.Address));
        Assert.Equal(["harry@example.com"], mime.Bcc.Mailboxes.Select(m => m.Address));
        Assert.Equal("Hidden Harry", mime.Bcc.Mailboxes.Single().Name);
        Assert.Equal("sent.1@example.org", mime.MessageId);
        Assert.Equal("question@example.net", mime.InReplyTo);
        Assert.Equal(["root@example.net", "question@example.net"], mime.References);
        Assert.Equal(new DateTimeOffset(SampleStore.Sent1, TimeSpan.Zero), mime.Date);
        Assert.Equal(MessageImportance.High, mime.Importance);
        Assert.Equal("Kunden, Wichtig", mime.Headers["Keywords"]);

        // Structure: mixed( alternative( plain, related( html, image ) ), pdf, message/rfc822 )
        var mixed = Assert.IsType<Multipart>(mime.Body);
        Assert.Equal("mixed", mixed.ContentType.MediaSubtype);
        Assert.Equal(3, mixed.Count);
        var alternative = Assert.IsType<MultipartAlternative>(mixed[0]);
        Assert.Equal("Caf\u00e9 cr\u00e8me \u20ac5", Assert.IsType<TextPart>(alternative[0]).Text);
        var related = Assert.IsType<MultipartRelated>(alternative[1]);
        Assert.Equal(html, Assert.IsType<TextPart>(related[0]).Text); // decoded with PR_INTERNET_CPID
        var image = Assert.IsType<MimePart>(related[1]);
        Assert.Equal("image/png", image.ContentType.MimeType);
        Assert.Equal("logo@mailbridge.test", image.ContentId);
        Assert.Equal("logo.png", image.FileName);
        Assert.Equal(ContentDisposition.Inline, image.ContentDisposition.Disposition);
        Assert.Equal(Png, image.Content.Open().ReadAllBytes());

        var pdfPart = Assert.IsType<MimePart>(mixed[1]);
        Assert.Equal("application/pdf", pdfPart.ContentType.MimeType);
        Assert.Equal("Bericht M\u00e4rz 2021.pdf", pdfPart.FileName); // long file name preferred over the 8.3 name
        Assert.True(pdfPart.IsAttachment);
        Assert.Equal(pdf, pdfPart.Content.Open().ReadAllBytes());

        var attached = Assert.IsType<MessagePart>(mixed[2]);
        Assert.Equal("Forwarded item.eml", attached.ContentDisposition.FileName);
        Assert.Equal("Inner \u00e4ttachment", attached.Message.Subject);
        Assert.Equal("dave@example.com", attached.Message.From.Mailboxes.Single().Address);
        Assert.Equal("inner@example.com", attached.Message.MessageId);
        var innerMixed = Assert.IsType<Multipart>(attached.Message.Body);
        Assert.Equal("inner body", Assert.IsType<TextPart>(innerMixed[0]).Text);
        Assert.Equal("nested content", ((MimePart)innerMixed[1]).Content.Open().ReadAllBytes().Utf8());

        // The content fingerprint used by deep verification can be computed from the spooled stream.
        fetched.Mime.Position = 0;
        var fingerprint = Fingerprints.Content(fetched.Mime);
        Assert.Equal(3, fingerprint.AttachmentCount);

        fetched.Dispose();
        Assert.Empty(sb.SpoolFiles()); // DeleteOnClose
    }

    [Fact]
    public async Task Received_message_keeps_its_transport_headers()
    {
        using var sb = new PstSandbox();
        var f = SampleStore.Build();
        f.Folder(SampleStore.Inbox).Add(SampleStore.ReceivedMessage(0x200024).Attach(FakeAttachment.File("figures.csv", "a;b\r\n1;2\r\n"u8.ToArray())));
        await using var c = new PstSourceConnector(sb.PstPath, sb.TempDir, f);

        using var fetched = await c.FetchMimeAsync("8062", "200024", default);
        var mime = MimeMessage.Load(fetched!.Mime);
        Assert.Contains("mx.example.net", mime.Headers[HeaderId.Received]);
        Assert.Equal("abc.123@example.net", mime.MessageId);
        Assert.Equal("Alice Example", mime.From.Mailboxes.Single().Name);
        // The stale structural headers of the original are not copied: the body is rebuilt.
        Assert.DoesNotContain("old", mime.Body.ContentType.Boundary);
        var mixed = Assert.IsType<Multipart>(mime.Body);
        Assert.Equal("Figures attached.\n", Lf(Assert.IsType<TextPart>(mixed[0]).Text));
        var csv = Assert.IsAssignableFrom<MimePart>(mixed[1]);
        Assert.Equal("figures.csv", csv.FileName);
        Assert.Equal("text/csv", csv.ContentType.MimeType); // guessed from the name when the PST has no MIME tag
        Assert.Empty(fetched.FidelityNotes);
    }

    [Fact]
    public async Task Unreadable_attachments_leave_a_marker_and_a_fidelity_note()
    {
        using var sb = new PstSandbox();
        var f = SampleStore.Build();
        var ole = new FakeAttachment();
        ole[PstTag.AttachMethod] = PstTag.AttachOle;
        ole[PstTag.AttachLongFilename] = "Worksheet.xls";
        var linked = new FakeAttachment();
        linked[PstTag.AttachMethod] = PstTag.AttachByReference;
        linked[PstTag.AttachLongFilename] = "S:\\shared\\plan.docx";
        var damaged = FakeAttachment.File("broken.zip", [1, 2, 3]);
        damaged.ContentFailure = new InvalidDataException("Node not found in sub node tree");
        var good = FakeAttachment.File("good.txt", "fine"u8.ToArray(), "text/plain");
        var lostEmbedded = new FakeAttachment();
        lostEmbedded[PstTag.AttachMethod] = PstTag.AttachEmbeddedMessage;
        lostEmbedded[PstTag.DisplayName] = "Lost message";
        f.Folder(SampleStore.Inbox).Add(SampleStore.ReceivedMessage(0x200024).Attach(ole).Attach(linked).Attach(damaged).Attach(good).Attach(lostEmbedded));
        await using var c = new PstSourceConnector(sb.PstPath, sb.TempDir, f);

        using var fetched = await c.FetchMimeAsync("8062", "200024", default);
        Assert.NotNull(fetched);
        Assert.Contains(fetched.FidelityNotes, n => n.Contains("Worksheet.xls") && n.Contains("OLE object") && n.Contains("NOT in the migrated copy"));
        Assert.Contains(fetched.FidelityNotes, n => n.Contains("plan.docx") && n.Contains("linked file"));
        Assert.Contains(fetched.FidelityNotes, n => n.Contains("broken.zip") && n.Contains("Node not found in sub node tree"));
        Assert.Contains(fetched.FidelityNotes, n => n.Contains("Lost message") && n.Contains("could not be opened"));
        Assert.Equal(4, fetched.FidelityNotes.Count);

        var mime = MimeMessage.Load(fetched.Mime);
        var names = mime.BodyParts.OfType<MimePart>().Select(p => p.FileName).Where(n => n != null).ToList();
        Assert.Contains("Worksheet.xls.not-migrated.txt", names);
        Assert.Contains("broken.zip.not-migrated.txt", names);
        Assert.Contains("good.txt", names);
        Assert.Empty(sb.SpoolFiles().Skip(1));
    }

    [Fact]
    public async Task Rtf_only_bodies_are_converted_and_flagged()
    {
        using var sb = new PstSandbox();
        var f = SampleStore.Build();
        var encapsulated = RtfTests.Mela(RtfTests.EncapsulatedHtml);
        var plainRtf = RtfTests.Mela("{\\rtf1\\ansi\\ansicpg1252\\deff0{\\fonttbl{\\f0 Arial;}}\\pard Rich \\b text\\b0\\par Zweite Zeile \\'fc\\par}");
        f.Folder(SampleStore.Inbox)
            .Add(SampleStore.SentMessage(0x200024).With(PstTag.RtfCompressed, encapsulated).With(PstTag.Body, "Hello W\u00f6rld"))
            .Add(SampleStore.SentMessage(0x200044).With(PstTag.RtfCompressed, plainRtf))
            .Add(SampleStore.SentMessage(0x200064).With(PstTag.RtfCompressed, plainRtf).With(PstTag.Body, "Rich text").With(PstTag.NativeBody, 1))
            .Add(SampleStore.SentMessage(0x200084).With(PstTag.RtfCompressed, new byte[] { 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15, 16, 17 }).With(PstTag.Body, "fallback"));
        await using var c = new PstSourceConnector(sb.PstPath, sb.TempDir, f);

        // HTML that Outlook wrapped in RTF is recovered as HTML.
        using (var fetched = await c.FetchMimeAsync("8062", "200024", default))
        {
            var mime = MimeMessage.Load(fetched!.Mime);
            Assert.Contains("<p>Hello W\u00f6rld &amp; more</p>", mime.HtmlBody);
            Assert.DoesNotContain("\\par", mime.HtmlBody);
            Assert.Equal("Hello W\u00f6rld", Lf(mime.TextBody).TrimEnd());
            Assert.Contains(fetched.FidelityNotes, n => n.Contains("rich text (RTF)"));
        }
        // Genuine RTF without a plain-text property: text is extracted, formatting is lost and reported.
        using (var fetched = await c.FetchMimeAsync("8062", "200044", default))
        {
            var mime = MimeMessage.Load(fetched!.Mime);
            Assert.Null(mime.HtmlBody);
            Assert.Equal("Rich text\nZweite Zeile \u00fc\n", Lf(mime.TextBody));
            Assert.Contains(fetched.FidelityNotes, n => n.Contains("rich text (RTF)"));
        }
        // Natively plain text: the RTF is only Outlook's synchronised copy, nothing to report.
        using (var fetched = await c.FetchMimeAsync("8062", "200064", default))
        {
            Assert.Equal("Rich text", Lf(MimeMessage.Load(fetched!.Mime).TextBody).TrimEnd());
            Assert.Empty(fetched.FidelityNotes);
        }
        // Undecodable RTF: plain text is used and the problem is reported.
        using (var fetched = await c.FetchMimeAsync("8062", "200084", default))
        {
            Assert.Equal("fallback", Lf(MimeMessage.Load(fetched!.Mime).TextBody).TrimEnd());
            Assert.Contains(fetched.FidelityNotes, n => n.Contains("could not be decompressed"));
        }
    }

    [Fact]
    public async Task Html_stored_as_text_or_without_code_page_is_decoded()
    {
        using var sb = new PstSandbox();
        var f = SampleStore.Build();
        f.Folder(SampleStore.Inbox)
            .Add(SampleStore.SentMessage(0x200024).With(PstTag.Html, "<p>Unicode string \u2013 \u65e5\u672c</p>"))
            .Add(SampleStore.SentMessage(0x200044).With(PstTag.Html, Encoding.UTF8.GetBytes("<p>utf-8 \u20ac</p>")))
            .Add(SampleStore.SentMessage(0x200064).With(PstTag.Html, Encoding.GetEncoding(1252).GetBytes("<p>latin \u00e9\u20ac</p>")))
            .Add(SampleStore.SentMessage(0x200084).With(PstTag.Html, Encoding.GetEncoding("iso-8859-2").GetBytes("<meta http-equiv=\"Content-Type\" content=\"text/html; charset=iso-8859-2\"><p>\u0142\u00f3d\u017a</p>")));
        await using var c = new PstSourceConnector(sb.PstPath, sb.TempDir, f);

        async Task<string> Html(string id)
        {
            using var fetched = await c.FetchMimeAsync("8062", id, default);
            return MimeMessage.Load(fetched!.Mime).HtmlBody.TrimEnd('\r', '\n');
        }
        Assert.Equal("<p>Unicode string \u2013 \u65e5\u672c</p>", await Html("200024"));
        Assert.Equal("<p>utf-8 \u20ac</p>", await Html("200044"));
        Assert.Equal("<p>latin \u00e9\u20ac</p>", await Html("200064"));
        Assert.EndsWith("<p>\u0142\u00f3d\u017a</p>", await Html("200084"));
    }

    [Fact]
    public async Task Addresses_that_are_not_smtp_are_kept_as_names_and_reported()
    {
        using var sb = new PstSandbox();
        var f = SampleStore.Build();
        var message = new FakeMessage(0x200024)
            .With(PstTag.Subject, "Internal")
            .With(PstTag.InternetMessageId, "<int@corp>")
            .With(PstTag.ClientSubmitTime, SampleStore.Sent1)
            .With(PstTag.SenderName, "Erin Legacy")
            .With(PstTag.SenderAddrType, "EX")
            .With(PstTag.SenderEmail, "/o=Corp/ou=Site/cn=Recipients/cn=erin")
            .With(PstTag.SentRepresentingName, "Shared Mailbox")
            .With(PstTag.SentRepresentingSmtpAddress, "shared@corp.example")
            .With(PstTag.Body, "x")
            .To("Frank Legacy", null);
        message.Recipients[0][PstTag.AddrType] = "EX";
        message.Recipients[0][PstTag.EmailAddress] = "/o=Corp/ou=Site/cn=Recipients/cn=frank";
        f.Folder(SampleStore.Sent).Add(message);
        await using var c = new PstSourceConnector(sb.PstPath, sb.TempDir, f);

        using var fetched = await c.FetchMimeAsync("8082", "200024", default);
        var mime = MimeMessage.Load(fetched!.Mime);
        Assert.Equal("shared@corp.example", mime.From.Mailboxes.Single().Address); // sent on behalf of
        Assert.Contains("Erin Legacy", mime.Headers[HeaderId.Sender]);
        Assert.Contains("Frank Legacy", mime.Headers[HeaderId.To]);
        Assert.DoesNotContain("/o=Corp", mime.Headers[HeaderId.To]);
        Assert.Contains(fetched.FidelityNotes, n => n.Contains("Frank Legacy") && n.Contains("not an Internet address"));

        var meta = Assert.Single(await c.FetchMetadataAsync("8082", ["200024"], default));
        fetched.Mime.Position = 0;
        Assert.Equal(meta.HeaderFingerprint, Fingerprints.HeaderFromStream(fetched.Mime).Fingerprint);
    }

    [Fact]
    public async Task Unknown_item_returns_null()
    {
        using var sb = new PstSandbox();
        var f = SampleStore.Build();
        f.Folder(SampleStore.Inbox).Add(SampleStore.ReceivedMessage(0x200024));
        f.Folder(SampleStore.Sent).Add(SampleStore.SentMessage(0x200044));
        await using var c = new PstSourceConnector(sb.PstPath, sb.TempDir, f);
        Assert.Null(await c.FetchMimeAsync("8062", "2fffe4", default));
        Assert.Null(await c.FetchMimeAsync("8062", "200044", default)); // exists, but in another folder
        Assert.Null(await c.FetchMimeAsync("8062", "garbage", default));
        Assert.Empty(sb.SpoolFiles());
    }

    [Fact]
    public async Task Corrupt_item_is_a_permanent_item_failure_and_the_connector_carries_on()
    {
        using var sb = new PstSandbox();
        var f = SampleStore.Build();
        var failing = FakeAttachment.File("big.bin", new byte[5_000_000]);
        f.Folder(SampleStore.Inbox)
            .Add(new FakeMessage(0x200024) { Corrupt = new InvalidOperationException("Data block number out of bounds") })
            .Add(SampleStore.ReceivedMessage(0x200044))
            .Add(SampleStore.ReceivedMessage(0x200064).Attach(FakeAttachment.File("ok.bin", new byte[2_000_000])).Attach(failing));
        await using var c = new PstSourceConnector(sb.PstPath, sb.TempDir, f);

        var ex = await Assert.ThrowsAsync<PermanentItemException>(() => c.FetchMimeAsync("8062", "200024", default));
        Assert.Equal(ErrorClass.Item, ErrorClass.Classify(ex));
        Assert.Contains("200024", ex.Message);
        Assert.Contains("Inbox", ex.Message);
        Assert.Contains("archive.pst", ex.Message);
        Assert.Contains("Data block number out of bounds", ex.Message);
        Assert.Empty(sb.SpoolFiles());

        // A message that cannot be recovered at all (recipient table gone) fails the same way, without leaking spool files.
        var third = f.Folder(SampleStore.Inbox).Messages[2];
        using (var partial = await c.FetchMimeAsync("8062", "200064", default)) Assert.NotNull(partial);
        third.Corrupt = new NullReferenceException("Object reference not set");
        await Assert.ThrowsAsync<PermanentItemException>(() => c.FetchMimeAsync("8062", "200064", default));
        Assert.Empty(sb.SpoolFiles());

        using var good = await c.FetchMimeAsync("8062", "200044", default);
        Assert.Equal("Quarterly figures", MimeMessage.Load(good!.Mime).Subject);
    }

    // ---- S/MIME and attachments labelled with a structural media type -------------------------------------

    /// <summary>The signed part exactly as it travelled: any change to these bytes would break the signature.</summary>
    private const string SignedPart =
        "Content-Type: text/plain; charset=\"iso-8859-1\"\r\n" +
        "Content-Transfer-Encoding: quoted-printable\r\n" +
        "\r\n" +
        "Sehr geehrte Damen und Herren,=20\r\n" +
        "\r\n" +
        "die Rechnung =FCber 1.234,56 =80 ist freigegeben.\r\n" +
        " Zeile mit f=FChrendem Leerzeichen und einem sehr langen Text, der weich umbr=\r\n" +
        "ochen wurde.\r\n";

    private static readonly byte[] Signature = Pattern(1800);

    /// <summary>What Outlook stores as the single attachment of a clear-signed message ([MS-OXOSMIME] 2.1.3.1): the whole multipart/signed entity.</summary>
    private static byte[] ClearSignedEntity() => Encoding.Latin1.GetBytes(
        "Content-Type: multipart/signed; protocol=\"application/pkcs7-signature\"; micalg=sha-256;\r\n" +
        "\tboundary=\"----=_NextPart_000_0012_01D7A1B2.3C4D5E60\"\r\n" +
        "\r\n" +
        "This is a multipart message in MIME format.\r\n" +
        "\r\n" +
        "------=_NextPart_000_0012_01D7A1B2.3C4D5E60\r\n" +
        SignedPart +
        "\r\n" +
        "------=_NextPart_000_0012_01D7A1B2.3C4D5E60\r\n" +
        "Content-Type: application/pkcs7-signature; name=\"smime.p7s\"\r\n" +
        "Content-Transfer-Encoding: base64\r\n" +
        "Content-Disposition: attachment; filename=\"smime.p7s\"\r\n" +
        "\r\n" +
        Convert.ToBase64String(Signature, Base64FormattingOptions.InsertLineBreaks) + "\r\n" +
        "\r\n" +
        "------=_NextPart_000_0012_01D7A1B2.3C4D5E60--\r\n");

    /// <summary>The start of a CMS ContentInfo of the given type (RFC 5652), followed by filler: enough for a reader to recognise it.</summary>
    private static byte[] Cms(byte contentType)
    {
        byte[] head = [0x30, 0x80, 0x06, 0x09, 0x2A, 0x86, 0x48, 0x86, 0xF7, 0x0D, 0x01, 0x07, contentType, 0xA0, 0x80];
        return [.. head, .. Pattern(5000)];
    }

    private static int IndexOf(byte[] haystack, byte[] needle) => haystack.AsSpan().IndexOf(needle);

    [Fact]
    public async Task Clear_signed_message_keeps_its_multipart_signed_entity_and_the_signed_bytes_untouched()
    {
        using var sb = new PstSandbox();
        var f = SampleStore.Build();
        var message = SampleStore.ReceivedMessage(0x200024)
            .With(PstTag.MessageClass, "IPM.Note.SMIME.MultipartSigned")
            .With(PstTag.Body, "Sehr geehrte Damen und Herren, …")                       // Outlook's promoted copy of the text
            .Attach(FakeAttachment.File("SMIME.p7m", ClearSignedEntity(), "multipart/signed"));
        f.Folder(SampleStore.Inbox).Add(message);
        await using var c = new PstSourceConnector(sb.PstPath, sb.TempDir, f);

        using var fetched = await c.FetchMimeAsync("8062", "200024", default);
        Assert.NotNull(fetched);
        var raw = fetched.Mime.ReadAllBytes();
        fetched.Mime.Position = 0;
        var mime = MimeMessage.Load(fetched.Mime);

        // The message IS the signed entity – not a text body with a mislabelled "SMIME.p7m" attachment beside it.
        var signed = Assert.IsAssignableFrom<Multipart>(mime.Body);
        Assert.Equal("multipart/signed", signed.ContentType.MimeType);
        Assert.Equal("application/pkcs7-signature", signed.ContentType.Parameters["protocol"]);
        Assert.Equal("sha-256", signed.ContentType.Parameters["micalg"]);
        Assert.Equal(2, signed.Count);
        var text = Assert.IsType<TextPart>(signed[0]);
        Assert.Contains("die Rechnung über 1.234,56 \u0080 ist freigegeben.", text.Text);   // iso-8859-1 0x80, decoded from the original part
        var signature = Assert.IsType<MimePart>(signed[1]);
        Assert.Equal("application/pkcs7-signature", signature.ContentType.MimeType);
        Assert.Equal(Signature, signature.Content.Open().ReadAllBytes());

        // The signed part is in the output byte for byte, between the original boundary lines.
        var part = Encoding.Latin1.GetBytes("------=_NextPart_000_0012_01D7A1B2.3C4D5E60\r\n" + SignedPart + "\r\n------=_NextPart_000_0012_01D7A1B2.3C4D5E60\r\n");
        Assert.True(IndexOf(raw, part) > 0, "the signed part was altered");
        Assert.Equal(1, raw.AsSpan().Count(Encoding.ASCII.GetBytes("multipart/signed")));     // declared once, as the body

        // The envelope still comes from the stored transport headers, and nothing is reported as lost.
        Assert.Equal("Quarterly figures", mime.Subject);
        Assert.Equal("abc.123@example.net", mime.MessageId);
        Assert.Contains("mx.example.net", mime.Headers[HeaderId.Received]);
        Assert.Empty(fetched.FidelityNotes);
        var meta = Assert.Single(await c.FetchMetadataAsync("8062", ["200024"], default));
        fetched.Mime.Position = 0;
        Assert.Equal(meta.HeaderFingerprint, Fingerprints.HeaderFromStream(fetched.Mime).Fingerprint);

        fetched.Dispose();
        Assert.Empty(sb.SpoolFiles());
    }

    [Theory]
    [InlineData("application/pkcs7-mime", "smime.p7m", (byte)0x03, "enveloped-data")]
    [InlineData("application/x-pkcs7-mime", "smime.p7m", (byte)0x02, "signed-data")]
    [InlineData("application/octet-stream", "Encrypted.P7M", (byte)0x03, null)]
    [InlineData("application/pkcs7-mime", "smime.p7m", (byte)0x09, null)]            // not a type this code names: no parameter is invented
    [InlineData("application/pkcs7-mime", "smime.p7c", (byte)0x02, null)]            // certificates only: SignedData too, so nothing is claimed
    public async Task Encrypted_or_opaque_signed_message_is_migrated_as_the_cms_object_itself(string mimeTag, string fileName, byte cmsType, string? smimeType)
    {
        using var sb = new PstSandbox();
        var f = SampleStore.Build();
        var cms = Cms(cmsType);
        var message = SampleStore.ReceivedMessage(0x200024)
            .With(PstTag.MessageClass, "IPM.Note.SMIME")
            .With(PstTag.Body, null)
            .Attach(FakeAttachment.File(fileName, cms, mimeTag));
        f.Folder(SampleStore.Inbox).Add(message);
        await using var c = new PstSourceConnector(sb.PstPath, sb.TempDir, f);

        using var fetched = await c.FetchMimeAsync("8062", "200024", default);
        var mime = MimeMessage.Load(fetched!.Mime);

        var body = Assert.IsType<MimePart>(mime.Body);                               // the whole body, not one part of a multipart/mixed
        Assert.Equal(mimeTag, body.ContentType.MimeType);
        Assert.Equal(smimeType, body.ContentType.Parameters["smime-type"]);
        Assert.Equal(fileName, body.FileName);
        Assert.Equal(ContentEncoding.Base64, body.ContentTransferEncoding);
        Assert.Equal(cms, body.Content.Open().ReadAllBytes());                       // nothing decrypted, nothing changed
        Assert.Equal("Quarterly figures", mime.Subject);
        Assert.Empty(fetched.FidelityNotes);
    }

    [Fact]
    public async Task Smime_item_that_does_not_have_the_documented_shape_is_rebuilt_as_ordinary_mail_and_says_so()
    {
        using var sb = new PstSandbox();
        var f = SampleStore.Build();
        var entity = ClearSignedEntity();
        f.Folder(SampleStore.Inbox)
            // Two attachments: not the single-attachment layout of an S/MIME item.
            .Add(SampleStore.ReceivedMessage(0x200024).With(PstTag.MessageClass, "IPM.Note.SMIME.MultipartSigned")
                .Attach(FakeAttachment.File("SMIME.p7m", entity, "multipart/signed"))
                .Attach(FakeAttachment.File("extra.txt", "extra"u8.ToArray(), "text/plain")))
            // One attachment labelled multipart/signed whose content is not such an entity.
            .Add(SampleStore.ReceivedMessage(0x200044).With(PstTag.MessageClass, "IPM.Note.SMIME.MultipartSigned")
                .Attach(FakeAttachment.File("SMIME.p7m", "just some text, no MIME entity"u8.ToArray(), "multipart/signed")));
        await using var c = new PstSourceConnector(sb.PstPath, sb.TempDir, f);

        using (var fetched = await c.FetchMimeAsync("8062", "200024", default))
        {
            var mime = MimeMessage.Load(fetched!.Mime);
            var mixed = Assert.IsType<Multipart>(mime.Body);
            Assert.Equal("multipart/mixed", mixed.ContentType.MimeType);
            var kept = Assert.IsType<MimePart>(mixed[1]);                            // a file, not a broken multipart
            Assert.Equal("application/octet-stream", kept.ContentType.MimeType);
            Assert.Equal("SMIME.p7m", kept.FileName);
            Assert.Equal(entity, kept.Content.Open().ReadAllBytes());
            Assert.Contains(fetched.FidelityNotes, n => n.Contains("S/MIME") && n.Contains("could not be preserved"));
            Assert.Contains(fetched.FidelityNotes, n => n.Contains("SMIME.p7m") && n.Contains("multipart/signed"));
        }
        using (var fetched = await c.FetchMimeAsync("8062", "200044", default))
        {
            var mime = MimeMessage.Load(fetched!.Mime);
            var kept = Assert.Single(mime.BodyParts.OfType<MimePart>(), p => p.FileName == "SMIME.p7m");
            Assert.Equal("application/octet-stream", kept.ContentType.MimeType);
            Assert.Equal("just some text, no MIME entity", kept.Content.Open().ReadAllBytes().Utf8());
            Assert.Contains(fetched.FidelityNotes, n => n.Contains("S/MIME") && n.Contains("could not be preserved"));
        }
        Assert.Empty(sb.SpoolFiles());
    }

    [Theory]
    [InlineData("multipart/related; boundary=\"x\"", "page.mht")]
    [InlineData("multipart/signed", "note.p7m")]
    [InlineData("message/rfc822", "forwarded.eml")]
    [InlineData("message/delivery-status", "status.txt")]
    public async Task File_attachment_labelled_with_a_structural_media_type_stays_a_file_with_its_bytes(string mimeTag, string fileName)
    {
        using var sb = new PstSandbox();
        var f = SampleStore.Build();
        // Deliberately content that would be mangled if anything tried to interpret it as MIME structure.
        var content = Encoding.Latin1.GetBytes("Subject: inner\r\n\r\n--x\r\nnot really a part\r\n--x--\r\näöü\0\u0001\u0002");
        f.Folder(SampleStore.Inbox).Add(SampleStore.ReceivedMessage(0x200024).Attach(FakeAttachment.File(fileName, content, mimeTag)));
        await using var c = new PstSourceConnector(sb.PstPath, sb.TempDir, f);

        using var fetched = await c.FetchMimeAsync("8062", "200024", default);
        var mime = MimeMessage.Load(fetched!.Mime);

        var mixed = Assert.IsType<Multipart>(mime.Body);
        Assert.Equal(2, mixed.Count);
        var file = Assert.IsType<MimePart>(mixed[1]);                                // a leaf part a mail client can save
        Assert.Equal("application/octet-stream", file.ContentType.MimeType);
        Assert.Equal(fileName, file.FileName);
        Assert.True(file.IsAttachment);
        Assert.Equal(content, file.Content.Open().ReadAllBytes());
        Assert.Contains(fetched.FidelityNotes, n => n.Contains(fileName) && n.Contains(mimeTag.Split(';')[0]) && n.Contains("application/octet-stream"));
        Assert.Single(fetched.FidelityNotes);
    }

    [Fact]
    public async Task Unusable_spool_directory_is_an_environment_problem_not_an_item_failure()
    {
        using var sb = new PstSandbox();
        var f = SampleStore.Build();
        f.Folder(SampleStore.Inbox).Add(SampleStore.ReceivedMessage(0x200024));
        var blocked = Path.Combine(sb.Root, "not-a-directory");
        File.WriteAllText(blocked, "x");
        await using var c = new PstSourceConnector(sb.PstPath, blocked, f);
        var ex = await Assert.ThrowsAsync<ProviderUnavailableException>(() => c.FetchMimeAsync("8062", "200024", default));
        Assert.Contains("temporary directory", ex.Message);
    }
}

public class RtfTests
{
    internal const string EncapsulatedHtml =
        "{\\rtf1\\ansi\\ansicpg1252\\fromhtml1 \\deff0{\\fonttbl{\\f0\\fswiss Arial;}}{\\colortbl\\red0\\green0\\blue0;}\r\n" +
        "{\\*\\generator Microsoft Exchange Server;}\r\n" +
        "{\\*\\htmltag19 <html>}{\\*\\htmltag34 <head>}{\\*\\htmltag41 </head>}{\\*\\htmltag50 <body>}\r\n" +
        "{\\*\\htmltag64 <p>}\\htmlrtf {\\f0 \\htmlrtf0 Hello W\\'f6rld {\\*\\htmltag84 &amp;}\\htmlrtf &\\htmlrtf0  more\\htmlrtf }\\htmlrtf0 {\\*\\htmltag72 </p>}\\htmlrtf \\par\\htmlrtf0\r\n" +
        "{\\*\\htmltag64 <p>}\\u8364?5 \\{braces\\}{\\*\\htmltag72 </p>}{\\*\\htmltag0 \\par }{\\*\\htmltag58 </body>}{\\*\\htmltag27 </html>}}";

    /// <summary>Wrap raw RTF in the uncompressed ("MELA") container of [MS-OXRTFCP].</summary>
    internal static byte[] Mela(string rtf)
    {
        var raw = Encoding.Latin1.GetBytes(rtf);
        var bytes = new byte[16 + raw.Length];
        BitConverter.TryWriteBytes(bytes.AsSpan(0), (uint)(raw.Length + 12));
        BitConverter.TryWriteBytes(bytes.AsSpan(4), (uint)raw.Length);
        BitConverter.TryWriteBytes(bytes.AsSpan(8), 0x414C454Du);
        raw.CopyTo(bytes, 16);
        return bytes;
    }

    [Fact]
    public void Compressed_rtf_from_the_specification_is_decompressed()
    {
        Assert.Equal(207, CompressedRtf.Prebuffer.Length);
        // [MS-OXRTFCP] example 1.
        var compressed = Convert.FromHexString(
            "2d0000002b0000004c5a4675f1c5c7a703000a007263706731323542320af32068656c090020627705b06c647d0a800fa0");
        var rtf = CompressedRtf.Decompress(compressed);
        Assert.Equal("{\\rtf1\\ansi\\ansicpg1252\\pard hello world}\r\n", Encoding.ASCII.GetString(rtf!));
    }

    [Fact]
    public void Uncompressed_container_and_garbage_are_handled()
    {
        Assert.Equal("{\\rtf1 x}", Encoding.ASCII.GetString(CompressedRtf.Decompress(Mela("{\\rtf1 x}"))!));
        Assert.Null(CompressedRtf.Decompress(null));
        Assert.Null(CompressedRtf.Decompress([1, 2, 3]));
        Assert.Null(CompressedRtf.Decompress(new byte[32]));
    }

    [Fact]
    public void Encapsulated_html_is_recovered()
    {
        var (kind, text) = RtfText.Convert(Encoding.Latin1.GetBytes(EncapsulatedHtml));
        Assert.Equal(RtfKind.EncapsulatedHtml, kind);
        Assert.Equal("<html><head></head><body><p>Hello W\u00f6rld &amp; more</p><p>\u20ac5 {braces}</p>\r\n</body></html>", text);
    }

    [Fact]
    public void Plain_rtf_yields_its_text()
    {
        var (kind, text) = RtfText.Convert(Encoding.Latin1.GetBytes(
            "{\\rtf1\\ansi\\ansicpg1250{\\fonttbl{\\f0 Times New Roman;}}{\\*\\generator Riched20;}{\\info{\\title Secret title}}\\pard\\f0 Line one\\par\\tab \\'b3\\'f3d\\'9f \\u8364\\'80 \\ldblquote q\\rdblquote\\line end{\\pict\\wmetafile8 010203}}"));
        Assert.Equal(RtfKind.Rtf, kind);
        Assert.Equal("Line one\r\n\t\u0142\u00f3d\u017a \u20ac \u201Cq\u201D\r\nend", text);

        var (textKind, wrapped) = RtfText.Convert(Encoding.Latin1.GetBytes("{\\rtf1\\ansi\\fromtext \\deff0{\\fonttbl{\\f0 Courier;}}\\pard just text\\par}"));
        Assert.Equal(RtfKind.EncapsulatedText, textKind);
        Assert.Equal("just text\r\n", wrapped);
    }
}
