using System.Diagnostics;
using System.IO.Pipes;
using MailBridge.Hosting;
using MailBridge.Ipc;
using MailBridge.Testing;
using CliP = MailBridge.Cli.Program;

namespace MailBridge.Host.Tests;

/// <summary>A pipe server that accepts every connection and never answers: an agent that hangs.</summary>
public sealed class SilentAgent : IAsyncDisposable
{
    private readonly CancellationTokenSource _cts = new();
    private readonly List<NamedPipeServerStream> _held = [];
    private readonly Task _loop;

    public string Pipe { get; } = "mailbridge-silent-" + Guid.NewGuid().ToString("N");
    public int Connections { get { lock (_held) return _held.Count; } }

    public SilentAgent()
    {
        var first = IpcProtocol.CreateServer(Pipe);     // listening before any client tries
        _loop = Task.Run(() => AcceptAsync(first));
    }

    private async Task AcceptAsync(NamedPipeServerStream pipe)
    {
        while (true)
        {
            try { await pipe.WaitForConnectionAsync(_cts.Token); }
            catch (OperationCanceledException) { await pipe.DisposeAsync(); return; }
            lock (_held) _held.Add(pipe);                // kept open, never read, never written
            pipe = IpcProtocol.CreateServer(Pipe);
        }
    }

    public async ValueTask DisposeAsync()
    {
        _cts.Cancel();
        try { await _loop; } catch { /* stopping */ }
        lock (_held) foreach (var p in _held) p.Dispose();
        _cts.Dispose();
    }
}

public class CliTimeLimitTests
{
    private static AppPaths NoPaths() => new(Path.Combine(Path.GetTempPath(), "mailbridge-none-" + Guid.NewGuid().ToString("N")), Path.Combine(Path.GetTempPath(), "mailbridge-none-m-" + Guid.NewGuid().ToString("N")));

    private static async Task<(int Code, string Out, string Err, TimeSpan Took)> RunAsync(string pipe, ISessionControl? session, params string[] args)
    {
        var o = new StringWriter();
        var e = new StringWriter();
        var watch = Stopwatch.StartNew();
        var code = await CliP.RunAsync(args, o, e, NoPaths(), pipe, session);
        return (code, o.ToString(), e.ToString(), watch.Elapsed);
    }

    [Fact]
    public void Every_kind_of_call_has_a_finite_limit()
    {
        Assert.Equal(TimeSpan.FromSeconds(5), CliP.StatusLimit);
        Assert.Equal(TimeSpan.FromSeconds(30), CliP.ControlLimit);
        Assert.Equal(TimeSpan.FromSeconds(30), CliP.ShutdownLimit);
        Assert.InRange(CliP.LongLimit, TimeSpan.FromHours(1), TimeSpan.FromDays(1));
        Assert.InRange(CliP.RemoveStateLimit, TimeSpan.FromSeconds(30), TimeSpan.FromMinutes(10));
    }

    [Fact]
    public async Task Status_of_a_hung_agent_gives_exit_6_after_about_five_seconds()
    {
        await using var hung = new SilentAgent();
        var r = await RunAsync(hung.Pipe, null, "--status", "--json");
        Assert.Equal(CliP.Stale, r.Code);
        Assert.InRange(r.Took, TimeSpan.FromSeconds(4), TimeSpan.FromSeconds(20));       // the default limit, not for ever
        Assert.Contains("did not answer", r.Err);
        Assert.Equal("", r.Out.Trim());                                                    // nothing invented
        Assert.True(hung.Connections >= 1);
    }

    [Theory]
    [InlineData("--status")]
    [InlineData("--pause")]
    [InlineData("--resume")]
    [InlineData("--delta")]
    [InlineData("--verify")]
    [InlineData("--export-report")]
    [InlineData("--health-check")]
    public async Task Every_command_gives_exit_6_when_the_agent_does_not_answer_within_its_limit(string command)
    {
        await using var hung = new SilentAgent();
        var r = await RunAsync(hung.Pipe, null, command, "--timeout", "1");
        Assert.Equal(CliP.Stale, r.Code);
        Assert.InRange(r.Took, TimeSpan.FromMilliseconds(800), TimeSpan.FromSeconds(15));
        if (command is "--verify" or "--export-report") Assert.Contains("--timeout", r.Err);   // says how to wait longer
        if (command == "--health-check") Assert.Contains("did not answer", r.Out);
    }

