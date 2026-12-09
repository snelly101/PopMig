using System.Text.Json;
using MailBridge.Auth;
using MailBridge.Core;
using MailBridge.Engine;
using MailBridge.Hosting;
using MailBridge.Ipc;
using MailBridge.Testing;
using CliP = MailBridge.Cli.Program;

namespace MailBridge.Host.Tests;

/// <summary>The real agent host, control channel and command line, with synthetic mail accounts behind them.</summary>
public sealed class HostFixture : IAsyncDisposable
{
    private sealed class Dest(HostFixture f) : IDestinationFactory
    {
        public IDestinationMailbox Create(TargetMailbox mailbox) => new SyntheticDestination(f.Mailbox);
    }

    public string Dir { get; } = Path.Combine(Path.GetTempPath(), "mailbridge-host", Guid.NewGuid().ToString("N"));
    public string Pipe { get; } = "mailbridge-test-" + Guid.NewGuid().ToString("N");
    public AppPaths Paths { get; }
    public SyntheticStore Source { get; } = new();
    public SyntheticMailbox Mailbox { get; } = new();
    public MemorySecretStore Secrets { get; } = new();
    public AgentHost Host { get; }

    public HostFixture()
    {
        Paths = new AppPaths(Path.Combine(Dir, "user"), Path.Combine(Dir, "machine"));
        Directory.CreateDirectory(Paths.HealthDirectory);
        Host = new AgentHost(Paths, (s, _) => s.Register(SourceKind.Synthetic, _ => new SyntheticSource(Source)), Pipe, Secrets, new Dest(this));
        Host.Start();
    }

    public async Task<(int Code, string Out, string Err)> CliAsync(params string[] args)
    {
        var o = new StringWriter();
        var e = new StringWriter();
        var code = await CliP.RunAsync(args, o, e, Paths, Pipe);
        return (code, o.ToString(), e.ToString());
    }

    public Task<AgentClient> ClientAsync() => AgentClient.ConnectAsync(5000, Pipe);

    public async Task ConfigureAsync(AgentClient client)
    {
        Source.Folder("Inbox"); Source.Folder("Filed");
        await client.CallAsync<SourceAccount>(Api.SourcesSave, new SaveSourceArgs(new SourceAccount { Id = "src", Name = "Old mailbox", Kind = SourceKind.Synthetic, Address = "user@old.example" }, "s3cret-value"));
        await client.CallAsync<TargetMailbox>(Api.MailboxesSave, new TargetMailbox { Id = "dst", Name = "New mailbox", MailboxAddress = "user@new.example", SignedInIdentity = "user@new.example", TenantId = "t" });
        var folders = await client.CallAsync<List<FolderView>>(Api.SourcesFolders, new FoldersArgs("src", true));
        var set = new ReplicationSet { Id = "main", Name = "Main" };
        var mappings = folders.Where(f => f.Path is "Inbox" or "Filed").Select(f => new Mapping
        {
            Id = "m-" + f.Path, SetId = "main", SourceAccountId = "src", SourceFolderId = f.FolderId, SourcePath = f.Path, TargetMailboxId = "dst", TargetPath = f.Path == "Inbox" ? "INBOX" : "Filed",
        }).ToList();
        var check = await client.CallAsync<ValidateResult>(Api.SetsValidate, new ValidateArgs(set, mappings));
        Assert.True(check.CanSave, string.Join("; ", check.Findings.Select(x => x.Message)));
        Assert.Equal(2, check.Preview.Count);
        await client.CallAsync<ReplicationSet>(Api.SetsSave, new SaveSetArgs(set, mappings, "initial set-up", true));
    }

    public async Task WaitAsync(Func<bool> condition, string what)
    {
        var until = DateTime.UtcNow.AddSeconds(60);
        while (!condition())
        {
            if (DateTime.UtcNow > until) throw new TimeoutException("Timed out waiting for " + what);
            await Task.Delay(100);
        }
    }

    public async ValueTask DisposeAsync()
    {
        await Host.DisposeAsync();
        try { Directory.Delete(Dir, true); } catch { /* best effort */ }
    }
}

