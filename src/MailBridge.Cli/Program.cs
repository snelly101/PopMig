using System.Text.Json;
using MailBridge.Engine;
using MailBridge.Hosting;
using MailBridge.Ipc;

namespace MailBridge.Cli;

/// <summary>
/// MailBridge.exe: command line for engineers and RMM tools. It only talks to the agent of the user it runs
/// as, over the local control channel, or reads health snapshots. It never prints credentials, addresses of
/// correspondents, subjects or message content. Every call to the agent has a time limit, so a hung agent
/// gives exit code 6 and never an indefinite wait.
/// </summary>
public static class Program
{
    public const int Ok = 0, Error = 1, InvalidArguments = 2, NotRunning = 3, Attention = 4, AuthRequired = 5, Stale = 6, NotReady = 7, StillRunning = 8;
    public static readonly TimeSpan StaleAfter = TimeSpan.FromMinutes(10);

    /// <summary>Time limits per kind of call. <c>--timeout SECONDS</c> replaces the limit of the command it is given with.</summary>
    public static readonly TimeSpan StatusLimit = TimeSpan.FromSeconds(5), ControlLimit = TimeSpan.FromSeconds(30), ShutdownLimit = TimeSpan.FromSeconds(30),
        RemoveStateLimit = TimeSpan.FromSeconds(120), LongLimit = TimeSpan.FromHours(12);
    private const int ConnectMs = 2000;

    private static readonly JsonSerializerOptions Pretty = new(IpcProtocol.Json) { WriteIndented = true };

    public const string Help = """
        SnelsonServer MailBridge command line

          MailBridge.exe --status [--json]            Current state, queue and health.
          MailBridge.exe --pause  [--set ID | --mapping ID]
          MailBridge.exe --resume [--set ID | --mapping ID]
          MailBridge.exe --delta  [--set ID | --mapping ID]   Scan everything in scope again now (final delta).
          MailBridge.exe --verify [--level quick|standard|deep] [--set ID | --mapping ID] [--json]
          MailBridge.exe --export-report [pdf|csv|json|all] [--out FOLDER] [--kind summary|verification|cutover] [--full]
                                                      Writes a PDF unless a format is given. --out is a folder; the file
                                                      name is chosen by MailBridge. Reports are redacted unless --full is given.
          MailBridge.exe --health-check [--all-users] [--json]
                                                      For monitoring. Works without a signed-in user (reads health snapshots).
          MailBridge.exe --shutdown                   Stop MailBridge for this user on purpose: the desktop application and
                                                      the background agent both exit and are not restarted (used before
                                                      upgrades). Waits until both have gone.
          MailBridge.exe --remove-local-state --confirm "DELETE MIGRATION STATE"
                                                      Stops MailBridge for this user, signs out, and deletes this user's
                                                      migration state, stored source passwords, temporary files and logs.
                                                      Future ownership and duplicate detection are lost. No mailbox
                                                      content is touched.
          MailBridge.exe --version | --help

        Options
          --timeout SECONDS    How long to wait for MailBridge. Defaults: 5 for --status and --health-check, 30 for
                               --pause, --resume, --delta and --shutdown, 120 for --remove-local-state, and 43200
                               (12 hours) for --verify and --export-report.

        Exit codes
          0  OK                     5  Microsoft 365 or source sign-in required
          1  error                  6  MailBridge is not reporting (stale heartbeat) or did not answer in time
          2  invalid arguments      7  verification found discrepancies / not ready for cutover
          3  not running / no user session
          4  attention needed (errors, conflicts, approvals)
          8  MailBridge was asked to stop but is still running (--shutdown, --remove-local-state)
        """;

    public static async Task<int> Main(string[] args) => await RunAsync(args, Console.Out, Console.Error, new AppPaths());

