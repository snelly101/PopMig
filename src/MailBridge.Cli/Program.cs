using System.Text.Json;
using MailBridge.Engine;
using MailBridge.Hosting;
using MailBridge.Ipc;

namespace MailBridge.Cli;

/// <summary>
/// MailBridge.exe: command line for engineers and RMM tools. It only talks to the agent of the user it runs
/// as, over the local control channel, or reads health snapshots. It never prints credentials, addresses of
/// correspondents, subjects or message content.
/// </summary>
public static class Program
{
    public const int Ok = 0, Error = 1, InvalidArguments = 2, NotRunning = 3, Attention = 4, AuthRequired = 5, Stale = 6, NotReady = 7;
    public static readonly TimeSpan StaleAfter = TimeSpan.FromMinutes(10);
    private static readonly JsonSerializerOptions Pretty = new(IpcProtocol.Json) { WriteIndented = true };

    public const string Help = """
        SnelsonServer MailBridge command line

          MailBridge.exe --status [--json]            Current state, queue and health.
          MailBridge.exe --pause  [--set ID | --mapping ID]
          MailBridge.exe --resume [--set ID | --mapping ID]
          MailBridge.exe --delta  [--set ID | --mapping ID]   Scan everything in scope again now (final delta).
          MailBridge.exe --verify [--level quick|standard|deep] [--set ID | --mapping ID] [--json]
          MailBridge.exe --export-report pdf|csv|json|all [--out FOLDER] [--kind summary|verification|cutover] [--full]
                                                      Reports are redacted unless --full is given.
          MailBridge.exe --health-check [--all-users] [--json]
                                                      For monitoring. Works without a signed-in user (reads health snapshots).
          MailBridge.exe --shutdown                   Ask MailBridge to exit cleanly (used before upgrades).
          MailBridge.exe --version | --help

        Exit codes
          0  OK                     4  attention needed (errors, conflicts, approvals)
          1  error                  5  Microsoft 365 or source sign-in required
          2  invalid arguments      6  MailBridge is not reporting (stale heartbeat)
          3  not running / no user session    7  verification found discrepancies / not ready for cutover
        """;

    public static async Task<int> Main(string[] args) => await RunAsync(args, Console.Out, Console.Error, new AppPaths());

    public static async Task<int> RunAsync(string[] args, TextWriter output, TextWriter error, AppPaths paths, string? pipeName = null)
    {
        string? command = null, setId = null, mappingId = null, format = null, outDir = null, level = "standard", kind = "summary";
        bool json = false, allUsers = false, full = false;
        try
        {
            for (var i = 0; i < args.Length; i++)
            {
                var a = args[i].ToLowerInvariant();
                string Next() => i + 1 < args.Length && !args[i + 1].StartsWith("--") ? args[++i] : throw new ArgumentException($"{args[i]} needs a value.");
                switch (a)
                {
                    case "--status" or "--pause" or "--resume" or "--delta" or "--verify" or "--health-check" or "--shutdown" or "--version" or "--help" or "-h" or "/?":
                        if (command != null) throw new ArgumentException("Give one command at a time.");
                        command = a is "-h" or "/?" ? "--help" : a;
                        break;
                    case "--export-report":
                        if (command != null) throw new ArgumentException("Give one command at a time.");
                        command = a; format = Next().ToLowerInvariant();
                        if (format is not ("pdf" or "csv" or "json" or "all")) throw new ArgumentException("The report format must be pdf, csv, json or all.");
                        break;
                    case "--json": json = true; break;
                    case "--all-users": allUsers = true; break;
                    case "--full": full = true; break;
                    case "--set": setId = Next(); break;
                    case "--mapping": mappingId = Next(); break;
                    case "--out": outDir = Next(); break;
                    case "--kind": kind = Next().ToLowerInvariant(); break;
                    case "--level":
                        level = Next().ToLowerInvariant();
                        if (level is not ("quick" or "standard" or "deep")) throw new ArgumentException("The level must be quick, standard or deep.");
                        break;
                    default: throw new ArgumentException($"Unknown option '{args[i]}'.");
                }
            }
            if (command == null) throw new ArgumentException("No command given.");
            if (setId != null && mappingId != null) throw new ArgumentException("Use --set or --mapping, not both.");
        }
        catch (ArgumentException ex)
        {
            error.WriteLine(ex.Message);
            error.WriteLine("Run MailBridge.exe --help for usage.");
            return InvalidArguments;
        }

        if (command == "--help") { output.WriteLine(Help); return Ok; }
        if (command == "--version") { output.WriteLine(MigrationEngine.Version); return Ok; }
        if (command == "--health-check") return HealthCheck(paths, allUsers, json, output, await TryLiveStatusAsync(pipeName));

        AgentClient client;
        try { client = await AgentClient.ConnectAsync(2000, pipeName); }
        catch (AgentNotRunningException)
        {
            if (command == "--shutdown") { output.WriteLine("MailBridge is not running."); return Ok; }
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
                            var s = await client.StatusAsync();
                            if (json) output.WriteLine(JsonSerializer.Serialize(s, Pretty)); else PrintStatus(s, output);
                            return CodeFor(s);
                        }
                    case "--pause": await client.PauseAsync(scope); output.WriteLine("Paused."); return Ok;
                    case "--resume": await client.ResumeAsync(scope); output.WriteLine("Resumed."); return Ok;
                    case "--delta":
                        {
                            var n = await client.DeltaAsync(scope);
                            output.WriteLine($"Delta requested for {n.Count} folder(s). Use --status to follow progress.");
                            return Ok;
                        }
                    case "--verify":
                        {
                            var report = await client.VerifyAsync(new VerifyArgs(Enum.Parse<VerifyLevel>(level, true), setId, mappingId));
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
                            var result = await client.ExportReportAsync(new ReportArgs(format!, outDir ?? "", kind, !full));
                            output.WriteLine(result.Path);
                            return Ok;
                        }
                    case "--shutdown":
                        await client.CallAsync(Api.Shutdown);
                        output.WriteLine("MailBridge is shutting down.");
                        return Ok;
                }
                return Error;
            }
            catch (AgentNotRunningException) { error.WriteLine("MailBridge stopped while the command was running."); return NotRunning; }
            catch (IpcException ex)
            {
                error.WriteLine(ex.Message);
                return ex.Code switch { IpcErrors.Invalid or IpcErrors.NotFound => InvalidArguments, IpcErrors.Auth => AuthRequired, _ => Error };
            }
        }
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

    private static async Task<EngineStatus?> TryLiveStatusAsync(string? pipeName)
    {
        try
        {
            await using var client = await AgentClient.ConnectAsync(1000, pipeName);
            return await client.StatusAsync();
        }
        catch (Exception ex) when (ex is AgentNotRunningException or IpcException) { return null; }
    }

    /// <summary>
    /// Health for monitoring. With a running agent for this user the live status is used; otherwise the snapshot
    /// files. As SYSTEM (an RMM) use --all-users: there is no session to talk to, and Outlook is never touched.
    /// </summary>
    public static int HealthCheck(AppPaths paths, bool allUsers, bool json, TextWriter output, EngineStatus? live, DateTimeOffset? now = null)
    {
        now ??= DateTimeOffset.UtcNow;
        var results = new List<(string User, int Code, string Text, HealthSnapshot? Snapshot)>();
        if (live != null && !allUsers)
        {
            var snap = HealthSnapshot.From(live, AgentHost.HealthState(live));
            results.Add((snap.User, CodeFor(live), live.StateText, snap));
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