public class HostTests
{
    [Fact]
    public async Task Agent_migrates_in_the_background_and_the_command_line_controls_it()
    {
        await using var f = new HostFixture();
        await using var client = await f.ClientAsync();
        var hello = await client.HelloAsync();
        Assert.Equal(IpcProtocol.Version, hello.Protocol);
        await f.ConfigureAsync(client);

        var item = f.Source.Deliver("Inbox", Mime.Build("Background copy"), notify: true);
        await f.WaitAsync(() => f.Mailbox.Count("INBOX") == 1, "the first copy");
        f.Source.Move("Inbox", item, "Filed");
        var (code, text, _) = await f.CliAsync("--delta");
        Assert.Equal(CliP.Ok, code);
        Assert.Contains("folder(s)", text);
        await f.WaitAsync(() => f.Mailbox.Count("Filed") == 1 && f.Mailbox.Count("INBOX") == 0, "the move");
        Assert.Equal(1, f.Mailbox.AppendCalls);

        // The destination shows the move a moment before the ledger records it as verified; wait for the ledger.
        await f.WaitAsync(() => f.Host.Engine.Status().Moved == 1, "the move to be recorded");
        (code, text, _) = await f.CliAsync("--status", "--json");
        Assert.Equal(CliP.Ok, code);
        var status = JsonSerializer.Deserialize<EngineStatus>(text, IpcProtocol.Json)!;
        Assert.Equal(1, status.Copied);
        Assert.Equal(1, status.Moved);
        Assert.DoesNotContain("Background copy", text);            // subjects are not exposed
        Assert.DoesNotContain("s3cret-value", text);

        (code, text, _) = await f.CliAsync("--verify", "--level", "deep");
        Assert.Equal(CliP.Ok, code);
        Assert.Contains("no discrepancies", text);

        // Pause: nothing is written while paused; resume catches up.
        Assert.Equal(CliP.Ok, (await f.CliAsync("--pause")).Code);
        f.Source.Deliver("Inbox", Mime.Build("While paused"), notify: true);
        await Task.Delay(1500);
        Assert.Equal(0, f.Mailbox.Count("INBOX"));
        Assert.True((await client.StatusAsync()).Paused);
        Assert.Equal(CliP.Ok, (await f.CliAsync("--resume")).Code);
        await f.WaitAsync(() => f.Mailbox.Count("INBOX") == 1, "the copy after resume");

        // Reports: redacted by default.
        var outDir = Path.Combine(f.Dir, "reports");
        (code, text, _) = await f.CliAsync("--export-report", "all", "--out", outDir);
        Assert.Equal(CliP.Ok, code);
        var files = Directory.GetFiles(outDir);
        Assert.Contains(files, p => p.EndsWith(".pdf"));
        Assert.Contains(files, p => p.EndsWith(".csv"));
        var jsonReport = File.ReadAllText(files.Single(p => p.EndsWith(".json")));
        Assert.DoesNotContain("user@old.example", jsonReport);
        Assert.DoesNotContain("Background copy", jsonReport);

        // Exported configuration and diagnostics hold no secrets.
        var cfg = (await client.CallAsync<PathResult>(Api.ConfigExport, new PathArgs(Path.Combine(f.Dir, "config.json")))).Path;
        Assert.DoesNotContain("s3cret-value", File.ReadAllText(cfg));
        var zip = (await client.CallAsync<PathResult>(Api.DiagnosticsExport, new PathArgs(Path.Combine(f.Dir, "diag.zip")))).Path;
        using (var archive = System.IO.Compression.ZipFile.OpenRead(zip))
            foreach (var entry in archive.Entries)
            {
                using var r = new StreamReader(entry.Open());
                var body = r.ReadToEnd();
                Assert.DoesNotContain("s3cret-value", body);
                Assert.DoesNotContain("Background copy", body);
            }

        var sources = await client.SourcesAsync();
        Assert.True(sources.Single().HasSecret);
        Assert.DoesNotContain("s3cret-value", JsonSerializer.Serialize(sources, IpcProtocol.Json));
    }