    public static async Task<int> RunAsync(string[] args, TextWriter output, TextWriter error, AppPaths paths, string? pipeName = null, ISessionControl? session = null)
    {
        string? command = null, setId = null, mappingId = null, format = null, outDir = null, level = "standard", kind = "summary", confirm = null;
        bool json = false, allUsers = false, full = false;
        TimeSpan? timeout = null;
        try
        {
            for (var i = 0; i < args.Length; i++)
            {
                var a = args[i].ToLowerInvariant();
                string Next() => i + 1 < args.Length && !args[i + 1].StartsWith("--") ? args[++i] : throw new ArgumentException($"{args[i]} needs a value.");
                switch (a)
                {
                    case "--status" or "--pause" or "--resume" or "--delta" or "--verify" or "--health-check" or "--shutdown" or "--remove-local-state" or "--version" or "--help" or "-h" or "/?":
                        if (command != null) throw new ArgumentException("Give one command at a time.");
                        command = a is "-h" or "/?" ? "--help" : a;
                        break;
                    case "--export-report":
                        if (command != null) throw new ArgumentException("Give one command at a time.");
                        command = a;
                        // The format is optional: a report is a PDF unless something else is asked for.
                        format = i + 1 < args.Length && !args[i + 1].StartsWith("--") ? args[++i].ToLowerInvariant() : "pdf";
                        if (format is not ("pdf" or "csv" or "json" or "all")) throw new ArgumentException("The report format must be pdf, csv, json or all.");
                        break;
                    case "--json": json = true; break;
                    case "--all-users": allUsers = true; break;
                    case "--full": full = true; break;
                    case "--set": setId = Next(); break;
                    case "--mapping": mappingId = Next(); break;
                    case "--out": outDir = Next(); break;
                    case "--confirm": confirm = Next(); break;
                    case "--kind":
                        kind = Next().ToLowerInvariant();
                        if (kind is not ("summary" or "verification" or "cutover")) throw new ArgumentException("The report kind must be summary, verification or cutover.");
                        break;
                    case "--level":
                        level = Next().ToLowerInvariant();
                        if (level is not ("quick" or "standard" or "deep")) throw new ArgumentException("The level must be quick, standard or deep.");
                        break;
                    case "--timeout":
                        if (!int.TryParse(Next(), System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var seconds) || seconds is < 1 or > 604800)
                            throw new ArgumentException("--timeout needs a whole number of seconds between 1 and 604800.");
                        timeout = TimeSpan.FromSeconds(seconds);
                        break;
                    default: throw new ArgumentException($"Unknown option '{args[i]}'.");
                }
            }
            if (command == null) throw new ArgumentException("No command given.");
            if (setId != null && mappingId != null) throw new ArgumentException("Use --set or --mapping, not both.");
            if (confirm != null && command != "--remove-local-state") throw new ArgumentException("--confirm belongs to --remove-local-state.");
            if (outDir != null && command != "--export-report") throw new ArgumentException("--out belongs to --export-report.");
            if (outDir != null && (File.Exists(outDir) || (!Directory.Exists(outDir) && Path.GetExtension(outDir).ToLowerInvariant() is ".pdf" or ".csv" or ".json")))
                throw new ArgumentException($"--out names a file ({outDir}). Give the folder to write the report into; MailBridge chooses the file name.");
        }
        catch (ArgumentException ex)
        {
            error.WriteLine(ex.Message);
            error.WriteLine("Run MailBridge.exe --help for usage.");
            return InvalidArguments;
        }

        if (command == "--help") { output.WriteLine(Help); return Ok; }
        if (command == "--version") { output.WriteLine(MigrationEngine.Version); return Ok; }
        session ??= SessionSignals.ForCurrentUser();
        if (command == "--health-check")
        {
            var (live, hung) = await TryLiveStatusAsync(pipeName, timeout ?? StatusLimit);
            return HealthCheck(paths, allUsers, json, output, live, null, hung ? timeout ?? StatusLimit : null);
        }
        if (command == "--shutdown") return await ShutdownAsync(session, pipeName, timeout ?? ShutdownLimit, output, error);
        if (command == "--remove-local-state")
        {
            // The one way in: the exact text, checked before anything is contacted, signalled or deleted.
            if (!string.Equals(confirm, LocalState.ConfirmationText, StringComparison.Ordinal))
            {
                error.WriteLine(LocalState.Warning);
                error.WriteLine($"To go ahead, run: MailBridge.exe --remove-local-state --confirm \"{LocalState.ConfirmationText}\" (exact text). Nothing was removed.");
                return InvalidArguments;
            }
            return await RemoveLocalStateAsync(session, paths, pipeName, timeout ?? RemoveStateLimit, output, error);
        }

        AgentClient client;
        try { client = await AgentClient.ConnectAsync(ConnectMs, pipeName); }
        catch (AgentNotRunningException)
        {
            error.WriteLine("MailBridge is not running for this user. Sign in to Windows as the user and start MailBridge.");
            return NotRunning;
        }
        await using (client)
        {
            try
            {
                var scope = new ScopeArgs(setId, mappingId);
                switch (command)
                {
                    case "--status":
                        {
                            var s = await client.CallAsync<EngineStatus>(Api.Status, null, timeout ?? StatusLimit);
                            if (json) output.WriteLine(JsonSerializer.Serialize(s, Pretty)); else PrintStatus(s, output);
                            return CodeFor(s);
                        }
                    case "--pause": await client.CallAsync(Api.Pause, scope, timeout ?? ControlLimit); output.WriteLine("Paused."); return Ok;
                    case "--resume": await client.CallAsync(Api.Resume, scope, timeout ?? ControlLimit); output.WriteLine("Resumed."); return Ok;
                    case "--delta":
                        {
                            var n = await client.CallAsync<CountResult>(Api.Delta, scope, timeout ?? ControlLimit);
                            output.WriteLine($"Delta requested for {n.Count} folder(s). Use --status to follow progress.");
                            return Ok;
                        }
                    case "--verify":
                        {
                            var report = await client.CallAsync<VerificationReport>(Api.Verify, new VerifyArgs(Enum.Parse<VerifyLevel>(level, true), setId, mappingId), timeout ?? LongLimit);
                            if (json) output.WriteLine(JsonSerializer.Serialize(report, Pretty));
                            else
                            {
                                output.WriteLine($"{report.Level} verification of {report.Folders.Count} folder(s): {(report.Clean ? "no discrepancies" : "DISCREPANCIES FOUND")}");
                                output.WriteLine($"  migrated {report.Folders.Sum(f => f.Migrated)}, matched existing {report.Folders.Sum(f => f.MatchedExisting)}, missing {report.Folders.Sum(f => f.Missing)}, pending {report.Folders.Sum(f => f.Pending)}, failed {report.Folders.Sum(f => f.Failed)}");
                                foreach (var f in report.Folders.Where(f => !f.Clean).Take(50))
                                    output.WriteLine($"  ! {f.SourcePath} -> {f.TargetPath}: missing {f.Missing}, pending {f.Pending}, failed {f.Failed}, unverified {f.Unverified}{(f.ScanCurrent ? "" : ", scan not current")}");
                            }
                            return report.Clean ? Ok : NotReady;
                        }
                    case "--export-report":
                        {
                            var result = await client.CallAsync<PathResult>(Api.ReportExport, new ReportArgs(format!, outDir ?? "", kind, !full), timeout ?? LongLimit);
                            output.WriteLine(result.Path);
                            return Ok;
                        }
                }
                return Error;
            }
            catch (AgentNotRunningException) { error.WriteLine("MailBridge stopped while the command was running."); return NotRunning; }
            catch (AgentNotRespondingException ex)
            {
                error.WriteLine(ex.Message + (command is "--verify" or "--export-report"
                    ? " If the work is simply taking longer, it continues in MailBridge; wait longer with --timeout SECONDS."
                    : " MailBridge is running but not answering. Check its log, or stop it with --shutdown and start it again."));
                return Stale;
            }
            catch (IpcException ex)
            {
                error.WriteLine(ex.Message);
                return ex.Code switch { IpcErrors.Invalid or IpcErrors.NotFound => InvalidArguments, IpcErrors.Auth => AuthRequired, _ => Error };
            }
        }
    }

