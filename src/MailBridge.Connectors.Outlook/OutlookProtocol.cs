using System.Text.Json;
using System.Text.Json.Serialization;

namespace MailBridge.Outlook.Protocol;

// -----------------------------------------------------------------------------------------------
// Wire protocol between the MailBridge agent and MailBridge.OutlookHelper.exe.
//
// Transport: the helper's stdin (agent → helper) and stdout (helper → agent), UTF-8 without BOM,
// one JSON object per line ("JSON lines"). The helper's stderr carries free-text diagnostics only.
//
//   request   {"v":1,"id":7,"op":"listFolders","args":{...}}
//   response  {"v":1,"id":7,"ok":true,"result":{...}}
//             {"v":1,"id":7,"ok":true,"more":true,"result":{...}}     partial; further lines follow
//             {"v":1,"id":7,"ok":false,"error":{"code":"store-unavailable","message":"…"}}
//   event     {"v":1,"event":"changeHint","data":{"storeId":"…","folderId":null}}
//
// Every response carries the id of its request. Responses may arrive in any order. A long listing
// may be split into several partial responses ("more": true); the last line has no "more".
//
// This file is compiled into both the agent-side connector and the helper (linked as source), so it
// must depend on nothing but the base class library.
// -----------------------------------------------------------------------------------------------

public static class OutlookProtocol
{
    /// <summary>Incremented on any incompatible change. Agent and helper must agree exactly.</summary>
    public const int Version = 1;

    public static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        PropertyNameCaseInsensitive = true,
    };

    public static string Serialise(ProtocolLine line) => JsonSerializer.Serialize(line, Json);

    /// <summary>Parses one line. Returns null for blank or malformed input; never throws.</summary>
    public static ProtocolLine? TryParse(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        try { return JsonSerializer.Deserialize<ProtocolLine>(text, Json); }
        catch (JsonException) { return null; }
    }

    public static JsonElement ToElement<T>(T value) => JsonSerializer.SerializeToElement(value, Json);

    public static T? FromElement<T>(JsonElement? element) =>
        element is { ValueKind: not (JsonValueKind.Undefined or JsonValueKind.Null) } e ? e.Deserialize<T>(Json) : default;

    public static ProtocolLine Request(long id, string op, object? args = null) =>
        new() { V = Version, Id = id, Op = op, Args = args == null ? null : JsonSerializer.SerializeToElement(args, args.GetType(), Json) };

    public static ProtocolLine Success(long id, object? result = null, bool more = false) =>
        new() { V = Version, Id = id, Ok = true, More = more ? true : null, Result = result == null ? null : JsonSerializer.SerializeToElement(result, result.GetType(), Json) };

    public static ProtocolLine Failure(long id, string code, string message) =>
        new() { V = Version, Id = id, Ok = false, Error = new ProtocolError { Code = code, Message = message } };

    public static ProtocolLine EventLine(string name, object? data = null) =>
        new() { V = Version, Event = name, Data = data == null ? null : JsonSerializer.SerializeToElement(data, data.GetType(), Json) };
}

/// <summary>One line on the wire. Exactly one of <see cref="Op"/> (request), <see cref="Ok"/> (response) or <see cref="Event"/> is set.</summary>
public sealed class ProtocolLine
{
    public int V { get; set; }
    public long? Id { get; set; }
    public string? Op { get; set; }
    public JsonElement? Args { get; set; }
    public bool? Ok { get; set; }
    /// <summary>True on a partial response: more lines with the same id follow.</summary>
    public bool? More { get; set; }
    public JsonElement? Result { get; set; }
    public ProtocolError? Error { get; set; }
    public string? Event { get; set; }
    public JsonElement? Data { get; set; }

    [JsonIgnore] public bool IsRequest => Op != null;
    [JsonIgnore] public bool IsResponse => Op == null && Event == null && Id != null && Ok != null;
    [JsonIgnore] public bool IsEvent => Event != null;
}

public sealed class ProtocolError
{
    public string Code { get; set; } = ErrorCodes.Internal;
    public string Message { get; set; } = "";
}

public static class Ops
{
    public const string Hello = "hello";
    public const string ListProfilesAndStores = "listProfilesAndStores";
    public const string ListFolders = "listFolders";
    public const string ListItems = "listItems";
    public const string FetchMetadata = "fetchMetadata";
    public const string FetchMime = "fetchMime";
    public const string Subscribe = "subscribe";
    public const string GetChangeToken = "getChangeToken";
    public const string Ping = "ping";
}

public static class Events
{
    /// <summary>Something changed in a folder (folderId) or somewhere in the store (folderId null). A hint, never proof.</summary>
    public const string ChangeHint = "changeHint";
    /// <summary>The Outlook the helper was attached to has gone away.</summary>
    public const string OutlookClosed = "outlookClosed";
    /// <summary>Outlook is running (again) and the helper has attached and re-subscribed.</summary>
    public const string OutlookAvailable = "outlookAvailable";
}