    [Fact]
    public async Task Invalid_arguments_and_absent_agent_give_the_documented_exit_codes()
    {
        var paths = new AppPaths(Path.Combine(Path.GetTempPath(), "mailbridge-none-" + Guid.NewGuid().ToString("N")), Path.Combine(Path.GetTempPath(), "mailbridge-none-m-" + Guid.NewGuid().ToString("N")));
        var pipe = "mailbridge-absent-" + Guid.NewGuid().ToString("N");
        async Task<int> Run(params string[] a) => await CliP.RunAsync(a, new StringWriter(), new StringWriter(), paths, pipe);
        Assert.Equal(CliP.InvalidArguments, await Run());
        Assert.Equal(CliP.InvalidArguments, await Run("--bogus"));
        Assert.Equal(CliP.InvalidArguments, await Run("--export-report", "docx"));
        Assert.Equal(CliP.InvalidArguments, await Run("--pause", "--set", "a", "--mapping", "b"));
        Assert.Equal(CliP.Ok, await Run("--help"));
        Assert.Equal(CliP.NotRunning, await Run("--status"));
        Assert.Equal(CliP.NotRunning, await Run("--health-check"));
        Assert.Equal(CliP.Ok, await Run("--shutdown"));              // nothing to stop is a success for upgrade scripts
    }

    [Fact]
    public async Task Health_snapshot_is_written_without_identifying_content_and_goes_stale_and_stopped()
    {
        var f = new HostFixture();
        string snapshotText;
        try
        {
            await using (var client = await f.ClientAsync())
            {
                await f.ConfigureAsync(client);
                f.Source.Deliver("Inbox", Mime.Build("Private subject"), notify: true);
                await f.WaitAsync(() => f.Mailbox.Count("INBOX") == 1, "the copy");
            }
            await f.WaitAsync(() => File.Exists(f.Paths.HealthFile), "the health snapshot");
            snapshotText = File.ReadAllText(f.Paths.HealthFile);
            Assert.DoesNotContain("Private subject", snapshotText);
            Assert.DoesNotContain("old.example", snapshotText);
            var snap = JsonSerializer.Deserialize<HealthSnapshot>(snapshotText, new JsonSerializerOptions(JsonSerializerDefaults.Web))!;

            // Read as an RMM would: from the files, for all users, no session needed.
            var o = new StringWriter();
            Assert.Contains(CliP.HealthCheck(f.Paths, true, true, o, null, snap.Heartbeat.AddMinutes(1)), new[] { CliP.Ok, CliP.Attention });
            Assert.Equal(CliP.Stale, CliP.HealthCheck(f.Paths, true, false, new StringWriter(), null, snap.Heartbeat.AddMinutes(11)));
        }
        finally { await f.Host.DisposeAsync(); }
        var stopped = JsonSerializer.Deserialize<HealthSnapshot>(File.ReadAllText(f.Paths.HealthFile), new JsonSerializerOptions(JsonSerializerDefaults.Web))!;
        Assert.Equal("stopped", stopped.State);
        Assert.Equal(CliP.NotRunning, CliP.HealthCheck(f.Paths, true, false, new StringWriter(), null));
        try { Directory.Delete(f.Dir, true); } catch { }
    }