    [Fact]
    public async Task Shutdown_of_a_hung_agent_ends_with_exit_8_and_terminates_nothing()
    {
        await using var hung = new SilentAgent();
        var session = new FakeSession { Agent = () => true };
        var r = await RunAsync(hung.Pipe, session, "--shutdown", "--timeout", "2");
        Assert.Equal(CliP.StillRunning, r.Code);
        Assert.InRange(r.Took, TimeSpan.FromSeconds(1.5), TimeSpan.FromSeconds(15));
        Assert.Contains("still running", r.Err);
        Assert.Contains("background agent: running", r.Err);
    }

    [Fact]
    public async Task Local_state_is_not_removed_while_a_hung_agent_holds_it()
    {
        await using var hung = new SilentAgent();
        var paths = NoPaths();
        Directory.CreateDirectory(paths.Logs);
        File.WriteAllText(paths.Database, "in use by the agent");
        var o = new StringWriter();
        var e = new StringWriter();
        var code = await CliP.RunAsync(["--remove-local-state", "--confirm", LocalState.ConfirmationText, "--timeout", "1"], o, e, paths, hung.Pipe, new FakeSession { Agent = () => true });
        Assert.Equal(CliP.Stale, code);
        Assert.True(File.Exists(paths.Database));
        Assert.Contains("Nothing was removed", e.ToString());
        Directory.Delete(paths.UserData, true);
    }

    [Theory]
    [InlineData("--status", "--timeout")]
    [InlineData("--status", "--timeout", "0")]
    [InlineData("--status", "--timeout", "-5")]
    [InlineData("--status", "--timeout", "soon")]
    [InlineData("--status", "--timeout", "1.5")]
    [InlineData("--status", "--timeout", "99999999")]
    public async Task An_invalid_time_limit_is_an_invalid_argument(params string[] args)
    {
        var r = await RunAsync("mailbridge-absent-" + Guid.NewGuid().ToString("N"), null, args);
        Assert.Equal(CliP.InvalidArguments, r.Code);
    }
}

public class CliReportTests
{
    [Fact]
    public async Task Export_report_without_a_format_writes_a_pdf_into_the_folder_given_with_out()
    {
        await using var f = new HostFixture();
        await using (var client = await f.ClientAsync()) await f.ConfigureAsync(client);
        var folder = Path.Combine(f.Dir, "evidence");

        var (code, text, err) = await f.CliAsync("--export-report", "--out", folder);       // the form in the specification, plus where to put it
        Assert.True(code == CliP.Ok, err);
        var path = text.Trim();
        Assert.EndsWith(".pdf", path);
        Assert.Equal(Path.GetFullPath(folder), Path.GetDirectoryName(path));
        Assert.Equal([path], Directory.GetFiles(folder));
        Assert.Equal("%PDF-", File.ReadAllText(path)[..5]);

        // No --out: the user's own reports folder.
        (code, text, _) = await f.CliAsync("--export-report");
        Assert.Equal(CliP.Ok, code);
        Assert.Equal(f.Paths.Reports, Path.GetDirectoryName(text.Trim()));
        Assert.EndsWith(".pdf", text.Trim());

        // A format may still be named, before or without --kind.
        (code, text, _) = await f.CliAsync("--export-report", "csv", "--out", folder, "--kind", "summary");
        Assert.Equal(CliP.Ok, code);
        Assert.EndsWith(".csv", text.Trim());
        (code, text, _) = await f.CliAsync("--export-report", "--kind", "summary", "--out", folder, "--full");
        Assert.Equal(CliP.Ok, code);
        Assert.EndsWith(".pdf", text.Trim());
        Assert.DoesNotContain("-redacted", Path.GetFileName(text.Trim()));
    }

