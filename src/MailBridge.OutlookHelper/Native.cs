using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;

namespace MailBridge.OutlookHelper;

/// <summary>Win32 and COM declarations. Nothing in here has been exercised on Linux; all of it needs live validation.</summary>
internal static class Native
{
    public const int S_OK = 0;
    public const int MK_E_UNAVAILABLE = unchecked((int)0x800401E3);
    public const int E_NOINTERFACE = unchecked((int)0x80004002);
    public const int E_ABORT = unchecked((int)0x80004004);
    public const int E_ACCESSDENIED = unchecked((int)0x80070005);
    public const int MAPI_E_NOT_FOUND = unchecked((int)0x8004010F);
    public const int RPC_E_CALL_REJECTED = unchecked((int)0x80010001);
    public const int RPC_E_CALL_CANCELED = unchecked((int)0x80010002);
    public const int RPC_E_SERVER_DIED = unchecked((int)0x80010007);
    public const int RPC_E_SERVER_DIED_DNE = unchecked((int)0x80010012);
    public const int RPC_E_DISCONNECTED = unchecked((int)0x80010108);
    public const int RPC_E_SERVERCALL_RETRYLATER = unchecked((int)0x8001010A);
    public const int RPC_S_SERVER_UNAVAILABLE = unchecked((int)0x800706BA);
    public const int RPC_S_CALL_FAILED = unchecked((int)0x800706BE);
    public const int CO_E_OBJNOTCONNECTED = unchecked((int)0x800401FD);

    public static bool IsOutlookGone(int hr) => hr is RPC_E_SERVER_DIED or RPC_E_SERVER_DIED_DNE or RPC_E_DISCONNECTED or RPC_S_SERVER_UNAVAILABLE or RPC_S_CALL_FAILED or CO_E_OBJNOTCONNECTED;
    public static bool IsBusy(int hr) => hr is RPC_E_SERVERCALL_RETRYLATER or RPC_E_CALL_REJECTED;
    public static bool IsDenied(int hr) => hr is E_ABORT or E_ACCESSDENIED;

    // ---- attach to a running Outlook (Marshal.GetActiveObject does not exist in modern .NET) ----

