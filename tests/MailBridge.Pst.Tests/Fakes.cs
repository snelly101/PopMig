using System.Buffers.Binary;
using System.Text;
using MailBridge.Connectors.Pst;

namespace MailBridge.Pst.Tests;

/// <summary>A scratch directory holding a fake "PST" (header only) plus spool and working-copy directories.</summary>
public sealed class PstSandbox : IDisposable
{
    public string Root { get; } = Path.Combine(Path.GetTempPath(), "mb-pst-tests-" + Guid.NewGuid().ToString("N"));
    public string PstPath => Path.Combine(Root, "archive.pst");
    public string TempDir => Path.Combine(Root, "spool");
    public string WorkDir => Path.Combine(Root, "work");

    public PstSandbox(bool writeHeader = true)
    {
        Directory.CreateDirectory(Root);
        if (writeHeader) File.WriteAllBytes(PstPath, Header());
    }

    /// <summary>A syntactically valid [MS-PST] header: enough for the pre-flight checks, with no content behind it.</summary>
    public static byte[] Header(int version = 23, byte crypt = 1, string client = "SM", int length = 1024, long? declaredLength = null)
    {
        var bytes = new byte[length];
        "!BDN"u8.CopyTo(bytes);
        Encoding.ASCII.GetBytes(client).CopyTo(bytes, 8);
        BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(10), (ushort)version);
        if (version is 14 or 15)
        {
            bytes[461] = crypt;
            BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(168), (uint)(declaredLength ?? length));
        }
        else
        {
            bytes[513] = crypt;
            BinaryPrimitives.WriteInt64LittleEndian(bytes.AsSpan(184), declaredLength ?? length);
        }
        return bytes;
    }

    public string[] SpoolFiles() => Directory.Exists(TempDir) ? Directory.GetFiles(TempDir) : [];

    public void Dispose()
    {
        try { Directory.Delete(Root, recursive: true); } catch (IOException) { }
    }
}

/// <summary>In-memory stand-in for a PST library. Records how it is used and can be told to misbehave.</summary>
public sealed class FakePstFactory : IPstReaderFactory
{
    public bool ExposesNodeIds { get; set; } = true;
    public bool RequiresWriteAccess { get; set; }
    public bool SupportsDirectOpen { get; set; } = true;
    public bool ReadsCategories { get; set; } = true;
    public string Description => "fake reader";

    public FakeFolder Root { get; } = new(0x122, "Root");
    public Dictionary<ushort, object?> StoreProperties { get; } = [];
    public List<string> OpenedPaths { get; } = [];
    public int OpenCount;
    public int DisposeCount;
    public Exception? OpenFailure { get; set; }

    // Concurrency probe: every call into the "library" passes through Enter().
    private int _inside;
    public int MaxConcurrency;
    public int Calls;
    public int DelayMs { get; set; }

    internal void Enter()
    {
        var now = Interlocked.Increment(ref _inside);
        InterlockedMax(ref MaxConcurrency, now);
        Interlocked.Increment(ref Calls);
        if (DelayMs > 0) Thread.Sleep(DelayMs);
        Interlocked.Decrement(ref _inside);
    }

    private static void InterlockedMax(ref int target, int value)
    {
        int current;
        while ((current = Volatile.Read(ref target)) < value && Interlocked.CompareExchange(ref target, value, current) != current) { }
    }

    public IPstReader Open(string path)
    {
        Enter();
        OpenedPaths.Add(path);
        Interlocked.Increment(ref OpenCount);
        if (OpenFailure != null) throw OpenFailure;
        Root.Attach(this);
        return new Reader(this);
    }

    private sealed class Reader(FakePstFactory owner) : IPstReader
    {
        public IPstFolder RootFolder => owner.Root;
        public object? GetStoreProperty(ushort propertyId) { owner.Enter(); return owner.StoreProperties.GetValueOrDefault(propertyId); }
        public void Dispose() => Interlocked.Increment(ref owner.DisposeCount);
    }

    public static byte[] EntryId(uint node)
    {
        var id = new byte[24];
        BinaryPrimitives.WriteUInt32LittleEndian(id.AsSpan(20), node);
        return id;
    }
}

