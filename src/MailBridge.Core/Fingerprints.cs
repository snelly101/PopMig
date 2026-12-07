using System.Security.Cryptography;
using System.Text;
using MimeKit;

namespace MailBridge.Core;

/// <summary>
/// Fingerprints used for matching. None of them is ever, on its own, proof of ownership or of a move:
/// they narrow candidates; ownership comes from server-returned identities and the operation journal.
/// </summary>
public static class Fingerprints
{
    public static readonly string[] IndexHeaderFields = ["Message-ID", "Date", "From", "To", "Cc", "Subject"];

    /// <summary>
    /// Canonical header fingerprint. Computed identically for the source (when real headers exist),
    /// for the uploaded MIME and for the destination index.
    /// </summary>
    public static string Header(string? messageId, DateTimeOffset? date, IEnumerable<string> from, IEnumerable<string> toAndCc, string? subject)
    {
        var sb = new StringBuilder();
        sb.Append(NormaliseMessageId(messageId)).Append('\n');
        sb.Append(date?.ToUniversalTime().ToUnixTimeSeconds().ToString() ?? "").Append('\n');
        sb.AppendJoin(',', from.Select(a => a.Trim().ToLowerInvariant()).Where(a => a.Length > 0).Order(StringComparer.Ordinal)).Append('\n');
        sb.AppendJoin(',', toAndCc.Select(a => a.Trim().ToLowerInvariant()).Where(a => a.Length > 0).Order(StringComparer.Ordinal)).Append('\n');
        sb.Append(NormaliseText(subject));
        return Hash(sb.ToString());
    }

    public static string Header(MimeMessage m) => Header(
        m.MessageId,
        m.Headers.Contains(HeaderId.Date) ? m.Date : null,
        m.From.Mailboxes.Select(x => x.Address),
        m.To.Mailboxes.Concat(m.Cc.Mailboxes).Select(x => x.Address),
        m.Subject);

    /// <summary>Parse a raw header block (or a full message) and fingerprint it.</summary>
    public static (string Fingerprint, string? MessageId, DateTimeOffset? Date, string? Subject) HeaderFromStream(Stream headers)
    {
        var start = headers.CanSeek ? headers.Position : 0;
        try { return HeaderFromList(HeaderList.Load(headers)); }
        catch (FormatException)
        {
            // A message whose headers cannot be parsed must not stop its folder or its account. It is identified
            // by its raw bytes instead and carries no Message-ID, so it is never matched to anything on weak evidence.
            if (!headers.CanSeek) return ("raw:unparseable", null, null, null);
            headers.Position = start;
            return ("raw:" + RawHash(headers), null, null, null);
        }
    }

    /// <summary>Hash of the first 256 KiB of a stream, for content that cannot be parsed as a message.</summary>
    private static string RawHash(Stream stream)
    {
        var buffer = new byte[256 * 1024];
        int read, total = 0;
        while (total < buffer.Length && (read = stream.Read(buffer, total, buffer.Length - total)) > 0) total += read;
        return Convert.ToHexStringLower(SHA256.HashData(buffer.AsSpan(0, total)))[..40];
    }

    public static (string Fingerprint, string? MessageId, DateTimeOffset? Date, string? Subject) HeaderFromList(HeaderList list)
    {
        var m = new MimeMessage(list.Select(h => h));
        var hasDate = list.Contains(HeaderId.Date);
        return (Header(m), NullIfEmpty(m.MessageId), hasDate ? m.Date : null, m.Subject);
    }

    public static string NormaliseMessageId(string? id) =>
        string.IsNullOrWhiteSpace(id) ? "" : id.Trim().TrimStart('<').TrimEnd('>').Trim();

    public static string NormaliseText(string? s)
    {
        if (string.IsNullOrEmpty(s)) return "";
        var sb = new StringBuilder(s.Length);
        var space = false;
        foreach (var ch in s.Normalize(NormalizationForm.FormC))
        {
            if (char.IsWhiteSpace(ch)) { space = sb.Length > 0; continue; }
            if (space) { sb.Append(' '); space = false; }
            sb.Append(ch);
        }
        return sb.ToString();
    }

    /// <summary>Correlation key for providers that expose real RFC 5322 metadata (IMAP, POP3, PST).</summary>
    public static (string Key, bool Strong) Correlation(string? providerStrongId, string? messageId, string headerFingerprint, long size)
    {
        var mid = NormaliseMessageId(messageId);
        var strong = !string.IsNullOrEmpty(providerStrongId) || mid.Length > 0;
        return (Hash($"{providerStrongId}\n{mid}\n{headerFingerprint}\n{size}"), strong);
    }

