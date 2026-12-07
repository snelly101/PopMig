using System.Text;
using System.Text.RegularExpressions;
using MailBridge.Core;
using MailBridge.Core.MimeBuilding;
using MimeKit;

namespace MailBridge.Connectors.Pst;

/// <summary>Typed, forgiving access to property values: a value of an unexpected type is treated as absent.</summary>
internal static class PstPropertyExtensions
{
    public static string? Str(this IPstPropertySource source, ushort id)
    {
        if (source.GetProperty(id) is not string s) return null;
        s = s.TrimEnd('\0');
        return s.Length == 0 ? null : s;
    }

    public static int? Int(this IPstPropertySource source, ushort id) => source.GetProperty(id) switch
    {
        int i => i,
        short s => s,
        long l when l is >= int.MinValue and <= int.MaxValue => (int)l,
        uint u when u <= int.MaxValue => (int)u,
        Enum e => Convert.ToInt32(e),
        _ => null,
    };

    public static long? Long(this IPstPropertySource source, ushort id) => source.GetProperty(id) switch
    {
        long l => l,
        int i => i,
        short s => s,
        uint u => u,
        _ => null,
    };

    public static bool? Bool(this IPstPropertySource source, ushort id) => source.GetProperty(id) switch
    {
        bool b => b,
        int i => i != 0,
        short s => s != 0,
        _ => null,
    };

    public static byte[]? Bytes(this IPstPropertySource source, ushort id) => source.GetProperty(id) is byte[] { Length: > 0 } b ? b : null;

    public static DateTimeOffset? Date(this IPstPropertySource source, ushort id)
    {
        if (source.GetProperty(id) is not DateTime dt) return null;
        // 1601-01-01 is FILETIME zero: "not set".
        if (dt.Year <= 1601) return null;
        var utc = dt.Kind == DateTimeKind.Local ? dt.ToUniversalTime() : DateTime.SpecifyKind(dt, DateTimeKind.Utc);
        return new DateTimeOffset(utc, TimeSpan.Zero);
    }
}

/// <summary>The header-level identity of a message, read once and used for both metadata and MIME building.</summary>
internal sealed class PstEnvelope
{
    public string? TransportHeaders;
    public string? Subject;
    public string? MessageId;
    public DateTimeOffset? Sent;
    public DateTimeOffset? Received;
    public MapiAddress? Sender;
    public MapiAddress? From;
    public List<MapiAddress> To = [];
    public List<MapiAddress> Cc = [];
    public List<MapiAddress> Bcc = [];
}

/// <summary>Owns the temporary streams created while one message is converted.</summary>
internal sealed class PstSpool(string tempDirectory) : IDisposable
{
    /// <summary>Attachments up to this declared size are held in memory; larger or unknown sizes go to a temporary file.</summary>
    public const int InMemoryLimit = 1024 * 1024;

    private readonly List<Stream> _streams = [];

    public Stream CreateTempFile() => Track(OpenTempFile(tempDirectory));

    public Stream Create(long? sizeHint) => sizeHint is >= 0 and <= InMemoryLimit ? Track(new MemoryStream()) : CreateTempFile();

    private Stream Track(Stream s) { _streams.Add(s); return s; }

    /// <summary>Stop tracking a stream whose ownership passes to the caller.</summary>
    public void Release(Stream s) => _streams.Remove(s);

    public void Dispose()
    {
        foreach (var s in _streams)
            try { s.Dispose(); } catch (IOException) { /* best effort clean-up of a temporary file */ }
        _streams.Clear();
    }

    internal static FileStream OpenTempFile(string directory)
    {
        try { Directory.CreateDirectory(directory); }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
        { throw new ProviderUnavailableException($"The temporary directory '{directory}' cannot be created: {ex.Message}", ex); }
        var options = new FileStreamOptions
        {
            Mode = FileMode.CreateNew,
            Access = FileAccess.ReadWrite,
            Share = FileShare.None,
            BufferSize = 81920,
            Options = FileOptions.DeleteOnClose,
        };
        // Mail content: keep the spool file private to the service account.
        if (!OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        try { return new FileStream(Path.Combine(directory, $"mb-pst-{Guid.NewGuid():N}.tmp"), options); }
        catch (Exception ex) when (ex is UnauthorizedAccessException || (ex is IOException io && ErrorClass.Classify(io) != ErrorClass.Disk))
        {
            // A broken spool directory is an environment problem, not a property of the message being converted.
            throw new ProviderUnavailableException($"The temporary directory '{directory}' cannot be used for spooling messages: {ex.Message}", ex);
        }
    }
}

/// <summary>Maps PST message properties to the provider-neutral <see cref="MapiMessageData"/> and to engine metadata.</summary>
internal static partial class PstMessageMapper
{
    private const int MaxEmbeddingDepth = 16;

