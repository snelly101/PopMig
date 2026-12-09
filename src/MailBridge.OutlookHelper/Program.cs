using System.Runtime.InteropServices;
using System.Text;
using MailBridge.Outlook.Protocol;

namespace MailBridge.OutlookHelper;

/// <summary>
/// MailBridge.OutlookHelper.exe – the only process that touches Outlook.
///
/// It is started by the MailBridge agent in the signed-in user's session, reads requests as JSON lines from
/// standard input and writes responses and events as JSON lines to standard output (see OutlookProtocol.cs).
/// Standard error carries diagnostics only, never message content. When standard input closes (the agent
/// has exited or crashed) the helper lets go of Outlook and exits. Outlook itself is never started or closed.
/// </summary>
internal static class Program
{
    private const int PageSize = 1000;
    private const int EnrichChunk = 25;
    private static readonly TimeSpan DefaultLimit = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan FetchLimit = TimeSpan.FromSeconds(240);
    private static readonly TimeSpan CacheLifetime = TimeSpan.FromMinutes(2);
    private const int CacheMaxRows = 150_000;

    private static readonly Lock OutputLock = new();
    private static Stream _output = Stream.Null;
    private static StaDispatcher _sta = null!;
    private static OutlookSession _session = null!;
    private static int _inFlight;

    // Rows of recently listed folders, so that the metadata request that follows a listing does not scan again.
    private static readonly Lock CacheLock = new();
    private static readonly Dictionary<string, (DateTime At, Dictionary<string, ItemRow> Rows)> Cache = new(StringComparer.OrdinalIgnoreCase);

    public static void Log(string message)
    {
        try { Console.Error.WriteLine(message); }
        catch (IOException) { }
    }

    private static void Write(ProtocolLine line)
    {
        var bytes = Encoding.UTF8.GetBytes(OutlookProtocol.Serialise(line) + "\n");
        lock (OutputLock)
        {
            try
            {
                _output.Write(bytes, 0, bytes.Length);
                _output.Flush();
            }
            catch (IOException) { /* the agent has gone; the stdin loop will notice and exit */ }
        }
    }

    private static int Main()
    {
        if (!OperatingSystem.IsWindows())
        {
            Console.Error.WriteLine("MailBridge.OutlookHelper only runs on Windows.");
            return 2;
        }

        _output = Console.OpenStandardOutput();
        Console.SetOut(Console.Error); // nothing but protocol lines may ever reach standard output

        _session = new OutlookSession(new HintQueue(Write), Write);
        _sta = new StaDispatcher(_session.Poll, TimeSpan.FromSeconds(3));
        _sta.Start();
        _sta.Post(_session.Poll);

        using (var input = new StreamReader(Console.OpenStandardInput(), new UTF8Encoding(false)))
        {
            while (input.ReadLine() is { } text)
            {
                var line = OutlookProtocol.TryParse(text);
                if (line is not { IsRequest: true, Id: not null }) continue;
                Interlocked.Increment(ref _inFlight);
                _ = Task.Run(async () =>
                {
                    try { await HandleAsync(line).ConfigureAwait(false); }
                    finally { Interlocked.Decrement(ref _inFlight); }
                });
            }
        }

        // Standard input closed. Give requests that are already running a short, bounded time to answer (this is
        // what makes "echo request | helper" usable for manual testing), then release Outlook's objects and leave.
        // Outlook keeps running.
        var deadline = DateTime.UtcNow.AddSeconds(15);
        while (Volatile.Read(ref _inFlight) > 0 && DateTime.UtcNow < deadline) Thread.Sleep(50);
        try { _sta.InvokeAsync(() => { _session.Shutdown(); return true; }, TimeSpan.FromSeconds(3)).Wait(TimeSpan.FromSeconds(5)); }
        catch (Exception) { }
        return 0;
    }

