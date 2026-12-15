using System.Runtime.InteropServices;
using MailBridge.Core.MimeBuilding;
using MailBridge.Outlook.Protocol;
using MimeKit;

namespace MailBridge.OutlookHelper;

// MAPI → MIME. Two paths:
//
//  1. NATIVE: Outlook's own converter (IConverterSession::MAPIToMIMEStm) fed with the item's MAPIOBJECT.
//     Best fidelity. Works only when this process has the same bitness as Outlook, when the converter class
//     can be created here, and when Outlook's IMessage can be used from this process at all (MAPI interfaces
//     have no standard cross-process marshalling; whether MAPIOBJECT is usable out of process NEEDS LIVE
//     VALIDATION – if it is not, every attempt ends cleanly at the QueryInterface check below).
//
//  2. FALLBACK: read the item through the object model into MapiMessageData and let
//     MailBridge.Core.MimeBuilding.MapiMimeBuilder reconstruct a message. Every deviation is reported as a
//     fidelity note. Attachments are written by Outlook (Attachment.SaveAsFile) into a private temporary
//     directory, streamed into the MIME and deleted. They are never opened or executed, and no remote
//     content is fetched.
//
// Neither path changes the source item: nothing is saved, sent, moved, deleted or marked as read.
internal sealed partial class OutlookSession
{
    private const string PR_SENDER_NAME = PropTag + "0C1A001F";
    private const string PR_SENDER_SMTP_ADDRESS = PropTag + "5D01001F";
    private const string PR_SENT_REPRESENTING_NAME = PropTag + "0042001F";
    private const string PR_SENT_REPRESENTING_EMAIL_ADDRESS = PropTag + "0065001F";
    private const string PR_SENT_REPRESENTING_SMTP_ADDRESS = PropTag + "5D02001F";
    private const string PR_SMTP_ADDRESS = PropTag + "39FE001F";
    private const string PR_IN_REPLY_TO_ID = PropTag + "1042001F";
    private const string PR_INTERNET_REFERENCES = PropTag + "1039001F";
    private const string PR_ATTACH_MIME_TAG = PropTag + "370E001F";
    private const string PR_ATTACH_CONTENT_ID = PropTag + "3712001F";
    private const string PR_ATTACHMENT_HIDDEN = PropTag + "7FFE000B";
    private const string PR_ATTACH_FLAGS = PropTag + "37140003";

    private const int MaxEmbeddedDepth = 8;
    private const int NativeFailuresBeforeGivingUp = 3;

    private IConverterSession? _converter;
    private bool _converterProbed;
    private string? _converterProblem;
    private int _nativeFailures;
    private string? _nativeDisabledBecause;

    private void ResetConverterState()
    {
        _converterProbed = false;
        _converterProblem = null;
        _nativeFailures = 0;
        _nativeDisabledBecause = null;
    }

    private void ReleaseConverter()
    {
        Native.FinalRelease(_converter);
        _converter = null;
        _converterProbed = false;
    }

    /// <summary>Whether Outlook's converter can be used in this process, with the reason when it cannot.</summary>
    private bool ProbeConverter(out string? detail)
    {
        if (_nativeDisabledBecause != null) { detail = _nativeDisabledBecause; return false; }
        if (!_converterProbed)
        {
            _converterProbed = true;
            _converter = CreateConverter(out _converterProblem);
        }
        detail = _converterProblem;
        return _converter != null;
    }

