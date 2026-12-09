using System.Collections;
using System.Reflection;
using XstReader;
using XstReader.ElementProperties;

namespace MailBridge.Connectors.Pst;

/// <summary>
/// <see cref="IPstReaderFactory"/> over the XstReader.Api NuGet package (1.0.6, MS-PL). XstReader opens the file with
/// <c>new FileStream(name, FileMode.Open, FileAccess.Read)</c> – read-only, shared for reading – so no working copy is needed.
/// See docs/pst-connector.md for what was verified and what was not.
/// </summary>
public sealed class XstReaderFactory : IPstReaderFactory
{
    public bool ExposesNodeIds => XstInternals.NodeIdsAvailable;
    public bool RequiresWriteAccess => false;
    /// <summary>XstReader.Api never reads the name-to-id map, so named properties such as categories are out of reach.</summary>
    public bool ReadsCategories => false;
    public string Description => $"XstReader.Api {typeof(XstFile).Assembly.GetName().Version?.ToString(3)}" + (XstInternals.DirectAccessAvailable ? "" : " (public API only)");
    public IPstReader Open(string path) => new XstPstReader(path);
}

/// <summary>
/// The few XstReader internals the adapter needs. XstReader.Api keeps the node id of every element in the
/// <c>internal NID Nid</c> property of <c>XstElement</c> and offers no public way to open one message by id, so these
/// members are reached by reflection against the pinned package version. Every use degrades gracefully when a member
/// is missing (another package version, trimming): the adapter then uses the public API only.
/// </summary>
internal static class XstInternals
{
    private const BindingFlags Any = BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
    private const uint NidTypeMask = 0x1F;
    private const uint NidTypeContentsTable = 0x0E;
    public const uint NidMessageStore = 0x21;

    private static readonly Type? NidType = typeof(XstFile).Assembly.GetType("XstReader.NID");
    private static readonly PropertyInfo? NidProperty = typeof(XstElement).GetProperty("Nid", Any);
    private static readonly FieldInfo? NidValue = NidType?.GetField("dwValue", Any);
    private static readonly ConstructorInfo? NidConstructor = NidType?.GetConstructor(Any, [typeof(uint)]);
    private static readonly PropertyInfo? LtpProperty = typeof(XstFile).GetProperty("Ltp", Any);
    private static readonly MethodInfo? ReadTableRowIdsMethod = NidType == null ? null : LtpProperty?.PropertyType.GetMethod("ReadTableRowIds", Any, [NidType]);
    private static readonly MethodInfo? ReadPropertyMethod = NidType == null ? null : LtpProperty?.PropertyType.GetMethod("ReadProperty", Any, [NidType, typeof(PropertyCanonicalName)]);
    private static readonly MethodInfo? InitializeMessageMethod = NidType == null ? null : typeof(XstMessage).GetMethod("Initialize", Any, [NidType, typeof(XstFolder)]);

    public static bool NodeIdsAvailable { get; } = NidProperty != null && NidValue != null && NidProperty.PropertyType == NidType;

    public static bool DirectAccessAvailable { get; } = NodeIdsAvailable && NidConstructor != null && LtpProperty != null && ReadTableRowIdsMethod != null && InitializeMessageMethod != null;

    public static bool StorePropertiesAvailable { get; } = NidConstructor != null && LtpProperty != null && ReadPropertyMethod != null;

    public static uint? GetNodeId(XstElement element)
    {
        if (!NodeIdsAvailable) return null;
        var nid = NidProperty!.GetValue(element);
        return nid != null && NidValue!.GetValue(nid) is uint value and not 0 ? value : null;
    }

    private static object MakeNid(uint value) => NidConstructor!.Invoke([value]);

    /// <summary>Row ids (message node ids) of a folder's contents table, in table order.</summary>
    public static List<uint> ReadContentsRowIds(XstFile file, uint folderNode)
    {
        var ltp = LtpProperty!.GetValue(file)!;
        var contents = MakeNid((folderNode & ~NidTypeMask) | NidTypeContentsTable);
        var rows = (IEnumerable)ReadTableRowIdsMethod!.Invoke(ltp, BindingFlags.DoNotWrapExceptions, null, [contents], null)!;
        var list = new List<uint>();
        foreach (var row in rows)
            if (NidValue!.GetValue(row) is uint id) list.Add(id);
        return list;
    }