    private static readonly HashSet<string> StructuralHeaders = new(StringComparer.OrdinalIgnoreCase)
    {
        "Content-Type", "Content-Transfer-Encoding", "MIME-Version", "Content-Disposition", "Content-Length", "Content-ID", "Content-Description",
    };

    public static MailFlags ReadFlags(IPstMessage message)
    {
        var flags = MailFlags.None;
        var mapi = message.Int(PstTag.MessageFlags) ?? 0;
        if ((mapi & PstTag.MsgFlagRead) != 0) flags |= MailFlags.Seen;
        if ((mapi & PstTag.MsgFlagUnsent) != 0) flags |= MailFlags.Draft;
        if (message.Int(PstTag.FlagStatus) == 2) flags |= MailFlags.Flagged; // followupFlagged; 1 = followupComplete
        switch (message.Int(0x1081)) // PR_LAST_VERB_EXECUTED
        {
            case 102 or 103: flags |= MailFlags.Answered; break;
            case 104: flags |= MailFlags.Forwarded; break;
        }
        return flags;
    }

    public static PstEnvelope ReadEnvelope(IPstMessage message)
    {
        var envelope = new PstEnvelope
        {
            TransportHeaders = message.Str(PstTag.TransportHeaders),
            Subject = CleanSubject(message.Str(PstTag.Subject)),
            MessageId = message.Str(PstTag.InternetMessageId),
            Sent = message.Date(PstTag.ClientSubmitTime),
            Received = message.Date(PstTag.MessageDeliveryTime),
            Sender = Address(message, PstTag.SenderName, PstTag.SenderSmtpAddress, PstTag.SenderAddrType, PstTag.SenderEmail),
        };
        var representing = Address(message, PstTag.SentRepresentingName, PstTag.SentRepresentingSmtpAddress, PstTag.SentRepresentingAddrType, PstTag.SentRepresentingEmail);
        if (representing != null && (envelope.Sender == null || Differs(representing, envelope.Sender)))
        {
            // Prefer whichever of the two can actually be expressed as an Internet address.
            if (envelope.Sender is { IsSmtp: true } && !representing.IsSmtp) { /* keep the sender as From */ }
            else envelope.From = representing;
        }

        foreach (var r in message.GetRecipients())
        {
            var address = Address(r, PstTag.DisplayName, PstTag.SmtpAddress, PstTag.AddrType, PstTag.EmailAddress);
            if (address == null) continue;
            switch (r.Int(PstTag.RecipientType) ?? 1)
            {
                case 2: envelope.Cc.Add(address); break;
                case 3: envelope.Bcc.Add(address); break;
                case 1: envelope.To.Add(address); break;
                // 0 (originator) and the P1/resend variants are not addressees.
            }
        }
        return envelope;
    }

    /// <summary>
    /// The canonical header fingerprint exactly as it will come out of <see cref="MapiMimeBuilder"/>: from the stored
    /// transport headers when they are usable, otherwise from the same properties the builder writes.
    /// </summary>
    public static (string Fingerprint, string? MessageId, DateTimeOffset? HeaderDate, string? Subject) HeaderIdentity(PstEnvelope e)
    {
        if (!string.IsNullOrWhiteSpace(e.TransportHeaders))
        {
            try
            {
                var bytes = Encoding.UTF8.GetBytes(e.TransportHeaders.TrimEnd() + "\r\n\r\n");
                bool usable;
                using (var probe = new MemoryStream(bytes)) usable = HeaderList.Load(probe).Any(h => !StructuralHeaders.Contains(h.Field));
                if (usable)
                {
                    using var ms = new MemoryStream(bytes);
                    var (fp, mid, date, subject) = Fingerprints.HeaderFromStream(ms);
                    return (fp, mid ?? NormalisedId(e.MessageId), date, subject ?? e.Subject);
                }
            }
            catch (FormatException) { /* the builder falls back to properties as well */ }
        }

        var from = e.From ?? e.Sender;
        var headerDate = e.Sent ?? e.Received;
        var fingerprint = Fingerprints.Header(
            e.MessageId,
            headerDate,
            from is { IsSmtp: true } ? [from.Address!] : [],
            e.To.Concat(e.Cc).Where(a => a.IsSmtp).Select(a => a.Address!),
            e.Subject ?? "");
        return (fingerprint, NormalisedId(e.MessageId), headerDate, e.Subject);
    }

