using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.InteropServices;
using MailBridge.Outlook.Protocol;

namespace MailBridge.OutlookHelper;

/// <summary>An error that is reported to the agent with a machine-readable code.</summary>
public sealed class HelperException(string code, string message) : Exception(message)
{
    public string Code { get; } = code;
}

/// <summary>
/// The one thread that talks to Outlook. It is a single-threaded apartment with a Win32 message pump:
/// Outlook delivers its events as COM calls into this thread, and COM can only deliver them while the
/// thread pumps messages. Every piece of Outlook work is queued here and run strictly one at a time.
///
/// A caller never waits without limit. If a piece of work makes no progress for its time limit (Outlook
/// is showing a modal prompt, or is hung) the caller receives outlook-busy, the pending COM call is asked
/// to cancel, and further requests are refused immediately until the thread is free again.
/// </summary>
internal sealed class StaDispatcher
{
    private readonly ConcurrentQueue<Work> _queue = new();
    private readonly AutoResetEvent _signal = new(false);
    private readonly Thread _thread;
    private readonly TimeSpan _idleInterval;
    private readonly Action _idle;
    private readonly ManualResetEventSlim _ready = new(false);
    private volatile bool _stop;
    private volatile Work? _current;
    private uint _threadId;
    private BusyMessageFilter? _filter; // kept alive for as long as it is registered

    [ThreadStatic] private static Work? t_current;

    /// <param name="idle">Runs on the Outlook thread whenever <paramref name="idleInterval"/> has passed (presence polling).</param>
    public StaDispatcher(Action idle, TimeSpan idleInterval)
    {
        _idle = idle;
        _idleInterval = idleInterval;
        _thread = new Thread(Run) { IsBackground = true, Name = "Outlook STA" };
        _thread.SetApartmentState(ApartmentState.STA);
    }

    public void Start()
    {
        _thread.Start();
        _ready.Wait();
    }

    /// <summary>True while an abandoned piece of work still occupies the Outlook thread.</summary>
    public bool Stuck => _current is { Abandoned: true };

    /// <summary>Called by long-running work to show it is making progress.</summary>
    public static void Beat()
    {
        if (t_current is { } work) work.LastBeat = Stopwatch.GetTimestamp();
    }

    /// <summary>Queues work that needs no answer (clean-up). Runs whenever the thread becomes free.</summary>
    public void Post(Action action)
    {
        _queue.Enqueue(new Work(() => { action(); return null; }));
        _signal.Set();
    }

