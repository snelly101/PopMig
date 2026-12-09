namespace MailBridge.Hosting;

/// <summary>
/// How the command line finds and stops the two per-user processes (the desktop application and the agent)
/// of the Windows user it runs as, in that user's session. Nothing here reaches another user or another session.
/// </summary>
public interface ISessionControl
{
    /// <summary>
    /// Tells the desktop application of this user that MailBridge is being stopped on purpose: it stops
    /// relaunching the agent, asks the agent to stop, removes its notification icon and exits.
    /// Returns false when no desktop application of this user is running (nothing was signalled).
    /// </summary>
    bool SignalUiShutdown();
    bool UiRunning { get; }
    bool AgentRunning { get; }
}

/// <summary>
/// Names of the per-user kernel objects. All are created for the current user only and in the current session
/// only (<see cref="NamedWaitHandleOptions"/>), so another account on the same computer can neither signal nor
/// squat them unnoticed, and fast user switching or Remote Desktop sessions never meet.
/// </summary>
public static class SessionSignals
{
    private static readonly NamedWaitHandleOptions Options = new() { CurrentUserOnly = true, CurrentSessionOnly = true };

    /// <summary>Held by MailBridge.Agent.exe for as long as it runs: single instance per user, and how --shutdown knows it has exited.</summary>
    public static string AgentMutexName(string? userKey = null) => "SnelsonServer.MailBridge.Agent." + (userKey ?? AppPaths.UserKey());
    /// <summary>Created by MailBridge.UI.exe for as long as it runs; set (manual reset) by MailBridge.exe --shutdown.</summary>
    public static string UiShutdownEventName(string? userKey = null) => "SnelsonServer.MailBridge.UI.Shutdown." + (userKey ?? AppPaths.UserKey());

    /// <summary>The agent's single-instance mutex. <paramref name="first"/> is false when another agent of this user already holds it.</summary>
    /// <param name="userKey">The user key the names are built from; the current user's (<see cref="AppPaths.UserKey()"/>) unless given.</param>
    public static Mutex CreateAgentMutex(out bool first, string? userKey = null) => new(true, AgentMutexName(userKey), Options, out first);

    /// <summary>
    /// The desktop application's shutdown event, unsignalled. A stale signal left by a command line that is
    /// still waiting is cleared: starting the application again is a new decision by the user.
    /// Returns null where named events do not exist (not Windows) or the name is held by another account.
    /// </summary>
    public static EventWaitHandle? CreateUiShutdownEvent(string? userKey = null)
    {
        if (!OperatingSystem.IsWindows()) return null;
        try
        {
            var signal = new EventWaitHandle(false, EventResetMode.ManualReset, UiShutdownEventName(userKey), Options, out var created);
            if (!created) signal.Reset();
            return signal;
        }
        catch (Exception ex) when (ex is WaitHandleCannotBeOpenedException or UnauthorizedAccessException or IOException) { return null; }
    }

    /// <summary>The control used by MailBridge.exe on an installed system.</summary>
    public static ISessionControl ForCurrentUser() => new Control(AppPaths.UserKey());

    /// <summary>The same for an explicit user key (the names of the kernel objects are built from it).</summary>
    public static ISessionControl For(string userKey) => new Control(userKey);

    private sealed class Control(string userKey) : ISessionControl
    {
        public bool SignalUiShutdown()
        {
            if (!OperatingSystem.IsWindows()) return false;
            try
            {
                if (!EventWaitHandle.TryOpenExisting(UiShutdownEventName(userKey), Options, out var signal) || signal == null) return false;
                using (signal) signal.Set();
                return true;
            }
            catch (Exception ex) when (ex is WaitHandleCannotBeOpenedException or UnauthorizedAccessException or IOException) { return false; }
        }

        public bool UiRunning
        {
            get
            {
                if (!OperatingSystem.IsWindows()) return false;
                try
                {
                    if (!EventWaitHandle.TryOpenExisting(UiShutdownEventName(userKey), Options, out var signal) || signal == null) return false;
                    signal.Dispose();
                    return true;
                }
                catch (Exception ex) when (ex is WaitHandleCannotBeOpenedException or UnauthorizedAccessException or IOException) { return false; }
            }
        }

        public bool AgentRunning
        {
            get
            {
                try
                {
                    if (!Mutex.TryOpenExisting(AgentMutexName(userKey), Options, out var mutex) || mutex == null) return false;
                    mutex.Dispose();
                    return true;
                }
                catch (Exception ex) when (ex is WaitHandleCannotBeOpenedException or UnauthorizedAccessException or IOException) { return false; }
            }
        }
    }
}