public abstract class FakeElement : IPstPropertySource
{
    internal FakePstFactory? Owner;
    public Dictionary<ushort, object?> Properties { get; } = [];
    /// <summary>When set, every property read throws: simulates a damaged node.</summary>
    public Exception? Corrupt { get; set; }

    public object? GetProperty(ushort propertyId)
    {
        Owner?.Enter();
        if (Corrupt != null) throw Corrupt;
        return Properties.GetValueOrDefault(propertyId);
    }

    public object? this[ushort id] { set => Properties[id] = value; }
}

public sealed class FakeFolder : FakeElement, IPstFolder
{
    private readonly uint _node;

    public FakeFolder(uint node, string name, string? containerClass = null)
    {
        _node = node;
        DisplayName = name;
        if (containerClass != null) Properties[PstTag.ContainerClass] = containerClass;
    }

    public uint Node => _node;
    public uint? NodeId => Owner is { ExposesNodeIds: false } ? null : _node;
    public string DisplayName { get; set; }
    public List<FakeFolder> Children { get; } = [];
    public List<FakeMessage> Messages { get; } = [];
    public int? ContentCountOverride { get; set; }
    public int ContentCount => ContentCountOverride ?? Messages.Count;
    /// <summary>Enumeration throws after yielding this many messages.</summary>
    public int? FailEnumerationAfter { get; set; }
    public Exception? SubfolderFailure { get; set; }
    public int Enumerations;

    public FakeFolder Add(FakeFolder child) { Children.Add(child); return this; }
    public FakeFolder Add(FakeMessage message) { Messages.Add(message); return this; }

    internal void Attach(FakePstFactory owner)
    {
        Owner = owner;
        foreach (var m in Messages) m.Attach(owner);
        foreach (var c in Children) c.Attach(owner);
    }

    public IReadOnlyList<IPstFolder> GetSubfolders()
    {
        Owner?.Enter();
        if (SubfolderFailure != null) throw SubfolderFailure;
        return Children;
    }

    public IEnumerable<IPstMessage> EnumerateMessages()
    {
        Interlocked.Increment(ref Enumerations);
        var n = 0;
        foreach (var m in Messages)
        {
            Owner?.Enter();
            if (FailEnumerationAfter == n++) throw new InvalidDataException("Out of bounds reading table data");
            yield return m;
        }
    }

    public bool TryOpenMessage(uint nodeId, out IPstMessage? message)
    {
        Owner?.Enter();
        message = null;
        if (Owner is { SupportsDirectOpen: false } or { ExposesNodeIds: false }) return false;
        message = Messages.FirstOrDefault(m => m.Node == nodeId);
        return true;
    }
}

public sealed class FakeMessage(uint node) : FakeElement, IPstMessage
{
    public uint Node { get; } = node;
    public uint? NodeId => Owner is { ExposesNodeIds: false } ? null : Node;
    public List<FakeRecipient> Recipients { get; } = [];
    public List<IPstAttachment> Attachments { get; } = [];
    public List<string>? Categories { get; set; }

    internal void Attach(FakePstFactory owner)
    {
        Owner = owner;
        foreach (var r in Recipients) r.Owner = owner;
        foreach (var a in Attachments.OfType<FakeAttachment>()) a.Attach(owner);
    }

    public IReadOnlyList<IPstRecipient> GetRecipients() { Owner?.Enter(); if (Corrupt != null) throw Corrupt; return Recipients; }
    public IReadOnlyList<IPstAttachment> GetAttachments() { Owner?.Enter(); if (Corrupt != null) throw Corrupt; return Attachments; }
    public IReadOnlyList<string>? GetCategories() => Categories;

    public FakeMessage To(string name, string? smtp, int type = 1)
    {
        var r = new FakeRecipient();
        r[PstTag.RecipientType] = type;
        r[PstTag.DisplayName] = name;
        if (smtp != null) { r[PstTag.SmtpAddress] = smtp; r[PstTag.AddrType] = "SMTP"; r[PstTag.EmailAddress] = smtp; }
        Recipients.Add(r);
        return this;
    }

    public FakeMessage With(ushort id, object? value) { Properties[id] = value; return this; }
    public FakeMessage Attach(IPstAttachment attachment) { Attachments.Add(attachment); return this; }
}

