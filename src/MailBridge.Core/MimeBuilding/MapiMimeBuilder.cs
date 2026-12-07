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

    private static MimeMessage Build(MapiMessageData data, List<string> notes, int depth)
    {
        var message = new MimeMessage();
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

        if (data.BodyDerivedFromRtf) notes.Add("The body existed only as Outlook rich text (RTF) and was converted; formatting may differ.");
        if (!data.MessageClass.StartsWith("IPM.Note", StringComparison.OrdinalIgnoreCase))
            notes.Add($"Item class '{data.MessageClass}' is not an ordinary e-mail; it was migrated as a message and item-specific fields may be lost.");
        else if (data.MessageClass.Contains("SMIME", StringComparison.OrdinalIgnoreCase))
            notes.Add("Signed or encrypted (S/MIME) message rebuilt from properties: the original signature/encryption wrapper could not be preserved byte-for-byte.");

        message.Body = BuildBody(data, notes, depth);
        return message;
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
        if (a.IsSmtp) return new MailboxAddress(a.Name ?? "", a.Address);
        // An Exchange legacy DN or empty address cannot be expressed as SMTP. Keep the display name; never invent an address.
        var note = $"Address of '{a.Name ?? a.Address}' is not an Internet address and was kept as a display name only.";
        if (!notes.Contains(note)) notes.Add(note);
        return new MailboxAddress(a.Name ?? a.Address ?? "", "");
    }
}