    /// <summary>
    /// Deliberate stop of the whole application for this user. The desktop application is told first (so it does
    /// not start the agent again), then the agent; then both are waited for. 0 only when both have gone.
    /// </summary>
    private static async Task<int> ShutdownAsync(ISessionControl session, string? pipeName, TimeSpan limit, TextWriter output, TextWriter error)
    {
        var deadline = DateTime.UtcNow + limit;
        var uiSignalled = session.SignalUiShutdown();
        var agentAsked = await AskAgentToStopAsync(pipeName, ConnectMs, deadline);
        if (!uiSignalled && !agentAsked && !session.UiRunning && !session.AgentRunning)
        {
            output.WriteLine("MailBridge is not running.");
            return Ok;
        }
        return await WaitForExitAsync(session, deadline, limit, output, error, agentAsked ? null : () => AskAgentToStopAsync(pipeName, 1000, deadline)) ? Ok : StillRunning;
    }

    /// <summary>True when the agent took the request to stop (or went away while it was being made); false when it could not be reached or did not answer.</summary>
    private static async Task<bool> AskAgentToStopAsync(string? pipeName, int connectMs, DateTime deadline)
    {
        try
        {
            await using var client = await AgentClient.ConnectAsync(connectMs, pipeName);
            try { await client.CallAsync(Api.Shutdown, null, Remaining(deadline)); }
            catch (AgentNotRunningException) { /* going away already */ }
            catch (Exception ex) when (ex is AgentNotRespondingException or IpcException) { return false; }
            return true;
        }
        catch (AgentNotRunningException) { return false; }
    }