    private IConverterSession? CreateConverter(out string? problem)
    {
        problem = null;
        var mine = Environment.Is64BitProcess ? 64 : 32;
        if (_outlookBitness is { } theirs && theirs != mine)
        {
            problem = $"this helper is {mine}-bit but Outlook is {theirs}-bit";
            return null;
        }

        // 1. The registered class.
        string first;
        try
        {
            var type = Type.GetTypeFromCLSID(ConverterConstants.ClsidConverterSession, throwOnError: true)!;
            var instance = Activator.CreateInstance(type);
            if (instance is IConverterSession converter) return converter;
            Native.Release(instance);
            first = "the registered converter does not offer IConverterSession";
        }
        catch (Exception ex) when (ex is COMException or InvalidCastException or TypeLoadException or FileNotFoundException or BadImageFormatException or MissingMethodException or System.Reflection.TargetInvocationException)
        {
            first = $"the converter class could not be created (0x{ex.HResult:X8})";
        }

        // 2. Click-to-Run Office keeps its COM registration in a private registry that other processes cannot see.
        //    Load the converter library that sits next to the running OUTLOOK.EXE and ask its class factory directly.
        try
        {
            var image = OutlookImagePath(out _);
            var directory = image == null ? null : Path.GetDirectoryName(image);
            var library = directory == null ? null : Path.Combine(directory, "OUTLMIME.DLL");
            if (library != null && File.Exists(library))
            {
                var module = Native.LoadLibraryEx(library, IntPtr.Zero, Native.LOAD_WITH_ALTERED_SEARCH_PATH);
                var entry = module == IntPtr.Zero ? IntPtr.Zero : Native.GetProcAddress(module, "DllGetClassObject");
                if (entry != IntPtr.Zero)
                {
                    var getClassObject = Marshal.GetDelegateForFunctionPointer<Native.DllGetClassObjectDelegate>(entry);
                    var clsid = ConverterConstants.ClsidConverterSession;
                    var iidFactory = ConverterConstants.IidIClassFactory;
                    var hr = getClassObject(ref clsid, ref iidFactory, out var factory);
                    if (hr >= 0 && factory != null)
                    {
                        try
                        {
                            var iid = ConverterConstants.IidConverterSession;
                            hr = factory.CreateInstance(IntPtr.Zero, ref iid, out var instance);
                            if (hr >= 0 && instance is IConverterSession converter) return converter;
                            Native.Release(instance);
                        }
                        finally { Native.Release(factory); }
                    }
                    first += $"; loading OUTLMIME.DLL directly failed (0x{hr:X8})";
                }
                else first += "; OUTLMIME.DLL could not be loaded";
            }
        }
        catch (Exception ex) when (ex is COMException or InvalidCastException or DllNotFoundException or EntryPointNotFoundException or BadImageFormatException)
        {
            first += $"; loading OUTLMIME.DLL directly failed (0x{ex.HResult:X8})";
        }
        problem = first;
        return null;
    }

    // ---- fetchMime ----------------------------------------------------------------------------------

