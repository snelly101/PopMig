using MailBridge.Core;
using MailBridge.Testing;

namespace MailBridge.Tests;

/// <summary>Synthetic set-ups shared by the test classes.</summary>
internal static class Rigs
{
    public const string S = "user@old.example", D = "user@new.example";

    /// <summary>One source, one mailbox, one replication set; Inbox, A, B and C mapped to folders of the same name.</summary>
    public static (Rig Rig, SyntheticStore Src, SyntheticMailbox Dst) Abc(ReplicationPolicy policy = ReplicationPolicy.MirrorMoves,
        Func<ReplicationSet, ReplicationSet>? set = null, Func<Mapping, Mapping>? map = null, bool strongIds = false)
    {
        var rig = new Rig();
        var src = rig.AddSource(S);
        src.StrongIds = strongIds;
        var dst = rig.AddMailbox(D);
        rig.AddSet("s", policy, set);
        foreach (var f in new[] { "Inbox", "A", "B", "C" }) src.Folder(f);
        rig.Map("s", S, "Inbox", D, "INBOX", customise: map);
        rig.Map("s", S, "A", D, "A", customise: map);
        rig.Map("s", S, "B", D, "B", customise: map);
        rig.Map("s", S, "C", D, "C", customise: map);
        return (rig, src, dst);
    }

    /// <summary>One source folder mapped to one destination folder.</summary>
    public static (Rig Rig, SyntheticStore Src, SyntheticMailbox Dst) Single(string sourcePath = "Inbox", string targetPath = "INBOX",
        Func<ReplicationSet, ReplicationSet>? set = null, Func<Mapping, Mapping>? map = null, ReplicationPolicy policy = ReplicationPolicy.MirrorMoves)
    {
        var rig = new Rig();
        var src = rig.AddSource(S);
        var dst = rig.AddMailbox(D);
        rig.AddSet("s", policy, set);
        src.Folder(sourcePath);
        rig.Map("s", S, sourcePath, D, targetPath, customise: map);
        return (rig, src, dst);
    }

    public static string Subject(SynMessage m) => MimeKit.MimeMessage.Load(new MemoryStream(m.Data)).Subject ?? "";

    public static long Bindings(this Rig rig, Ownership ownership) => rig.Count("SELECT COUNT(*) FROM binding WHERE ownership=?", ownership);

    public static long OpenIssues(this Rig rig, string code) => rig.Count("SELECT COUNT(*) FROM issue WHERE code=? AND resolved=0", code);

    public static long Activities(this Rig rig, string action) => rig.Count("SELECT COUNT(*) FROM activity WHERE action=?", action);

    /// <summary>Wait (in real time) until a condition holds; fails the test when it does not within the limit.</summary>
    public static async Task UntilAsync(Func<bool> condition, int timeoutMs = 20000)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        while (!condition())
        {
            Assert.True(sw.ElapsedMilliseconds < timeoutMs, "condition was not reached in time");
            await Task.Delay(10);
        }
    }
}
