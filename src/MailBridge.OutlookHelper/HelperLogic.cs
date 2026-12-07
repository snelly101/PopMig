using System.Text;
using MailBridge.Core;
using MailBridge.Outlook.Protocol;

namespace MailBridge.OutlookHelper;

/// <summary>
/// The parts of the helper that are plain computation: no COM, no Windows API. Kept apart so they can be
/// unit-tested on any platform (the test project compiles this file as source).
/// </summary>
public static class HelperLogic
{
    // MAPI message flags (PR_MESSAGE_FLAGS).
    public const int MsgFlagRead = 0x1;
    public const int MsgFlagUnsent = 0x8;

    // Outlook object model constants (OlAccountType, OlExchangeStoreType).
    public const int AccountExchange = 0, AccountImap = 1, AccountPop3 = 2, AccountHttp = 3, AccountEas = 4, AccountOther = 5;
    public const int ExchangeStoreNotExchange = 3;

    /// <summary>Upper-case hexadecimal form of an identifier that Outlook returns either as bytes or already as a hex string.</summary>
    public static string? ToHex(object? value) => value switch
    {
        byte[] { Length: > 0 } bytes => Convert.ToHexString(bytes),
        string { Length: > 0 } s => s.Trim().ToUpperInvariant(),
        _ => null,
    };

    /// <summary>Maps MAPI state to the wire flags. Reading these never changes the item.</summary>
    /// <param name="messageFlags">PR_MESSAGE_FLAGS.</param>
    /// <param name="flagStatus">PR_FLAG_STATUS: 2 = flagged for follow-up.</param>
    /// <param name="lastVerb">PR_LAST_VERB_EXECUTED: 102 reply, 103 reply to all, 104 forward.</param>
    public static int Flags(int messageFlags, int? flagStatus, int? lastVerb)
    {
        var flags = 0;
        if ((messageFlags & MsgFlagRead) != 0) flags |= WireFlags.Seen;
        if ((messageFlags & MsgFlagUnsent) != 0) flags |= WireFlags.Draft;
        if (flagStatus == 2) flags |= WireFlags.Flagged;
        if (lastVerb is 102 or 103) flags |= WireFlags.Answered;
        if (lastVerb == 104) flags |= WireFlags.Forwarded;
        return flags;
    }

    /// <summary>
    /// Correlation key of an Outlook item: equal for the same message wherever it lies in the same Outlook data.
    /// PR_SEARCH_KEY survives a move (while EntryID may not), which is what makes the key strong.
    ///
    /// Caveat: a COPY made inside Outlook keeps the search key of its original, so two distinct occurrences can
    /// share one key. That is expected: the engine tells a copy from a move by checking whether the original
    /// occurrence is still present in its folder.
    /// </summary>
    public static (string Key, bool Strong) CorrelationKey(string? searchKeyHex, string? internetMessageId, DateTimeOffset? deliveryOrSubmitTime, string? senderAddress, string? subject)
    {
        var search = (searchKeyHex ?? "").Trim().ToUpperInvariant();
        var mid = Fingerprints.NormaliseMessageId(internetMessageId);
        var time = deliveryOrSubmitTime?.ToUniversalTime().ToUnixTimeSeconds().ToString() ?? "";
        var sender = (senderAddress ?? "").Trim().ToLowerInvariant();
        // Table columns can truncate long strings; cap the subject so a truncated and a full reading agree.
        var subj = Fingerprints.NormaliseText(subject);
        if (subj.Length > 200) subj = subj[..200];
        return (Fingerprints.Hash($"{search}\n{mid}\n{time}\n{sender}\n{subj}"), search.Length > 0);
    }

    /// <summary>Fingerprint of PR_TRANSPORT_MESSAGE_HEADERS; null when the item has no stored Internet headers.</summary>
    public static (string Fingerprint, string? MessageId, DateTimeOffset? Date)? HeaderFingerprint(string? transportHeaders)
    {
        if (string.IsNullOrWhiteSpace(transportHeaders)) return null;
        try
        {
            using var ms = new MemoryStream(Encoding.UTF8.GetBytes(transportHeaders.TrimEnd() + "\r\n\r\n"));
            var (fingerprint, messageId, date, _) = Fingerprints.HeaderFromStream(ms);
            return (fingerprint, messageId, date);
        }
        catch (FormatException) { return null; }
    }