    [Fact]
    public async Task Out_is_a_folder_and_a_file_name_is_refused_before_anything_is_written()
    {
        await using var f = new HostFixture();
        await using (var client = await f.ClientAsync()) await f.ConfigureAsync(client);

        var asFile = Path.Combine(f.Dir, "report.pdf");
        var (code, _, err) = await f.CliAsync("--export-report", "--kind", "verification", "--out", asFile);
        Assert.Equal(CliP.InvalidArguments, code);
        Assert.Contains("folder", err);
        Assert.False(File.Exists(asFile));
        Assert.False(Directory.Exists(asFile));                         // not silently turned into a folder called report.pdf

        var existing = Path.Combine(f.Dir, "notes.txt");
        File.WriteAllText(existing, "keep me");
        (code, _, _) = await f.CliAsync("--export-report", "--out", existing);
        Assert.Equal(CliP.InvalidArguments, code);
        Assert.Equal("keep me", File.ReadAllText(existing));

        Assert.Equal(CliP.InvalidArguments, (await f.CliAsync("--export-report", "--kind", "everything")).Code);
        Assert.Equal(CliP.InvalidArguments, (await f.CliAsync("--status", "--out", f.Dir)).Code);           // --out belongs to --export-report
    }
}

public class CliShutdownTests
{
    [Fact]
    public async Task Shutdown_tells_the_desktop_application_first_then_the_agent_and_succeeds_only_when_both_have_gone()
    {
        await using var f = new HostFixture();
        var uiRunning = true;
        bool? agentStillUntouchedWhenUiWasTold = null;
        var session = new FakeSession
        {
            Ui = () => uiRunning,
            Agent = () => f.HostRunning,
            OnSignal = () =>
            {
                agentStillUntouchedWhenUiWasTold ??= !f.Host.Service.ShutdownRequested.Task.IsCompleted;
                _ = Task.Run(async () => { await Task.Delay(400); uiRunning = false; });     // the application exits a moment later
            },
        };
        // The agent process ends once it has been asked to.
        _ = f.Host.Service.ShutdownRequested.Task.ContinueWith(async _ => { await Task.Delay(300); await f.StopHostAsync(); });

        var (code, text, err) = await f.CliAsync(session, "--shutdown");
        Assert.True(code == CliP.Ok, err);
        Assert.Contains("has stopped", text);
        Assert.True(session.Signals >= 1);                              // told at once, and again for as long as it is still there
        Assert.True(agentStillUntouchedWhenUiWasTold);                  // signalled before the agent was asked: no window for a relaunch
        Assert.True(f.Host.Service.ShutdownRequested.Task.IsCompleted);
        Assert.False(uiRunning);
        Assert.False(f.HostRunning);
    }

    [Fact]
    public async Task Shutdown_returns_8_when_the_desktop_application_does_not_go_away()
    {
        await using var f = new HostFixture();
        var session = new FakeSession { Ui = () => true, Agent = () => f.HostRunning };
        _ = f.Host.Service.ShutdownRequested.Task.ContinueWith(_ => f.StopHostAsync());
        var watch = Stopwatch.StartNew();
        var (code, text, err) = await f.CliAsync(session, "--shutdown", "--timeout", "2");
        Assert.Equal(CliP.StillRunning, code);
        Assert.InRange(watch.Elapsed, TimeSpan.FromSeconds(1.5), TimeSpan.FromSeconds(15));
        Assert.Contains("desktop application: running", err);
        Assert.Contains("background agent: stopped", err);
        Assert.DoesNotContain("has stopped", text);
    }

