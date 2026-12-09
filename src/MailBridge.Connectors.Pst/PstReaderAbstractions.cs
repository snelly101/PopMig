namespace MailBridge.Connectors.Pst;

/// <summary>
/// Opens a PST file for reading. The connector never talks to a PST library directly; everything goes
/// through these interfaces so that the reader can be replaced (commercial library, a maintained fork)
/// and so that the connector logic can be tested without a real PST.
/// </summary>
public interface IPstReaderFactory
{
    /// <summary>
    /// True when folders and messages carry their [MS-PST] node id (NID). Node ids are stable for the life
    /// of the file; without them the connector falls back to path-based folder ids and composite item ids.
    /// </summary>
    bool ExposesNodeIds { get; }

    /// <summary>
    /// True when the reader needs write access to the file. The connector then works on a private copy and
    /// never hands the original path to the reader.
    /// </summary>
    bool RequiresWriteAccess { get; }

    /// <summary>
    /// True when the reader can read Outlook categories. They are stored as a named property ("Keywords" in
    /// PS_PUBLIC_STRINGS), which needs the file's name-to-id map; a reader without it returns null from
    /// <see cref="IPstMessage.GetCategories"/> and the connector warns that categories are not carried over.
    /// </summary>
    bool ReadsCategories { get; }

    /// <summary>Human-readable name and version of the reader, for diagnostics.</summary>
    string Description { get; }

    /// <summary>Open the file. Implementations must open it read-only unless <see cref="RequiresWriteAccess"/> is set.</summary>
    IPstReader Open(string path);
}

/// <summary>One open PST file. Not required to be thread-safe: the connector serialises every call.</summary>
public interface IPstReader : IDisposable
{
    /// <summary>The root folder of the file (NID_ROOT_FOLDER), i.e. the parent of the visible "Top of Personal Folders".</summary>
    IPstFolder RootFolder { get; }

    /// <summary>
    /// A property of the message store object (PR_IPM_SUBTREE_ENTRYID, PR_IPM_WASTEBASKET_ENTRYID, PR_PST_PASSWORD…),
    /// or null when the property is absent or the reader cannot reach the store object.
    /// </summary>
    object? GetStoreProperty(ushort propertyId);
}

/// <summary>
/// Property access by MAPI property id (the upper 16 bits of the property tag). Values use plain CLR types:
/// <see cref="string"/>, <see cref="int"/>, <see cref="short"/>, <see cref="long"/>, <see cref="bool"/>,
/// <see cref="DateTime"/> (UTC), <c>byte[]</c>, <c>string[]</c>, <c>IReadOnlyList&lt;byte[]&gt;</c>. Null when absent or unreadable.
/// </summary>
public interface IPstPropertySource
{
    object? GetProperty(ushort propertyId);
}

public interface IPstFolder : IPstPropertySource
{
    /// <summary>[MS-PST] node id, or null when the reader does not expose it.</summary>
    uint? NodeId { get; }
    string DisplayName { get; }
    /// <summary>PR_CONTENT_COUNT as stored in the file.</summary>
    int ContentCount { get; }
    IReadOnlyList<IPstFolder> GetSubfolders();

    /// <summary>
    /// Lazily enumerates the folder's messages (never the associated/hidden items). May throw part-way when
    /// the contents table is damaged; whatever was yielded before the exception is still valid.
    /// </summary>
    IEnumerable<IPstMessage> EnumerateMessages();

    /// <summary>
    /// Direct access by node id. Returns false when the reader cannot open a message without enumerating the
    /// folder; returns true with a null message when the node is not in this folder.
    /// </summary>
    bool TryOpenMessage(uint nodeId, out IPstMessage? message);
}

public interface IPstMessage : IPstPropertySource
{
    /// <summary>[MS-PST] node id, or null when the reader does not expose it.</summary>
    uint? NodeId { get; }
    /// <summary>Rows of the recipient table.</summary>
    IReadOnlyList<IPstRecipient> GetRecipients();
    IReadOnlyList<IPstAttachment> GetAttachments();
    /// <summary>
    /// Outlook categories (named property "Keywords" in PS_PUBLIC_STRINGS). Null when the reader cannot resolve
    /// named properties; an empty list when it can and the message has none.
    /// </summary>
    IReadOnlyList<string>? GetCategories();
}

public interface IPstRecipient : IPstPropertySource;

public interface IPstAttachment : IPstPropertySource
{
    /// <summary>Stream the attachment's bytes (PR_ATTACH_DATA_BIN) to <paramref name="destination"/> without buffering the whole attachment where the reader allows.</summary>
    void CopyContentTo(Stream destination);
    /// <summary>For PR_ATTACH_METHOD = ATTACH_EMBEDDED_MSG: the attached message. Null for anything else.</summary>
    IPstMessage? OpenEmbeddedMessage();
}