    /// <summary>Runs <paramref name="function"/> on the Outlook thread. Fails with outlook-busy when it makes no progress for <paramref name="limit"/>.</summary>
    public async Task<T> InvokeAsync<T>(Func<T> function, TimeSpan limit)
    {
        if (Stuck) throw Busy();
        var work = new Work(() => function());
        _queue.Enqueue(work);
        _signal.Set();
        while (true)
        {
            var finished = await Task.WhenAny(work.Completion.Task, Task.Delay(250)).ConfigureAwait(false);
            if (finished == work.Completion.Task) return (T)(await work.Completion.Task.ConfigureAwait(false))!;
            if (work.Started)
            {
                if (Stopwatch.GetElapsedTime(work.LastBeat) <= limit) continue;
                work.Abandoned = true;
                // Ask COM to give up the outgoing call that is blocking the thread. Best effort.
                try { Native.CoCancelCall(_threadId, 0); } catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException) { }
                throw Busy();
            }
            // Still queued. If whatever occupies the thread (another request, or the presence check) has made no
            // progress for the limit, the thread is blocked inside Outlook: give up instead of queueing behind it.
            if (_current is { } blocking && !blocking.Abandoned && Stopwatch.GetElapsedTime(blocking.LastBeat) > limit)
            {
                blocking.Abandoned = true;
                try { Native.CoCancelCall(_threadId, 0); } catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException) { }
            }
            if (Stuck)
            {
                work.Skip = true;
                throw Busy();
            }
        }
    }

    private static HelperException Busy() => new(ErrorCodes.OutlookBusy,
        "Outlook did not answer in time. It may be busy or waiting for an answer to a dialogue (for example a security prompt). Nothing was changed; the request can be repeated.");

    public void Stop() { _stop = true; _signal.Set(); }

    private void Run()
    {
        _threadId = Native.GetCurrentThreadId();
        try
        {
            _filter = new BusyMessageFilter();
            Native.CoRegisterMessageFilter(_filter, out _);
            Native.CoEnableCallCancellation(IntPtr.Zero);
        }
        catch (Exception ex) { Program.Log($"COM call filtering could not be set up: {ex.Message}"); }
        _ready.Set();

        var handles = new[] { _signal.SafeWaitHandle.DangerousGetHandle() };
        var lastIdle = Stopwatch.GetTimestamp();
        while (!_stop)
        {
            if (_queue.TryDequeue(out var work)) Execute(work);
            Pump();
            if (Stopwatch.GetElapsedTime(lastIdle) >= _idleInterval)
            {
                // Run as tracked work, so that a presence check blocked inside Outlook is visible to waiting callers.
                var check = new Work(() => { _idle(); return null; });
                Execute(check);
                if (check.Completion.Task.Exception is { } failure) Program.Log($"Presence check failed: {failure.InnerException?.Message}");
                lastIdle = Stopwatch.GetTimestamp();
            }
            if (_queue.IsEmpty)
                Native.MsgWaitForMultipleObjectsEx(1, handles, (uint)Math.Max(50, _idleInterval.TotalMilliseconds / 2), Native.QS_ALLINPUT, Native.MWMO_INPUTAVAILABLE);
        }
    }

    private static void Pump()
    {
        while (Native.PeekMessage(out var msg, IntPtr.Zero, 0, 0, Native.PM_REMOVE))
        {
            if (msg.message == Native.WM_QUIT) continue;
            Native.TranslateMessage(ref msg);
            Native.DispatchMessage(ref msg);
        }
    }

    private void Execute(Work work)
    {
        if (work.Skip) return;
        work.LastBeat = Stopwatch.GetTimestamp();
        work.Started = true;
        _current = work;
        t_current = work;
        try
        {
            object? result = null;
            // "Busy, retry later" that reaches us as an error is retried a few times; every request is a pure read.
            for (var attempt = 1; ; attempt++)
            {
                try { result = work.Function(); break; }
                catch (COMException ex) when (Native.IsBusy(ex.HResult) && attempt < 4 && !work.Abandoned)
                {
                    var until = Stopwatch.GetTimestamp();
                    while (Stopwatch.GetElapsedTime(until) < TimeSpan.FromMilliseconds(400 * attempt)) { Pump(); Thread.Sleep(25); }
                    work.LastBeat = Stopwatch.GetTimestamp();
                }
            }
            work.Completion.TrySetResult(result);
        }
        catch (Exception ex) { work.Completion.TrySetException(ex); }
        finally
        {
            t_current = null;
            _current = null;
        }
    }

    private sealed class Work(Func<object?> function)
    {
        public Func<object?> Function { get; } = function;
        public TaskCompletionSource<object?> Completion { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public volatile bool Started;
        public volatile bool Abandoned;
        public volatile bool Skip;
        private long _lastBeat;
        public long LastBeat { get => Interlocked.Read(ref _lastBeat); set => Interlocked.Exchange(ref _lastBeat, value); }
    }
}

/// <summary>
/// Collects change hints raised by Outlook's event callbacks and writes them out a moment later, so a burst
/// of events (a rule moving 500 messages) becomes one line per folder. Callbacks only add to a set.
/// </summary>
internal sealed class HintQueue
{
    private readonly HashSet<(string Store, string? Folder)> _pending = [];
    private readonly AutoResetEvent _signal = new(false);
    private readonly Action<ProtocolLine> _write;

    public HintQueue(Action<ProtocolLine> write)
    {
        _write = write;
        new Thread(Run) { IsBackground = true, Name = "Hint writer" }.Start();
    }

    public void Add(string storeKey, string? folderId)
    {
        lock (_pending) _pending.Add((storeKey, folderId));
        _signal.Set();
    }

    private void Run()
    {
        while (true)
        {
            _signal.WaitOne();
            Thread.Sleep(300); // let the burst finish
            (string Store, string? Folder)[] batch;
            lock (_pending)
            {
                batch = [.. _pending];
                _pending.Clear();
            }
            foreach (var (store, folder) in batch)
                _write(OutlookProtocol.EventLine(Events.ChangeHint, new ChangeHintData { StoreId = store, FolderId = folder }));
        }
    }
}