    /// <summary>
    /// Classifies a store from what the object model reports. <c>Store.IsDataFileStore</c> is deliberately not
    /// used: it is False for IMAP stores and says nothing reliable about POP3 delivery files.
    /// </summary>
    /// <param name="deliveringAccountTypes">OlAccountType of every account whose DeliveryStore is this store.</param>
    public static string ClassifyStore(string? filePath, int? exchangeStoreType, IReadOnlyCollection<int> deliveringAccountTypes)
    {
        if (deliveringAccountTypes.Contains(AccountPop3)) return StoreKinds.Pop3DeliveryPst;
        if (deliveringAccountTypes.Contains(AccountImap)) return StoreKinds.Imap;
        if (deliveringAccountTypes.Contains(AccountExchange)) return StoreKinds.ExchangeOst;
        if (exchangeStoreType is { } t && t != ExchangeStoreNotExchange) return StoreKinds.ExchangeOst;
        if (deliveringAccountTypes.Count == 0 && filePath != null && filePath.EndsWith(".pst", StringComparison.OrdinalIgnoreCase)) return StoreKinds.ArchivePst;
        return StoreKinds.Other;
    }

    public static List<string> StoreWarnings(string kind, IReadOnlyCollection<string> deliveringAddresses)
    {
        var warnings = new List<string>();
        if (deliveringAddresses.Count > 1)
            warnings.Add($"{deliveringAddresses.Count} accounts ({string.Join(", ", deliveringAddresses)}) deliver into this one data file. Outlook does not record which account a stored message belongs to, so their mail cannot be separated.");
        if (kind == StoreKinds.Imap)
            warnings.Add("IMAP cache: Outlook may hold only the headers of some messages. Those cannot be copied until Outlook has downloaded them.");
        if (kind == StoreKinds.ExchangeOst)
            warnings.Add("Exchange mailbox: items outside the cached period are not visible through Outlook.");
        return warnings;
    }

    /// <summary>Outlook stores categories as one string separated by the regional list separator.</summary>
    public static List<string> SplitCategories(string? categories) =>
        string.IsNullOrWhiteSpace(categories) ? [] : [.. categories.Split([',', ';'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Distinct(StringComparer.OrdinalIgnoreCase)];

    /// <summary>Outlook represents "no date" as 1 January 4501; MAPI times read by property tag are UTC.</summary>
    public static DateTimeOffset? ToUtc(object? value)
    {
        if (value is not DateTime dt || dt.Year >= 4500 || dt.Year < 1900) return null;
        return new DateTimeOffset(DateTime.SpecifyKind(dt, DateTimeKind.Utc));
    }

    public static int? ToInt(object? value) => value switch
    {
        int i => i,
        short s => s,
        long l => (int)l,
        uint u => (int)u,
        byte b => b,
        bool f => f ? 1 : 0,
        double d => (int)d,
        _ => null,
    };

    /// <summary>Identifier epoch of every folder in a store: EntryIDs mean nothing outside the store that issued them.</summary>
    public static string Epoch(string storeId) => "outlook:" + Fingerprints.Hash(storeId.Trim().ToUpperInvariant())[..16];

    /// <summary>Token that changes whenever the folder's contents do. Null when the store does not report a commit time.</summary>
    public static string? ChangeToken(int itemCount, int? unreadCount, DateTimeOffset? localCommitTimeMax, int? deletedCountTotal)
    {
        if (localCommitTimeMax == null) return null;
        return $"{itemCount}:{unreadCount?.ToString() ?? "-"}:{localCommitTimeMax.Value.UtcTicks}:{deletedCountTotal?.ToString() ?? "-"}";
    }
}