    [Fact]
    public async Task An_agent_that_has_only_just_started_and_is_not_listening_yet_is_still_stopped()
    {
        await using var f = new HostFixture(start: false);
        var agentProcess = true;                                        // the process exists before its control channel is open
        var session = new FakeSession { Agent = () => agentProcess };
        var starting = Task.Run(async () =>
        {
            await Task.Delay(3000);                                     // longer than the first connection attempt waits
            f.StartHost();
            _ = f.Host.Service.ShutdownRequested.Task.ContinueWith(async _ => { await f.StopHostAsync(); agentProcess = false; });
        });
        var (code, text, err) = await f.CliAsync(session, "--shutdown");
        await starting;
        Assert.True(code == CliP.Ok, err);
        Assert.Contains("has stopped", text);
        Assert.False(agentProcess);
        Assert.Equal(1, f.HostStarts);
    }

    [Fact]
    public async Task Shutdown_with_nothing_running_succeeds_and_a_lone_desktop_application_is_still_stopped()
    {
        var paths = new AppPaths(Path.Combine(Path.GetTempPath(), "mailbridge-none-" + Guid.NewGuid().ToString("N")), Path.Combine(Path.GetTempPath(), "mailbridge-none-m-" + Guid.NewGuid().ToString("N")));
        var pipe = "mailbridge-absent-" + Guid.NewGuid().ToString("N");
        var o = new StringWriter();
        Assert.Equal(CliP.Ok, await CliP.RunAsync(["--shutdown"], o, new StringWriter(), paths, pipe, new FakeSession()));
        Assert.Contains("not running", o.ToString());

        // The application is up but its agent is not (it is between restarts): the application is told and waited for.
        var uiRunning = true;
        var session = new FakeSession { Ui = () => uiRunning, OnSignal = () => uiRunning = false };
        o = new StringWriter();
        Assert.Equal(CliP.Ok, await CliP.RunAsync(["--shutdown"], o, new StringWriter(), paths, pipe, session));
        Assert.Equal(1, session.Signals);
        Assert.Contains("has stopped", o.ToString());
    }
}

public class SessionSignalTests
{
    [Fact]
    public void The_agents_presence_is_its_single_instance_mutex()
    {
        var key = "test_" + Guid.NewGuid().ToString("N");               // never the names of a MailBridge that may really be running here
        var control = SessionSignals.For(key);
        Assert.False(control.AgentRunning);
        using (SessionSignals.CreateAgentMutex(out var first, key))
        {
            Assert.True(first);
            Assert.True(control.AgentRunning);
            using var second = SessionSignals.CreateAgentMutex(out var alsoFirst, key);   // a second agent for the same user
            Assert.False(alsoFirst);
        }
        Assert.False(control.AgentRunning);                             // gone with the process that held it
        Assert.False(control.UiRunning);
        Assert.False(control.SignalUiShutdown());
        Assert.EndsWith(AppPaths.UserKey(), SessionSignals.AgentMutexName());
        Assert.EndsWith(AppPaths.UserKey(), SessionSignals.UiShutdownEventName());
    }

    /// <summary>The same vectors are checked against the PowerShell implementation in deploy/tests/Test-DeployLogic.ps1.</summary>
    [Theory]
    [InlineData("CONTOSO", "alice", "CONTOSO_alice")]
    [InlineData("", "alice", "alice")]
    [InlineData(null, "alice", "alice")]
    [InlineData("AzureAD", "Jane Doe", "AzureAD_Jane_Doe")]
    [InlineData("CONTOSO", "o'brien", "CONTOSO_o_brien")]
    [InlineData("CORP", "anna.müller-2", "CORP_anna.müller-2")]
    [InlineData("NT AUTHORITY", "SYSTEM", "NT_AUTHORITY_SYSTEM")]
    [InlineData("D", "a\\b/c:d*e?f\"g<h>i|j", "D_a_b_c_d_e_f_g_h_i_j")]
    [InlineData("D", "user@example.com", "D_user_example.com")]
    [InlineData("D", "名前", "D_名前")]
    [InlineData("D", "..", "D_..")]
    public void The_user_key_keeps_letters_digits_underscore_hyphen_and_dot_and_replaces_everything_else(string? domain, string user, string expected)
    {
        Assert.Equal(expected, AppPaths.UserKey(domain, user));
        Assert.Equal(expected, Path.GetFileName(expected));             // never a path
    }
}

