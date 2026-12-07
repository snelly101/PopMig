using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace MailBridge.Reporting;

/// <summary>
/// Pseudonymises identifying values and strips message identifiers from free text.
/// Tokens are the first 8 hex digits of an HMAC-SHA-256 keyed per state database, so they are stable between
/// reports from the same database (two redacted reports can be compared) and are not comparable across
/// databases. This is pseudonymisation for sharing with third parties, not encryption.
/// </summary>
public sealed partial class Redactor
{
    private readonly byte[] _key;
    private readonly List<(string Value, string Replacement)> _literals = [];
    private bool _sorted;

    public bool Enabled { get; }

    public Redactor(bool enabled, string keyMaterial)
    {
        Enabled = enabled;
        _key = SHA256.HashData(Encoding.UTF8.GetBytes("MailBridge.Reporting.Redaction.v1|" + keyMaterial));
    }

    /// <summary>Stable token such as <c>Folder-3F2A9C01</c>. Case-insensitive in the value.</summary>
    public string Token(string prefix, string value)
    {
        var mac = HMACSHA256.HashData(_key, Encoding.UTF8.GetBytes(prefix + "|" + value.Trim().ToUpperInvariant()));
        return prefix + "-" + Convert.ToHexString(mac, 0, 4);
    }

    /// <summary>Mail address: the domain is kept, the local part becomes a token. Other labels become an account token.</summary>
    public string Address(string value)
    {
        if (!Enabled || value.Length == 0) return value;
        var at = value.LastIndexOf('@');
        if (at > 0 && at < value.Length - 1 && !value.Contains(' '))
            return Token("user", value).ToLowerInvariant() + "@" + value[(at + 1)..].ToLowerInvariant();
        return Token("Account", value);
    }

    /// <summary>Folder path: the first segment is kept; every deeper segment becomes a token derived from the path up to it.</summary>
    public string Path(string path)
    {
        if (!Enabled || path.Length == 0) return path;
        var parts = path.Split('/');
        if (parts.Length == 1) return path;
        var sb = new StringBuilder(parts[0]);
        var prefix = parts[0];
        for (var i = 1; i < parts.Length; i++)
        {
            prefix += "/" + parts[i];
            sb.Append('/').Append(Token("Folder", prefix));
        }
        return sb.ToString();
    }

    public string Device(string value) => Enabled && value.Length > 0 ? Token("Device", value) : value;
    public string User(string value) => Enabled && value.Length > 0 ? Token("User", value) : value;
    public string Id(string prefix, string value) => Enabled && value.Length > 0 ? Token(prefix, value) : value;

    /// <summary>Register a value that must not survive in free text when redaction is on.</summary>
    public void AddLiteral(string value, string replacement)
    {
        if (!Enabled || value.Length < 3 || value == replacement) return;
        _literals.Add((value, replacement));
        _sorted = false;
    }

    /// <summary>
    /// Clean free text (reasons, error messages, conflict summaries). Always removes anything shaped like a
    /// Message-ID and the given per-item values (subject, message id); with redaction on it also replaces every
    /// registered literal and masks anything that still looks like a mail address.
    /// </summary>
    public string Text(string? text, params string?[] alwaysRemove)
    {
        if (string.IsNullOrEmpty(text)) return "";
        var s = text;
        foreach (var r in alwaysRemove)
            if (!string.IsNullOrWhiteSpace(r) && r.Length >= 3) s = s.Replace(r, "[removed]", StringComparison.OrdinalIgnoreCase);
        s = MessageIdShape().Replace(s, "[message id removed]");
        if (!Enabled) return s;

        if (!_sorted)
        {
            // Longest first, so a full path is replaced before any of its segments.
            var distinct = _literals.GroupBy(l => l.Value, StringComparer.OrdinalIgnoreCase).Select(g => g.First()).ToList();
            distinct.Sort((a, b) => b.Value.Length != a.Value.Length ? b.Value.Length.CompareTo(a.Value.Length) : string.CompareOrdinal(a.Value, b.Value));
            _literals.Clear();
            _literals.AddRange(distinct);
            _sorted = true;
        }
        foreach (var (value, replacement) in _literals)
        {
            if (value.Length > s.Length) continue;
            if (s.Contains(value, StringComparison.OrdinalIgnoreCase)) s = s.Replace(value, replacement, StringComparison.OrdinalIgnoreCase);
        }
        return AddressShape().Replace(s, m => MaskedLocal().IsMatch(m.Value) ? m.Value : Address(m.Value));
    }

    [GeneratedRegex(@"<[^<>\s@]+@[^<>\s]+>")]
    private static partial Regex MessageIdShape();

    [GeneratedRegex(@"[\p{L}\p{N}._%+\-']+@[\p{L}\p{N}\-]+(\.[\p{L}\p{N}\-]+)*")]
    private static partial Regex AddressShape();

    [GeneratedRegex(@"^user-[0-9a-f]{8}@")]
    private static partial Regex MaskedLocal();
}