    [DllImport("ole32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, PreserveSig = true)]
    public static extern int CLSIDFromProgID(string progId, out Guid clsid);

    /// <summary>Looks the object up in the Running Object Table. Never activates (starts) the server.</summary>
    [DllImport("oleaut32.dll", ExactSpelling = true, PreserveSig = true)]
    public static extern int GetActiveObject(ref Guid rclsid, IntPtr pvReserved, [MarshalAs(UnmanagedType.IUnknown)] out object? ppunk);

    // ---- busy handling and call cancellation ----

    [DllImport("ole32.dll", ExactSpelling = true, PreserveSig = true)]
    public static extern int CoRegisterMessageFilter(IOleMessageFilter? newFilter, out IOleMessageFilter? oldFilter);

    [DllImport("ole32.dll", ExactSpelling = true, PreserveSig = true)]
    public static extern int CoEnableCallCancellation(IntPtr reserved);

    [DllImport("ole32.dll", ExactSpelling = true, PreserveSig = true)]
    public static extern int CoCancelCall(uint threadId, uint timeoutMilliseconds);

    [DllImport("kernel32.dll", ExactSpelling = true)]
    public static extern uint GetCurrentThreadId();

    // ---- message pump ----

    [StructLayout(LayoutKind.Sequential)]
    public struct MSG
    {
        public IntPtr hwnd;
        public uint message;
        public IntPtr wParam;
        public IntPtr lParam;
        public uint time;
        public int ptX;
        public int ptY;
    }

    public const uint PM_REMOVE = 0x0001;
    public const uint QS_ALLINPUT = 0x04FF;
    public const uint MWMO_INPUTAVAILABLE = 0x0004;
    public const uint WM_QUIT = 0x0012;

    [DllImport("user32.dll", EntryPoint = "PeekMessageW", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool PeekMessage(out MSG msg, IntPtr hwnd, uint filterMin, uint filterMax, uint removeMsg);

    [DllImport("user32.dll", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool TranslateMessage(ref MSG msg);

    [DllImport("user32.dll", EntryPoint = "DispatchMessageW", ExactSpelling = true)]
    public static extern IntPtr DispatchMessage(ref MSG msg);

    [DllImport("user32.dll", ExactSpelling = true, SetLastError = true)]
    public static extern uint MsgWaitForMultipleObjectsEx(uint count, IntPtr[] handles, uint milliseconds, uint wakeMask, uint flags);

    // ---- bitness of the Outlook process ----

    public const uint PROCESS_QUERY_LIMITED_INFORMATION = 0x1000;

    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
    public static extern IntPtr OpenProcess(uint access, [MarshalAs(UnmanagedType.Bool)] bool inherit, int processId);

    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool CloseHandle(IntPtr handle);

    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool IsWow64Process(IntPtr process, [MarshalAs(UnmanagedType.Bool)] out bool wow64);

    [DllImport("kernel32.dll", EntryPoint = "QueryFullProcessImageNameW", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool QueryFullProcessImageName(IntPtr process, uint flags, [Out] char[] buffer, ref uint size);

    // ---- loading Outlook's converter library directly (Click-to-Run hides its COM registration) ----

    public const uint LOAD_WITH_ALTERED_SEARCH_PATH = 0x0008;

    [DllImport("kernel32.dll", EntryPoint = "LoadLibraryExW", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    public static extern IntPtr LoadLibraryEx(string fileName, IntPtr reserved, uint flags);

    [DllImport("kernel32.dll", CharSet = CharSet.Ansi, ExactSpelling = true, BestFitMapping = false, SetLastError = true)]
    public static extern IntPtr GetProcAddress(IntPtr module, string procName);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    public delegate int DllGetClassObjectDelegate(ref Guid clsid, ref Guid iid, [MarshalAs(UnmanagedType.Interface)] out IClassFactory? factory);

    public static void Release(object? o)
    {
        if (o == null) return;
        try { if (Marshal.IsComObject(o)) Marshal.ReleaseComObject(o); }
        catch (Exception ex) when (ex is COMException or InvalidComObjectException or ArgumentException) { }
    }

    public static void FinalRelease(object? o)
    {
        if (o == null) return;
        try { if (Marshal.IsComObject(o)) Marshal.FinalReleaseComObject(o); }
        catch (Exception ex) when (ex is COMException or InvalidComObjectException or ArgumentException) { }
    }
}

/// <summary>
/// Releases every COM object registered with it, newest first, when disposed. Used with <c>using</c> so the
/// release sits in a finally block whatever happens: Outlook keeps items and folders open for as long as any
/// reference to them exists.
/// </summary>
internal sealed class ComScope : IDisposable
{
    private readonly List<object> _objects = [];

    /// <summary>Registers <paramref name="o"/> for release and returns it for late-bound use.</summary>
    public dynamic? Add(object? o)
    {
        if (o != null && Marshal.IsComObject(o)) _objects.Add(o);
        return o;
    }

    public void Dispose()
    {
        for (var i = _objects.Count - 1; i >= 0; i--) Native.Release(_objects[i]);
        _objects.Clear();
    }
}

[ComImport, Guid("00000001-0000-0000-C000-000000000046"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IClassFactory
{
    [PreserveSig] int CreateInstance(IntPtr outer, ref Guid iid, [MarshalAs(UnmanagedType.IUnknown)] out object? instance);
    [PreserveSig] int LockServer([MarshalAs(UnmanagedType.Bool)] bool fLock);
}

/// <summary>COM's IMessageFilter: lets a client decide what to do while the server (Outlook) is busy.</summary>
[ComImport, Guid("00000016-0000-0000-C000-000000000046"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IOleMessageFilter
{
    [PreserveSig] int HandleInComingCall(int dwCallType, IntPtr hTaskCaller, int dwTickCount, IntPtr lpInterfaceInfo);
    [PreserveSig] int RetryRejectedCall(IntPtr hTaskCallee, int dwTickCount, int dwRejectType);
    [PreserveSig] int MessagePending(IntPtr hTaskCallee, int dwTickCount, int dwPendingType);
}

/// <summary>
/// While Outlook answers "busy, retry later" the call is retried for a bounded time; after that COM fails the
/// call with RPC_E_CALL_REJECTED, which the helper reports as outlook-busy instead of hanging.
/// </summary>
internal sealed class BusyMessageFilter : IOleMessageFilter
{
    private const int ServerCallRetryLater = 2;
    private const int PendingMsgWaitDefProcess = 2;
    private const int RetryWindowMilliseconds = 20_000;

    public int HandleInComingCall(int dwCallType, IntPtr hTaskCaller, int dwTickCount, IntPtr lpInterfaceInfo) => 0; // SERVERCALL_ISHANDLED

    public int RetryRejectedCall(IntPtr hTaskCallee, int dwTickCount, int dwRejectType) =>
        dwRejectType == ServerCallRetryLater && dwTickCount < RetryWindowMilliseconds
            ? 250   // values of 100 and more: wait that many milliseconds, then retry
            : -1;   // cancel the call

    public int MessagePending(IntPtr hTaskCallee, int dwTickCount, int dwPendingType) => PendingMsgWaitDefProcess;
}

/// <summary>
/// Outlook's MAPI ⇄ MIME converter. Hand-declared: the vtable order below is the documented one
/// (IConverterSession : IUnknown) and must not be changed.
///
/// MIMEToMAPI is the slot that WRITES into a MAPI message. It is declared as an opaque placeholder with no
/// usable signature on purpose, so that this read-only helper cannot call it even by mistake.
/// </summary>
[ComImport, Guid("4b401570-b77b-11d0-9da5-00c04fd65685"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IConverterSession
{
    [PreserveSig] int SetAdrBook(IntPtr addressBook);
    [PreserveSig] int SetEncoding(int encodingType);
    [PreserveSig] int PlaceHolder1();
    [PreserveSig] int Reserved_MIMEToMAPI_NeverCalled();
    [PreserveSig] int MAPIToMIMEStm(IntPtr message, [MarshalAs(UnmanagedType.Interface)] IStream stream, uint flags);
    [PreserveSig] int PlaceHolder2();
    [PreserveSig] int PlaceHolder3();
    [PreserveSig] int PlaceHolder4();
    [PreserveSig] int SetTextWrapping([MarshalAs(UnmanagedType.Bool)] bool wrapText, uint wrapWidth);
    [PreserveSig] int SetSaveFormat(int saveFormat);
    [PreserveSig] int PlaceHolder5();
    [PreserveSig] int SetCharset([MarshalAs(UnmanagedType.Bool)] bool apply, IntPtr charset, int applyType);
}

internal static class ConverterConstants
{
    public static readonly Guid ClsidConverterSession = new("4e3a7680-b77a-11d0-9da5-00c04fd65685");
    public static readonly Guid IidConverterSession = new("4b401570-b77b-11d0-9da5-00c04fd65685");
    public static readonly Guid IidIMessage = new("00020307-0000-0000-C000-000000000046");
    public static readonly Guid IidIClassFactory = new("00000001-0000-0000-C000-000000000046");

    public const uint CCSF_SMTP = 0x0002;          // "This flag must always be set."
    public const uint CCSF_NOHEADERS = 0x0004;
    public const uint CCSF_USE_TNEF = 0x0010;      // never set: TNEF would hide the content from non-Outlook clients
    public const uint CCSF_INCLUDE_BCC = 0x0020;   // keep BCC recipients of sent items
    public const uint CCSF_8BITHEADERS = 0x0040;
    public const uint CCSF_USE_RTF = 0x0080;
    public const uint CCSF_PLAIN_TEXT_ONLY = 0x1000;
    public const uint CCSF_NO_MSGID = 0x4000;      // never set: the original Message-ID must survive

    public const int IET_BASE64 = 1;
    public const int IET_QP = 3;
    public const int SAVE_RFC1521 = 1;             // MIME (as opposed to SAVE_RFC822 = 0, plain uuencode-era format)
}

/// <summary>Outlook's Items events (dispinterface ItemsEvents). DISPIDs are those of the Outlook type library.</summary>
[ComImport, Guid("00063077-0000-0000-C000-000000000046"), InterfaceType(ComInterfaceType.InterfaceIsIDispatch)]
public interface IOutlookItemsEvents
{
    [DispId(0xF001)] void ItemAdd([MarshalAs(UnmanagedType.IDispatch)] object item);
    [DispId(0xF002)] void ItemChange([MarshalAs(UnmanagedType.IDispatch)] object item);
    [DispId(0xF003)] void ItemRemove();
}

/// <summary>Outlook's Folders events (dispinterface FoldersEvents).</summary>
[ComImport, Guid("00063076-0000-0000-C000-000000000046"), InterfaceType(ComInterfaceType.InterfaceIsIDispatch)]
public interface IOutlookFoldersEvents
{
    [DispId(0xF001)] void FolderAdd([MarshalAs(UnmanagedType.IDispatch)] object folder);
    [DispId(0xF002)] void FolderChange([MarshalAs(UnmanagedType.IDispatch)] object folder);
    [DispId(0xF003)] void FolderRemove();
}

/// <summary>
/// Event sinks. A handler does no Outlook work at all: it lets go of the object Outlook passed in (holding it
/// would keep the item open) and queues a hint. The actual reading happens later, on request.
/// </summary>
[ComVisible(true), ClassInterface(ClassInterfaceType.None)]
public sealed class ItemsEventSink(Action hint) : IOutlookItemsEvents
{
    public void ItemAdd(object item) { Native.Release(item); hint(); }
    public void ItemChange(object item) { Native.Release(item); hint(); }
    public void ItemRemove() => hint();
}

[ComVisible(true), ClassInterface(ClassInterfaceType.None)]
public sealed class FoldersEventSink(Action hint) : IOutlookFoldersEvents
{
    public void FolderAdd(object folder) { Native.Release(folder); hint(); }
    public void FolderChange(object folder) { Native.Release(folder); hint(); }
    public void FolderRemove() => hint();
}

/// <summary>A COM IStream that only ever writes into one local file (the MIME output chosen by the agent).</summary>
internal sealed class FileComStream(FileStream file) : IStream
{
    public void Read(byte[] pv, int cb, IntPtr pcbRead)
    {
        var n = file.Read(pv, 0, cb);
        if (pcbRead != IntPtr.Zero) Marshal.WriteInt32(pcbRead, n);
    }

    public void Write(byte[] pv, int cb, IntPtr pcbWritten)
    {
        file.Write(pv, 0, cb);
        if (pcbWritten != IntPtr.Zero) Marshal.WriteInt32(pcbWritten, cb);
    }

    public void Seek(long dlibMove, int dwOrigin, IntPtr plibNewPosition)
    {
        var position = file.Seek(dlibMove, (SeekOrigin)dwOrigin);
        if (plibNewPosition != IntPtr.Zero) Marshal.WriteInt64(plibNewPosition, position);
    }

    public void SetSize(long libNewSize) => file.SetLength(libNewSize);
    public void Commit(int grfCommitFlags) => file.Flush();
    public void Revert() { }
    public void LockRegion(long libOffset, long cb, int dwLockType) { }
    public void UnlockRegion(long libOffset, long cb, int dwLockType) { }
    public void Clone(out IStream ppstm) => throw new NotSupportedException();

    public void CopyTo(IStream pstm, long cb, IntPtr pcbRead, IntPtr pcbWritten)
    {
        var buffer = new byte[81920];
        long total = 0;
        while (total < cb)
        {
            var n = file.Read(buffer, 0, (int)Math.Min(buffer.Length, cb - total));
            if (n <= 0) break;
            pstm.Write(buffer, n, IntPtr.Zero);
            total += n;
        }
        if (pcbRead != IntPtr.Zero) Marshal.WriteInt64(pcbRead, total);
        if (pcbWritten != IntPtr.Zero) Marshal.WriteInt64(pcbWritten, total);
    }

    public void Stat(out System.Runtime.InteropServices.ComTypes.STATSTG pstatstg, int grfStatFlag)
    {
        pstatstg = new System.Runtime.InteropServices.ComTypes.STATSTG { type = 2 /* STGTY_STREAM */, cbSize = file.Length };
    }
}