    public static SourceItemMeta BuildMeta(string itemId, IPstMessage message)
    {
        var envelope = ReadEnvelope(message);
        var (fingerprint, messageId, headerDate, subject) = HeaderIdentity(envelope);
        var size = message.Long(PstTag.MessageSize) ?? 0;
        var searchKey = message.Bytes(PstTag.SearchKey);
        var (key, strong) = Fingerprints.Correlation(searchKey != null ? Convert.ToHexStringLower(searchKey) : null, messageId, fingerprint, size);
        return new SourceItemMeta
        {
            ItemId = itemId,
            CorrelationKey = key,
            CorrelationStrong = strong,
            HeaderFingerprint = fingerprint,
            MessageId = messageId,
            Size = size,
            ReceivedDate = envelope.Received,
            HeaderDate = headerDate,
            Flags = ReadFlags(message),
            Subject = subject,
        };
    }

    public static MapiMessageData BuildData(IPstMessage message, PstSpool spool, List<string> notes, int depth = 0)
    {
        var e = ReadEnvelope(message);
        var data = new MapiMessageData
        {
            TransportHeaders = e.TransportHeaders,
            Subject = e.Subject,
            Sender = e.Sender,
            From = e.From,
            InternetMessageId = e.MessageId,
            InReplyTo = message.Str(PstTag.InReplyTo),
            References = message.Str(PstTag.InternetReferences),
            SentTime = e.Sent,
            ReceivedTime = e.Received,
            Importance = message.Int(PstTag.Importance) is { } importance and >= 0 and <= 2 ? importance : 1,
            MessageClass = message.Str(PstTag.MessageClass) ?? "IPM.Note",
        };
        data.To.AddRange(e.To);
        data.Cc.AddRange(e.Cc);
        data.Bcc.AddRange(e.Bcc);

        if (message.GetCategories() is { } categories)
            data.Categories.AddRange(categories.Where(c => !string.IsNullOrWhiteSpace(c)));

        ReadBodies(message, data, notes);

        foreach (var attachment in message.GetAttachments())
            data.Attachments.Add(MapAttachment(attachment, data, spool, notes, depth));
        return data;
    }

    private static void ReadBodies(IPstMessage message, MapiMessageData data, List<string> notes)
    {
        data.TextBody = message.Str(PstTag.Body);
        data.HtmlBody = message.GetProperty(PstTag.Html) switch
        {
            string { Length: > 0 } s => s,
            byte[] { Length: > 0 } b => DecodeHtml(b, message.Int(PstTag.InternetCodepage)),
            _ => null,
        };
        if (data.HtmlBody != null) return;

        var compressed = message.Bytes(PstTag.RtfCompressed);
        if (compressed == null) return;
        try
        {
            var rtf = CompressedRtf.Decompress(compressed);
            if (rtf == null)
            {
                notes.Add("The rich-text (RTF) body could not be decompressed; " + (data.TextBody != null ? "the plain-text body was used." : "the message has no readable body."));
                return;
            }
            var (kind, text) = RtfText.Convert(rtf);
            switch (kind)
            {
                case RtfKind.EncapsulatedHtml when !string.IsNullOrWhiteSpace(text):
                    data.HtmlBody = text;
                    data.BodyDerivedFromRtf = true;
                    break;
                case RtfKind.EncapsulatedText:
                    data.TextBody ??= text;
                    break;
                default:
                    // PR_NATIVE_BODY_INFO = 1 means the message was written as plain text and the RTF is only Outlook's synchronised copy.
                    if (message.Int(PstTag.NativeBody) == 1 && data.TextBody != null) break;
                    data.TextBody ??= text;
                    data.BodyDerivedFromRtf = true;
                    break;
            }
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            notes.Add($"The rich-text (RTF) body could not be converted ({ex.Message}); " + (data.TextBody != null ? "the plain-text body was used." : "the message has no readable body."));
        }
    }