    /// <summary>Create a message object for a node of the folder, exactly as XstReader's own table reader initialises it.</summary>
    public static XstMessage OpenMessage(XstFolder folder, uint messageNode)
    {
        var message = new XstMessage();
        InitializeMessageMethod!.Invoke(message, BindingFlags.DoNotWrapExceptions, null, [MakeNid(messageNode), folder], null);
        return message;
    }

    public static XstProperty? ReadNodeProperty(XstFile file, uint node, ushort propertyId)
    {
        var ltp = LtpProperty!.GetValue(file)!;
        return (XstProperty?)ReadPropertyMethod!.Invoke(ltp, BindingFlags.DoNotWrapExceptions, null, [MakeNid(node), (PropertyCanonicalName)propertyId], null);
    }

    /// <summary>
    /// XstReader hands values out as <c>dynamic</c> and reports unreadable values as explanatory strings
    /// ("&lt;Could not read string value&gt;", "Unsupported property type …"). Those are mapped to null.
    /// </summary>
    public static object? Value(XstProperty? property)
    {
        if (property == null) return null;
        object? value = property.Value;
        if (value is string s)
        {
            if (property.PropertyType is not (PropertyType.PT_UNICODE or PropertyType.PT_STRING8)) return null;
            if (s.StartsWith("<Could not read", StringComparison.Ordinal)) return null;
        }
        return value;
    }

    public static object? Get(XstElement element, ushort propertyId)
    {
        var properties = element.Properties;
        // A miss can be an artefact: for a message without a sub-node tree XstReader loads the whole property
        // context while answering "not present". Asking again then finds the value.
        return Value(properties.Get(propertyId) ?? properties.Get(propertyId));
    }
}

internal sealed class XstPstReader : IPstReader
{
    private readonly XstFile _file;

    public XstPstReader(string path)
    {
        _file = new XstFile(path);
        try
        {
            // Forces the header and both B-trees to be read now, so that a damaged or foreign file fails at Open.
            RootFolder = new XstFolderAdapter(_file, _file.RootFolder);
        }
        catch
        {
            _file.Dispose();
            throw;
        }
    }

    public IPstFolder RootFolder { get; }

    public object? GetStoreProperty(ushort propertyId)
    {
        if (!XstInternals.StorePropertiesAvailable) return null;
        try { return XstInternals.Value(XstInternals.ReadNodeProperty(_file, XstInternals.NidMessageStore, propertyId)); }
        catch (Exception ex) when (ex is not (IOException or OutOfMemoryException)) { return null; }
    }

    public void Dispose() => _file.Dispose();
}

internal sealed class XstFolderAdapter(XstFile file, XstFolder folder) : IPstFolder
{
    private List<IPstFolder>? _subfolders;
    private List<uint>? _rowIds;
    private HashSet<uint>? _rowIdSet;

    public uint? NodeId { get; } = XstInternals.GetNodeId(folder);
    public string DisplayName => folder.DisplayName ?? "";
    public int ContentCount => folder.ContentCount;
    public object? GetProperty(ushort propertyId) => XstInternals.Get(folder, propertyId);

    public IReadOnlyList<IPstFolder> GetSubfolders() =>
        _subfolders ??= folder.GetFolders().Select(f => (IPstFolder)new XstFolderAdapter(file, f)).ToList();

    private List<uint> RowIds()
    {
        if (_rowIds == null)
        {
            _rowIds = XstInternals.ReadContentsRowIds(file, NodeId!.Value);
            _rowIdSet = [.. _rowIds];
        }
        return _rowIds;
    }

    public IEnumerable<IPstMessage> EnumerateMessages()
    {
        // Preferred: walk the row index of the contents table and open each message by node id. This avoids the
        // per-message post-processing of XstFolder.GetMessages (it opens attachments of every message and tries to
        // decrypt S/MIME mail with the current user's certificates, and one failure there aborts the enumeration).
        if (XstInternals.DirectAccessAvailable && NodeId != null)
        {
            List<uint>? rows = null;
            try { rows = RowIds(); }
            catch (Exception ex) when (ex is not (IOException or OutOfMemoryException)) { /* fall back to the public enumeration below */ }
            if (rows != null)
            {
                foreach (var id in rows) yield return new XstMessageAdapter(XstInternals.OpenMessage(folder, id), id);
                yield break;
            }
        }

        // Public API only. Note that GetMessages swallows table errors and returns nothing; the connector notices
        // the shortfall against PR_CONTENT_COUNT and reports the listing as incomplete.
        foreach (var message in folder.GetMessages())
            yield return new XstMessageAdapter(message, null);
    }