public static class ErrorCodes
{
    public const string OutlookNotRunning = "outlook-not-running";
    public const string StoreUnavailable = "store-unavailable";
    public const string FolderNotFound = "folder-not-found";
    public const string ItemNotFound = "item-not-found";
    public const string SecurityPromptDenied = "security-prompt-denied";
    public const string NewOutlookUnsupported = "new-outlook-unsupported";
    public const string ProfileChanged = "profile-changed";
    public const string Internal = "internal";

    // Additions to the minimum set: both are retryable conditions that deserve a precise message.
    /// <summary>Only the headers of the item are cached locally (partially synchronised IMAP); there is no body to convert.</summary>
    public const string BodyNotAvailable = "body-not-available";
    /// <summary>Outlook did not answer in time (busy, or waiting behind a modal dialogue).</summary>
    public const string OutlookBusy = "outlook-busy";
    public const string BadRequest = "bad-request";
}

public static class StoreKinds
{
    /// <summary>A .pst that one or more POP3 accounts deliver into.</summary>
    public const string Pop3DeliveryPst = "pop3-delivery-pst";
    /// <summary>The local cache of an IMAP account. May hold headers only for some items.</summary>
    public const string Imap = "imap";
    /// <summary>An Exchange mailbox (cached .ost or online).</summary>
    public const string ExchangeOst = "exchange-ost";
    /// <summary>A .pst attached to the profile that no account delivers into.</summary>
    public const string ArchivePst = "archive-pst";
    public const string Other = "other";
}

public static class DefaultFolders
{
    public const string None = "none";
    public const string Inbox = "inbox";
    public const string Sent = "sent";
    public const string Drafts = "drafts";
    public const string Deleted = "deleted";
    public const string Junk = "junk";
    public const string Outbox = "outbox";
    public const string Archive = "archive";
}

/// <summary>Bit values of <see cref="ItemFlagsDto.Flags"/>; numerically identical to MailBridge.Core.MailFlags.</summary>
public static class WireFlags
{
    public const int Seen = 1, Flagged = 2, Answered = 4, Draft = 8, Forwarded = 16;
}

// ---- hello -------------------------------------------------------------------------------------

public sealed class HelloResult
{
    public int ProtocolVersion { get; set; } = OutlookProtocol.Version;
    public string HelperVersion { get; set; } = "";
    /// <summary>32 or 64.</summary>
    public int HelperBitness { get; set; }
    public bool OutlookRunning { get; set; }
    public string? OutlookVersion { get; set; }
    /// <summary>32 or 64; null when it could not be determined.</summary>
    public int? OutlookBitness { get; set; }
    /// <summary>The MAPI profile the running Outlook session uses. Null when Outlook is not running.</summary>
    public string? ProfileName { get; set; }
    /// <summary>True when Outlook's own MAPI-to-MIME converter (IConverterSession) could be created in this process.</summary>
    public bool ConverterAvailable { get; set; }
    /// <summary>Why the converter is unavailable, when it is not.</summary>
    public string? ConverterDetail { get; set; }
}

// ---- listProfilesAndStores -----------------------------------------------------------------------

public sealed class ListProfilesAndStoresResult
{
    /// <summary>The profile of the running Outlook session. Its stores are the only ones that can be listed.</summary>
    public string ProfileName { get; set; } = "";
    /// <summary>Outlook's default profile (Application.DefaultProfileName). Null when Outlook did not report one.</summary>
    public string? DefaultProfileName { get; set; }
    public List<StoreDto> Stores { get; set; } = [];
    /// <summary>What could not be read while accounts and stores were listed. The list then holds what could be.</summary>
    public List<string> Warnings { get; set; } = [];
}

public sealed class StoreDto
{
    public string StoreId { get; set; } = "";
    public string DisplayName { get; set; } = "";
    /// <summary>Path of the .pst/.ost, when the store is file-backed.</summary>
    public string? FilePath { get; set; }
    /// <summary>One of <see cref="StoreKinds"/>.</summary>
    public string Kind { get; set; } = StoreKinds.Other;
    /// <summary>SMTP addresses of every account whose delivery store this is.</summary>
    public List<string> DeliveryAccounts { get; set; } = [];
    /// <summary>Several accounts deliver into this one store: per-account ownership of its mail cannot be separated.</summary>
    public bool SharedByMultipleAccounts { get; set; }
    /// <summary>
    /// The folders POP3 accounts of this store deliver new mail into, each with the accounts that use it. Empty when
    /// the store has no POP3 account or the folders could not be determined (then a warning says so).
    /// </summary>
    public List<DeliveryFolderDto> DeliveryFolders { get; set; } = [];
    public List<string> Warnings { get; set; } = [];
}

public sealed class DeliveryFolderDto
{
    /// <summary>MAPI EntryID of the folder, hexadecimal, as in <see cref="FolderDto.FolderId"/>.</summary>
    public string FolderId { get; set; } = "";
    /// <summary>SMTP addresses of the accounts that deliver into the folder.</summary>
    public List<string> Accounts { get; set; } = [];
}

// ---- store-scoped requests -----------------------------------------------------------------------

