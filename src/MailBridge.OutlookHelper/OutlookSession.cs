using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;
using MailBridge.Core;
using MailBridge.Outlook.Protocol;
using Microsoft.CSharp.RuntimeBinder;

namespace MailBridge.OutlookHelper;

/// <summary>One row of a folder's contents table: everything the listing and the metadata need, read without opening the item.</summary>
internal sealed class ItemRow
{
    public required string Id { get; init; }
    public string? SearchKey { get; init; }
    public string? MessageId { get; init; }
    public DateTimeOffset? Delivery { get; init; }
    public DateTimeOffset? Submit { get; init; }
    public long Size { get; init; }
    public int Flags { get; init; }
    public string? MessageClass { get; init; }
    public string? Subject { get; init; }
    public string? Sender { get; init; }
}

internal sealed record ScanPage(List<ItemRow> Rows, bool End);

/// <summary>
/// All access to Outlook. Every member must be called on the Outlook STA thread (see <see cref="StaDispatcher"/>).
///
/// Ground rules, enforced by construction in this class and in OutlookSession.Mime.cs:
///  * ATTACH ONLY. The Application object is taken from the Running Object Table. Outlook is never started,
///    closed or terminated; no profile, account or option is changed; Logon is never called.
///  * READ ONLY. No Save, Move, Delete, Send, Copy, Display or property assignment is made on any source object,
///    and nothing marks an item as read. The only writes are to files in MailBridge's own temporary directory.
///  * LATE BOUND. Outlook is driven through IDispatch (C# dynamic); no Office interop assembly is referenced.
///  * EVERY COM object is released deterministically (ComScope / finally), because Outlook keeps items open
///    for as long as a reference exists.
/// </summary>
internal sealed partial class OutlookSession(HintQueue hints, Action<ProtocolLine> write)
{
    private const string PropTag = "http://schemas.microsoft.com/mapi/proptag/0x";
    // Property tags (docs/compatibility.md §7.3). 001F = Unicode string, 0102 = binary, 0040 = time, 0003 = integer, 000B = boolean.
    private const string PR_SEARCH_KEY = PropTag + "300B0102";
    private const string PR_INTERNET_MESSAGE_ID = PropTag + "1035001F";
    private const string PR_MESSAGE_DELIVERY_TIME = PropTag + "0E060040";
    private const string PR_CLIENT_SUBMIT_TIME = PropTag + "00390040";
    private const string PR_MESSAGE_SIZE = PropTag + "0E080003";
    private const string PR_MESSAGE_FLAGS = PropTag + "0E070003";
    private const string PR_SENDER_EMAIL_ADDRESS = PropTag + "0C1F001F";
    private const string PR_FLAG_STATUS = PropTag + "10900003";
    private const string PR_LAST_VERB_EXECUTED = PropTag + "10810003";
    private const string PR_TRANSPORT_MESSAGE_HEADERS = PropTag + "007D001F";
    private const string PR_CONTENT_UNREAD = PropTag + "36030003";
    private const string PR_LOCAL_COMMIT_TIME_MAX = PropTag + "670A0040";
    private const string PR_DELETED_COUNT_TOTAL = PropTag + "670B0003";
    private const string PR_CONTAINER_CLASS = PropTag + "3613001F";
    private const int OlFolderInbox = 6; // OlDefaultFolders.olFolderInbox

    private static readonly Guid DiidItemsEvents = new("00063077-0000-0000-C000-000000000046");
    private static readonly Guid DiidFoldersEvents = new("00063076-0000-0000-C000-000000000046");

    // OlDefaultFolders values and the names used on the wire.
    private static readonly (int Constant, string Name)[] DefaultFolderConstants =
    [
        (6, DefaultFolders.Inbox), (5, DefaultFolders.Sent), (16, DefaultFolders.Drafts),
        (3, DefaultFolders.Deleted), (23, DefaultFolders.Junk), (4, DefaultFolders.Outbox),
    ];

    private object? _app;
    private object? _ns;
    private volatile string? _profile;
    private volatile string? _version;
    private int? _outlookBitness;
    private volatile bool _attached;

    private readonly Dictionary<string, SubscribeArgs> _wanted = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, List<Advice>> _advice = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Safe to read from any thread.</summary>
    public bool Attached => _attached;

    // ---- error classification ---------------------------------------------------------------------

    /// <summary>Errors that must end the whole request: Outlook is gone or busy, or access was refused.</summary>
    internal static bool Fatal(COMException ex) =>
        Native.IsOutlookGone(ex.HResult) || Native.IsBusy(ex.HResult) || Native.IsDenied(ex.HResult) || ex.HResult == Native.RPC_E_CALL_CANCELED;

    /// <summary>Errors that only mean "this optional piece of information is not there".</summary>
    internal static bool Benign(Exception ex) =>
        ex is RuntimeBinderException or MissingMemberException or InvalidCastException or ArgumentException || (ex is COMException c && !Fatal(c));