public sealed class FakeRecipient : FakeElement, IPstRecipient;

public sealed class FakeAttachment : FakeElement, IPstAttachment
{
    public byte[]? Content { get; set; }
    public FakeMessage? Embedded { get; set; }
    public Exception? ContentFailure { get; set; }
    public int MaxWriteChunk;

    internal void Attach(FakePstFactory owner) { Owner = owner; Embedded?.Attach(owner); }

    public void CopyContentTo(Stream destination)
    {
        Owner?.Enter();
        if (ContentFailure != null) throw ContentFailure;
        // Written in blocks, like a reader copying data blocks: nothing forces the whole attachment into one buffer.
        var content = Content ?? [];
        for (var offset = 0; offset < content.Length; offset += 8192)
        {
            var n = Math.Min(8192, content.Length - offset);
            destination.Write(content, offset, n);
            MaxWriteChunk = Math.Max(MaxWriteChunk, n);
        }
    }

    public IPstMessage? OpenEmbeddedMessage() { Owner?.Enter(); return Embedded; }

    public static FakeAttachment File(string name, byte[] content, string? mimeType = null, string? contentId = null, bool renderedInBody = false)
    {
        var a = new FakeAttachment { Content = content };
        a[PstTag.AttachMethod] = PstTag.AttachByValue;
        a[PstTag.AttachLongFilename] = name;
        a[PstTag.AttachFilename] = "SHORT~1.BIN";
        a[PstTag.AttachSize] = content.Length;
        if (mimeType != null) a[PstTag.AttachMimeTag] = mimeType;
        if (contentId != null) a[PstTag.AttachContentId] = contentId;
        if (renderedInBody) a[PstTag.AttachFlags] = PstTag.AttachRenderedInBody;
        return a;
    }

    public static FakeAttachment Message(string name, FakeMessage embedded)
    {
        var a = new FakeAttachment { Embedded = embedded };
        a[PstTag.AttachMethod] = PstTag.AttachEmbeddedMessage;
        a[PstTag.DisplayName] = name;
        return a;
    }
}

/// <summary>A small, realistic folder tree shared by most tests.</summary>
public static class SampleStore
{
    public const uint IpmRoot = 0x8022, Inbox = 0x8062, Sent = 0x8082, Deleted = 0x80A2, Drafts = 0x80C2, Junk = 0x80E2, Outbox = 0x8102, Contacts = 0x8122, Calendar = 0x8142, Projects = 0x8162, Slash = 0x8182;

    public static readonly DateTime Received = new(2021, 3, 4, 10, 15, 30, DateTimeKind.Utc);
    public static readonly DateTime Sent1 = new(2021, 3, 4, 10, 15, 0, DateTimeKind.Utc);

    public static FakePstFactory Build()
    {
        var f = new FakePstFactory();
        var top = new FakeFolder(IpmRoot, "Top of Personal Folders");
        f.Root.Add(top).Add(new FakeFolder(0x8042, "Search Root")).Add(new FakeFolder(0x2223, "SPAM Search Folder 2"));
        f.StoreProperties[PstTag.IpmSubtreeEntryId] = FakePstFactory.EntryId(IpmRoot);
        f.StoreProperties[PstTag.IpmWastebasketEntryId] = FakePstFactory.EntryId(Deleted);
        f.StoreProperties[PstTag.IpmSentMailEntryId] = FakePstFactory.EntryId(Sent);
        f.StoreProperties[PstTag.IpmOutboxEntryId] = FakePstFactory.EntryId(Outbox);
        f.Root[PstTag.IpmDraftsEntryId] = FakePstFactory.EntryId(Drafts);
        f.Root[PstTag.AdditionalRenEntryIds] = new List<byte[]> { new byte[24], new byte[24], new byte[24], new byte[24], FakePstFactory.EntryId(Junk) };

        var inbox = new FakeFolder(Inbox, "Inbox", "IPF.Note");
        var projects = new FakeFolder(Projects, "Projects", "IPF.Note");
        projects.Add(new FakeFolder(Slash, "Q1/Q2 Übersicht", "IPF.Note"));
        inbox.Add(projects);
        top.Add(inbox)
           .Add(new FakeFolder(Sent, "Gesendete Elemente", "IPF.Note"))
           .Add(new FakeFolder(Deleted, "Gelöschte Elemente", "IPF.Note"))
           .Add(new FakeFolder(Drafts, "Entwürfe", "IPF.Note"))
           .Add(new FakeFolder(Junk, "Junk-E-Mail", "IPF.Note"))
           .Add(new FakeFolder(Outbox, "Postausgang"))
           .Add(new FakeFolder(Contacts, "Contacts", "IPF.Contact"))
           .Add(new FakeFolder(Calendar, "Calendar", "IPF.Appointment"));
        return f;
    }

