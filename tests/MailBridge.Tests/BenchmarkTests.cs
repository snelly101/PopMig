using System.Diagnostics;
using MailBridge.Core;
using MailBridge.Testing;
using Xunit.Abstractions;

namespace MailBridge.Tests;

/// <summary>
/// Opt-in benchmark of the engine's own overhead on a large synthetic inventory (in-memory accounts, real
/// SQLite file). Run with MAILBRIDGE_BENCH=&lt;item count&gt;. It measures bookkeeping, not network or Outlook speed.
/// </summary>
public class BenchmarkTests(ITestOutputHelper output)
{
    [Fact]
    public async Task Large_inventory_benchmark()
    {
        if (!int.TryParse(Environment.GetEnvironmentVariable("MAILBRIDGE_BENCH"), out var n) || n <= 0) return;
        await using var rig = new Rig();
        var src = rig.AddSource("bench@old.example");
        var dst = rig.AddMailbox("bench@new.example");
        rig.AddSet("s");
        var folders = Enumerable.Range(0, 50).Select(i => $"Folder {i:00}").ToList();
        foreach (var f in folders) src.Folder(f);
        src.Folder("Filed");
        foreach (var f in folders) rig.Map("s", "bench@old.example", f, "bench@new.example", "Migrated/" + f);
        rig.Map("s", "bench@old.example", "Filed", "bench@new.example", "Migrated/Filed");
        var items = new List<(string Folder, SynItem Item)>(n);
        for (var i = 0; i < n; i++) { var f = folders[i % folders.Count]; items.Add((f, src.Deliver(f, Mime.Build($"bench {i}")))); }

        GC.Collect();
        var before = GC.GetTotalMemory(true);
        var peak = 0L;
        using var sampler = new Timer(_ => peak = Math.Max(peak, Process.GetCurrentProcess().WorkingSet64), null, 0, 250);
        var sw = Stopwatch.StartNew();
        await rig.SyncAsync();
        var initial = sw.Elapsed;
        Assert.Equal(n, dst.Total);

        sw.Restart();
        await rig.SyncAsync();
        var idle = sw.Elapsed;

        var moved = n / 10;
        for (var i = 0; i < moved; i++) src.Move(items[i].Folder, items[i].Item, "Filed");
        sw.Restart();
        await rig.SyncAsync();
        await rig.SettleAsync();
        // Above the bulk-change threshold the moves are held for an engineer; approve them as one would.
        var approval = rig.Count("SELECT IFNULL(MAX(id),0) FROM approval WHERE status='pending'");
        if (approval > 0)
        {
            rig.Engine.Correlation.DecideApproval(approval, true, "engineer", "benchmark reorganisation");
            await rig.SyncAsync();
        }
        var moves = sw.Elapsed;
        Assert.Equal(moved, dst.Count("Migrated/Filed"));
        Assert.Equal(n, dst.AppendCalls);

        sw.Restart();
        var report = await rig.Engine.VerifyAsync(MailBridge.Engine.VerifyLevel.Standard, default);
        var verify = sw.Elapsed;
        Assert.True(report.Clean);

        var db = new FileInfo(Path.Combine(rig.Dir, "state.db")).Length;
        output.WriteLine($"items={n} folders={folders.Count + 1}");
        output.WriteLine($"initial scan+plan+upload: {initial.TotalSeconds:F1}s = {n / initial.TotalSeconds:F0} items/s");
        output.WriteLine($"idle full pass (no changes): {idle.TotalSeconds:F1}s");
        output.WriteLine($"{moved} moves detected and applied: {moves.TotalSeconds:F1}s = {moved / moves.TotalSeconds:F0} moves/s");
        output.WriteLine($"standard verification: {verify.TotalSeconds:F1}s");
        output.WriteLine($"peak working set: {peak / 1048576} MiB (includes the in-memory synthetic mailboxes); managed heap before: {before / 1048576} MiB");
        output.WriteLine($"database size: {db / 1048576.0:F1} MiB = {db / (double)n:F0} bytes per item");
    }
}