public class CliLocalStateTests
{
    private static void Touch(string path, string content = "x")
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content);
    }

    [Theory]
    [InlineData("--remove-local-state")]
    [InlineData("--remove-local-state", "--confirm", "delete migration state")]
    [InlineData("--remove-local-state", "--confirm", "DELETE MIGRATION STATE ")]
    [InlineData("--remove-local-state", "--confirm", "DELETE")]
    [InlineData("--remove-local-state", "--confirm", "yes")]
    public async Task Without_the_exact_confirmation_text_nothing_is_contacted_signalled_or_removed(params string[] args)
    {
        await using var f = new HostFixture();
        await using (var client = await f.ClientAsync()) await f.ConfigureAsync(client);
        var session = new FakeSession { Ui = () => true, Agent = () => true };
        var (code, text, err) = await f.CliAsync(session, args);
        Assert.Equal(CliP.InvalidArguments, code);
        Assert.Equal(0, session.Signals);
        Assert.False(f.Host.Service.ShutdownRequested.Task.IsCompleted);
        Assert.True(File.Exists(f.Paths.Database));
        Assert.NotNull(f.Secrets.Get(SourceFactory.SecretKey("src")));
        Assert.Contains("ownership and duplicate detection are lost", err);             // the warning is shown even on refusal
        Assert.Contains(LocalState.ConfirmationText, err);
        Assert.Equal("", text);
        Assert.Equal(CliP.Ok, (await f.CliAsync("--status")).Code);                      // still serving
    }

    [Fact]
    public async Task Confirm_belongs_to_remove_local_state_only()
    {
        await using var f = new HostFixture();
        Assert.Equal(CliP.InvalidArguments, (await f.CliAsync("--shutdown", "--confirm", LocalState.ConfirmationText)).Code);
        Assert.False(f.Host.Service.ShutdownRequested.Task.IsCompleted);
    }

    [Fact]
    public async Task Confirmed_removal_stops_the_engine_deletes_the_users_state_and_touches_no_mailbox_content()
    {
        await using var f = new HostFixture();
        await using (var client = await f.ClientAsync())
        {
            await f.ConfigureAsync(client);
            f.Source.Deliver("Inbox", Mime.Build("Copied before the state went"), notify: true);
            await f.WaitAsync(() => f.Mailbox.Count("INBOX") == 1, "the copy");
            await client.CallAsync<PathResult>(Api.ReportExport, new ReportArgs("json", ""));
        }
        Touch(Path.Combine(f.Paths.Identity, "identity.cache"), "cached sign-in");
        Touch(Path.Combine(f.Paths.Temp, "left-over.tmp"));
        Touch(Path.Combine(f.Paths.UserData, "ui-state.json"), "{}");
        Assert.True(File.Exists(f.Paths.Database));
        Assert.NotEmpty(Directory.GetFiles(f.Paths.Logs));
        var report = Assert.Single(Directory.GetFiles(f.Paths.Reports));

        var uiRunning = true;
        var session = new FakeSession { Ui = () => uiRunning, Agent = () => f.HostRunning, OnSignal = () => uiRunning = false };
        _ = f.Host.Service.ShutdownRequested.Task.ContinueWith(_ => f.StopHostAsync());

        var (code, text, err) = await f.CliAsync(session, "--remove-local-state", "--confirm", LocalState.ConfirmationText);
        Assert.True(code == CliP.Ok, err + text);
        Assert.Equal(1, session.Signals);                                                // the application was told, so it starts no fresh agent
        Assert.Contains("ownership and duplicate detection are lost", text);
        Assert.Contains("No mailbox content is touched", text);
        Assert.Contains("No mailbox content was touched", text);
        Assert.False(f.HostRunning);                                                     // the agent has exited

        Assert.False(File.Exists(f.Paths.Database));
        Assert.False(File.Exists(f.Paths.Database + "-wal"));
        Assert.False(Directory.Exists(f.Paths.Secrets));
        Assert.False(Directory.Exists(f.Paths.Identity));
        Assert.False(Directory.Exists(f.Paths.Temp));
        Assert.False(Directory.Exists(f.Paths.Logs));
        Assert.Null(f.Secrets.Get(SourceFactory.SecretKey("src")));                      // the stored source password is gone

        Assert.True(File.Exists(report));                                                // evidence already exported is kept
        Assert.True(File.Exists(Path.Combine(f.Paths.UserData, "ui-state.json")));
        Assert.Equal(1, f.Mailbox.Count("INBOX"));                                       // Microsoft 365: untouched
        Assert.Equal(1, f.Mailbox.AppendCalls);
        Assert.Equal(0, f.Mailbox.MoveCalls);
        lock (f.Source.Gate) Assert.Single(f.Source.Folder("Inbox").Items);              // source: untouched
    }

    [Fact]
    public async Task Removal_works_without_a_running_agent_even_when_the_database_no_longer_opens_and_never_follows_a_link()
    {
        var root = Path.Combine(Path.GetTempPath(), "mailbridge-state-" + Guid.NewGuid().ToString("N"));
        var paths = new AppPaths(Path.Combine(root, "user"), Path.Combine(root, "machine"));
        var outside = Path.Combine(root, "elsewhere");
        Touch(Path.Combine(outside, "not-mailbridge.txt"), "must survive");
        Touch(paths.Database, "this is not a database any more");
        Touch(paths.Database + "-wal");
        Touch(Path.Combine(paths.Secrets, "abc.bin"));
        Touch(Path.Combine(paths.Identity, "identity.cache"));
        Touch(Path.Combine(paths.Temp, "t.tmp"));
        Touch(Path.Combine(paths.Logs, "mailbridge-20261201.log"));
        Touch(Path.Combine(paths.Reports, "MailBridge-Report.pdf"), "evidence");
        Directory.CreateSymbolicLink(Path.Combine(paths.Logs, "link-out"), outside);
        try
        {
            var o = new StringWriter();
            var e = new StringWriter();
            var code = await CliP.RunAsync(["--remove-local-state", "--confirm", LocalState.ConfirmationText], o, e, paths, "mailbridge-absent-" + Guid.NewGuid().ToString("N"), new FakeSession());
            Assert.True(code == CliP.Ok, e.ToString());
            Assert.False(File.Exists(paths.Database));
            Assert.False(Directory.Exists(paths.Secrets));
            Assert.False(Directory.Exists(paths.Identity));
            Assert.False(Directory.Exists(paths.Temp));
            Assert.False(Directory.Exists(paths.Logs));
            Assert.Equal("evidence", File.ReadAllText(Path.Combine(paths.Reports, "MailBridge-Report.pdf")));
            Assert.Equal("must survive", File.ReadAllText(Path.Combine(outside, "not-mailbridge.txt")));   // the link was removed, its target never entered
            Assert.Contains("Removed:", o.ToString());
        }
        finally { Directory.Delete(root, true); }
    }

    [Fact]
    public async Task Removal_waits_for_a_running_application_and_removes_nothing_if_it_stays()
    {
        var root = Path.Combine(Path.GetTempPath(), "mailbridge-state-" + Guid.NewGuid().ToString("N"));
        var paths = new AppPaths(Path.Combine(root, "user"), Path.Combine(root, "machine"));
        Touch(paths.Database, "state");
        try
        {
            var e = new StringWriter();
            var code = await CliP.RunAsync(["--remove-local-state", "--confirm", LocalState.ConfirmationText, "--timeout", "1"], new StringWriter(), e, paths,
                "mailbridge-absent-" + Guid.NewGuid().ToString("N"), new FakeSession { Ui = () => true });
            Assert.Equal(CliP.StillRunning, code);
            Assert.True(File.Exists(paths.Database));
            Assert.Contains("Nothing was removed", e.ToString());
        }
        finally { Directory.Delete(root, true); }
    }
}