    public static FakeFolder Folder(this FakePstFactory f, uint node) => Find(f.Root, node) ?? throw new InvalidOperationException("no such folder");

    private static FakeFolder? Find(FakeFolder folder, uint node)
    {
        if (folder.Node == node) return folder;
        foreach (var c in folder.Children)
            if (Find(c, node) is { } hit) return hit;
        return null;
    }

    public const string TransportHeaders =
        "Received: from mx.example.net (mx.example.net [192.0.2.1])\r\n\tby mail.example.org with ESMTP id 4F1;\r\n\tThu, 4 Mar 2021 10:15:29 +0000\r\n" +
        "From: \"Alice Example\" <alice@example.net>\r\n" +
        "To: Bob <bob@example.org>\r\n" +
        "Cc: carol@example.org\r\n" +
        "Subject: Quarterly figures\r\n" +
        "Date: Thu, 4 Mar 2021 10:15:00 +0000\r\n" +
        "Message-ID: <abc.123@example.net>\r\n" +
        "MIME-Version: 1.0\r\n" +
        "Content-Type: multipart/mixed; boundary=\"old\"\r\n";

    /// <summary>A received message with stored transport headers.</summary>
    public static FakeMessage ReceivedMessage(uint node) => new FakeMessage(node)
        .With(PstTag.MessageClass, "IPM.Note")
        .With(PstTag.TransportHeaders, TransportHeaders)
        .With(PstTag.Subject, "Quarterly figures")
        .With(PstTag.InternetMessageId, "<abc.123@example.net>")
        .With(PstTag.MessageDeliveryTime, Received)
        .With(PstTag.ClientSubmitTime, Sent1)
        .With(PstTag.MessageSize, 4321)
        .With(PstTag.MessageFlags, PstTag.MsgFlagRead)
        .With(PstTag.SearchKey, new byte[] { 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15, 16 })
        .With(PstTag.SenderName, "Alice Example")
        .With(PstTag.SenderSmtpAddress, "alice@example.net")
        .With(PstTag.Body, "Figures attached.\r\n")
        .To("Bob", "bob@example.org")
        .To("carol@example.org", "carol@example.org", 2);

    /// <summary>A sent item: no transport headers, everything comes from properties.</summary>
    public static FakeMessage SentMessage(uint node) => new FakeMessage(node)
        .With(PstTag.MessageClass, "IPM.Note")
        .With(PstTag.Subject, "\u0001\u0001Grüße aus Zürich – 日本語")
        .With(PstTag.InternetMessageId, "<sent.1@example.org>")
        .With(PstTag.ClientSubmitTime, Sent1)
        .With(PstTag.MessageDeliveryTime, Received)
        .With(PstTag.MessageSize, 99000L)
        .With(PstTag.MessageFlags, PstTag.MsgFlagRead)
        .With(PstTag.SenderName, "Bob Sender")
        .With(PstTag.SenderAddrType, "EX")
        .With(PstTag.SenderEmail, "/o=ExampleOrg/ou=First/cn=Recipients/cn=bob")
        .With(PstTag.SenderSmtpAddress, "bob@example.org")
        .With(PstTag.SentRepresentingName, "Bob Sender")
        .With(PstTag.SentRepresentingSmtpAddress, "bob@example.org")
        .With(PstTag.Importance, 2)
        .To("Alice Example", "alice@example.net")
        .To("Carol", "carol@example.org", 2)
        .To("Hidden Harry", "harry@example.com", 3);
}
