using System.Buffers.Binary;

namespace MailBridge.Connectors.Pst;

public enum PstFormat
{
    Unknown = 0,
    /// <summary>Outlook 97–2002 format (wVer 14/15): 32-bit offsets, 2 GB limit, 8-bit strings in the creator's code page.</summary>
    Ansi = 1,
    /// <summary>Outlook 2003+ format (wVer 23; 21 is tolerated as written by some tools).</summary>
    Unicode = 2,
    /// <summary>Unicode with 4K pages (wVer 36). Written by Outlook 2013+ for OST files only.</summary>
    Unicode4K = 3,
}

public enum PstEncryption
{
    Unknown = 0,
    /// <summary>NDB_CRYPT_NONE.</summary>
    None = 1,
    /// <summary>NDB_CRYPT_PERMUTE – Outlook's default "compressible encryption".</summary>
    Compressible = 2,
    /// <summary>NDB_CRYPT_CYCLIC – "high encryption".</summary>
    High = 3,
}

public enum PstLockState
{
    /// <summary>Not determined (the file is missing).</summary>
    Unknown = 0,
    /// <summary>The file could be opened for shared reading: no other process is writing to it.</summary>
    Free = 1,
    /// <summary>Another process (normally Outlook) holds the file open in a way that forbids shared reading.</summary>
    Locked = 2,
    /// <summary>The current user is not permitted to read the file.</summary>
    AccessDenied = 3,
}

/// <summary>What can be learnt about a PST from the file system and its header, without parsing its contents.</summary>
public sealed record PstFileInfo
{
    public required string Path { get; init; }
    public bool Exists { get; init; }
    public long Length { get; init; }
    public DateTime LastWriteTimeUtc { get; init; }
    public PstLockState LockState { get; init; }
    public PstFormat Format { get; init; }
    /// <summary>Raw wVer from the header (14/15 ANSI, 21/23 Unicode, 36 Unicode 4K).</summary>
    public int FormatVersion { get; init; }
    /// <summary>True when the header's client signature says the file is an offline cache (.ost), not a personal folders file.</summary>
    public bool IsOst { get; init; }
    public PstEncryption Encryption { get; init; }
    /// <summary>File size recorded in the header (ibFileEof); smaller than <see cref="Length"/> is normal, larger means truncation.</summary>
    public long? DeclaredLength { get; init; }
    /// <summary>Why the file cannot be migrated as a standalone PST; null when it can.</summary>
    public string? Problem { get; init; }
    public IReadOnlyList<string> Warnings { get; init; } = [];

    public bool Usable => Problem == null;

    public string FormatDescription => Format switch
    {
        PstFormat.Ansi => "ANSI (Outlook 97–2002)",
        PstFormat.Unicode => "Unicode (Outlook 2003 or later)",
        PstFormat.Unicode4K => "Unicode, 4K pages",
        _ => "unknown",
    };

    public string EncryptionDescription => Encryption switch
    {
        PstEncryption.None => "none",
        PstEncryption.Compressible => "compressible encryption",
        PstEncryption.High => "high encryption",
        _ => "unknown",
    };

    /// <summary>
    /// Changes whenever the file is replaced or rewritten. Used as the identifier epoch of every folder:
    /// node ids are only meaningful within one unchanged file.
    /// </summary>
    public string Identity => $"pst-{Length:x}-{LastWriteTimeUtc.Ticks:x}";
}

/// <summary>Cheap, read-only checks on a PST file for the account wizard and for the connector's pre-flight.</summary>
public static class PstInspector
{
    public const string OutlookHoldsFileMessage =
        "The PST file is open in another program, most likely attached in Outlook. A PST that is attached in Outlook must be migrated " +
        "through the Outlook connector: MailBridge never parses a live PST behind Outlook's back. Either add the Outlook store as the source, " +
        "or detach the data file in Outlook (and close Outlook) and try again.";

    private const int HeaderBytes = 564; // large enough for both header layouts up to bCryptMethod