    public FetchMimeResult FetchMime(FetchMimeArgs args)
    {
        if (string.IsNullOrWhiteSpace(args.OutFile) || !Path.IsPathFullyQualified(args.OutFile))
            throw new HelperException(ErrorCodes.BadRequest, "fetchMime needs an absolute output file path.");

        using var scope = new ComScope();
        dynamic store = scope.Add(ResolveStore(args))!;
        var storeId = (string)store.StoreID;
        dynamic ns = _ns!;

        object? raw = null;
        try { raw = ns.GetItemFromID(args.ItemId, storeId); }
        catch (Exception ex) when (Benign(ex)) { }
        if (raw == null) throw new HelperException(ErrorCodes.ItemNotFound, "The item is no longer in the Outlook store.");
        dynamic item = scope.Add(raw)!;

        // The engine asked for the item at one particular place. If it has been moved, say so.
        if (args.FolderId.Length > 0)
        {
            dynamic? parent = scope.Add(Try(() => (object?)item.Parent));
            var parentId = parent == null ? null : Try(() => (string?)parent.EntryID);
            if (parentId != null && !SameEntry(ns, parentId, args.FolderId))
                throw new HelperException(ErrorCodes.ItemNotFound, "The item is no longer in that folder.");
        }

        // Partially synchronised IMAP: Outlook holds the headers only. Converting would produce an empty shell,
        // and asking Outlook to download the body would change the source's state. Refuse clearly instead.
        if (Try(() => (int?)item.DownloadState) == 0)
            throw new HelperException(ErrorCodes.BodyNotAvailable,
                "Fidelity error: Outlook has only downloaded the headers of this message (partially synchronised IMAP). The body is not available locally, so the message was not copied. Let Outlook download full items for this folder, or use the direct IMAP connector.");

        var messageClass = Try(() => (string?)item.MessageClass) ?? "IPM.Note";
        var notes = new List<string>();
        var directory = Path.GetDirectoryName(args.OutFile)!;
        Directory.CreateDirectory(directory);
        SweepStaleWorkDirectories(directory);

        // --- 1. Outlook's own converter ---
        string whyNotNative;
        // Whether the cause lies in the environment (the same for every message) or in this one message.
        var environmental = true;
        if (ProbeConverter(out var detail))
        {
            try
            {
                var size = ConvertNatively((object)item, args.OutFile);
                _nativeFailures = 0;
                if (!messageClass.StartsWith("IPM.Note", StringComparison.OrdinalIgnoreCase))
                    notes.Add($"Item class '{messageClass}' is not an ordinary e-mail; Outlook converted it as a message and item-specific fields may be lost.");
                return new FetchMimeResult { NativeConversion = true, FidelityNotes = notes, Size = size };
            }
            catch (NativeConversionException ex)
            {
                whyNotNative = ex.Message;
                environmental = ex.Structural;
                TryDeleteFile(args.OutFile);
                if (ex.Structural && ++_nativeFailures >= NativeFailuresBeforeGivingUp)
                {
                    _nativeDisabledBecause = ex.Message;
                    Program.Log($"Native MIME conversion switched off for this Outlook session: {ex.Message}");
                }
            }
            catch
            {
                // Outlook went away, was busy or the call was cancelled half-way: never leave a partial message behind.
                TryDeleteFile(args.OutFile);
                throw;
            }
        }
        else whyNotNative = detail ?? "Outlook's converter is not available";

        // --- 2. Reconstruction from properties ---
        // A cause that is the same for every message is reported once for the account (ConversionDetail), not as a
        // note on each of a hundred thousand messages. Only a converter failure of this one message is a note.
        if (!environmental)
            notes.Add($"Rebuilt from Outlook item properties because Outlook's own MIME converter could not be used ({whyNotNative}). The result is a reconstruction, not the original message bytes.");
        var work = Path.Combine(directory, "mbh-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(work);
        try
        {
            var counter = new Counter();
            var data = ReadItem((object)item, work, notes, 0, counter);
            using var message = MapiMimeBuilder.Build(data, notes);
            long size;
            using (var file = new FileStream(args.OutFile, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                message.WriteTo(file);
                file.Flush();
                size = file.Length;
            }
            return new FetchMimeResult { NativeConversion = false, ConversionDetail = environmental ? whyNotNative : null, FidelityNotes = notes, Size = size };
        }
        catch
        {
            TryDeleteFile(args.OutFile);
            throw;
        }
        finally { TryDeleteDirectory(work); }
    }

    private sealed class NativeConversionException(string message, bool structural) : Exception(message)
    {
        /// <summary>True when the cause is the environment (cannot work for any item), not this one item.</summary>
        public bool Structural { get; } = structural;
    }

    private long ConvertNatively(object item, string outFile)
    {
        object? mapiObject = null;
        var unknown = IntPtr.Zero;
        var message = IntPtr.Zero;
        try
        {
            try { mapiObject = ((dynamic)item).MAPIOBJECT; }
            catch (Exception ex) when (Benign(ex)) { throw new NativeConversionException($"the item's MAPI object is not accessible (0x{ex.HResult:X8})", true); }
            if (mapiObject == null) throw new NativeConversionException("the item has no MAPI object", true);

            unknown = Marshal.GetIUnknownForObject(mapiObject);
            var iid = ConverterConstants.IidIMessage;
            var hr = Marshal.QueryInterface(unknown, in iid, out message);
            if (hr < 0 || message == IntPtr.Zero)
                throw new NativeConversionException($"Outlook's message object cannot be used from another process (IMessage unavailable, 0x{hr:X8})", true);

            var converter = _converter!;
            using (var file = new FileStream(outFile, FileMode.Create, FileAccess.ReadWrite, FileShare.None))
            {
                var stream = new FileComStream(file);
                converter.SetEncoding(ConverterConstants.IET_QP);          // documented: call before MAPIToMIMEStm
                converter.SetSaveFormat(ConverterConstants.SAVE_RFC1521);
                // CCSF_SMTP is mandatory. CCSF_INCLUDE_BCC keeps the BCC list of sent items. No TNEF, and the Message-ID is kept.
                hr = converter.MAPIToMIMEStm(message, stream, ConverterConstants.CCSF_SMTP | ConverterConstants.CCSF_INCLUDE_BCC);
                file.Flush();
            }
            if (hr < 0) throw new NativeConversionException($"Outlook's converter failed for this item (0x{hr:X8})", false);
            var size = new FileInfo(outFile).Length;
            if (size == 0 || !LooksLikeMessage(outFile)) throw new NativeConversionException("Outlook's converter produced no usable message", false);
            return size;
        }
        catch (COMException ex) when (!Fatal(ex)) { throw new NativeConversionException($"Outlook's converter failed (0x{ex.HResult:X8})", false); }
        catch (InvalidCastException ex) { throw new NativeConversionException($"Outlook's converter could not be called (0x{ex.HResult:X8})", true); }
        finally
        {
            if (message != IntPtr.Zero) Marshal.Release(message);
            if (unknown != IntPtr.Zero) Marshal.Release(unknown);
            Native.Release(mapiObject);
        }
    }

    private static bool LooksLikeMessage(string path)
    {
        try
        {
            using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            return new MimeParser(file, MimeFormat.Entity, MimeContentStorage.Source).ParseHeaders().Count > 0;
        }
        catch (Exception ex) when (ex is FormatException or IOException) { return false; }
    }

    // ---- fallback: object model → MapiMessageData ----------------------------------------------------

    private sealed class Counter { public int Value; }

    private MapiMessageData ReadItem(object itemObject, string work, List<string> notes, int depth, Counter counter)
    {
        StaDispatcher.Beat();
        dynamic item = itemObject;
        using var scope = new ComScope();
        var data = new MapiMessageData { MessageClass = Try(() => (string?)item.MessageClass) ?? "IPM.Note" };

        dynamic? accessor = scope.Add(Try(() => (object?)item.PropertyAccessor));
        string? Text(string tag) => accessor == null ? null : Try(() => accessor.GetProperty(tag) as string);
        DateTimeOffset? Time(string tag) => accessor == null ? null : HelperLogic.ToUtc(Try(() => (object?)accessor.GetProperty(tag)));

        data.TransportHeaders = Text(PR_TRANSPORT_MESSAGE_HEADERS);
        data.Subject = Try(() => (string?)item.Subject);
        data.InternetMessageId = Text(PR_INTERNET_MESSAGE_ID);
        data.InReplyTo = Text(PR_IN_REPLY_TO_ID);
        data.References = Text(PR_INTERNET_REFERENCES);
        data.SentTime = Time(PR_CLIENT_SUBMIT_TIME);
        data.ReceivedTime = Time(PR_MESSAGE_DELIVERY_TIME);
        data.Importance = Try(() => (int?)item.Importance) ?? 1;
        data.Categories.AddRange(HelperLogic.SplitCategories(Try(() => (string?)item.Categories)));

        // Sender and "on behalf of". Prefer the SMTP form; an Exchange legacy DN is passed on as it is and the
        // builder keeps the display name only (it never invents an address).
        var senderAddress = Text(PR_SENDER_SMTP_ADDRESS) ?? Text(PR_SENDER_EMAIL_ADDRESS);
        var senderName = Text(PR_SENDER_NAME);
        if (senderAddress != null || senderName != null) data.Sender = new MapiAddress(senderName, senderAddress);
        var fromAddress = Text(PR_SENT_REPRESENTING_SMTP_ADDRESS) ?? Text(PR_SENT_REPRESENTING_EMAIL_ADDRESS);
        var fromName = Text(PR_SENT_REPRESENTING_NAME);
        if ((fromAddress != null || fromName != null) && !string.Equals(fromAddress, senderAddress, StringComparison.OrdinalIgnoreCase))
            data.From = new MapiAddress(fromName, fromAddress);

        // Bodies. These reads are NOT optional: if Outlook refuses them the conversion fails and is retried later,
        // rather than producing a message without its text.
        var format = Try(() => (int?)item.BodyFormat) ?? 0; // OlBodyFormat: 1 plain, 2 HTML, 3 rich text
        var text = (string?)item.Body;
        var html = format is 2 or 3 ? (string?)item.HTMLBody : null;
        data.HtmlBody = string.IsNullOrEmpty(html) ? null : html;
        data.TextBody = string.IsNullOrEmpty(text) && data.HtmlBody != null ? null : text ?? "";
        data.BodyDerivedFromRtf = format == 3;

        // Recipients. Type 3 is BCC for mail (known for sent items and drafts only).
        var isMail = data.MessageClass.StartsWith("IPM.Note", StringComparison.OrdinalIgnoreCase);
        object? recipientsObject = null;
        try { recipientsObject = item.Recipients; }
        catch (Exception ex) when (ex is Microsoft.CSharp.RuntimeBinder.RuntimeBinderException or MissingMemberException) { notes.Add("This item type has no recipient list."); }
        if (recipientsObject != null)
        {
            dynamic recipients = scope.Add(recipientsObject)!;
            var count = (int)recipients.Count;
            for (var i = 1; i <= count; i++)
            {
                using var inner = new ComScope();
                dynamic recipient = inner.Add((object)recipients.Item(i))!;
                MapiAddress address = ReadAddress((object)recipient, inner);
                switch (Try(() => (int?)recipient.Type) ?? 1)
                {
                    case 2: data.Cc.Add(address); break;
                    case 3 when isMail: data.Bcc.Add(address); break;
                    default: data.To.Add(address); break;
                }
            }
        }
        object? replyObject = Try(() => (object?)item.ReplyRecipients);
        if (replyObject != null)
        {
            dynamic replyTo = scope.Add(replyObject)!;
            var count = Try(() => (int?)replyTo.Count) ?? 0;
            for (var i = 1; i <= count; i++)
            {
                using var inner = new ComScope();
                dynamic recipient = inner.Add((object)replyTo.Item(i))!;
                data.ReplyTo.Add(ReadAddress((object)recipient, inner));
            }
        }

        // Attachments.
        dynamic attachments = scope.Add((object)item.Attachments)!;
        var attachmentCount = (int)attachments.Count;
        for (var i = 1; i <= attachmentCount; i++)
        {
            StaDispatcher.Beat();
            using var inner = new ComScope();
            dynamic attachment = inner.Add((object)attachments.Item(i))!;
            data.Attachments.Add(ReadAttachment((object)attachment, inner, work, notes, depth, counter));
        }
        return data;
    }

    private static MapiAddress ReadAddress(object recipientObject, ComScope scope)
    {
        dynamic recipient = recipientObject;
        var name = Try(() => (string?)recipient.Name);
        var address = Try(() => (string?)recipient.Address);
        if (address == null || !address.Contains('@') || address.StartsWith("/o=", StringComparison.OrdinalIgnoreCase))
        {
            // Exchange addresses: the SMTP form is a plain property of the recipient. No address-book lookup is made.
            dynamic? accessor = scope.Add(Try(() => (object?)recipient.PropertyAccessor));
            var smtp = accessor == null ? null : Try(() => accessor.GetProperty(PR_SMTP_ADDRESS) as string);
            if (!string.IsNullOrEmpty(smtp)) address = smtp;
        }
        return new MapiAddress(name, address);
    }

    private MapiAttachmentData ReadAttachment(object attachmentObject, ComScope scope, string work, List<string> notes, int depth, Counter counter)
    {
        dynamic attachment = attachmentObject;
        var data = new MapiAttachmentData
        {
            FileName = Try(() => (string?)attachment.FileName) ?? Try(() => (string?)attachment.DisplayName),
        };
        dynamic? accessor = scope.Add(Try(() => (object?)attachment.PropertyAccessor));
        if (accessor != null)
        {
            data.MimeType = NullIfEmpty(Try(() => accessor.GetProperty(PR_ATTACH_MIME_TAG) as string));
            data.ContentId = NullIfEmpty(Try(() => accessor.GetProperty(PR_ATTACH_CONTENT_ID) as string));
            var hidden = HelperLogic.ToInt(Try(() => (object?)accessor.GetProperty(PR_ATTACHMENT_HIDDEN))) == 1;
            var flags = HelperLogic.ToInt(Try(() => (object?)accessor.GetProperty(PR_ATTACH_FLAGS))) ?? 0;
            data.Inline = data.ContentId != null && (hidden || (flags & 0x4) != 0); // ATT_MHTML_REF
        }

        var number = ++counter.Value;
        switch (Try(() => (int?)attachment.Type) ?? 1) // OlAttachmentType
        {
            case 6: // olOLE
                data.Unreadable = "embedded OLE object from a rich-text message";
                break;
            case 4: // olByReference
                data.Unreadable = "linked file that is not stored inside the message";
                break;
            case 5: // olEmbeddeditem: an attached message
                if (data.FileName != null && data.FileName.EndsWith(".msg", StringComparison.OrdinalIgnoreCase)) data.FileName = data.FileName[..^4];
                if (depth >= MaxEmbeddedDepth) { data.Unreadable = "attached message nested too deeply"; break; }
                var msgPath = Path.Combine(work, $"embedded-{number}.msg");
                object? embedded = null;
                try
                {
                    attachment.SaveAsFile(msgPath);
                    // Reads the saved copy (a file in our own temporary directory), not the source store.
                    embedded = ((dynamic)_ns!).OpenSharedItem(msgPath);
                    if (embedded == null) { data.Unreadable = "attached message could not be read"; break; }
                    data.EmbeddedMessage = ReadItem(embedded, work, notes, depth + 1, counter);
                }
                catch (Exception ex) when (Benign(ex)) { data.Unreadable = $"attached message could not be read (0x{ex.HResult:X8})"; }
                finally { Native.Release(embedded); }
                break;
            default: // olByValue
                var path = Path.Combine(work, $"attachment-{number}.bin");
                try
                {
                    // Outlook writes the bytes; the file is never opened by a viewer or executed.
                    attachment.SaveAsFile(path);
                    data.Open = () => new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete, 81920, FileOptions.DeleteOnClose);
                }
                catch (Exception ex) when (Benign(ex)) { data.Unreadable = $"Outlook could not save it (0x{ex.HResult:X8})"; }
                break;
        }
        return data;
    }

    private static string? NullIfEmpty(string? s) => string.IsNullOrEmpty(s) ? null : s;

    // ---- temporary files ------------------------------------------------------------------------------

    /// <summary>
    /// Removes the output of a conversion the agent has stopped waiting for. Only ever given the output path of a
    /// fetchMime request, i.e. a file in MailBridge's own temporary directory; never a file of Outlook's.
    /// </summary>
    internal static void RemoveAbandonedOutput(string? path)
    {
        if (string.IsNullOrWhiteSpace(path) || !Path.IsPathFullyQualified(path)) return;
        TryDeleteFile(path);
    }

    private static void TryDeleteFile(string path)
    {
        try { File.Delete(path); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    private static void TryDeleteDirectory(string path)
    {
        for (var attempt = 0; attempt < 5; attempt++)
        {
            try
            {
                if (Directory.Exists(path)) Directory.Delete(path, recursive: true);
                return;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { Thread.Sleep(100); } // Outlook may still hold a saved .msg for a moment
        }
    }

    /// <summary>Removes work directories that an earlier, interrupted conversion left behind.</summary>
    private static void SweepStaleWorkDirectories(string directory)
    {
        try
        {
            var cutoff = DateTime.UtcNow.AddHours(-1);
            foreach (var stale in Directory.EnumerateDirectories(directory, "mbh-*"))
                if (Directory.GetCreationTimeUtc(stale) < cutoff) TryDeleteDirectory(stale);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }
}