public class StoreArgs
{
    public string StoreId { get; set; } = "";
    /// <summary>Optional: file path of the store, used to find it again when Outlook has assigned a new StoreID.</summary>
    public string? StoreFile { get; set; }
    /// <summary>Optional: the profile the account was configured in. A different running profile yields profile-changed.</summary>
    public string? Profile { get; set; }
}

public sealed class ListFoldersResult
{
    public List<FolderDto> Folders { get; set; } = [];
    /// <summary>Optional facts about the folders that could not be established (the tree itself is always complete).</summary>
    public List<string> Warnings { get; set; } = [];
}

public sealed class FolderDto
{
    /// <summary>MAPI EntryID of the folder, hexadecimal.</summary>
    public string FolderId { get; set; } = "";
    /// <summary>Null for folders directly below the store root.</summary>
    public string? ParentFolderId { get; set; }
    /// <summary>The display name exactly as Outlook shows it (may contain '/').</summary>
    public string Name { get; set; } = "";
    /// <summary>One of <see cref="DefaultFolders"/>.</summary>
    public string DefaultFolder { get; set; } = DefaultFolders.None;
    /// <summary>False for calendar, contact, task, note and journal folders.</summary>
    public bool MailFolder { get; set; } = true;
    public long? ItemCount { get; set; }
    public string? Note { get; set; }
    /// <summary>
    /// True when the folder of an IMAP account exists only in Outlook's data file and not on the mail server
    /// ("This computer only"); false when it is synchronised with the server. Null when not applicable (the
    /// whole store is local, or is an Exchange mailbox) or when it could not be determined.
    /// </summary>
    public bool? LocalOnly { get; set; }
}

public class FolderArgs : StoreArgs
{
    public string FolderId { get; set; } = "";
}

public sealed class ListItemsResult
{
    /// <summary>Identifier epoch of the folder; set on the first (or only) part.</summary>
    public string? Epoch { get; set; }
    public List<ItemFlagsDto> Items { get; set; } = [];
    /// <summary>False when enumeration was interrupted; set on the final part only.</summary>
    public bool Complete { get; set; } = true;
    public string? IncompleteReason { get; set; }
}

public sealed class ItemFlagsDto
{
    public string Id { get; set; } = "";
    public int Flags { get; set; }
}

public sealed class FetchMetadataArgs : FolderArgs
{
    public List<string> ItemIds { get; set; } = [];
}

public sealed class FetchMetadataResult
{
    /// <summary>Items that no longer exist in the folder are simply absent.</summary>
    public List<ItemMetaDto> Items { get; set; } = [];
}

public sealed class ItemMetaDto
{
    public string Id { get; set; } = "";
    public string CorrelationKey { get; set; } = "";
    public bool CorrelationStrong { get; set; }
    public string? HeaderFingerprint { get; set; }
    public string? MessageId { get; set; }
    public long Size { get; set; }
    public DateTimeOffset? Received { get; set; }
    public DateTimeOffset? HeaderDate { get; set; }
    public int Flags { get; set; }
    public bool BodyAvailable { get; set; } = true;
    public string? Subject { get; set; }
}

public sealed class FetchMimeArgs : FolderArgs
{
    public string ItemId { get; set; } = "";
    /// <summary>Absolute path chosen by the agent. The helper creates the file and writes the MIME into it.</summary>
    public string OutFile { get; set; } = "";
}

public sealed class FetchMimeResult
{
    /// <summary>True when Outlook's own converter produced the MIME; false when it was rebuilt from properties.</summary>
    public bool NativeConversion { get; set; }
    /// <summary>
    /// Why Outlook's own converter was not used, when the cause is the environment (it cannot work for any message
    /// of this Outlook session) rather than this one message. Null otherwise; a cause that concerns this message
    /// alone is one of the <see cref="FidelityNotes"/>.
    /// </summary>
    public string? ConversionDetail { get; set; }
    /// <summary>Deviations that concern this message.</summary>
    public List<string> FidelityNotes { get; set; } = [];
    public long Size { get; set; }
}

public sealed class SubscribeArgs : StoreArgs
{
    public List<string> FolderIds { get; set; } = [];
}

public sealed class SubscribeResult
{
    public int Subscribed { get; set; }
    /// <summary>Folders that could not be subscribed (no longer exist, store offline).</summary>
    public List<string> Failed { get; set; } = [];
}

public sealed class ChangeTokenResult
{
    /// <summary>Null when the store offers no trustworthy cheap change indicator for this folder.</summary>
    public string? Token { get; set; }
}

public sealed class PingResult
{
    public bool OutlookRunning { get; set; }
}

// ---- events --------------------------------------------------------------------------------------

public sealed class ChangeHintData
{
    /// <summary>The store id exactly as given in the subscribe request. Null means "any store".</summary>
    public string? StoreId { get; set; }
    /// <summary>Null means "something in the store changed; rediscover".</summary>
    public string? FolderId { get; set; }
}

public sealed class OutlookAvailableData
{
    public string? ProfileName { get; set; }
}