    public static string Hash(string s) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(s)))[..40];

    private static string? NullIfEmpty(string? s) => string.IsNullOrEmpty(s) ? null : s;

    /// <summary>
    /// Fingerprint of decoded content: every leaf part's decoded bytes (text normalised for line endings
    /// and charset) plus the key headers. Survives transport re-encoding, re-wrapped boundaries and
    /// header re-folding, so it can compare source with destination where raw bytes legitimately differ.
    /// </summary>
    public static ContentFingerprint Content(Stream mime)
    {
        if (mime.CanSeek) mime.Position = 0;
        // persistent: content stays in the (file-backed) stream instead of being copied into memory.
        ContentFingerprint fp;
        try
        {
            var message = new MimeParser(mime, MimeFormat.Entity, mime.CanSeek ? MimeContentStorage.Source : MimeContentStorage.Memory).ParseMessage();
            fp = Content(message);
        }
        catch (FormatException) when (mime.CanSeek)
        {
            // Not parseable as MIME: compare the raw bytes. Identical bytes still verify as identical.
            mime.Position = 0;
            var raw = "raw:" + RawHash(mime);
            fp = new ContentFingerprint(raw, raw, []);
        }
        if (mime.CanSeek) mime.Position = 0;
        return fp;
    }

    public static ContentFingerprint Content(MimeMessage message)
    {
        var parts = new List<PartFingerprint>();
        if (message.Body != null) Collect(message.Body, parts, 0);
        var sb = new StringBuilder();
        sb.Append(Header(message)).Append('\n');
        foreach (var p in parts) sb.Append(p.Kind).Append(':').Append(p.Hash).Append('\n');
        return new ContentFingerprint(Hash(sb.ToString()), Header(message), parts);
    }

    private static void Collect(MimeEntity entity, List<PartFingerprint> parts, int depth)
    {
        if (depth > 64) { parts.Add(new PartFingerprint("too-deep", "", 0, false, null)); return; }
        switch (entity)
        {
            case Multipart mp:
                foreach (var child in mp) Collect(child, parts, depth + 1);
                break;
            case MessagePart msg:
                if (msg.Message != null)
                {
                    var inner = Content(msg.Message);
                    parts.Add(new PartFingerprint("message/rfc822", inner.Hash, 0, true, msg.ContentDisposition?.FileName));
                }
                break;
            case TextPart text:
                {
                    string decoded;
                    try { decoded = text.Text ?? ""; } catch { decoded = ""; }
                    var normalised = decoded.Replace("\r\n", "\n").Replace('\r', '\n').TrimEnd('\n', ' ', '\t');
                    var bytes = Encoding.UTF8.GetBytes(normalised);
                    parts.Add(new PartFingerprint(text.ContentType.MimeType.ToLowerInvariant(), Convert.ToHexStringLower(SHA256.HashData(bytes))[..40], bytes.Length, text.IsAttachment, text.FileName));
                    break;
                }
            case MimePart part:
                {
                    using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                    long length = 0;
                    if (part.Content != null)
                    {
                        using var decoded = part.Content.Open();
                        var buffer = new byte[81920];
                        int n;
                        while ((n = decoded.Read(buffer, 0, buffer.Length)) > 0) { sha.AppendData(buffer, 0, n); length += n; }
                    }
                    var isAttachment = part.IsAttachment || !string.IsNullOrEmpty(part.FileName);
                    parts.Add(new PartFingerprint(part.ContentType.MimeType.ToLowerInvariant(), Convert.ToHexStringLower(sha.GetHashAndReset())[..40], length, isAttachment, part.FileName));
                    break;
                }
        }
    }
}

public sealed record PartFingerprint(string Kind, string Hash, long DecodedLength, bool IsAttachment, string? FileName);

public sealed record ContentFingerprint(string Hash, string HeaderFingerprint, IReadOnlyList<PartFingerprint> Parts)
{
    public int AttachmentCount => Parts.Count(p => p.IsAttachment);

    /// <summary>Human-readable differences, used by deep verification reports.</summary>
    public IReadOnlyList<string> Diff(ContentFingerprint other)
    {
        var diffs = new List<string>();
        if (HeaderFingerprint != other.HeaderFingerprint) diffs.Add("Key headers differ (Message-ID, Date, participants or subject).");
        if (Parts.Count != other.Parts.Count) diffs.Add($"Part count differs: {Parts.Count} vs {other.Parts.Count}.");
        var mine = Parts.Select(p => p.Kind + ":" + p.Hash).ToList();
        foreach (var p in other.Parts.Select(p => p.Kind + ":" + p.Hash)) mine.Remove(p);
        if (mine.Count > 0) diffs.Add($"{mine.Count} part(s) have different decoded content ({string.Join(", ", mine.Select(m => m.Split(':')[0]).Distinct())}).");
        if (AttachmentCount != other.AttachmentCount) diffs.Add($"Attachment count differs: {AttachmentCount} vs {other.AttachmentCount}.");
        return diffs;
    }
}