    private static TimeSpan Remaining(DateTime deadline) => deadline - DateTime.UtcNow is var left && left > TimeSpan.FromMilliseconds(200) ? left : TimeSpan.FromMilliseconds(200);

    /// <summary>
    /// Waits until neither process of this user runs. While waiting, a desktop application that is (still, or
    /// again) running is signalled again, so one that was only just starting stops too; and an agent that could
    /// not be reached at first (it had only just started and was not listening yet) is asked again through
    /// <paramref name="askAgent"/> until it has taken the request.
    /// </summary>
    private static async Task<bool> WaitForExitAsync(ISessionControl session, DateTime deadline, TimeSpan limit, TextWriter output, TextWriter error, Func<Task<bool>>? askAgent = null)
    {
        var agentAsked = askAgent == null;
        while (true)
        {
            var ui = session.UiRunning;
            var agent = session.AgentRunning;
            if (!ui && !agent)
            {
                output.WriteLine("MailBridge has stopped for this user.");
                return true;
            }
            if (DateTime.UtcNow >= deadline)
            {
                error.WriteLine($"MailBridge was asked to stop but is still running after {limit.TotalSeconds:0} second(s) " +
                                $"(desktop application: {(ui ? "running" : "stopped")}; background agent: {(agent ? "running" : "stopped")}). Nothing was terminated.");
                return false;
            }
            if (ui) session.SignalUiShutdown();
            if (agent && !agentAsked) agentAsked = await askAgent!();
            await Task.Delay(200);
        }
    }

