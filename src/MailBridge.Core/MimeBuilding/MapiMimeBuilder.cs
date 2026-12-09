using System.Text;
using MimeKit;
using MimeKit.Utils;

namespace MailBridge.Core.MimeBuilding;

/// <summary>Provider-neutral description of a message read from MAPI properties (Outlook object model or a PST file).</summary>
public sealed class MapiMessageData
{
    /// <summary>PR_TRANSPORT_MESSAGE_HEADERS when the message arrived from the Internet; null for sent items and drafts.</summary>
    public string? TransportHeaders { get; set; }
    public string? Subject { get; set; }
    public MapiAddress? Sender { get; set; }
    /// <summary>"Sent on behalf of" representation, when different from the sender.</summary>
    public MapiAddress? From { get; set; }
    public List<MapiAddress> To { get; } = [];
    public List<MapiAddress> Cc { get; } = [];
    public List<MapiAddress> Bcc { get; } = [];
    public List<MapiAddress> ReplyTo { get; } = [];
    public string? InternetMessageId { get; set; }
    public string? InReplyTo { get; set; }
    public string? References { get; set; }
    /// <summary>PR_CLIENT_SUBMIT_TIME.</summary>
    public DateTimeOffset? SentTime { get; set; }
    /// <summary>PR_MESSAGE_DELIVERY_TIME.</summary>
    public DateTimeOffset? ReceivedTime { get; set; }
    public string? TextBody { get; set; }
    public string? HtmlBody { get; set; }
    /// <summary>True when only an RTF body existed and text/HTML was derived from it.</summary>
    public bool BodyDerivedFromRtf { get; set; }
    /// <summary>0 low, 1 normal, 2 high.</summary>
    public int Importance { get; set; } = 1;
    public List<string> Categories { get; } = [];
    public List<MapiAttachmentData> Attachments { get; } = [];
    /// <summary>IPM.Note, IPM.Note.SMIME, IPM.Schedule.Meeting.Request…</summary>
    public string MessageClass { get; set; } = "IPM.Note";
}

public sealed record MapiAddress(string? Name, string? Address)
{
    /// <summary>True when the address is an SMTP address rather than an Exchange legacy DN that could not be resolved.</summary>
    public bool IsSmtp => !string.IsNullOrEmpty(Address) && Address.Contains('@') && !Address.StartsWith("/o=", StringComparison.OrdinalIgnoreCase);
}

public sealed class MapiAttachmentData
{
    public string? FileName { get; set; }
    public string? MimeType { get; set; }
    public string? ContentId { get; set; }
    /// <summary>Referenced from the HTML body (cid:) and hidden from the attachment list.</summary>
    public bool Inline { get; set; }
    /// <summary>Opens the attachment bytes. Called once; the builder disposes the stream.</summary>
    public Func<Stream>? Open { get; set; }
    /// <summary>For attached messages (ATTACH_EMBEDDED_MSG): the embedded message.</summary>
    public MapiMessageData? EmbeddedMessage { get; set; }
    /// <summary>Set when the attachment could not be read (OLE object, linked file, blocked). Reported, never silently dropped.</summary>
    public string? Unreadable { get; set; }
}

/// <summary>
/// Fallback MAPI-to-MIME conversion used when no native converter (IConverterSession) is available, and for PST files.
/// The result is a reconstruction, not the original bytes: every deviation is returned as a fidelity note.
/// </summary>
public static class MapiMimeBuilder
{
    // Structural headers are regenerated for the reconstructed body and must not be copied from the transport headers.
    private static readonly HashSet<string> Structural = new(StringComparer.OrdinalIgnoreCase)
    {
        "Content-Type", "Content-Transfer-Encoding", "MIME-Version", "Content-Disposition", "Content-Length", "Content-ID", "Content-Description",
    };

    public static MimeMessage Build(MapiMessageData data, List<string> notes) => Build(data, notes, 0);

    /// <summary>A built message that also closes the source streams its content is read from, when it is disposed.</summary>
    private sealed class BuiltMessage : MimeMessage
    {
        private readonly List<Stream> _sources = [];

        public void Own(Stream source) => _sources.Add(source);

        protected override void Dispose(bool disposing)
        {
            base.Dispose(disposing);
            if (!disposing) return;
            foreach (var source in _sources)
                try { source.Dispose(); } catch (IOException) { /* a temporary file that is already gone */ }
            _sources.Clear();
        }
    }