    private static T? Try<T>(Func<T> read)
    {
        try { return read(); }
        catch (Exception ex) when (Benign(ex)) { return default; }
    }

    // ---- presence: attach to a running Outlook, notice when it goes away ---------------------------

    /// <summary>Runs every few seconds on the Outlook thread.</summary>
    public void Poll()
    {
        if (_app != null)
        {
            if (!Alive()) Detach(announce: true);
            return;
        }
        if (!ProcessRunning("OUTLOOK")) return;
        TryAttach(out _);
    }

    private bool Alive()
    {
        try
        {
            _ = (string)((dynamic)_app!).Name;
            return true;
        }
        catch (Exception ex) when (ex is InvalidComObjectException || (ex is COMException c && Native.IsOutlookGone(c.HResult))) { return false; }
        catch (COMException) { return true; } // busy is still alive
    }

    private void Ensure()
    {
        if (_app != null) return;
        if (!TryAttach(out var why)) throw why!;
    }

    private bool TryAttach(out HelperException? why)
    {
        why = null;
        var hr = Native.CLSIDFromProgID("Outlook.Application", out var clsid);
        if (hr < 0)
        {
            why = ProcessRunning("olk")
                ? new HelperException(ErrorCodes.NewOutlookUnsupported, "Only the new Outlook for Windows is present. It has no automation interface, so MailBridge cannot read mail through it. Use the direct IMAP, POP3 or PST connectors instead.")
                : new HelperException(ErrorCodes.OutlookNotRunning, "Classic Outlook is not installed for this user (its automation class is not registered).");
            return false;
        }

        // GetActiveObject only looks in the Running Object Table. Unlike CoCreateInstance it can never start Outlook.
        hr = Native.GetActiveObject(ref clsid, IntPtr.Zero, out var app);
        if (hr < 0 || app == null)
        {
            if (ProcessRunning("OUTLOOK"))
                why = new HelperException(ErrorCodes.OutlookNotRunning, $"Classic Outlook is running but cannot be reached (0x{hr:X8}). This happens while Outlook is still starting, or when Outlook and MailBridge run with different privileges (one of them \"as administrator\").");
            else if (ProcessRunning("olk"))
                why = new HelperException(ErrorCodes.NewOutlookUnsupported, "Only the new Outlook for Windows is running. It has no automation interface, so MailBridge cannot read mail through it. Open Classic Outlook, or use the direct IMAP, POP3 or PST connectors instead.");
            else
                why = new HelperException(ErrorCodes.OutlookNotRunning, "Classic Outlook is not running. MailBridge never starts Outlook itself; open Outlook and the copy will continue.");
            return false;
        }

        object? ns = null;
        try
        {
            dynamic application = app;
            // Returns the session Outlook is already logged on to. Logon is deliberately never called.
            ns = application.GetNamespace("MAPI");
            _profile = Try(() => (string?)((dynamic)ns).CurrentProfileName);
            _version = Try(() => (string?)application.Version);
        }
        catch (Exception ex) when (ex is COMException or InvalidComObjectException or RuntimeBinderException)
        {
            Native.Release(ns);
            Native.Release(app);
            why = new HelperException(ErrorCodes.OutlookNotRunning, $"Classic Outlook is running but its session is not ready yet ({ex.Message.Trim()}).");
            return false;
        }

        _app = app;
        _ns = ns;
        _outlookBitness = DetectOutlookBitness();
        _attached = true;
        ResetConverterState();
        Reapply();
        write(OutlookProtocol.EventLine(Events.OutlookAvailable, new OutlookAvailableData { ProfileName = _profile }));
        return true;
    }

    /// <summary>Lets go of every Outlook object. Called when Outlook has gone, and at shutdown. Never closes Outlook.</summary>
    public void Detach(bool announce)
    {
        if (_app == null) return;
        foreach (var key in _advice.Keys.ToArray()) RemoveAdvice(key);
        ReleaseConverter();
        Native.FinalRelease(_ns);
        Native.FinalRelease(_app);
        _ns = null;
        _app = null;
        _attached = false;
        if (announce) write(OutlookProtocol.EventLine(Events.OutlookClosed));
    }

