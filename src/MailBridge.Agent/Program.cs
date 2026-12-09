using MailBridge.Connectors.Pst;
using MailBridge.Core;
using MailBridge.Hosting;

namespace MailBridge.Agent;

/// <summary>
/// MailBridge.Agent.exe: the per-user background process. Started by the desktop application at sign-in;
/// it has no window of its own. Exit codes: 0 stopped normally, 1 failed to start, 3 no interactive session.
/// </summary>
public static class Program
{
    public static async Task<int> Main(string[] args)
    {
        // Outlook can only be automated from the user's own desktop session; refuse to run as a service or as SYSTEM.
        if (OperatingSystem.IsWindows() && (!Environment.UserInteractive || Environment.UserName.Equals("SYSTEM", StringComparison.OrdinalIgnoreCase)))
            return 3;

        var paths = new AppPaths();
        // One agent per Windows user and session. The same mutex tells "MailBridge.exe --shutdown" when the agent has gone.
        Mutex single;
        bool first;
        try { single = SessionSignals.CreateAgentMutex(out first); }
        catch (Exception ex) when (ex is WaitHandleCannotBeOpenedException or UnauthorizedAccessException or IOException)
        {
            try { new FileLog(paths.Logs).Write("error", $"Agent did not start: its single-instance name is held by another account ({ex.GetType().Name})."); } catch { /* nothing else can be done */ }
            return 1;
        }
        using var held = single;
        if (!first) return 0;   // already running for this user

        try
        {
            await using var host = new AgentHost(paths, Composition.Register);
            using var stop = new CancellationTokenSource();
            Console.CancelKeyPress += (_, e) => { e.Cancel = true; stop.Cancel(); };
            AppDomain.CurrentDomain.ProcessExit += (_, _) => stop.Cancel();
            await host.RunAsync(stop.Token);
            return 0;
        }
        catch (Exception ex)
        {
            try { new FileLog(paths.Logs).Write("error", $"Agent failed to start: {ex.GetType().Name}: {ex.Message}"); } catch { /* nothing else can be done */ }
            return 1;
        }
    }
}

/// <summary>Registers the source connectors that ship in this build.</summary>
public static class Composition
{
    public static void Register(SourceFactory sources, AppPaths paths)
    {
        var pst = new PstFactory(paths.Temp);
        sources.Register(SourceKind.Pst, pst.Create);
        OutlookComposition.Register(sources, paths);
    }
}