    private static MimeMessage Build(MapiMessageData data, List<string> notes, int depth)
    {
        var message = new BuiltMessage();
        message.Headers.Clear();
        var usedTransportHeaders = false;

        if (!string.IsNullOrWhiteSpace(data.TransportHeaders))
        {
            try
            {
                // Outlook stores the header block as text; keep every original header (Received, DKIM, threading…) in order.
                var block = data.TransportHeaders.TrimEnd() + "\r\n\r\n";
                using var ms = new MemoryStream(Encoding.UTF8.GetBytes(block));
                foreach (var h in HeaderList.Load(ms))
                    if (!Structural.Contains(h.Field)) message.Headers.Add(h);
                usedTransportHeaders = message.Headers.Count > 0;
            }
            catch (FormatException) { notes.Add("Stored transport headers could not be parsed; headers were rebuilt from message properties."); }
        }

        if (!usedTransportHeaders)
        {
            var from = data.From ?? data.Sender;
            if (from != null) message.From.Add(ToMailbox(from, notes));
            if (data.From != null && data.Sender != null && !string.Equals(data.From.Address, data.Sender.Address, StringComparison.OrdinalIgnoreCase))
                message.Sender = ToMailbox(data.Sender, notes);
            foreach (var a in data.To) message.To.Add(ToMailbox(a, notes));
            foreach (var a in data.Cc) message.Cc.Add(ToMailbox(a, notes));
            foreach (var a in data.ReplyTo) message.ReplyTo.Add(ToMailbox(a, notes));
            message.Subject = data.Subject ?? "";
            var date = data.SentTime ?? data.ReceivedTime;
            if (date != null) message.Date = date.Value;
            else notes.Add("The message has no sent or received time; no Date header was written.");
            if (!string.IsNullOrWhiteSpace(data.InternetMessageId)) message.MessageId = Fingerprints.NormaliseMessageId(data.InternetMessageId);
            else notes.Add("The message has no Internet Message-ID; none was invented.");
            if (!string.IsNullOrWhiteSpace(data.InReplyTo)) message.InReplyTo = Fingerprints.NormaliseMessageId(data.InReplyTo);
            if (!string.IsNullOrWhiteSpace(data.References))
                foreach (var r in MimeUtils.EnumerateReferences(data.References)) message.References.Add(r);
            if (data.Importance == 2) { message.Importance = MessageImportance.High; }
            else if (data.Importance == 0) { message.Importance = MessageImportance.Low; }
        }

        // BCC is never present in transport headers of received mail; for sent items it is known and preserved.
        if (data.Bcc.Count > 0 && message.Bcc.Count == 0)
            foreach (var a in data.Bcc) message.Bcc.Add(ToMailbox(a, notes));
        if (data.Categories.Count > 0 && !message.Headers.Contains("Keywords"))
            message.Headers.Add("Keywords", string.Join(", ", data.Categories));

        var isMail = data.MessageClass.StartsWith("IPM.Note", StringComparison.OrdinalIgnoreCase);
        if (!isMail)
            notes.Add($"Item class '{data.MessageClass}' is not an ordinary e-mail; it was migrated as a message and item-specific fields may be lost.");

        // A signed or encrypted message is stored as one attachment that holds the protected content exactly as it
        // travelled. When the item has that shape, the attachment IS the body: it is passed on untouched.
        MimeEntity? protectedBody = null;
        if (isMail && data.MessageClass.Contains("SMIME", StringComparison.OrdinalIgnoreCase))
        {
            protectedBody = SmimeBody(data, message);
            if (protectedBody == null)
                notes.Add("Signed or encrypted (S/MIME) message rebuilt from properties: the original signature/encryption wrapper could not be preserved byte-for-byte.");
        }
        if (protectedBody == null && data.BodyDerivedFromRtf)
            notes.Add("The body existed only as Outlook rich text (RTF) and was converted; formatting may differ.");

        message.Body = protectedBody ?? BuildBody(data, notes, depth);
        return message;
    }