    private static async Task HandleAsync(ProtocolLine request)
    {
        var id = request.Id!.Value;
        try
        {
            if (request.V != OutlookProtocol.Version && request.Op != Ops.Hello)
                throw new HelperException(ErrorCodes.BadRequest, $"Protocol version {request.V} is not supported; this helper speaks version {OutlookProtocol.Version}.");

            switch (request.Op)
            {
                case Ops.Hello:
                    HelloResult hello;
                    try { hello = await _sta.InvokeAsync(_session.Hello, TimeSpan.FromSeconds(20)).ConfigureAwait(false); }
                    catch (HelperException ex) when (ex.Code == ErrorCodes.OutlookBusy) { hello = _session.CachedHello(); hello.ConverterDetail = "Outlook is busy"; }
                    Write(OutlookProtocol.Success(id, hello));
                    break;

                case Ops.Ping:
                    Write(OutlookProtocol.Success(id, new PingResult { OutlookRunning = _session.Attached }));
                    break;

                case Ops.ListProfilesAndStores:
                    Write(OutlookProtocol.Success(id, await _sta.InvokeAsync(_session.ListStores, DefaultLimit).ConfigureAwait(false)));
                    break;

                case Ops.ListFolders:
                {
                    var args = Args<StoreArgs>(request);
                    Write(OutlookProtocol.Success(id, await _sta.InvokeAsync(() => _session.ListFolders(args), DefaultLimit).ConfigureAwait(false)));
                    break;
                }

                case Ops.ListItems:
                    await ListItemsAsync(id, Args<FolderArgs>(request)).ConfigureAwait(false);
                    break;

                case Ops.FetchMetadata:
                    await FetchMetadataAsync(id, Args<FetchMetadataArgs>(request)).ConfigureAwait(false);
                    break;

                case Ops.FetchMime:
                {
                    var args = Args<FetchMimeArgs>(request);
                    FetchMimeResult converted;
                    try { converted = await _sta.InvokeAsync(() => _session.FetchMime(args), FetchLimit).ConfigureAwait(false); }
                    catch (HelperException ex) when (ex.Code == ErrorCodes.OutlookBusy)
                    {
                        // The agent is told "busy" and will not come back for this file. A conversion that is still
                        // running on the Outlook thread may yet write it: remove it as soon as that thread is free again.
                        _sta.Post(() => OutlookSession.RemoveAbandonedOutput(args.OutFile));
                        throw;
                    }
                    Write(OutlookProtocol.Success(id, converted));
                    break;
                }

                case Ops.Subscribe:
                {
                    var args = Args<SubscribeArgs>(request);
                    Write(OutlookProtocol.Success(id, await _sta.InvokeAsync(() => _session.Subscribe(args), DefaultLimit).ConfigureAwait(false)));
                    break;
                }

                case Ops.GetChangeToken:
                {
                    var args = Args<FolderArgs>(request);
                    Write(OutlookProtocol.Success(id, await _sta.InvokeAsync(() => _session.ChangeToken(args), DefaultLimit).ConfigureAwait(false)));
                    break;
                }

                default:
                    throw new HelperException(ErrorCodes.BadRequest, $"Unknown request '{request.Op}'.");
            }
        }
        catch (Exception ex)
        {
            var (code, message) = Translate(ex);
            Write(OutlookProtocol.Failure(id, code, message));
        }
    }

    private static T Args<T>(ProtocolLine request) where T : new()
    {
        try { return OutlookProtocol.FromElement<T>(request.Args) ?? new T(); }
        catch (System.Text.Json.JsonException) { throw new HelperException(ErrorCodes.BadRequest, $"The arguments of '{request.Op}' are malformed."); }
    }

    private static string CacheKey(FolderArgs args) => (args.StoreId.Length > 0 ? args.StoreId : args.StoreFile ?? "") + "|" + args.FolderId;

    /// <summary>Reads a whole folder table, page by page, handing every page to <paramref name="onPage"/>.</summary>
    private static async Task<(string Epoch, bool Complete, string? Reason, Dictionary<string, ItemRow> Rows)> ScanAsync(FolderArgs args, Action<List<ItemRow>, string>? onPage)
    {
        var scan = await _sta.InvokeAsync(() => _session.OpenScan(args), DefaultLimit).ConfigureAwait(false);
        try
        {
            var all = new Dictionary<string, ItemRow>(StringComparer.Ordinal);
            while (true)
            {
                var page = await _sta.InvokeAsync(() => scan.ReadPage(PageSize), DefaultLimit).ConfigureAwait(false);
                foreach (var row in page.Rows) all[row.Id] = row;
                if (page.Rows.Count > 0) onPage?.Invoke(page.Rows, scan.Epoch);
                if (page.End) break;
            }
            var (complete, reason) = await _sta.InvokeAsync(scan.Finish, DefaultLimit).ConfigureAwait(false);
            if (complete)
            {
                lock (CacheLock)
                {
                    foreach (var stale in Cache.Where(e => DateTime.UtcNow - e.Value.At > CacheLifetime).Select(e => e.Key).ToArray()) Cache.Remove(stale);
                    if (Cache.Values.Sum(e => e.Rows.Count) + all.Count > CacheMaxRows) Cache.Clear();
                    if (all.Count <= CacheMaxRows) Cache[CacheKey(args)] = (DateTime.UtcNow, all);
                }
            }
            return (scan.Epoch, complete, reason, all);
        }
        finally { _sta.Post(scan.Dispose); } // COM objects are released on the Outlook thread, whenever it is free
    }