/// <summary>MAPI property ids used by the connector (the property type half of the tag is left to the reader).</summary>
public static class PstTag
{
    public const ushort Importance = 0x0017;                 // PR_IMPORTANCE
    public const ushort MessageClass = 0x001A;               // PR_MESSAGE_CLASS
    public const ushort Subject = 0x0037;                    // PR_SUBJECT
    public const ushort ClientSubmitTime = 0x0039;           // PR_CLIENT_SUBMIT_TIME
    public const ushort SentRepresentingName = 0x0042;       // PR_SENT_REPRESENTING_NAME
    public const ushort SentRepresentingAddrType = 0x0064;   // PR_SENT_REPRESENTING_ADDRTYPE
    public const ushort SentRepresentingEmail = 0x0065;      // PR_SENT_REPRESENTING_EMAIL_ADDRESS
    public const ushort TransportHeaders = 0x007D;           // PR_TRANSPORT_MESSAGE_HEADERS
    public const ushort SenderName = 0x0C1A;                 // PR_SENDER_NAME
    public const ushort SenderAddrType = 0x0C1E;             // PR_SENDER_ADDRTYPE
    public const ushort SenderEmail = 0x0C1F;                // PR_SENDER_EMAIL_ADDRESS
    public const ushort RecipientType = 0x0C15;              // PR_RECIPIENT_TYPE
    public const ushort MessageDeliveryTime = 0x0E06;        // PR_MESSAGE_DELIVERY_TIME
    public const ushort MessageFlags = 0x0E07;               // PR_MESSAGE_FLAGS
    public const ushort MessageSize = 0x0E08;                // PR_MESSAGE_SIZE
    public const ushort Body = 0x1000;                       // PR_BODY
    public const ushort RtfCompressed = 0x1009;              // PR_RTF_COMPRESSED
    public const ushort Html = 0x1013;                       // PR_HTML / PR_BODY_HTML
    public const ushort NativeBody = 0x1016;                 // PR_NATIVE_BODY_INFO
    public const ushort InternetMessageId = 0x1035;          // PR_INTERNET_MESSAGE_ID
    public const ushort InternetReferences = 0x1039;         // PR_INTERNET_REFERENCES
    public const ushort InReplyTo = 0x1042;                  // PR_IN_REPLY_TO_ID
    public const ushort FlagStatus = 0x1090;                 // PR_FLAG_STATUS
    public const ushort DisplayName = 0x3001;                // PR_DISPLAY_NAME
    public const ushort AddrType = 0x3002;                   // PR_ADDRTYPE
    public const ushort EmailAddress = 0x3003;               // PR_EMAIL_ADDRESS
    public const ushort SearchKey = 0x300B;                  // PR_SEARCH_KEY
    public const ushort IpmSubtreeEntryId = 0x35E0;          // PR_IPM_SUBTREE_ENTRYID (store)
    public const ushort IpmOutboxEntryId = 0x35E2;           // PR_IPM_OUTBOX_ENTRYID (store)
    public const ushort IpmWastebasketEntryId = 0x35E3;      // PR_IPM_WASTEBASKET_ENTRYID (store)
    public const ushort IpmSentMailEntryId = 0x35E4;         // PR_IPM_SENTMAIL_ENTRYID (store)
    public const ushort ContainerClass = 0x3613;             // PR_CONTAINER_CLASS
    public const ushort IpmDraftsEntryId = 0x36D7;           // PR_IPM_DRAFTS_ENTRYID (root folder / Inbox)
    public const ushort AdditionalRenEntryIds = 0x36D8;      // PR_ADDITIONAL_REN_ENTRYIDS (index 4 = Junk E-mail)
    public const ushort AttachDataBinary = 0x3701;           // PR_ATTACH_DATA_BIN / PR_ATTACH_DATA_OBJ
    public const ushort AttachFilename = 0x3704;             // PR_ATTACH_FILENAME
    public const ushort AttachMethod = 0x3705;               // PR_ATTACH_METHOD
    public const ushort AttachLongFilename = 0x3707;         // PR_ATTACH_LONG_FILENAME
    public const ushort AttachMimeTag = 0x370E;              // PR_ATTACH_MIME_TAG
    public const ushort AttachContentId = 0x3712;            // PR_ATTACH_CONTENT_ID
    public const ushort AttachFlags = 0x3714;                // PR_ATTACH_FLAGS
    public const ushort AttachSize = 0x0E20;                 // PR_ATTACH_SIZE
    public const ushort SmtpAddress = 0x39FE;                // PR_SMTP_ADDRESS
    public const ushort InternetCodepage = 0x3FDE;           // PR_INTERNET_CPID
    public const ushort SenderSmtpAddress = 0x5D01;          // PR_SENDER_SMTP_ADDRESS
    public const ushort SentRepresentingSmtpAddress = 0x5D02; // PR_SENT_REPRESENTING_SMTP_ADDRESS
    public const ushort PstPassword = 0x67FF;                // PR_PST_PASSWORD (store): CRC of the password, 0 = none
    public const ushort AttachmentHidden = 0x7FFE;           // PR_ATTACHMENT_HIDDEN

    // PR_MESSAGE_FLAGS bits
    public const int MsgFlagRead = 0x0001;
    public const int MsgFlagUnsent = 0x0008;
    // PR_ATTACH_METHOD values
    public const int AttachByValue = 1;
    public const int AttachByReference = 2;
    public const int AttachByRefResolve = 3;
    public const int AttachByRefOnly = 4;
    public const int AttachEmbeddedMessage = 5;
    public const int AttachOle = 6;
    // PR_ATTACH_FLAGS bits
    public const int AttachRenderedInBody = 0x0004;
}