    /// <summary>
    /// The body of an S/MIME item, taken from its single attachment ([MS-OXOSMIME] 2.1.3):
    ///   * clear-signed: the attachment is labelled multipart/signed and holds the whole multipart/signed entity,
    ///     Content-Type header included. It is parsed only to find its parts; every byte is written out as stored.
    ///   * opaque-signed or encrypted: the attachment is labelled application/pkcs7-mime (or x-pkcs7-mime, or
    ///     application/octet-stream with a .p7m name) and holds the CMS object. It becomes the one and only body part.
    /// Nothing is decrypted or verified. Returns null when the item does not have that shape; it is then rebuilt like
    /// ordinary mail and reported.
    /// </summary>
    private static MimeEntity? SmimeBody(MapiMessageData data, BuiltMessage owner)
    {
        if (data.Attachments is not [{ Open: not null, EmbeddedMessage: null, Unreadable: null } only]) return null;
        if (!ContentType.TryParse(only.MimeType ?? "", out var declared)) return null;
        var name = string.IsNullOrWhiteSpace(only.FileName) ? "smime.p7m" : only.FileName;
        var clearSigned = declared.IsMimeType("multipart", "signed");
        var opaque = declared.IsMimeType("application", "pkcs7-mime") || declared.IsMimeType("application", "x-pkcs7-mime")
                     || (declared.IsMimeType("application", "octet-stream") && name.EndsWith(".p7m", StringComparison.OrdinalIgnoreCase));
        if (!clearSigned && !opaque) return null;

        // The stream may only be opened once. Whatever happens below, the same stream is what any later use gets.
        var stream = only.Open!();
        only.Open = () => stream;
        if (!stream.CanSeek) return null;

        if (clearSigned)
        {
            MimeEntity? entity = null;
            try
            {
                // Content stays in the source stream, so a signed message with large attachments is not held in memory.
                entity = MimeEntity.Load(stream, MimeContentStorage.Source);
                if (entity is Multipart { Count: >= 2 } && entity.ContentType.IsMimeType("multipart", "signed"))
                {
                    owner.Own(stream);
                    return entity;
                }
            }
            catch (FormatException) { /* not a MIME entity after all */ }
            entity?.Dispose();
            stream.Position = 0;
            return null;
        }

        var type = new ContentType(declared.MediaType, declared.MediaSubtype);
        foreach (var parameter in declared.Parameters) type.Parameters.Add(parameter.Name, parameter.Value);
        // The parameter is optional (RFC 8551 §3.2). It is only added for a ".p7m" object, where the two values below
        // are the only ones the content type can mean; a certificate-only ".p7c" is SignedData as well and is left alone.
        if (!type.IsMimeType("application", "octet-stream") && !type.Parameters.Contains("smime-type")
            && name.EndsWith(".p7m", StringComparison.OrdinalIgnoreCase) && CmsKind(stream) is { } kind)
            type.Parameters.Add("smime-type", kind);
        return new MimePart(type)
        {
            Content = new MimeContent(stream),
            ContentTransferEncoding = ContentEncoding.Base64,
            ContentDisposition = new ContentDisposition(ContentDisposition.Attachment) { FileName = name },
            FileName = name,
        };
    }

    /// <summary>
    /// The smime-type of a CMS object (RFC 8551 §3.2.2), read from the object identifier at the start of its
    /// ContentInfo (RFC 5652): id-signedData 1.2.840.113549.1.7.2 or id-envelopedData 1.2.840.113549.1.7.3.
    /// Null for anything else; the parameter is optional and is never guessed.
    /// </summary>
    private static string? CmsKind(Stream stream)
    {
        Span<byte> head = stackalloc byte[24];
        var n = stream.ReadAtLeast(head, head.Length, throwOnEndOfStream: false);
        stream.Position = 0;
        ReadOnlySpan<byte> pkcs7 = [0x06, 0x09, 0x2A, 0x86, 0x48, 0x86, 0xF7, 0x0D, 0x01, 0x07];
        var at = head[..n].IndexOf(pkcs7);
        // The identifier follows the outer SEQUENCE header directly (two to six bytes, depending on the length form).
        if (at is < 2 or > 6 || at + pkcs7.Length >= n || head[0] != 0x30) return null;
        return head[at + pkcs7.Length] switch
        {
            0x02 => "signed-data",
            0x03 => "enveloped-data",
            _ => null,
        };
    }