    public bool TryOpenMessage(uint nodeId, out IPstMessage? message)
    {
        message = null;
        if (!XstInternals.DirectAccessAvailable || NodeId == null) return false;
        try { RowIds(); }
        catch (Exception ex) when (ex is not (IOException or OutOfMemoryException)) { return false; }
        if (_rowIdSet!.Contains(nodeId)) message = new XstMessageAdapter(XstInternals.OpenMessage(folder, nodeId), nodeId);
        return true;
    }
}

internal sealed class XstMessageAdapter(XstMessage message, uint? nodeId) : IPstMessage
{
    private const ushort LtpRowId = 0x67F2; // PidTagLtpRowId: the node id, present as a column of every contents table
    private const int MsgFlagHasAttach = 0x10;

    /// <summary>Evaluated on demand: an embedded message has no node of its own in the folder and is never asked for one.</summary>
    public uint? NodeId => nodeId ?? XstInternals.GetNodeId(message) ?? (XstInternals.Value(message.Properties.Get(LtpRowId)) is int row and not 0 ? (uint)row : null);

    public object? GetProperty(ushort propertyId) => XstInternals.Get(message, propertyId);

    public IReadOnlyList<IPstRecipient> GetRecipients() =>
        message.Recipients.Items.Where(r => !r.IsGeneratedFromMessageProperties).Select(r => (IPstRecipient)new XstRecipientAdapter(r)).ToList();

    public IReadOnlyList<IPstAttachment> GetAttachments()
    {
        var list = message.Attachments.Select(a => (IPstAttachment)new XstAttachmentAdapter(a)).ToList();
        // XstMessage.GetAttachments swallows every error and returns an empty sequence. Never lose attachments silently.
        if (list.Count == 0 && GetProperty(PstTag.MessageFlags) is int flags && (flags & MsgFlagHasAttach) != 0)
            list.Add(new UnreadableAttachment("the message is flagged as having attachments but its attachment table could not be read"));
        return list;
    }

    /// <summary>XstReader.Api does not read the name-to-id map, so named properties such as Keywords cannot be resolved.</summary>
    public IReadOnlyList<string>? GetCategories() => null;
}

internal sealed class XstRecipientAdapter(XstRecipient recipient) : IPstRecipient
{
    public object? GetProperty(ushort propertyId) => XstInternals.Get(recipient, propertyId);
}

internal sealed class XstAttachmentAdapter(XstAttachment attachment) : IPstAttachment
{
    public object? GetProperty(ushort propertyId)
    {
        if (!attachment.WasLoadedFromMime) return XstInternals.Get(attachment, propertyId);
        // Synthetic attachment that XstReader extracted from a clear-signed S/MIME body: it has no property context.
        return propertyId switch
        {
            PstTag.AttachLongFilename => attachment.LongFileName,
            PstTag.AttachMethod => PstTag.AttachByValue,
            PstTag.AttachContentId => attachment.ContentId,
            PstTag.AttachFlags => attachment.IsInlineAttachment ? PstTag.AttachRenderedInBody : 0,
            PstTag.AttachSize => attachment.Size,
            _ => null,
        };
    }

    public void CopyContentTo(Stream destination)
    {
        if (!attachment.WasLoadedFromMime && !attachment.Properties.Contains(PstTag.AttachDataBinary))
            throw new InvalidDataException("the attachment has no data property (PR_ATTACH_DATA_BIN)");
        // Small values are written from the heap buffer; large ones are copied data block by data block.
        attachment.SaveToStream(destination);
    }

    public IPstMessage? OpenEmbeddedMessage() =>
        attachment.IsEmail && attachment.AttachedEmailMessage is { } inner ? new XstMessageAdapter(inner, null) : null;
}

/// <summary>Stands in for attachments that exist but cannot be enumerated, so that the loss is visible in the migrated message.</summary>
internal sealed class UnreadableAttachment(string reason) : IPstAttachment
{
    public object? GetProperty(ushort propertyId) => throw new InvalidDataException(reason);
    public void CopyContentTo(Stream destination) => throw new InvalidDataException(reason);
    public IPstMessage? OpenEmbeddedMessage() => null;
}