    private static async Task ListItemsAsync(long id, FolderArgs args)
    {
        var first = true;
        var result = await ScanAsync(args, (rows, epoch) =>
        {
            var part = new ListItemsResult { Epoch = first ? epoch : null, Items = rows.ConvertAll(r => new ItemFlagsDto { Id = r.Id, Flags = r.Flags }) };
            first = false;
            Write(OutlookProtocol.Success(id, part, more: true));
        }).ConfigureAwait(false);
        Write(OutlookProtocol.Success(id, new ListItemsResult { Epoch = result.Epoch, Complete = result.Complete, IncompleteReason = result.Reason }));
    }

    private static async Task FetchMetadataAsync(long id, FetchMetadataArgs args)
    {
        Dictionary<string, ItemRow>? rows = null;
        var wanted = args.ItemIds.Select(i => i.Trim().ToUpperInvariant()).Distinct().ToList();
        lock (CacheLock)
        {
            if (Cache.TryGetValue(CacheKey(args), out var cached) && DateTime.UtcNow - cached.At <= CacheLifetime && wanted.All(cached.Rows.ContainsKey))
                rows = cached.Rows;
        }
        // Not cached (or something asked for is newer than the cache): read the table again. Ids still missing afterwards no longer exist.
        rows ??= (await ScanAsync(args, null).ConfigureAwait(false)).Rows;

        var found = wanted.Where(rows.ContainsKey).Select(i => rows[i]).ToList();
        for (var offset = 0; offset < found.Count; offset += EnrichChunk)
        {
            var chunk = found.GetRange(offset, Math.Min(EnrichChunk, found.Count - offset));
            var metas = await _sta.InvokeAsync(() => _session.Enrich(args, chunk), DefaultLimit).ConfigureAwait(false);
            Write(OutlookProtocol.Success(id, new FetchMetadataResult { Items = metas }, more: true));
        }
        Write(OutlookProtocol.Success(id, new FetchMetadataResult()));
    }

    /// <summary>Turns any failure into a protocol error. Messages never contain mail content.</summary>
    private static (string Code, string Message) Translate(Exception ex)
    {
        if (ex is AggregateException { InnerException: { } inner }) ex = inner;
        switch (ex)
        {
            case HelperException helper:
                return (helper.Code, helper.Message);

            case InvalidComObjectException:
            case COMException gone when Native.IsOutlookGone(gone.HResult):
                // Outlook was closed (or crashed) under us. Let go of the dead references; the poll re-attaches when it returns.
                _sta.Post(() => _session.Detach(announce: true));
                return (ErrorCodes.OutlookNotRunning, "Outlook was closed while it was being read. MailBridge never starts Outlook; the copy continues when Outlook is open again.");

            case COMException busy when Native.IsBusy(busy.HResult) || busy.HResult == Native.RPC_E_CALL_CANCELED:
                return (ErrorCodes.OutlookBusy, $"Outlook is busy or waiting for an answer to a dialogue (0x{busy.HResult:X8}). Nothing was changed; the request can be repeated.");

            case COMException denied when Native.IsDenied(denied.HResult):
                return (ErrorCodes.SecurityPromptDenied,
                    $"Outlook refused programmatic access (0x{denied.HResult:X8}): the security prompt was declined, or policy forbids access. Allow access in Outlook's Trust Center (Programmatic Access) or keep the antivirus status healthy.");

            case COMException com:
                Log($"Outlook error 0x{com.HResult:X8} ({com.GetType().Name}).");
                return (ErrorCodes.Internal, $"Outlook reported error 0x{com.HResult:X8}.");

            case IOException or UnauthorizedAccessException:
                return (ErrorCodes.Internal, $"A temporary file could not be written: {ex.Message}");

            default:
                Log($"Unexpected {ex.GetType().FullName}: {ex.Message}");
                return (ErrorCodes.Internal, $"The Outlook helper failed unexpectedly ({ex.GetType().Name}).");
        }
    }
}