    private static MimeEntity BuildBody(MapiMessageData data, List<string> notes, int depth)
    {
        MimeEntity? text = data.TextBody != null ? new TextPart("plain") { Text = data.TextBody } : null;
        MimeEntity? html = data.HtmlBody != null ? new TextPart("html") { Text = data.HtmlBody } : null;

        var inline = new List<MimeEntity>();
        var regular = new List<MimeEntity>();
        foreach (var a in data.Attachments)
        {
            var entity = BuildAttachment(a, notes, depth);
            if (entity == null) continue;
            var referenced = a.Inline && html != null && !string.IsNullOrEmpty(a.ContentId) && data.HtmlBody!.Contains("cid:" + a.ContentId.Trim('<', '>'), StringComparison.OrdinalIgnoreCase);
            (referenced ? inline : regular).Add(entity);
        }

        if (html != null && inline.Count > 0)
        {
            var related = new MultipartRelated { html };
            foreach (var i in inline) related.Add(i);
            html = related;
        }
        MimeEntity body;
        if (text != null && html != null) body = new MultipartAlternative { text, html };
        else body = html ?? text ?? new TextPart("plain") { Text = "" };

        if (regular.Count == 0) return body;
        var mixed = new Multipart("mixed") { body };
        foreach (var r in regular) mixed.Add(r);
        return mixed;
    }

    private static MimeEntity? BuildAttachment(MapiAttachmentData a, List<string> notes, int depth)
    {
        var name = string.IsNullOrWhiteSpace(a.FileName) ? "attachment" : a.FileName;
        if (a.Unreadable != null)
        {
            // Never drop silently: leave a visible marker in the message and report it.
            notes.Add($"Attachment '{name}' could not be read ({a.Unreadable}) and is NOT in the migrated copy.");
            return new TextPart("plain")
            {
                Text = $"[MailBridge] The attachment '{name}' could not be read from the source and was not migrated: {a.Unreadable}\r\n",
                ContentDisposition = new ContentDisposition(ContentDisposition.Attachment) { FileName = name + ".not-migrated.txt" },
            };
        }
        if (a.EmbeddedMessage != null)
        {
            if (depth >= 16) { notes.Add($"Attached message '{name}' is nested too deeply and was not expanded."); return null; }
            var inner = Build(a.EmbeddedMessage, notes, depth + 1);
            return new MessagePart("rfc822") { Message = inner, ContentDisposition = new ContentDisposition(ContentDisposition.Attachment) { FileName = name.EndsWith(".eml", StringComparison.OrdinalIgnoreCase) ? name : name + ".eml" } };
        }
        if (a.Open == null) { notes.Add($"Attachment '{name}' has no readable content and is NOT in the migrated copy."); return null; }

        var type = ContentType.TryParse(a.MimeType ?? "", out var parsed) ? parsed : new ContentType("application", "octet-stream");
        if (a.MimeType == null && MimeTypes.GetMimeType(name) is { } guessed && ContentType.TryParse(guessed, out var g)) type = g;
        if (type.IsMimeType("multipart", "*") || type.IsMimeType("message", "*"))
        {
            // multipart/* and message/* describe structure, not a file: a part of such a type must contain MIME parts
            // or a message and may not be base64-encoded. Labelling a file's bytes that way yields a message that mail
            // clients read as an empty or broken container. The bytes are kept exactly; only the label changes.
            notes.Add($"Attachment '{name}' is a file labelled '{type.MimeType}', a type only a structured part of a message can have; it was migrated unchanged as an ordinary file (application/octet-stream).");
            type = new ContentType("application", "octet-stream");
        }
        var part = new MimePart(type)
        {
            Content = new MimeContent(a.Open()),
            ContentTransferEncoding = ContentEncoding.Base64,
            FileName = name,
        };
        if (!string.IsNullOrEmpty(a.ContentId)) part.ContentId = a.ContentId.Trim('<', '>');
        part.ContentDisposition = new ContentDisposition(a.Inline ? ContentDisposition.Inline : ContentDisposition.Attachment) { FileName = name };
        return part;
    }

    private static MailboxAddress ToMailbox(MapiAddress a, List<string> notes)
    {
        if (a.IsSmtp) return new MailboxAddress(a.Name ?? "", a.Address!);
        // An Exchange legacy DN or empty address cannot be expressed as SMTP. Keep the display name; never invent an address.
        var note = $"Address of '{a.Name ?? a.Address}' is not an Internet address and was kept as a display name only.";
        if (!notes.Contains(note)) notes.Add(note);
        return new MailboxAddress(a.Name ?? a.Address ?? "", "");
    }
}