    [Fact]
    public async Task Api_refuses_unsafe_configuration()
    {
        await using var f = new HostFixture();
        await using var client = await f.ClientAsync();
        await f.ConfigureAsync(client);

        // Cleartext mail servers are not accepted.
        var ex = await Assert.ThrowsAsync<IpcException>(() => client.CallAsync<SourceAccount>(Api.SourcesSave,
            new SaveSourceArgs(new SourceAccount { Id = "x", Name = "x", Kind = SourceKind.Imap, Address = "a@b.example", Settings = { ["host"] = "mail.b.example", ["security"] = "none" } })));
        Assert.Contains("Unencrypted", ex.Message);
        // Accounts and mailboxes in use cannot be removed from under their mappings.
        await Assert.ThrowsAsync<IpcException>(() => client.CallAsync(Api.SourcesDelete, new IdArgs("src")));
        await Assert.ThrowsAsync<IpcException>(() => client.CallAsync(Api.MailboxesDelete, new IdArgs("dst")));
        // Decisions need a reason for the audit trail.
        await Assert.ThrowsAsync<IpcException>(() => client.CallAsync(Api.IssuesAcknowledge, new AcknowledgeArgs(1, " ")));
        // Full Mirror needs an explicit reason.
        var sets = await client.SetsAsync();
        await Assert.ThrowsAsync<IpcException>(() => client.CallAsync<ReplicationSet>(Api.SetsSave,
            new SaveSetArgs(sets[0].Set with { Policy = ReplicationPolicy.FullMirror }, sets[0].Mappings, "", true)));
        // A second mapping of the same folder inside one set is rejected.
        var dup = sets[0].Mappings.Append(sets[0].Mappings[0] with { Id = "dup", TargetPath = "Elsewhere" }).ToList();
        var check = await client.CallAsync<ValidateResult>(Api.SetsValidate, new ValidateArgs(sets[0].Set, dup));
        Assert.False(check.CanSave);
        Assert.Equal(1, (int)f.Host.Store.Db.Scalar<long>("SELECT COUNT(*) FROM audit WHERE action='source.add'"));
    }
}

public class SafetyUnitTests
{
    [Theory]
    [InlineData("Authorization: Bearer abcdefghijklmnop.qrstuv", "abcdefghijklmnop")]
    [InlineData("login failed password=Hunter2!x for user", "Hunter2")]
    [InlineData("token eyJhbGciOiJSUzI1NiIsImtpZCI6.eyJhdWQiOiJodHRwczovL291dGxvb2s.sig_part-1 rejected", "eyJhbGci")]
    [InlineData("\"access_token\": \"0.AAAA-verysecretvalue\"", "verysecretvalue")]
    public void Log_scrubber_removes_credentials(string line, string mustNotAppear)
    {
        Assert.DoesNotContain(mustNotAppear, FileLog.Scrub(line));
    }

    [Fact]
    public void Tokens_are_bound_to_the_configured_tenant_and_identity()
    {
        var mailbox = new TargetMailbox { Id = "m", Name = "Shared sales", MailboxAddress = "sales@new.example", SignedInIdentity = "alice@new.example", TenantId = "11111111-1111-1111-1111-111111111111" };
        var good = new TokenResult("t", mailbox.TenantId, "Alice@new.example", DateTimeOffset.UtcNow.AddHours(1), null);
        MailboxTokenProvider.Validate(mailbox, good);
        Assert.True(mailbox.IsSharedMailbox);
        Assert.Throws<AuthenticationRequiredException>(() => MailboxTokenProvider.Validate(mailbox, good with { TenantId = "22222222-2222-2222-2222-222222222222" }));
        Assert.Throws<AuthenticationRequiredException>(() => MailboxTokenProvider.Validate(mailbox, good with { Username = "bob@new.example" }));
        Assert.Throws<AuthenticationRequiredException>(() => MailboxTokenProvider.Validate(mailbox, good with { ExpiresOn = DateTimeOffset.UtcNow.AddMinutes(-1) }));
        Assert.Throws<AuthenticationRequiredException>(() => EntraOptions.ClientIdFor(mailbox, new EntraOptions()));
    }

    [Theory]
    [InlineData("22:00-06:00", "23:30", true)]
    [InlineData("22:00-06:00", "05:59", true)]
    [InlineData("22:00-06:00", "12:00", false)]
    [InlineData("09:00-17:00", "17:00", false)]
    [InlineData("", "12:00", true)]
    [InlineData("nonsense", "12:00", true)]
    public void Backfill_window_handles_midnight(string window, string now, bool expected)
    {
        Assert.Equal(expected, DeviceConditions.InsideWindow(window, TimeOnly.Parse(now)));
    }
}