    private static async Task<int> RemoveLocalStateAsync(ISessionControl session, AppPaths paths, string? pipeName, TimeSpan limit, TextWriter output, TextWriter error)
    {
        output.WriteLine(LocalState.Warning);
        var deadline = DateTime.UtcNow + limit;
        session.SignalUiShutdown();   // the desktop application must not start a fresh agent on an empty database
        LocalStateRemoved? result = null;
        // A running agent has to do the removal itself (it holds the database). One that has only just started may
        // not be listening yet, so the connection is tried again for as long as the agent is known to be running.
        AgentClient? client = null;
        while (client == null)
        {
            try { client = await AgentClient.ConnectAsync(ConnectMs, pipeName); }
            catch (AgentNotRunningException)
            {
                if (!session.AgentRunning || DateTime.UtcNow >= deadline) break;
                await Task.Delay(250);
            }
        }
        if (client != null)
        {
            await using (client)
            {
                try { result = await client.CallAsync<LocalStateRemoved>(Api.LocalStateRemove, new RemoveLocalStateArgs(LocalState.ConfirmationText), Remaining(deadline)); }
                catch (AgentNotRespondingException ex)
                {
                    error.WriteLine(ex.Message + " MailBridge is running but not answering, so its state could not be removed safely. Nothing was removed by this command.");
                    return Stale;
                }
                catch (IpcException ex) { error.WriteLine(ex.Message); return Error; }
                catch (AgentNotRunningException) { /* it went away before answering: handled below as "no agent" */ }
            }
        }

        if (!await WaitForExitAsync(session, deadline, limit, TextWriter.Null, error))
        {
            if (result == null) error.WriteLine("Nothing was removed.");
            return StillRunning;
        }
        // No agent answered (not running, or its database no longer opens): remove the files directly.
        result ??= await LocalStateRemover.RemoveWithoutAgentAsync(paths);
        foreach (var line in result.Removed) output.WriteLine("Removed: " + line);
        foreach (var line in result.Remaining) error.WriteLine("NOT removed: " + line);
        output.WriteLine(result.Note);
        return result.Remaining.Count == 0 ? Ok : Error;
    }

    public static int CodeFor(EngineStatus s) =>
        s.AuthRequired ? AuthRequired
        : s.OpenErrors > 0 || s.Failed > 0 || s.OpenConflicts > 0 || s.QueueBlocked > 0 ? Attention
        : Ok;

    private static void PrintStatus(EngineStatus s, TextWriter o)
    {
        o.WriteLine($"MailBridge {s.Version}: {s.StateText}");
        o.WriteLine($"  Mappings active: {s.ActiveMappings}   copied: {s.Copied}   moved: {s.Moved}   duplicates skipped: {s.DuplicatesSkipped}");
        o.WriteLine($"  Queue: live {s.QueueLive}, history {s.QueueHistorical}, moves {s.QueueMoves}, retrying {s.QueueRetry}, uncertain {s.QueueUncertain}, blocked {s.QueueBlocked}, failed {s.Failed}");
        o.WriteLine($"  Conflicts: {s.OpenConflicts}   errors: {s.OpenErrors}   warnings: {s.OpenWarnings}");
        o.WriteLine($"  Last successful scan: {(s.LastSuccessfulScan?.ToLocalTime().ToString("u") ?? "never")}");
        o.WriteLine($"  Cutover readiness: {s.CutoverReadiness}");
        foreach (var r in s.CutoverReasons.Take(10)) o.WriteLine($"    - {r}");
        if (s.AuthRequired) o.WriteLine("  Sign-in is required. Open MailBridge and sign in again.");
    }

    /// <summary>The agent's own status, or (null, true) when an agent accepted the connection but did not answer in time.</summary>
    private static async Task<(EngineStatus? Status, bool Hung)> TryLiveStatusAsync(string? pipeName, TimeSpan limit)
    {
        try
        {
            await using var client = await AgentClient.ConnectAsync(1000, pipeName);
            return (await client.CallAsync<EngineStatus>(Api.Status, null, limit), false);
        }
        catch (AgentNotRespondingException) { return (null, true); }
        catch (Exception ex) when (ex is AgentNotRunningException or IpcException) { return (null, false); }
    }