    private static bool ProcessRunning(string name)
    {
        try
        {
            using var self = Process.GetCurrentProcess();
            var found = false;
            foreach (var p in Process.GetProcessesByName(name))
            {
                try { if (p.SessionId == self.SessionId) found = true; }
                catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception) { }
                finally { p.Dispose(); }
            }
            return found;
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception) { return false; }
    }

    /// <summary>Path of the running OUTLOOK.EXE in this Windows session, or null.</summary>
    private static string? OutlookImagePath(out int processId)
    {
        processId = 0;
        try
        {
            using var self = Process.GetCurrentProcess();
            foreach (var p in Process.GetProcessesByName("OUTLOOK"))
            {
                using (p)
                {
                    if (p.SessionId != self.SessionId) continue;
                    processId = p.Id;
                    var handle = Native.OpenProcess(Native.PROCESS_QUERY_LIMITED_INFORMATION, false, p.Id);
                    if (handle == IntPtr.Zero) continue;
                    try
                    {
                        var buffer = new char[1024];
                        var size = (uint)buffer.Length;
                        if (Native.QueryFullProcessImageName(handle, 0, buffer, ref size)) return new string(buffer, 0, (int)size);
                    }
                    finally { Native.CloseHandle(handle); }
                }
            }
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception) { }
        return null;
    }

    private static int? DetectOutlookBitness()
    {
        if (!Environment.Is64BitOperatingSystem) return 32;
        OutlookImagePath(out var pid);
        if (pid == 0) return null;
        var handle = Native.OpenProcess(Native.PROCESS_QUERY_LIMITED_INFORMATION, false, pid);
        if (handle == IntPtr.Zero) return null;
        try { return Native.IsWow64Process(handle, out var wow64) ? (wow64 ? 32 : 64) : null; }
        finally { Native.CloseHandle(handle); }
    }

    // ---- hello --------------------------------------------------------------------------------------

    public HelloResult Hello()
    {
        if (_app == null) TryAttach(out _);
        var hello = CachedHello();
        if (_app != null)
        {
            hello.ConverterAvailable = ProbeConverter(out var detail);
            hello.ConverterDetail = detail;
        }
        return hello;
    }

    /// <summary>Answer that needs no Outlook call; safe from any thread.</summary>
    public HelloResult CachedHello() => new()
    {
        ProtocolVersion = OutlookProtocol.Version,
        HelperVersion = typeof(OutlookSession).Assembly.GetName().Version?.ToString() ?? "0",
        HelperBitness = Environment.Is64BitProcess ? 64 : 32,
        OutlookRunning = _attached,
        OutlookVersion = _attached ? _version : null,
        OutlookBitness = _attached ? _outlookBitness : null,
        ProfileName = _attached ? _profile : null,
        ConverterAvailable = false,
        ConverterDetail = _attached ? "not checked" : "Outlook is not running",
    };

    // ---- stores ---------------------------------------------------------------------------------------

    /// <summary>One account of the profile and the store it delivers into.</summary>
    private sealed record AccountInfo(string StoreId, HelperLogic.AccountDelivery Delivery);

    /// <summary>
    /// Reads Namespace.Accounts: type, address and delivery store of every account and, for POP3 accounts, the
    /// Inbox of that store (the object model has no member for an account's delivery folder; see HelperLogic).
    /// Read-only. A failure that concerns one account, or the list as a whole, becomes a warning and the caller
    /// carries on with what could be read; only "Outlook has gone / is busy / refused access" ends the request.
    /// </summary>
    private static List<AccountInfo> ReadAccounts(object session, List<string> warnings, bool withDeliveryFolder)
    {
        // The parameter is typed object on purpose: a call that passes a dynamic argument is bound at run time and
        // returns dynamic, and LINQ cannot be used on that.
        dynamic ns = session;
        var list = new List<AccountInfo>();
        using var scope = new ComScope();
        dynamic accounts;
        int count;
        try
        {
            accounts = scope.Add((object)ns.Accounts)!;
            count = (int)accounts.Count;
        }
        catch (Exception ex) when (Benign(ex))
        {
            Program.Log($"The account list could not be read: 0x{ex.HResult:X8}");
            warnings.Add($"Outlook's list of accounts could not be read (0x{ex.HResult:X8}). Data files are shown without their accounts and delivery folders are not marked.");
            return list;
        }
        for (var i = 1; i <= count; i++)
        {
            using var inner = new ComScope();
            var address = "";
            try
            {
                dynamic account = inner.Add((object)accounts.Item(i))!;
                var type = (int)account.AccountType;
                address = Try(() => (string?)account.SmtpAddress) ?? "";
                dynamic? store = inner.Add((object?)account.DeliveryStore);
                if (store == null) continue;
                var storeId = (string)store.StoreID;
                string? inbox = null;
                if (withDeliveryFolder && type == HelperLogic.AccountPop3)
                {
                    dynamic? folder = inner.Add(Try(() => (object?)store.GetDefaultFolder(OlFolderInbox)));
                    if (folder != null) inbox = HelperLogic.ToHex(Try(() => (object?)folder.EntryID));
                }
                list.Add(new AccountInfo(storeId, new HelperLogic.AccountDelivery(type, address, inbox)));
            }
            catch (Exception ex) when (Benign(ex))
            {
                Program.Log($"Account {i} could not be read: 0x{ex.HResult:X8}");
                warnings.Add($"Account {i}{(address.Length > 0 ? $" ({address})" : "")} could not be read completely (0x{ex.HResult:X8}); its data file is shown without it.");
            }
        }
        return list;
    }

    public ListProfilesAndStoresResult ListStores()
    {
        Ensure();
        dynamic ns = _ns!;
        using var scope = new ComScope();
        var result = new ListProfilesAndStoresResult
        {
            ProfileName = Try(() => (string?)ns.CurrentProfileName) ?? "",
            // Read-only property of the Application object; an empty string means "no default profile".
            DefaultProfileName = Try(() => (string?)((dynamic)_app!).DefaultProfileName) is { Length: > 0 } name ? name : null,
        };

        // Which accounts deliver into which store, and where.
        List<AccountInfo> delivering = ReadAccounts(_ns!, result.Warnings, withDeliveryFolder: true);

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        dynamic stores = scope.Add((object)ns.Stores)!;
        var storeCount = (int)stores.Count;
        for (var i = 1; i <= storeCount; i++)
        {
            StaDispatcher.Beat();
            using var inner = new ComScope();
            try
            {
                dynamic store = inner.Add((object)stores.Item(i))!;
                var storeId = (string)store.StoreID;
                if (!seen.Add(storeId)) continue; // one entry per store, however many accounts share it
                var filePath = Try(() => (string?)store.FilePath);
                var exchangeType = Try(() => (int?)store.ExchangeStoreType);
                var mine = delivering.Where(d => SameEntry(ns, d.StoreId, storeId)).Select(d => d.Delivery).ToList();
                var addresses = mine.Select(d => d.Address).Where(a => a.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
                var kind = HelperLogic.ClassifyStore(filePath, exchangeType, mine.Select(d => d.AccountType).ToList());
                var warnings = HelperLogic.StoreWarnings(kind, addresses);
                warnings.AddRange(HelperLogic.DeliveryWarnings(mine));
                result.Stores.Add(new StoreDto
                {
                    StoreId = storeId,
                    DisplayName = Try(() => (string?)store.DisplayName) ?? "",
                    FilePath = string.IsNullOrEmpty(filePath) ? null : filePath,
                    Kind = kind,
                    DeliveryAccounts = addresses,
                    SharedByMultipleAccounts = mine.Count > 1,
                    DeliveryFolders = HelperLogic.DeliveryFolders(mine),
                    Warnings = warnings,
                });
            }
            catch (Exception ex) when (Benign(ex))
            {
                Program.Log($"Store {i} could not be read: 0x{ex.HResult:X8}");
                result.Warnings.Add($"One data file of the profile could not be read (0x{ex.HResult:X8}) and is not listed.");
            }
        }
        return result;
    }

    /// <summary>
    /// The kind of one store (see StoreKinds), or null when it cannot be established because the accounts could
    /// not be read. Used to decide whether "exists only on this computer" is a question worth asking of its folders.
    /// </summary>
    private static string? KindOf(object session, object storeObject, string storeId)
    {
        dynamic ns = session;
        dynamic store = storeObject;
        var problems = new List<string>();
        List<AccountInfo> accounts = ReadAccounts(session, problems, withDeliveryFolder: false);
        if (problems.Count > 0) return null;
        List<int> types = accounts.Where(a => SameEntry(ns, a.StoreId, storeId)).Select(a => a.Delivery.AccountType).ToList();
        var filePath = Try(() => (string?)store.FilePath);
        var exchangeType = Try(() => (int?)store.ExchangeStoreType);
        return HelperLogic.ClassifyStore(filePath, exchangeType, types);
    }

    private static bool SameEntry(dynamic ns, string a, string b)
    {
        if (string.Equals(a, b, StringComparison.OrdinalIgnoreCase)) return true;
        if (a.Length == 0 || b.Length == 0) return false;
        // EntryIDs are not binary comparable in general; ask the session.
        try { return (bool)ns.CompareEntryIDs(a, b); }
        catch (Exception ex) when (Benign(ex)) { return false; }
    }

    /// <summary>Finds the store of a request. The caller owns (and must release) the returned object.</summary>
    private object ResolveStore(StoreArgs args)
    {
        Ensure();
        dynamic ns = _ns!;
        if (args.Profile is { Length: > 0 } expected)
        {
            var current = Try(() => (string?)ns.CurrentProfileName);
            if (current != null) _profile = current;
            if (current != null && !string.Equals(current, expected, StringComparison.OrdinalIgnoreCase))
                throw new HelperException(ErrorCodes.ProfileChanged, $"Outlook is running with profile '{current}', but this account belongs to profile '{expected}'. Outlook uses one profile per session; restart Outlook with the right profile.");
        }
        if (args.StoreId.Length > 0)
        {
            try
            {
                object? byId = ns.GetStoreFromID(args.StoreId);
                if (byId != null) return byId;
            }
            catch (Exception ex) when (Benign(ex)) { }
        }
        if (args.StoreFile is { Length: > 0 } file)
        {
            using var scope = new ComScope();
            dynamic stores = scope.Add((object)ns.Stores)!;
            var count = (int)stores.Count;
            for (var i = 1; i <= count; i++)
            {
                object? candidate = null;
                var keep = false;
                try
                {
                    candidate = stores.Item(i);
                    var path = Try(() => (string?)((dynamic)candidate).FilePath);
                    if (path != null && string.Equals(path.TrimEnd('\\'), file.Replace('/', '\\').TrimEnd('\\'), StringComparison.OrdinalIgnoreCase))
                    {
                        keep = true;
                        return candidate!;
                    }
                }
                catch (Exception ex) when (Benign(ex)) { }
                finally { if (!keep) Native.Release(candidate); }
            }
        }
        throw new HelperException(ErrorCodes.StoreUnavailable, "The mail store is not open in the running Outlook profile (data file closed, disconnected or removed).");
    }

    private static object OpenFolder(dynamic ns, string folderId, string storeId)
    {
        try
        {
            object? folder = ns.GetFolderFromID(folderId, storeId);
            if (folder != null) return folder;
        }
        catch (Exception ex) when (Benign(ex)) { }
        throw new HelperException(ErrorCodes.FolderNotFound, "The folder no longer exists in the Outlook store.");
    }

    // ---- folders --------------------------------------------------------------------------------------

    public ListFoldersResult ListFolders(StoreArgs args)
    {
        using var scope = new ComScope();
        dynamic store = scope.Add(ResolveStore(args))!;

        var defaults = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (constant, name) in DefaultFolderConstants)
        {
            object? folder = null;
            try
            {
                folder = store.GetDefaultFolder(constant);
                if (folder != null) defaults.TryAdd((string)((dynamic)folder).EntryID, name);
            }
            catch (Exception ex) when (Benign(ex)) { /* this store has no such default folder */ }
            finally { Native.Release(folder); }
        }

        var result = new ListFoldersResult();

        // In the store of an IMAP account some folders exist only on this computer. Whether that question arises
        // depends on the kind of store; if the kind cannot be established the folders are listed without the mark.
        string? kind = null;
        try { kind = KindOf(_ns!, (object)store, (string)store.StoreID); }
        catch (Exception ex) when (Benign(ex)) { Program.Log($"The kind of the store could not be established: 0x{ex.HResult:X8}"); }
        if (kind == null)
            result.Warnings.Add("Outlook's accounts could not be read, so folders that exist only on this computer (and not on an IMAP server) are not marked.");
        var localOnlyKind = kind == StoreKinds.Imap ? kind : null;
        var undetermined = new Counter();

        object root = scope.Add((object)store.GetRootFolder())!;
        try { Walk(root, null, 0, result.Folders, defaults, localOnlyKind, undetermined); }
        catch (Exception ex) when (Benign(ex))
        {
            // A partial tree would look like deleted folders to the engine. Report failure instead.
            throw new HelperException(ErrorCodes.StoreUnavailable, $"The folder list of the store could not be read completely (0x{ex.HResult:X8}).");
        }
        if (undetermined.Value > 0)
            result.Warnings.Add($"For {undetermined.Value} mail folder(s) it could not be determined whether they exist only on this computer; they are not marked.");
        return result;
    }

    /// <param name="localOnlyKind">The store kind when "exists only on this computer" is to be determined for each folder; otherwise null.</param>
    /// <param name="undetermined">Counts mail folders for which that could not be determined.</param>
    private static void Walk(object parent, string? parentId, int depth, List<FolderDto> list, Dictionary<string, string> defaults, string? localOnlyKind, Counter undetermined)
    {
        if (depth > 48) throw new HelperException(ErrorCodes.Internal, "The folder tree is nested implausibly deep.");
        using var scope = new ComScope();
        dynamic folders = scope.Add((object)((dynamic)parent).Folders)!;
        var count = (int)folders.Count;
        for (var i = 1; i <= count; i++)
        {
            StaDispatcher.Beat();
            object? child = null;
            try
            {
                child = folders.Item(i);
                dynamic c = child!;
                var id = ((string)c.EntryID).ToUpperInvariant();
                var itemType = Try(() => (int?)c.DefaultItemType) ?? 0;
                long? itemCount = null;
                object? items = null;
                try
                {
                    items = c.Items;
                    itemCount = (int)((dynamic)items!).Count;
                }
                catch (Exception ex) when (Benign(ex)) { }
                finally { Native.Release(items); }

                bool? localOnly = null;
                if (localOnlyKind != null)
                {
                    // PR_CONTAINER_CLASS is read, never written. A folder without the property stays "not determined".
                    object? accessor = null;
                    try
                    {
                        accessor = c.PropertyAccessor;
                        if (accessor != null) localOnly = HelperLogic.LocalOnly(localOnlyKind, ((dynamic)accessor).GetProperty(PR_CONTAINER_CLASS) as string);
                    }
                    catch (Exception ex) when (Benign(ex)) { }
                    finally { Native.Release(accessor); }
                    if (localOnly == null && itemType == 0) undetermined.Value++;
                }

                list.Add(new FolderDto
                {
                    FolderId = id,
                    ParentFolderId = parentId,
                    Name = Try(() => (string?)c.Name) ?? "",
                    DefaultFolder = defaults.TryGetValue(id, out var special) ? special : DefaultFolders.None,
                    MailFolder = itemType == 0, // olMailItem
                    ItemCount = itemCount,
                    LocalOnly = localOnly,
                });
                Walk(child!, id, depth + 1, list, defaults, localOnlyKind, undetermined);
            }
            finally { Native.Release(child); }
        }
    }

    // ---- folder contents: a paged scan of the contents table -----------------------------------------

    /// <summary>
    /// An open contents table. Created, read page by page and disposed in separate steps on the Outlook thread,
    /// so that other requests (and Outlook's events) are served between the pages of a very large folder.
    /// </summary>
    internal sealed class FolderScan : IDisposable
    {
        private readonly ComScope _scope;
        private readonly dynamic _table;
        private readonly int[] _columns; // index of each wanted column in the table, or -1
        private int _read;
        private string? _interrupted;

        public string Epoch { get; }

        internal FolderScan(ComScope scope, object table, int[] columns, string epoch)
        {
            _scope = scope;
            _table = table;
            _columns = columns;
            Epoch = epoch;
        }

        public ScanPage ReadPage(int maxRows)
        {
            StaDispatcher.Beat();
            var rows = new List<ItemRow>();
            try
            {
                if ((bool)_table.EndOfTable) return new ScanPage(rows, true);
                // GetArray returns the next block of rows as one two-dimensional array: no per-row COM objects.
                object? raw = _table.GetArray(maxRows);
                if (raw is not Array { Rank: 2 } block) return new ScanPage(rows, true);
                int r0 = block.GetLowerBound(0), r1 = block.GetUpperBound(0), c0 = block.GetLowerBound(1);
                object? Cell(int row, int column) => _columns[column] < 0 ? null : block.GetValue(row, c0 + _columns[column]);
                for (var r = r0; r <= r1; r++)
                {
                    var id = HelperLogic.ToHex(Cell(r, 0));
                    if (id == null) { _interrupted ??= "Outlook returned a row without an identifier."; continue; }
                    rows.Add(new ItemRow
                    {
                        Id = id,
                        SearchKey = HelperLogic.ToHex(Cell(r, 1)),
                        MessageId = Cell(r, 2) as string,
                        Delivery = HelperLogic.ToUtc(Cell(r, 3)),
                        Submit = HelperLogic.ToUtc(Cell(r, 4)),
                        Size = HelperLogic.ToInt(Cell(r, 5)) ?? 0,
                        Flags = HelperLogic.Flags(HelperLogic.ToInt(Cell(r, 6)) ?? 0, HelperLogic.ToInt(Cell(r, 10)), HelperLogic.ToInt(Cell(r, 11))),
                        MessageClass = Cell(r, 7) as string,
                        Subject = Cell(r, 8) as string,
                        Sender = Cell(r, 9) as string,
                    });
                }
                _read += block.GetLength(0);
                return new ScanPage(rows, (bool)_table.EndOfTable);
            }
            catch (Exception ex) when (Benign(ex))
            {
                _interrupted ??= $"Outlook interrupted the listing after {_read} items (0x{ex.HResult:X8}).";
                return new ScanPage(rows, true);
            }
        }

        /// <summary>Whether everything was read. A listing that cannot be proven whole is reported as incomplete.</summary>
        public (bool Complete, string? Reason) Finish()
        {
            if (_interrupted != null) return (false, _interrupted);
            try
            {
                var expected = (int)_table.GetRowCount();
                if (expected != _read) return (false, $"The folder changed while it was being listed ({_read} of {expected} items read).");
            }
            catch (Exception ex) when (Benign(ex)) { return (false, $"Outlook could not confirm the size of the folder (0x{ex.HResult:X8})."); }
            return (true, null);
        }

        public void Dispose() => _scope.Dispose();
    }

    public FolderScan OpenScan(FolderArgs args)
    {
        var scope = new ComScope();
        try
        {
            dynamic store = scope.Add(ResolveStore(args))!;
            var storeId = (string)store.StoreID;
            dynamic folder = scope.Add(OpenFolder(_ns!, args.FolderId, storeId))!;
            // Default arguments: no filter, olUserItems (the visible items; hidden/associated items are not mail).
            dynamic table = scope.Add((object)folder.GetTable())!;
            dynamic columns = scope.Add((object)table.Columns)!;
            columns.RemoveAll();
            // "EntryID" by its built-in name yields the long-term identifier as a string; the property-tag form may yield short-term ids.
            string[] wanted =
            [
                "EntryID", PR_SEARCH_KEY, PR_INTERNET_MESSAGE_ID, PR_MESSAGE_DELIVERY_TIME, PR_CLIENT_SUBMIT_TIME, PR_MESSAGE_SIZE,
                PR_MESSAGE_FLAGS, "MessageClass", "Subject", PR_SENDER_EMAIL_ADDRESS, PR_FLAG_STATUS, PR_LAST_VERB_EXECUTED,
            ];
            var map = new int[wanted.Length];
            var next = 0;
            for (var i = 0; i < wanted.Length; i++)
            {
                object? column = null;
                try
                {
                    column = columns.Add(wanted[i]);
                    map[i] = next++;
                }
                catch (Exception ex) when (Benign(ex))
                {
                    if (i == 0) throw new HelperException(ErrorCodes.Internal, "Outlook's contents table does not offer the EntryID column.");
                    map[i] = -1; // this store does not offer the property; the value is simply unknown
                }
                finally { Native.Release(column); }
            }
            return new FolderScan(scope, (object)table, map, HelperLogic.Epoch(storeId));
        }
        catch
        {
            scope.Dispose();
            throw;
        }
    }

    // ---- metadata -------------------------------------------------------------------------------------

    /// <summary>
    /// Completes table rows with what a table cannot deliver: the full Internet headers (tables truncate long
    /// strings) and whether the body is present. Each item is opened by id, read and released at once. Opening
    /// through GetItemFromID does not display the item and does not mark it as read.
    /// </summary>
    public List<ItemMetaDto> Enrich(StoreArgs args, IReadOnlyList<ItemRow> rows)
    {
        using var scope = new ComScope();
        dynamic store = scope.Add(ResolveStore(args))!;
        var storeId = (string)store.StoreID;
        dynamic ns = _ns!;
        var list = new List<ItemMetaDto>(rows.Count);
        foreach (var row in rows)
        {
            StaDispatcher.Beat();
            string? headers = null;
            var bodyAvailable = true;
            var gone = false;
            object? item = null;
            object? accessor = null;
            try
            {
                item = ns.GetItemFromID(row.Id, storeId);
                if (item == null) gone = true;
                else
                {
                    dynamic it = item;
                    accessor = Try(() => (object?)it.PropertyAccessor);
                    if (accessor != null) headers = Try(() => ((dynamic)accessor).GetProperty(PR_TRANSPORT_MESSAGE_HEADERS) as string);
                    // OlDownloadState: 0 = olHeaderOnly, 1 = olFullItem. Only mail items have the property.
                    if (Try(() => (int?)it.DownloadState) == 0) bodyAvailable = false;
                }
            }
            catch (COMException ex) when (ex.HResult == Native.MAPI_E_NOT_FOUND) { gone = true; }
            catch (Exception ex) when (Benign(ex)) { /* could not be opened: the table data alone is still valid */ }
            finally
            {
                Native.Release(accessor);
                Native.Release(item);
            }
            if (gone) continue; // vanished since the listing: omitted, as the contract asks

            var fingerprint = HelperLogic.HeaderFingerprint(headers);
            var time = row.Delivery ?? row.Submit;
            var (key, strong) = HelperLogic.CorrelationKey(row.SearchKey, row.MessageId, time, row.Sender, row.Subject);
            var messageId = fingerprint?.MessageId ?? Fingerprints.NormaliseMessageId(row.MessageId);
            list.Add(new ItemMetaDto
            {
                Id = row.Id,
                CorrelationKey = key,
                CorrelationStrong = strong,
                HeaderFingerprint = fingerprint?.Fingerprint,
                MessageId = string.IsNullOrEmpty(messageId) ? null : messageId,
                Size = row.Size,
                Received = time,
                HeaderDate = fingerprint?.Date ?? row.Submit,
                Flags = row.Flags,
                BodyAvailable = bodyAvailable,
                Subject = row.Subject,
            });
        }
        return list;
    }

    // ---- change token ---------------------------------------------------------------------------------

    public ChangeTokenResult ChangeToken(FolderArgs args)
    {
        using var scope = new ComScope();
        dynamic store = scope.Add(ResolveStore(args))!;
        dynamic folder = scope.Add(OpenFolder(_ns!, args.FolderId, (string)store.StoreID))!;
        dynamic items = scope.Add((object)folder.Items)!;
        var count = (int)items.Count;
        dynamic? accessor = scope.Add(Try(() => (object?)folder.PropertyAccessor));
        if (accessor == null) return new ChangeTokenResult();
        var unread = HelperLogic.ToInt(Try(() => (object?)accessor.GetProperty(PR_CONTENT_UNREAD)));
        var commit = HelperLogic.ToUtc(Try(() => (object?)accessor.GetProperty(PR_LOCAL_COMMIT_TIME_MAX)));
        var deleted = HelperLogic.ToInt(Try(() => (object?)accessor.GetProperty(PR_DELETED_COUNT_TOTAL)));
        return new ChangeTokenResult { Token = HelperLogic.ChangeToken(count, unread, commit, deleted) };
    }

    // ---- change notifications -------------------------------------------------------------------------

    /// <summary>
    /// One event connection. Outlook only raises events while the source object is alive, so the source (and
    /// the folder it came from) is referenced here for the whole life of the subscription.
    /// </summary>
    private sealed record Advice(object Source, IConnectionPoint Point, int Cookie, object Sink, object? KeepAlive);

    public SubscribeResult Subscribe(SubscribeArgs args)
    {
        var key = args.StoreId.Length > 0 ? args.StoreId : args.StoreFile ?? "";
        _wanted[key] = args; // remembered even if Outlook is closed right now: applied when it comes back
        return Apply(key, args);
    }

    /// <summary>After Outlook has (re)started: connect every remembered subscription again.</summary>
    private void Reapply()
    {
        foreach (var (key, args) in _wanted.ToArray())
        {
            try { Apply(key, args); }
            catch (Exception ex) when (ex is HelperException || Benign(ex)) { Program.Log($"Re-subscribing a store failed: {ex.Message}"); }
        }
    }

    private SubscribeResult Apply(string key, SubscribeArgs args)
    {
        RemoveAdvice(key);
        var result = new SubscribeResult();
        using var scope = new ComScope();
        dynamic store = scope.Add(ResolveStore(args))!;
        var storeId = (string)store.StoreID;
        dynamic ns = _ns!;
        var list = new List<Advice>();
        _advice[key] = list;

        // Folder-level changes anywhere directly below the store root.
        object? root = null;
        try
        {
            root = store.GetRootFolder();
            AdviseFolders(root!, key, list);
            root = null; // now owned by the subscription
        }
        catch (Exception ex) when (Benign(ex)) { Program.Log($"Folder events of the store root are unavailable: 0x{ex.HResult:X8}"); }
        finally { Native.Release(root); }

        foreach (var folderId in args.FolderIds.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            StaDispatcher.Beat();
            object? folder = null;
            object? items = null;
            var owned = false;
            try
            {
                folder = ns.GetFolderFromID(folderId, storeId);
                items = ((dynamic)folder!).Items;
                var id = folderId;
                var sink = new ItemsEventSink(() => hints.Add(key, id));
                list.Add(Connect(items!, DiidItemsEvents, sink, folder));
                owned = true; // folder and items now belong to the subscription
                result.Subscribed++;
                try { AdviseFolders(folder!, key, list); }
                catch (Exception ex) when (Benign(ex)) { Program.Log($"Sub-folder events of a folder are unavailable: 0x{ex.HResult:X8}"); }
            }
            catch (Exception ex) when (Benign(ex)) { result.Failed.Add(folderId); }
            finally
            {
                if (!owned)
                {
                    Native.Release(items);
                    Native.Release(folder);
                }
            }
        }
        return result;
    }

    /// <summary>Subscribes to FolderAdd/FolderChange/FolderRemove of the sub-folders of <paramref name="folder"/>. On success the subscription keeps the folder alive.</summary>
    private void AdviseFolders(object folder, string key, List<Advice> list)
    {
        object? folders = null;
        try
        {
            folders = ((dynamic)folder).Folders;
            var sink = new FoldersEventSink(() => hints.Add(key, null));
            list.Add(Connect(folders!, DiidFoldersEvents, sink, folder));
        }
        catch (Exception ex) when (Benign(ex))
        {
            Native.Release(folders);
            throw;
        }
    }

    private static Advice Connect(object source, Guid eventInterface, object sink, object? keepAlive)
    {
        var container = (IConnectionPointContainer)source;
        container.FindConnectionPoint(ref eventInterface, out var point);
        if (point == null) throw new COMException("The object offers no such event interface.", Native.E_NOINTERFACE);
        try
        {
            point.Advise(sink, out var cookie);
            return new Advice(source, point, cookie, sink, keepAlive);
        }
        catch
        {
            Native.Release(point);
            throw;
        }
    }

    private void RemoveAdvice(string key)
    {
        if (!_advice.Remove(key, out var list)) return;
        var released = new HashSet<object>(ReferenceEqualityComparer.Instance);
        foreach (var advice in list)
        {
            try { advice.Point.Unadvise(advice.Cookie); }
            catch (Exception ex) when (ex is COMException or InvalidComObjectException) { /* Outlook has gone; nothing to disconnect */ }
            Native.Release(advice.Point);
            if (released.Add(advice.Source)) Native.Release(advice.Source);
            // One folder object can back two connections (its Items and its Folders): release it once.
            if (advice.KeepAlive != null && released.Add(advice.KeepAlive)) Native.Release(advice.KeepAlive);
        }
    }

    /// <summary>Called once when the agent has gone: disconnect events and let go of Outlook. Outlook itself keeps running.</summary>
    public void Shutdown() => Detach(announce: false);
}
