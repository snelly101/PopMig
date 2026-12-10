using System.Diagnostics;
using MailBridge.Core;
using MailBridge.Engine;
using MailBridge.Testing;

namespace MailBridge.Tests;

/// <summary>
/// Threads that meet inside the engine: the mapping cache beside database transactions, and the order in
/// which locks are taken. A test here fails by timing out, never by hanging the run: the engine is only
/// disposed of when nothing is stuck in it, because closing the database would wait for the stuck threads.
/// </summary>
public class ConcurrencyTests
{
    private const string S = Rigs.S, D = Rigs.D;

    [Fact]
    public async Task Mapping_read_inside_a_transaction_and_a_rebuild_outside_one_never_wait_for_each_other()
    {
        var (rig, _, _) = Rigs.Abc();
        var ctx = rig.Engine.Context;
        var mapping = rig.Store.Mappings()[0];
        using var inTransaction = new ManualResetEventSlim();
        using var rebuilding = new ManualResetEventSlim();

        // A unit of work that reads the mapping inside a transaction, as deciding a correlation group does.
        var inside = Task.Run(() => rig.Store.Db.Tx(() =>
        {
            inTransaction.Set();
            rebuilding.Wait(5000);
            Thread.Sleep(200);                                   // the other thread is rebuilding the cache now
            return ctx.Mapping.RootPath(mapping);
        }));
        // Anything outside a transaction that reads the mapping after it was invalidated: a scan, status, a worker.
        var outside = Task.Run(() =>
        {
            inTransaction.Wait(5000);
            ctx.InvalidateMapping();
            rebuilding.Set();
            return ctx.Mapping.RootPath(mapping);
        });

        var both = Task.WhenAll(inside, outside);
        Assert.True(await Task.WhenAny(both, Task.Delay(10000)) == both, "the transaction and the rebuild of the mapping cache wait for each other");
        Assert.Equal(mapping.SourcePath, (await both)[0]);
        Assert.Equal(mapping.SourcePath, (await both)[1]);
        await rig.DisposeAsync();
    }

    [Fact]
    public async Task Correlation_keeps_running_while_other_threads_invalidate_and_read_the_mapping()
    {
        var (rig, src, dst) = Rigs.Abc();
        // Groups that are not unique: each is decided in a transaction of its own that reads the mapping.
        for (var i = 0; i < 150; i++)
        {
            var bytes = Mime.Build($"pair {i}");
            src.Deliver("Inbox", bytes);
            src.Deliver("A", bytes);
        }
        foreach (var account in rig.Store.SourceAccounts()) await rig.Engine.AccountCycleAsync(account, true, default);
        var ctx = rig.Engine.Context;
        var folders = rig.Store.Folders();
        using var stop = new CancellationTokenSource();
        long reads = 0, passes = 0;

        // What folder discovery, a saved mapping and the status page do, from threads of their own.
        var readers = Enumerable.Range(0, 3).Select(n => Task.Run(() =>
        {
            while (!stop.IsCancellationRequested)
            {
                if (n < 2) ctx.InvalidateMapping();
                foreach (var folder in folders) Assert.Single(ctx.TargetsFor(folder, includePaused: true));
                Assert.Equal(4, ctx.Coverage("s").Count);
                Assert.Equal(4, ctx.Mappings.Count);
                Interlocked.Increment(ref reads);
            }
        })).ToList();
        var correlation = Task.Run(async () =>
        {
            var clock = Stopwatch.StartNew();
            while (clock.Elapsed < TimeSpan.FromSeconds(3))
            {
                rig.Store.Db.Exec("UPDATE tracked_item SET classified=0");
                await rig.Engine.CorrelateAsync(default);
                Interlocked.Increment(ref passes);
            }
        });

        var finished = await Task.WhenAny(correlation, Task.Delay(60000)) == correlation;
        stop.Cancel();
        Assert.True(finished, $"correlation stopped after {Interlocked.Read(ref passes)} pass(es) and {Interlocked.Read(ref reads)} read(s) of the mapping from other threads: they wait for each other");
        await correlation;
        var all = Task.WhenAll(readers);
        Assert.True(await Task.WhenAny(all, Task.Delay(20000)) == all, "a thread reading the mapping never came back");
        await all;
        Assert.True(Interlocked.Read(ref passes) > 0 && Interlocked.Read(ref reads) > 0);

        // And the engine is whole afterwards: everything is migrated exactly once.
        await rig.SyncAsync();
        Assert.Equal(150, dst.Count("INBOX"));
        Assert.Equal(150, dst.Count("A"));
        Assert.Equal(300, dst.AppendCalls);
        await rig.DisposeAsync();
    }
}