    /// <summary>
    /// Health for monitoring. With a running agent for this user the live status is used; otherwise the snapshot
    /// files. As SYSTEM (an RMM) use --all-users: there is no session to talk to, and Outlook is never touched.
    /// The order of the tests on a snapshot is the same as in deploy/Get-MailBridgeHealth.ps1 (Get-SnapshotExitCode):
    /// stopped (3) before stale (6), then sign-in required (5), then attention (4).
    /// </summary>
    /// <param name="notAnswering">Set when this user's agent accepted a connection but did not answer within that time.</param>
    public static int HealthCheck(AppPaths paths, bool allUsers, bool json, TextWriter output, EngineStatus? live, DateTimeOffset? now = null, TimeSpan? notAnswering = null)
    {
        now ??= DateTimeOffset.UtcNow;
        var results = new List<(string User, int Code, string Text, HealthSnapshot? Snapshot)>();
        if (live != null && !allUsers)
        {
            var snap = HealthSnapshot.From(live, AgentHost.HealthState(live));
            results.Add((snap.User, CodeFor(live), live.StateText, snap));
        }
        else if (notAnswering != null && !allUsers)
        {
            var user = string.IsNullOrEmpty(Environment.UserDomainName) ? Environment.UserName : Environment.UserDomainName + "\\" + Environment.UserName;
            results.Add((user, Stale, $"the agent is running but did not answer within {notAnswering.Value.TotalSeconds:0} second(s)", null));
        }
        else
        {
            var files = allUsers
                ? Directory.Exists(paths.HealthDirectory) ? SafeFiles(paths.HealthDirectory) : []
                : File.Exists(paths.HealthFile) ? [paths.HealthFile] : [];
            foreach (var file in files)
            {
                try
                {
                    var snap = JsonSerializer.Deserialize<HealthSnapshot>(File.ReadAllText(file), new JsonSerializerOptions(JsonSerializerDefaults.Web))!;
                    var age = now.Value - snap.Heartbeat;
                    var code = snap.State == "stopped" ? NotRunning
                        : age > StaleAfter ? Stale
                        : snap.AuthRequired ? AuthRequired
                        : snap.Errors > 0 || snap.Conflicts > 0 || snap.State is "error" or "attention" ? Attention
                        : Ok;
                    var text = code switch
                    {
                        NotRunning => "stopped",
                        Stale => $"no heartbeat for {(int)age.TotalMinutes} minute(s)",
                        AuthRequired => "sign-in required",
                        Attention => $"attention needed ({snap.Errors} error(s), {snap.Conflicts} conflict(s))",
                        _ => snap.State,
                    };
                    results.Add((snap.User, code, text, snap));
                }
                catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException or NullReferenceException)
                {
                    results.Add((Path.GetFileNameWithoutExtension(file), Attention, "health snapshot unreadable", null));
                }
            }
        }

        // Worst state wins, in the same order as the deployment kit: 1, 6, 5, 4, 3, 7, 0.
        int[] order = [Error, Stale, AuthRequired, Attention, NotRunning, NotReady, Ok];
        var overall = results.Count == 0 ? NotRunning : results.Select(r => r.Code).OrderBy(c => Array.IndexOf(order, c)).First();
        if (json)
            output.WriteLine(JsonSerializer.Serialize(new { exitCode = overall, users = results.Select(r => new { user = r.User, exitCode = r.Code, summary = r.Text, snapshot = r.Snapshot }) }, Pretty));
        else if (results.Count == 0)
            output.WriteLine("MailBridge is not running and has left no health information (no user has started it, or nobody is signed in).");
        else
            foreach (var r in results) output.WriteLine($"{r.User}: {r.Text} (code {r.Code})");
        return overall;
    }

    private static string[] SafeFiles(string directory)
    {
        try { return Directory.GetFiles(directory, "*.json"); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return []; }
    }
}