    private static MapiAttachmentData MapAttachment(IPstAttachment attachment, MapiMessageData owner, PstSpool spool, List<string> notes, int depth)
    {
        var result = new MapiAttachmentData();
        try
        {
            result.FileName = attachment.Str(PstTag.AttachLongFilename) ?? attachment.Str(PstTag.AttachFilename) ?? attachment.Str(PstTag.DisplayName);
            result.MimeType = attachment.Str(PstTag.AttachMimeTag);
            result.ContentId = attachment.Str(PstTag.AttachContentId)?.Trim('<', '>');
            if (string.IsNullOrWhiteSpace(result.ContentId)) result.ContentId = null;

            var rendered = ((attachment.Int(PstTag.AttachFlags) ?? 0) & PstTag.AttachRenderedInBody) != 0;
            var hidden = attachment.Bool(PstTag.AttachmentHidden) == true;
            var referenced = result.ContentId != null && owner.HtmlBody != null && owner.HtmlBody.Contains("cid:" + result.ContentId, StringComparison.OrdinalIgnoreCase);
            result.Inline = result.ContentId != null && (rendered || hidden || referenced);

            var method = attachment.Int(PstTag.AttachMethod) ?? PstTag.AttachByValue;
            switch (method)
            {
                case PstTag.AttachByValue:
                    {
                        var stream = spool.Create(attachment.Int(PstTag.AttachSize));
                        attachment.CopyContentTo(stream);
                        stream.Position = 0;
                        result.Open = () => stream;
                        break;
                    }
                case PstTag.AttachEmbeddedMessage:
                    if (depth >= MaxEmbeddingDepth) { result.Unreadable = "attached messages are nested too deeply"; break; }
                    var inner = attachment.OpenEmbeddedMessage();
                    if (inner == null) { result.Unreadable = "the attached message could not be opened"; break; }
                    result.EmbeddedMessage = BuildData(inner, spool, notes, depth + 1);
                    result.FileName ??= result.EmbeddedMessage.Subject;
                    break;
                case PstTag.AttachOle:
                    result.Unreadable = "embedded OLE object, not a file";
                    break;
                case PstTag.AttachByReference or PstTag.AttachByRefResolve or PstTag.AttachByRefOnly:
                    result.Unreadable = "linked file (attached by reference; the content is not stored in the PST)";
                    break;
                case 7:
                    result.Unreadable = "cloud attachment link; the content is not stored in the PST";
                    break;
                default:
                    result.Unreadable = method == 0 ? "the attachment has no data" : $"unsupported attachment method {method}";
                    break;
            }
        }
        catch (IOException io) when (io is not EndOfStreamException) { throw; } // disk full, or the PST itself became unreachable
        catch (Exception ex) when (ex is not (OperationCanceledException or OutOfMemoryException or ProviderUnavailableException))
        {
            result.Open = null;
            result.EmbeddedMessage = null;
            result.Unreadable = $"the attachment is damaged in the PST: {ex.Message}";
        }
        return result;
    }

    internal static string DecodeHtml(byte[] html, int? codePage)
    {
        if (html.AsSpan().StartsWith(Encoding.UTF8.Preamble)) return Encoding.UTF8.GetString(html, 3, html.Length - 3);
        Encoding? encoding = codePage is > 0 ? CodePages.Get(codePage.Value) : null;
        if (encoding == null)
        {
            // No PR_INTERNET_CPID: trust a charset declared in the markup, then valid UTF-8, then Windows-1252.
            var head = Encoding.Latin1.GetString(html, 0, Math.Min(html.Length, 4096));
            var match = CharsetPattern().Match(head);
            if (match.Success)
            {
                CodePages.EnsureRegistered();
                try { encoding = Encoding.GetEncoding(match.Groups[1].Value); } catch (ArgumentException) { encoding = null; }
            }
        }
        if (encoding == null)
        {
            try { return new UTF8Encoding(false, throwOnInvalidBytes: true).GetString(html); }
            catch (DecoderFallbackException) { encoding = CodePages.Get(1252) ?? Encoding.Latin1; }
        }
        return encoding.GetString(html);
    }

    /// <summary>
    /// In a PST the subject may start with a two-character prefix marker (0x01 followed by the prefix length);
    /// it is not part of the subject text.
    /// </summary>
    internal static string? CleanSubject(string? subject)
    {
        if (subject == null) return null;
        if (subject.Length >= 2 && subject[0] == '\u0001') subject = subject[2..];
        else if (subject.Length == 1 && subject[0] == '\u0001') subject = "";
        return subject;
    }

    private static MapiAddress? Address(IPstPropertySource source, ushort nameId, ushort smtpId, ushort typeId, ushort emailId)
    {
        var name = source.Str(nameId);
        var smtp = source.Str(smtpId);
        var email = source.Str(emailId);
        var type = source.Str(typeId);
        string? address;
        if (smtp != null && smtp.Contains('@')) address = smtp.Trim();
        else if (email != null && (string.Equals(type, "SMTP", StringComparison.OrdinalIgnoreCase) || (type == null && email.Contains('@')))) address = email.Trim();
        else address = email; // Exchange legacy DN, fax… – the builder keeps the display name and reports it
        if (name == null && address == null) return null;
        // Outlook often stores the address as the display name, sometimes wrapped in quotes.
        if (name != null && address != null && string.Equals(name.Trim('\'', '"'), address, StringComparison.OrdinalIgnoreCase)) name = null;
        return new MapiAddress(name, address);
    }

    private static bool Differs(MapiAddress a, MapiAddress b) =>
        a.Address != null && b.Address != null
            ? !string.Equals(a.Address, b.Address, StringComparison.OrdinalIgnoreCase)
            : !string.Equals(a.Name, b.Name, StringComparison.OrdinalIgnoreCase);

    private static string? NormalisedId(string? id) => Fingerprints.NormaliseMessageId(id) is { Length: > 0 } s ? s : null;

    [GeneratedRegex("""charset\s*=\s*["']?\s*([A-Za-z0-9_\-:.]+)""", RegexOptions.IgnoreCase)]
    private static partial Regex CharsetPattern();
}