    /// <summary>
    /// Inspect the file. Never modifies it (opened with <see cref="FileAccess.Read"/> and <see cref="FileShare.Read"/>),
    /// and never throws for the ordinary failure cases: they are reported through <see cref="PstFileInfo.Problem"/>.
    /// </summary>
    public static PstFileInfo Inspect(string path)
    {
        ArgumentNullException.ThrowIfNull(path);
        if (string.IsNullOrWhiteSpace(path)) return new PstFileInfo { Path = path, Problem = "No PST file path is configured." };

        FileInfo file;
        try { file = new FileInfo(path); }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        { return new PstFileInfo { Path = path, Problem = $"'{path}' is not a valid file path: {ex.Message}" }; }

        if (!file.Exists)
            return new PstFileInfo { Path = path, Problem = Directory.Exists(path) ? $"'{path}' is a folder, not a PST file." : $"The PST file '{path}' does not exist or is not reachable." };

        var info = new PstFileInfo { Path = path, Exists = true, Length = file.Length, LastWriteTimeUtc = file.LastWriteTimeUtc };
        if (file.Length == 0)
            return info with { Problem = $"The PST file '{path}' is empty (0 bytes)." };

        var header = new byte[HeaderBytes];
        int read;
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 4096, FileOptions.SequentialScan);
            read = stream.ReadAtLeast(header, header.Length, throwOnEndOfStream: false);
        }
        catch (UnauthorizedAccessException ex)
        {
            return info with { LockState = PstLockState.AccessDenied, Problem = $"Access to the PST file '{path}' was denied: {ex.Message}" };
        }
        catch (FileNotFoundException)
        {
            return new PstFileInfo { Path = path, Problem = $"The PST file '{path}' does not exist or is not reachable." };
        }
        catch (IOException)
        {
            // Sharing violation: somebody has it open for writing or exclusively.
            return info with { LockState = PstLockState.Locked, Problem = OutlookHoldsFileMessage };
        }

        info = info with { LockState = PstLockState.Free };
        if (read < 4 || !header.AsSpan(0, 4).SequenceEqual("!BDN"u8))
            return info with { Problem = $"'{path}' is not an Outlook data file: the \"!BDN\" signature is missing." };
        if (read < 12)
            return info with { Problem = $"The PST file '{path}' is truncated: its header is incomplete." };

        var client = header.AsSpan(8, 2);
        var isOst = client.SequenceEqual("SO"u8);
        int version = BinaryPrimitives.ReadUInt16LittleEndian(header.AsSpan(10, 2));
        var format = version switch
        {
            14 or 15 => PstFormat.Ansi,
            21 or 23 => PstFormat.Unicode,
            36 => PstFormat.Unicode4K,
            _ => PstFormat.Unknown,
        };
        info = info with { Format = format, FormatVersion = version, IsOst = isOst };

        if (format == PstFormat.Unknown)
            return info with { Problem = $"'{path}' has an unsupported Outlook data file version ({version}). Supported: ANSI (14, 15) and Unicode (21, 23, 36)." };
        if (!isOst && !client.SequenceEqual("SM"u8))
            return info with { Problem = $"'{path}' has an unexpected client signature in its header and is not a personal folders (PST) file." };

        // bCryptMethod and ibFileEof sit at different offsets in the two header layouts ([MS-PST] 2.2.2.6).
        var (cryptOffset, minHeader) = format == PstFormat.Ansi ? (461, 512) : (513, 564);
        if (read < minHeader || file.Length < minHeader)
            return info with { Problem = $"The PST file '{path}' is truncated: its header is incomplete ({file.Length} bytes)." };

        var warnings = new List<string>();
        var encryption = header[cryptOffset] switch
        {
            0 => PstEncryption.None,
            1 => PstEncryption.Compressible,
            2 => PstEncryption.High,
            _ => PstEncryption.Unknown,
        };
        long declared = format == PstFormat.Ansi
            ? BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(168, 4))
            : BinaryPrimitives.ReadInt64LittleEndian(header.AsSpan(184, 8));
        info = info with { Encryption = encryption, DeclaredLength = declared };

        if (encryption == PstEncryption.Unknown)
            return info with { Problem = $"The PST file '{path}' uses an unknown encryption method ({header[cryptOffset]}); it cannot be read." };
        if (isOst)
            return info with { Problem = $"'{path}' is an offline cache (OST), not a personal folders file. An OST belongs to a mail profile and must be migrated through the Outlook connector." };

        if (declared > file.Length)
            warnings.Add($"The file is shorter ({file.Length:N0} bytes) than its header says ({declared:N0} bytes): it is probably truncated and some folders or items may be unreadable.");
        if (format == PstFormat.Ansi)
            warnings.Add("ANSI PST (Outlook 97–2002): text is stored in the creator's code page; non-ASCII characters in subjects, names and plain-text bodies may not convert correctly.");
        if (format == PstFormat.Unicode4K)
            warnings.Add("The file uses the 4K-page Unicode layout that Outlook writes for OST files; reading it as a PST is less well tested.");
        if (encryption == PstEncryption.High)
            warnings.Add("The file uses 'high encryption' (NDB_CRYPT_CYCLIC).");

        return info with { Warnings = warnings };
    }
}
