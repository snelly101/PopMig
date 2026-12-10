using System.Text.Json;
using MailBridge.Auth;
using MailBridge.Core;
using MailBridge.Engine;
using MailBridge.Hosting;
using MailBridge.Ipc;
using MailBridge.Storage;
using MailBridge.Testing;

namespace MailBridge.Host.Tests;

/// <summary>Mailbox identity binding as the installed product enforces it: the real Exchange Online factory, with a stand-in for the sign-in library.</summary>
public class MailboxBindingTests
{
    private static HostFixture RealDestinations(FakeTokens tokens) => new(_ => new ExchangeOnlineFactory(new MailboxTokenProvider(tokens)));

    [Theory]
    [InlineData("")]
    [InlineData("t")]
    [InlineData("contoso.onmicrosoft.com")]
    [InlineData("organizations")]
    public async Task Saving_a_mailbox_needs_a_tenant_id_that_is_a_guid(string tenant)
    {
        await using var f = RealDestinations(new FakeTokens());
        await using var client = await f.ClientAsync();
        var ex = await Assert.ThrowsAsync<IpcException>(() => client.CallAsync<TargetMailbox>(Api.MailboxesSave, new SaveMailboxArgs(HostFixture.NewMailbox(tenant: tenant))));
        Assert.Equal(IpcErrors.Invalid, ex.Code);
        Assert.Contains("GUID", ex.Message);
        Assert.Empty(await client.MailboxesAsync());

        var saved = await client.CallAsync<TargetMailbox>(Api.MailboxesSave, new SaveMailboxArgs(HostFixture.NewMailbox()));
        Assert.Equal(HostFixture.Tenant, saved.TenantId);
    }

    [Fact]
    public async Task The_destination_host_is_checked_when_the_mailbox_is_saved()
    {
        var tokens = new FakeTokens { Next = FakeTokens.Token("user@new.example") };
        await using var f = RealDestinations(tokens);
        await using var client = await f.ClientAsync();
        var evil = HostFixture.NewMailbox();
        evil.Settings["host"] = "imap.attacker.example";
        var ex = await Assert.ThrowsAsync<IpcException>(() => client.CallAsync<TargetMailbox>(Api.MailboxesSave, evil));
        Assert.Contains("not a Microsoft 365 mail server", ex.Message);
        Assert.Empty(await client.MailboxesAsync());
        Assert.Equal(0, tokens.Calls);

        // Put into the database behind the API's back, it is still refused before any token is fetched.
        f.Host.Store.Save(evil);
        var test = await client.CallAsync<ConnectionTestResult>(Api.MailboxesTest, new IdArgs(evil.Id));
        Assert.False(test.Ok);
        Assert.Contains("not a Microsoft 365 mail server", test.Message);
        Assert.Equal(0, tokens.Calls);
    }

    [Fact]
    public async Task The_bound_identity_tenant_and_sign_in_mode_change_only_when_the_request_says_so_and_the_change_is_audited()
    {
        await using var f = RealDestinations(new FakeTokens());
        await using var client = await f.ClientAsync();
        var original = await client.CallAsync<TargetMailbox>(Api.MailboxesSave, new SaveMailboxArgs(HostFixture.NewMailbox(address: "sales@new.example", identity: "alice@new.example")));

        // An ordinary edit, in the old argument shape (the mailbox itself) and in the new one: fine.
        await client.CallAsync<TargetMailbox>(Api.MailboxesSave, original with { Name = "Sales" });
        await client.CallAsync<TargetMailbox>(Api.MailboxesSave, new SaveMailboxArgs(original with { Name = "Sales (shared)", SignedInIdentity = "ALICE@new.example" }));
        Assert.Equal(0, f.Audits("target.identity-change"));

        // What "Reauthenticate" as somebody else, a cleared tenant field or another tenant used to do silently.
        TargetMailbox[] attempts =
        [
            original with { SignedInIdentity = "mallory@new.example" },
            original with { TenantId = HostFixture.OtherTenant },
            original with { TenantId = "" },
            original with { AuthMode = TargetAuthMode.Certificate, Settings = new(StringComparer.OrdinalIgnoreCase) { ["certThumbprint"] = "AA11" } },
        ];
        foreach (var attempt in attempts)
        {
            foreach (var args in new object[] { attempt, new SaveMailboxArgs(attempt), new SaveMailboxArgs(attempt, AllowIdentityChange: false) })
            {
                var ex = await Assert.ThrowsAsync<IpcException>(() => client.CallAsync<TargetMailbox>(Api.MailboxesSave, args));
                Assert.Contains(ex.Code, new[] { IpcErrors.Blocked, IpcErrors.Invalid });
            }
        }
        var stored = (await client.MailboxesAsync()).Single().Mailbox;
        Assert.Equal(("alice@new.example", HostFixture.Tenant, TargetAuthMode.Delegated), (stored.SignedInIdentity.ToLowerInvariant(), stored.TenantId, stored.AuthMode));
        var refusal = await Assert.ThrowsAsync<IpcException>(() => client.CallAsync<TargetMailbox>(Api.MailboxesSave, attempts[0]));
        Assert.Equal(IpcErrors.Blocked, refusal.Code);
        Assert.Contains("alice@new.example", refusal.Message, StringComparison.OrdinalIgnoreCase);    // says what it is bound to
        Assert.Contains("confirmed explicitly", refusal.Message);
        Assert.Equal(0, f.Audits("target.identity-change"));

        // Said explicitly, the change is made and audited with what changed.
        var changed = await client.CallAsync<TargetMailbox>(Api.MailboxesSave, new SaveMailboxArgs(original with { SignedInIdentity = "bob@new.example", TenantId = HostFixture.OtherTenant }, AllowIdentityChange: true));
        Assert.Equal(("bob@new.example", HostFixture.OtherTenant), (changed.SignedInIdentity, changed.TenantId));
        Assert.Equal(1, f.Audits("target.identity-change"));
        var detail = f.Host.Store.Db.Scalar<string>("SELECT detail FROM audit WHERE action='target.identity-change'")!;
        Assert.Contains("bob@new.example", detail);
        Assert.Contains(HostFixture.OtherTenant, detail);

        // Even said explicitly, a tenant that is not a GUID is not accepted.
        await Assert.ThrowsAsync<IpcException>(() => client.CallAsync<TargetMailbox>(Api.MailboxesSave, new SaveMailboxArgs(changed with { TenantId = "" }, AllowIdentityChange: true)));
    }
}

public class SourceSignInApiTests
{
    private static SourceAccount OAuthAccount(string id = "o365") => new()
    {
        Id = id, Name = "Old tenant", Kind = SourceKind.Imap, Address = "shared@old.example",
        Settings = { ["host"] = "outlook.office365.com", ["auth"] = SourceAuth.MicrosoftOAuth },
    };

    [Fact]
    public async Task A_completed_sign_in_is_recorded_once_and_cannot_be_replaced_or_forged_silently()
    {
        var tokens = new FakeTokens { Throw = new AuthenticationRequiredException("not signed in") };
        await using var f = new HostFixture(sourceTokens: tokens);
        await using var client = await f.ClientAsync();

        // Saving cannot plant an identity: only a sign-in records one.
        var forged = OAuthAccount();
        forged.Settings[SourceAuth.IdentitySetting] = "mallory@old.example";
        forged.Settings[SourceAuth.HomeAccountSetting] = "home-x";
        var saved = await client.CallAsync<SourceAccount>(Api.SourcesSave, new SaveSourceArgs(forged));
        Assert.Equal("", saved.Setting(SourceAuth.IdentitySetting));
        Assert.Equal("", saved.Setting(SourceAuth.HomeAccountSetting));
        Assert.False((await client.SourcesAsync()).Single().HasSecret);

        // The first sign-in binds tenant and identity.
        var bound = await client.CallAsync<SourceAccount>(Api.SourcesSignedIn, new SourceSignedInArgs("o365", HostFixture.Tenant, "alice@old.example", "home-1"));
        Assert.Equal((HostFixture.Tenant, "alice@old.example", "home-1"), (bound.Setting(SourceAuth.TenantSetting), bound.Setting(SourceAuth.IdentitySetting), bound.Setting(SourceAuth.HomeAccountSetting)));
        Assert.Equal(1, f.Audits("source.signed-in"));

        // The same identity again (a renewal after a password change) is fine.
        await client.CallAsync<SourceAccount>(Api.SourcesSignedIn, new SourceSignedInArgs("o365", HostFixture.Tenant, "ALICE@old.example", "home-2"));
        Assert.Equal(0, f.Audits("source.identity-change"));

        // Another identity or tenant: refused unless said explicitly, then audited.
        foreach (var other in new[] { new SourceSignedInArgs("o365", HostFixture.Tenant, "mallory@old.example"), new SourceSignedInArgs("o365", HostFixture.OtherTenant, "alice@old.example") })
        {
            var ex = await Assert.ThrowsAsync<IpcException>(() => client.CallAsync<SourceAccount>(Api.SourcesSignedIn, other));
            Assert.Equal(IpcErrors.Blocked, ex.Code);
        }
        Assert.Equal("ALICE@old.example", f.Host.Store.SourceAccount("o365")!.Setting(SourceAuth.IdentitySetting));
        var changed = await client.CallAsync<SourceAccount>(Api.SourcesSignedIn, new SourceSignedInArgs("o365", HostFixture.OtherTenant, "bob@other.example", "home-3", AllowIdentityChange: true));
        Assert.Equal((HostFixture.OtherTenant, "bob@other.example"), (changed.Setting(SourceAuth.TenantSetting), changed.Setting(SourceAuth.IdentitySetting)));
        Assert.Equal(1, f.Audits("source.identity-change"));

        // An ordinary edit keeps the binding, whatever the request carries; a different tenant is refused.
        var edit = OAuthAccount() with { Name = "Renamed" };
        edit.Settings[SourceAuth.IdentitySetting] = "mallory@old.example";
        var kept = await client.CallAsync<SourceAccount>(Api.SourcesSave, new SaveSourceArgs(edit));
        Assert.Equal(("Renamed", "bob@other.example", HostFixture.OtherTenant, "home-3"),
            (kept.Name, kept.Setting(SourceAuth.IdentitySetting), kept.Setting(SourceAuth.TenantSetting), kept.Setting(SourceAuth.HomeAccountSetting)));
        var retarget = OAuthAccount();
        retarget.Settings[SourceAuth.TenantSetting] = HostFixture.Tenant;
        Assert.Equal(IpcErrors.Blocked, (await Assert.ThrowsAsync<IpcException>(() => client.CallAsync<SourceAccount>(Api.SourcesSave, new SaveSourceArgs(retarget)))).Code);

        // The account identifier of the sign-in library is left out of the exported configuration.
        var export = (await client.CallAsync<PathResult>(Api.ConfigExport, new PathArgs(Path.Combine(f.Dir, "config.json")))).Path;
        Assert.DoesNotContain("home-3", File.ReadAllText(export));
        Assert.Contains("bob@other.example", File.ReadAllText(export));
    }

    [Fact]
    public async Task Sign_in_results_and_settings_that_make_no_sense_are_refused()
    {
        await using var f = new HostFixture(sourceTokens: new FakeTokens());
        await using var client = await f.ClientAsync();
        await client.CallAsync<SourceAccount>(Api.SourcesSave, new SaveSourceArgs(OAuthAccount()));

        await Assert.ThrowsAsync<IpcException>(() => client.CallAsync<SourceAccount>(Api.SourcesSignedIn, new SourceSignedInArgs("o365", "contoso", "alice@old.example")));
        await Assert.ThrowsAsync<IpcException>(() => client.CallAsync<SourceAccount>(Api.SourcesSignedIn, new SourceSignedInArgs("o365", HostFixture.Tenant, "")));
        Assert.Equal(IpcErrors.NotFound, (await Assert.ThrowsAsync<IpcException>(() => client.CallAsync<SourceAccount>(Api.SourcesSignedIn, new SourceSignedInArgs("nope", HostFixture.Tenant, "a@b.example")))).Code);

        // A Microsoft sign-in for a server that is not Microsoft's, a password for a Microsoft sign-in, a sign-in for a password account.
        var elsewhere = OAuthAccount("x");
        elsewhere.Settings["host"] = "imap.gmail.com";
        Assert.Contains("not a Microsoft 365 mail server", (await Assert.ThrowsAsync<IpcException>(() => client.CallAsync<SourceAccount>(Api.SourcesSave, new SaveSourceArgs(elsewhere)))).Message);
        Assert.Contains("no password", (await Assert.ThrowsAsync<IpcException>(() => client.CallAsync<SourceAccount>(Api.SourcesSave, new SaveSourceArgs(OAuthAccount("y"), "hunter2")))).Message);
        await client.CallAsync<SourceAccount>(Api.SourcesSave, new SaveSourceArgs(new SourceAccount { Id = "pw", Name = "pw", Kind = SourceKind.Imap, Settings = { ["host"] = "mail.old.example", ["user"] = "u" } }, "pw"));
        Assert.Contains("password", (await Assert.ThrowsAsync<IpcException>(() => client.CallAsync<SourceAccount>(Api.SourcesSignedIn, new SourceSignedInArgs("pw", HostFixture.Tenant, "a@b.example")))).Message);
        Assert.Single(await client.SourcesAsync(), s => s.Account.Id == "pw" && s.HasSecret);
    }
}

/// <summary>The synthetic mailbox with the optional write test, counting what the test did.</summary>
public sealed class ProbingDestination(SyntheticDestination inner, List<string> probed) : IDestinationMailbox, IDestinationProbe
{
    public async Task<DestinationProbeResult> ProbeWritesAsync(string testFolderPath, CancellationToken ct)
    {
        probed.Add(testFolderPath);
        var folder = await inner.EnsureFolderAsync(testFolderPath, ct);
        return new DestinationProbeResult
        {
            FolderCreated = folder.CreatedNow, Appended = true, AppendIdentityReturned = true, FlagsPreserved = true, InternalDatePreserved = true, BytesIdentical = true,
            FlagsChangeable = true, ServerSideMove = false, AppendLimitBytes = 36_700_160, Quota = "1.2 GB of 50 GB", TestFolderPath = testFolderPath,
            Notes = ["The server did not move the test message; moves cannot be mirrored for this mailbox."],
        };
    }

    public Task<DestinationCapabilities> ConnectAsync(CancellationToken ct) => inner.ConnectAsync(ct);
    public Task<IReadOnlyList<DestFolderInfo>> ListFoldersAsync(CancellationToken ct) => inner.ListFoldersAsync(ct);
    public Task<DestFolderState?> GetFolderAsync(string path, CancellationToken ct) => inner.GetFolderAsync(path, ct);
    public Task<DestFolderState> EnsureFolderAsync(string path, CancellationToken ct) => inner.EnsureFolderAsync(path, ct);
    public Task<AppendResult> AppendAsync(string path, Stream mime, MailFlags flags, DateTimeOffset internalDate, CancellationToken ct) => inner.AppendAsync(path, mime, flags, internalDate, ct);
    public Task<MoveResult> MoveAsync(string fromPath, uint uid, string toPath, CancellationToken ct) => inner.MoveAsync(fromPath, uid, toPath, ct);
    public Task<IReadOnlyList<DestItemMeta>> FetchIndexAsync(string path, uint minUid, CancellationToken ct) => inner.FetchIndexAsync(path, minUid, ct);
    public Task<IReadOnlyList<uint>> ListUidsAsync(string path, CancellationToken ct) => inner.ListUidsAsync(path, ct);
    public Task<Stream?> FetchMimeAsync(string path, uint uid, CancellationToken ct) => inner.FetchMimeAsync(path, uid, ct);
    public Task<DestItemMeta?> FetchOneAsync(string path, uint uid, CancellationToken ct) => inner.FetchOneAsync(path, uid, ct);
    public Task SetFlagsAsync(string path, uint uid, MailFlags flags, MailFlags mask, CancellationToken ct) => inner.SetFlagsAsync(path, uid, flags, mask, ct);
    public Task<string?> GetDeletedItemsPathAsync(CancellationToken ct) => inner.GetDeletedItemsPathAsync(ct);
    public ValueTask DisposeAsync() => inner.DisposeAsync();
}

public class WriteProbeApiTests
{
    [Fact]
    public async Task The_write_test_needs_consent_runs_in_a_dedicated_folder_and_its_result_is_kept_shown_and_audited()
    {
        await using var f = new HostFixture();
        var probed = new List<string>();
        f.WrapDestination = inner => new ProbingDestination(inner, probed);
        await using var client = await f.ClientAsync();
        await f.ConfigureAsync(client);
        Assert.Null((await client.MailboxesAsync()).Single().WriteProbe);

        // No consent, no write: not with the default arguments and not with Consent false.
        foreach (var args in new[] { new ProbeArgs("dst"), new ProbeArgs("dst", "MailBridge Test", Consent: false) })
        {
            var refused = await Assert.ThrowsAsync<IpcException>(() => client.CallAsync<MailboxProbeView>(Api.MailboxesProbe, args));
            Assert.Equal(IpcErrors.Blocked, refused.Code);
            Assert.Contains("consent", refused.Message);
        }
        // Never the Inbox, never a folder that mappings write to (or one above or below it).
        foreach (var path in new[] { "INBOX", "inbox", "Filed", "filed", "Filed/Test", "/", "bad\u0001name" })
            await Assert.ThrowsAsync<IpcException>(() => client.CallAsync<MailboxProbeView>(Api.MailboxesProbe, new ProbeArgs("dst", path, Consent: true)));
        Assert.Empty(probed);
        Assert.False(f.Mailbox.Folders.ContainsKey("MailBridge Test"));
        Assert.Equal(0, f.Audits("target.write-probe"));
        Assert.Equal(IpcErrors.NotFound, (await Assert.ThrowsAsync<IpcException>(() => client.CallAsync<MailboxProbeView>(Api.MailboxesProbe, new ProbeArgs("gone", Consent: true)))).Code);

        // With consent: run in the default folder, returned, stored with the mailbox, audited.
        var result = await client.CallAsync<MailboxProbeView>(Api.MailboxesProbe, new ProbeArgs("dst", Consent: true));
        Assert.Equal(["MailBridge Test"], probed);
        Assert.True(f.Mailbox.Folders.ContainsKey("MailBridge Test"));
        Assert.Equal((true, true, true, false, 36_700_160L), (result.Result.FolderCreated, result.Result.Appended, result.Result.BytesIdentical, result.Result.ServerSideMove, result.Result.AppendLimitBytes));
        Assert.Equal("MailBridge Test", result.Result.TestFolderPath);
        Assert.Equal(0, f.Mailbox.Count("INBOX"));                                   // nothing outside the test folder
        Assert.Equal(1, f.Audits("target.write-probe"));
        Assert.Contains("consent=yes", f.Host.Store.Db.Scalar<string>("SELECT detail FROM audit WHERE action='target.write-probe'"));

        var shown = (await client.MailboxesAsync()).Single().WriteProbe!;
        Assert.Equal(result.At, shown.At);
        Assert.Equal(false, shown.Result.ServerSideMove);
        Assert.Single(shown.Result.Notes);

        // Still there after the engine has reconnected and rewritten the capabilities, and in the report and the preflight facts.
        Assert.True((await client.CallAsync<ConnectionTestResult>(Api.MailboxesTest, new IdArgs("dst"))).Ok);
        Assert.NotNull((await client.MailboxesAsync()).Single().WriteProbe);
        var sets = await client.SetsAsync();
        var preflight = await client.CallAsync<PreflightResult>(Api.SetsPreflight, new ValidateArgs(sets[0].Set, sets[0].Mappings));
        Assert.Equal(false, preflight.Mailboxes.Single().WriteProbe!.Result.ServerSideMove);
        var report = (await client.CallAsync<PathResult>(Api.ReportExport, new ReportArgs("json", Path.Combine(f.Dir, "r"), Redact: false))).Path;
        using (var json = JsonDocument.Parse(File.ReadAllText(report)))
        {
            var writeTest = json.RootElement.GetProperty("targets")[0].GetProperty("writeTest").GetString()!;
            Assert.StartsWith("Not passed", writeTest);                               // the move failed, and the report says so
            Assert.Contains("server-side move NO", writeTest);
            Assert.Contains("append yes", writeTest);
            Assert.Contains("'MailBridge Test'", writeTest);
        }

        // A custom folder is used as given.
        await client.CallAsync<MailboxProbeView>(Api.MailboxesProbe, new ProbeArgs("dst", "Checks/MailBridge", Consent: true));
        Assert.Equal("Checks/MailBridge", probed[^1]);
        Assert.Equal(2, f.Audits("target.write-probe"));
    }

    [Theory]
    [InlineData(false)]   // the safety stop
    [InlineData(true)]    // the global pause
    public async Task The_write_test_is_refused_while_the_safety_stop_or_the_pause_holds_every_write(bool pause)
    {
        await using var f = new HostFixture();
        var probed = new List<string>();
        f.WrapDestination = inner => new ProbingDestination(inner, probed);
        await using var client = await f.ClientAsync();
        await f.ConfigureAsync(client);

        if (pause) await client.PauseAsync(new ScopeArgs()); else await client.CallAsync(Api.SafetyStop, new SafetyArgs(true));
        var refused = await Assert.ThrowsAsync<IpcException>(() => client.CallAsync<MailboxProbeView>(Api.MailboxesProbe, new ProbeArgs("dst", Consent: true)));
        Assert.Equal(IpcErrors.Blocked, refused.Code);
        Assert.Contains(pause ? "MailBridge is paused" : "The safety stop is engaged", refused.Message);
        Assert.Contains("Nothing was written", refused.Message);
        Assert.Empty(probed);                                                        // consent or not: the test did not run
        Assert.False(f.Mailbox.Folders.ContainsKey("MailBridge Test"));
        Assert.Equal(0, f.Mailbox.FoldersCreated);
        Assert.Equal(0, f.Audits("target.write-probe"));
        Assert.Null((await client.MailboxesAsync()).Single().WriteProbe);

        if (pause) await client.ResumeAsync(new ScopeArgs()); else await client.CallAsync(Api.SafetyStop, new SafetyArgs(false));
        await client.CallAsync<MailboxProbeView>(Api.MailboxesProbe, new ProbeArgs("dst", Consent: true));
        Assert.Equal(["MailBridge Test"], probed);
    }

    [Fact]
    public async Task A_destination_without_the_test_says_so_and_writes_nothing()
    {
        await using var f = new HostFixture();                                        // the plain synthetic mailbox has no write test
        await using var client = await f.ClientAsync();
        await f.ConfigureAsync(client);
        var ex = await Assert.ThrowsAsync<IpcException>(() => client.CallAsync<MailboxProbeView>(Api.MailboxesProbe, new ProbeArgs("dst", Consent: true)));
        Assert.Equal(IpcErrors.Unavailable, ex.Code);
        Assert.False(f.Mailbox.Folders.ContainsKey("MailBridge Test"));
        Assert.Null((await client.MailboxesAsync()).Single().WriteProbe);
    }
}

public class SafetyStopApiTests
{
    [Fact]
    public async Task Saving_settings_never_releases_or_engages_the_safety_stop_whatever_the_saved_copy_says()
    {
        await using var f = new HostFixture();
        await using var client = await f.ClientAsync();
        await f.ConfigureAsync(client);

        // The settings page was opened before the engineer engaged the stop; it is saved afterwards with the copy it holds.
        var stale = await client.SettingsAsync();
        Assert.False(stale.SafetyStop);
        await client.CallAsync(Api.SafetyStop, new SafetyArgs(true));
        await client.CallAsync(Api.SettingsSet, stale with { PerTenantConcurrency = 7 });
        var afterSave = await client.SettingsAsync();
        Assert.True(afterSave.SafetyStop);                                           // still engaged
        Assert.True((await client.StatusAsync()).SafetyStop);
        Assert.Equal(7, afterSave.PerTenantConcurrency);                             // the edit itself was saved

        // And the other way round: a copy that says "engaged" does not engage it again after it was released.
        await client.CallAsync(Api.SafetyStop, new SafetyArgs(false));
        await client.CallAsync(Api.SettingsSet, afterSave with { PerTenantConcurrency = 5 });
        Assert.False((await client.SettingsAsync()).SafetyStop);
        Assert.Equal(5, (await client.SettingsAsync()).PerTenantConcurrency);

        Assert.Equal(1, f.Audits("safety-stop.engage"));                             // only the dedicated call changes it, and each change is audited
        Assert.Equal(1, f.Audits("safety-stop.release"));
        Assert.Equal(2, f.Audits("settings.change"));
    }
}

public class SetAndViewApiTests
{
    /// <summary>
    /// An account whose folders the agent has not been able to list yet: the source is unreachable when the account
    /// is added, so the engine's own discovery fails and backs off. The test decides when it becomes reachable.
    /// </summary>
    private static async Task<(ReplicationSet Set, List<Mapping> Mappings)> CustomersSetAsync(HostFixture f, AgentClient client, bool discoverNew)
    {
        f.Source.Unavailable = true;
        await client.CallAsync<SourceAccount>(Api.SourcesSave, new SaveSourceArgs(new SourceAccount { Id = "src", Name = "Old mailbox", Kind = SourceKind.Synthetic, Address = "user@old.example" }));
        await client.CallAsync<TargetMailbox>(Api.MailboxesSave, HostFixture.NewMailbox());
        await f.WaitAsync(() => f.Host.Store.SourceStatus("src").State == "unavailable", "the engine to notice that the source cannot be reached");
        Assert.Empty(f.Host.Store.Folders("src"));
        string id;
        lock (f.Source.Gate) id = f.Source.Folder("Customers").Id;
        var set = new ReplicationSet { Id = "main", Name = "Main" };
        var mapping = new Mapping
        {
            Id = "m-customers", SetId = "main", SourceAccountId = "src", SourceFolderId = id, SourcePath = "Customers", TargetMailboxId = "dst", TargetPath = "Customers",
            IncludeChildren = true, DiscoverNewChildren = discoverNew, KnownChildFolderIds = ["stale-id-from-the-client"],
        };
        return (set, [mapping]);
    }

    [Fact]
    public async Task A_mapping_that_excludes_later_subfolders_records_the_subfolders_that_exist_when_it_is_saved()
    {
        await using var f = new HostFixture();
        await using var client = await f.ClientAsync();
        foreach (var path in new[] { "Inbox", "Customers", "Customers/ABC Ltd", "Customers/ABC Ltd/2025", "Customers/Zephyr", "Customers Old/Not a child" }) f.Source.Folder(path);
        // The folder list is not known to the agent yet: saving must fetch it rather than record "no subfolders".
        var (set, mappings) = await CustomersSetAsync(f, client, discoverNew: false);
        f.Source.Unavailable = false;
        Assert.Empty(f.Host.Store.Folders("src"));

        // The mapping's folder is not in the (empty) folder list, which is a warning the engineer acknowledges.
        await client.CallAsync<ReplicationSet>(Api.SetsSave, new SaveSetArgs(set, mappings, "set-up", true));
        var saved = (await client.SetsAsync()).Single().Mappings.Single();
        string[] expected;
        lock (f.Source.Gate) expected = new[] { "Customers/ABC Ltd", "Customers/ABC Ltd/2025", "Customers/Zephyr" }.Select(p => f.Source.Folder(p).Id).ToArray();
        Assert.Equal(expected.Order(), saved.KnownChildFolderIds.Order());            // exactly the folders beneath it; not the look-alike sibling, not the client's stale value

        // A subfolder created afterwards becomes part of the mapping only when the engineer saves the mapping again.
        f.Source.Folder("Customers/New client");
        await client.CallAsync<List<FolderView>>(Api.SourcesFolders, new FoldersArgs("src", true));
        await client.CallAsync<ReplicationSet>(Api.SetsSave, new SaveSetArgs(set, [saved], "saved again", true));
        Assert.Equal(4, (await client.SetsAsync()).Single().Mappings.Single().KnownChildFolderIds.Count);

        // With "include subfolders created later" the list is not needed and is left empty.
        await client.CallAsync<ReplicationSet>(Api.SetsSave, new SaveSetArgs(set, [saved with { DiscoverNewChildren = true }], "follow new subfolders", true));
        Assert.Empty((await client.SetsAsync()).Single().Mappings.Single().KnownChildFolderIds);
    }

    [Fact]
    public async Task The_save_is_refused_when_the_folders_cannot_be_listed()
    {
        await using var f = new HostFixture();
        await using var client = await f.ClientAsync();
        f.Source.Folder("Customers"); f.Source.Folder("Customers/ABC Ltd");
        var (set, mappings) = await CustomersSetAsync(f, client, discoverNew: false);      // and the source stays unreachable

        var ex = await Assert.ThrowsAsync<IpcException>(() => client.CallAsync<ReplicationSet>(Api.SetsSave, new SaveSetArgs(set, mappings, "set-up", true)));
        Assert.Equal(IpcErrors.Unavailable, ex.Code);
        Assert.Contains("could not be listed", ex.Message);
        Assert.Contains("Nothing was saved", ex.Message);
        Assert.Empty(await client.SetsAsync());

        // The same mapping with "include subfolders created later" does not need the list and can be saved.
        await client.CallAsync<ReplicationSet>(Api.SetsSave, new SaveSetArgs(set, [mappings[0] with { DiscoverNewChildren = true }], "set-up", true));
        Assert.Single(await client.SetsAsync());
    }

    [Fact]
    public async Task Source_and_mailbox_views_carry_mapped_folders_tracked_items_and_bytes()
    {
        await using var f = new HostFixture();
        await using var client = await f.ClientAsync();
        f.Source.Folder("Unmapped");
        await f.ConfigureAsync(client);
        var first = Mime.Build("One");
        var second = Mime.Build("Two", body: new string('x', 4000));
        var third = Mime.Build("Three");
        f.Source.Deliver("Inbox", first, notify: true); f.Source.Deliver("Inbox", second, notify: true); f.Source.Deliver("Filed", third, notify: true);
        f.Source.Deliver("Unmapped", Mime.Build("Not in scope"));
        await f.WaitAsync(() => f.Mailbox.Count("INBOX") == 2 && f.Mailbox.Count("Filed") == 1, "the copies");
        await f.WaitAsync(() => f.Host.Engine.Status().Copied == 3, "the ledger");

        var total = first.Length + second.Length + third.Length;
        var source = (await client.SourcesAsync()).Single();
        Assert.Equal((2, 2, 3L, (long)total, (long)total), (source.MappingCount, source.MappedFolders, source.TrackedItems, source.BytesTracked, source.BytesCopied));
        var mailbox = (await client.MailboxesAsync()).Single();
        Assert.Equal((2, 2, 3L, (long)total, (long)total), (mailbox.MappingCount, mailbox.MappedFolders, mailbox.TrackedItems, mailbox.BytesTracked, mailbox.BytesCopied));

        // A copy that already existed in Microsoft 365 is tracked but was not copied by MailBridge.
        var existing = Mime.Build("Already there");
        f.Mailbox.UserAdd("INBOX", existing);
        f.Source.Deliver("Inbox", existing, notify: true);
        await f.WaitAsync(() => f.Host.Engine.Status().DuplicatesSkipped == 1, "the duplicate skip");
        source = (await client.SourcesAsync()).Single();
        Assert.Equal((4L, (long)(total + existing.Length), (long)total), (source.TrackedItems, source.BytesTracked, source.BytesCopied));
        Assert.Equal(total, (await client.MailboxesAsync()).Single().BytesCopied);
    }

    [Fact]
    public async Task Activity_can_be_filtered_by_source_or_destination_folder()
    {
        await using var f = new HostFixture();
        await using var client = await f.ClientAsync();
        await f.ConfigureAsync(client);
        f.Source.Deliver("Inbox", Mime.Build("To the inbox"), notify: true);
        f.Source.Deliver("Filed", Mime.Build("To filed"), notify: true);
        await f.WaitAsync(() => f.Mailbox.Count("INBOX") == 1 && f.Mailbox.Count("Filed") == 1, "the copies");
        await f.WaitAsync(() => f.Host.Engine.Status().Copied == 2, "the ledger");

        var all = await client.ActivityAsync(new ActivityArgs(1000));
        var filed = await client.ActivityAsync(new ActivityArgs(1000, Folder: "filed"));       // letter case is ignored
        Assert.NotEmpty(filed);
        Assert.True(filed.Count < all.Count);
        Assert.All(filed, r => Assert.True(r.Folder == "Filed" || (r.Detail ?? "").Contains("Filed"), $"{r.Action} {r.Folder} {r.Detail}"));
        Assert.Contains(filed, r => r.Action == "upload" && r.Folder == "Filed");
        Assert.DoesNotContain(filed, r => r.Action == "upload" && r.Folder == "Inbox");

        // By destination path: the Inbox upload names INBOX in its detail; the Filed upload does not.
        var inbox = await client.ActivityAsync(new ActivityArgs(1000, Action: "upload", Folder: "INBOX"));
        Assert.Equal("Inbox", Assert.Single(inbox).Folder);
        Assert.Empty(await client.ActivityAsync(new ActivityArgs(1000, Folder: "No such folder")));
        Assert.Equal(all.Count, (await client.ActivityAsync(new ActivityArgs(1000, Folder: " "))).Count);   // blank means no filter
        Assert.Single(await client.ActivityAsync(new ActivityArgs(1, Folder: "Filed")));                      // the limit applies to what matches
    }

    [Theory]
    [InlineData("Customers/ABC Ltd", null, "Customers", true)]                          // a folder beneath the filter
    [InlineData("Customers", null, "customers", true)]
    [InlineData("Customers Old", null, "Customers", false)]                             // a look-alike sibling is not beneath it
    [InlineData("Inbox", "→ sales@new.example/Customers/ABC Ltd", "Customers", true)]   // destination named in the detail
    [InlineData("Inbox", "→ sales@new.example/Customers/ABC Ltd", "ABC", false)]        // only whole folder names
    [InlineData(null, "sales@new.example: 'INBOX' → 'Customers/ABC Ltd'", "Customers/ABC Ltd", true)]
    [InlineData(null, "sales@new.example: 'INBOX' → 'Customers/ABC Ltd'", "INBOX", true)]
    [InlineData(null, "not monitoring between two times", "between", false)]
    [InlineData(null, null, "Inbox", false)]
    public void A_row_concerns_a_folder_when_it_is_in_it_beneath_it_or_names_it_as_destination(string? folder, string? detail, string filter, bool expected)
    {
        var row = new ActivityRow(1, DateTimeOffset.UtcNow, "account", folder, "upload", "done", null, null, null, detail);
        Assert.Equal(expected, AgentService.ConcernsFolder(row, filter));
    }

    [Fact]
    public async Task Verification_lane_work_can_be_listed_on_its_own()
    {
        await using var f = new HostFixture();
        await using var client = await f.ClientAsync();
        await f.ConfigureAsync(client);
        f.Source.Deliver("Inbox", Mime.Build("Copied"), notify: true);
        await f.WaitAsync(() => f.Host.Engine.Status().Copied == 1, "the copy");
        Assert.Equal(MailBridge.Cli.Program.Ok, (await f.CliAsync("--pause")).Code);     // nothing is executed from here on

        // A repair upload as the verification review queues it: lane Verification.
        var store = f.Host.Store;
        var item = store.Db.Query($"SELECT {Store.ItemCols} FROM tracked_item", Store.MapItem).Single();
        Assert.NotNull(store.Enqueue(OperationKind.Upload, item, "dst", Lane.Verification, 1, null, "INBOX", "queued from verification review"));

        var verification = await client.QueueAsync(new QueueArgs("active", Lane: "Verification"));
        var op = Assert.Single(verification.Items);
        Assert.Equal(("Verification", "Upload", "Planned", 1L), (op.Lane, op.Kind, op.State, verification.Total));
        Assert.Equal("queued from verification review", op.Reason);
        Assert.Empty((await client.QueueAsync(new QueueArgs("active", Lane: "Live"))).Items);
        Assert.Empty((await client.QueueAsync(new QueueArgs("active", Lane: "Historical"))).Items);
        Assert.Contains((await client.QueueAsync(new QueueArgs("active"))).Items, o => o.Id == op.Id);      // and in the unfiltered list
        Assert.Equal(1, (await client.CallAsync<CountResult>(Api.QueueCancel, new IdsArgs([op.Id]))).Count);
        Assert.Empty((await client.QueueAsync(new QueueArgs("active", Lane: "verification"))).Items);
    }

    [Fact]
    public async Task Monitoring_gap_and_pending_rescans_are_reported_in_detail()
    {
        await using var f = new HostFixture();
        await using var client = await f.ClientAsync();
        await f.ConfigureAsync(client);
        f.Source.Deliver("Inbox", Mime.Build("Seen"), notify: true);
        await f.WaitAsync(() => f.Host.Engine.Status().UpToDate, "up to date");

        var calm = await client.CallAsync<MonitoringView>(Api.StatusMonitoring);
        Assert.Equal((null, null, false, 0), (calm.GapFrom, calm.GapTo, calm.GapResolved, calm.FoldersNotRescannedSinceGap));
        Assert.NotNull(calm.LastHeartbeat);

        Assert.Equal(MailBridge.Cli.Program.Ok, (await f.CliAsync("--pause")).Code);     // freeze the engine so the picture cannot change under the test
        await Task.Delay(1500);
        var store = f.Host.Store;
        // A gap that ended before the last complete scans: recorded, and resolved.
        var from = DateTimeOffset.UtcNow.AddDays(-2);
        var to = DateTimeOffset.UtcNow.AddDays(-1);
        store.SetMeta("monitoringGap", $"{from.ToUnixTimeMilliseconds()}|{to.ToUnixTimeMilliseconds()}");
        var resolved = await client.CallAsync<MonitoringView>(Api.StatusMonitoring);
        Assert.Equal((from.ToUnixTimeMilliseconds(), to.ToUnixTimeMilliseconds(), true, 0),
            (resolved.GapFrom!.Value.ToUnixTimeMilliseconds(), resolved.GapTo!.Value.ToUnixTimeMilliseconds(), resolved.GapResolved, resolved.FoldersNotRescannedSinceGap));

        // A gap that ended after them: both mapped folders still have to be listed again.
        to = DateTimeOffset.UtcNow.AddMinutes(5);
        store.SetMeta("monitoringGap", $"{from.ToUnixTimeMilliseconds()}|{to.ToUnixTimeMilliseconds()}");
        store.Db.Exec("UPDATE source_folder SET hint=1 WHERE path='Filed'");
        var open = await client.CallAsync<MonitoringView>(Api.StatusMonitoring);
        Assert.Equal((false, 2, 1), (open.GapResolved, open.FoldersNotRescannedSinceGap, open.PendingRescans));
        var pending = Assert.Single(open.Folders);
        Assert.Equal(("src", "Old mailbox", "Filed"), (pending.SourceAccountId, pending.SourceAccount, pending.Path));
        Assert.NotNull(pending.LastCompleteScan);
        Assert.Equal(open.PendingRescans, (await client.StatusAsync()).PendingRescans);  // the same number the status carries
    }

    [Fact]
    public async Task Preflight_gives_what_is_known_cheaply_and_null_for_what_is_not()
    {
        await using var f = new HostFixture();
        await using var client = await f.ClientAsync();
        foreach (var path in new[] { "Inbox", "Filed", "Archive", "Archive/2019" }) f.Source.Folder(path);
        var small = Mime.Build("Small");
        var large = Mime.Build("Large", body: new string('x', 6000));
        var headersOnly = Mime.Build("Headers only so far");
        f.Source.Deliver("Inbox", small); f.Source.Deliver("Inbox", large);
        f.Source.Deliver("Inbox", headersOnly).BodyPending = true;
        f.Source.Deliver("Archive", Mime.Build("Old 1")); f.Source.Deliver("Archive/2019", Mime.Build("Old 2")); f.Source.Deliver("Archive/2019", Mime.Build("Old 3"));
        await f.ConfigureAsync(client);                                               // maps Inbox and Filed, and lists the folders
        await f.WaitAsync(() => f.Mailbox.Count("INBOX") == 2, "the two messages that can be copied");
        await f.WaitAsync(() => f.Host.Store.Folders("src").Where(x => x.Path is "Inbox" or "Filed").All(x => x.LastCompleteStarted != null), "complete listings");

        var sets = await client.SetsAsync();
        string archiveId;
        lock (f.Source.Gate) archiveId = f.Source.Folder("Archive").Id;
        var proposed = sets[0].Mappings.Append(new Mapping
        {
            Id = "m-archive", SetId = "main", SourceAccountId = "src", SourceFolderId = archiveId, SourcePath = "Archive", TargetMailboxId = "dst", TargetPath = "Archive",
            IncludeChildren = true, History = HistoryMode.DateRange, RangeFrom = new DateOnly(2020, 1, 1),
        }).ToList();

        var result = await client.CallAsync<PreflightResult>(Api.SetsPreflight, new ValidateArgs(sets[0].Set, proposed));
        Assert.Equal(3, result.Mappings.Count);
        Assert.Single((await client.SetsAsync()).Single().Mappings, m => m.Id == "m-Inbox");          // nothing was saved by asking
        Assert.Equal(2, (await client.SetsAsync()).Single().Mappings.Count);

        // Listed completely before: count from the source, sizes and headers-only from the ledger. No size limit is known yet.
        var inbox = result.Mappings.Single(m => m.MappingId == "m-Inbox");
        Assert.Equal((1, 3L, (long)(small.Length + large.Length + headersOnly.Length), 1L), (inbox.Folders, inbox.Items, inbox.Bytes, inbox.HeadersOnly));
        Assert.Null(inbox.Oversized);
        Assert.Null(inbox.MessageSizeLimitBytes);
        Assert.Contains("size limit is not known", inbox.Note);
        var filed = result.Mappings.Single(m => m.MappingId == "m-Filed");
        Assert.Equal((1, 0L, 0L, 0L), (filed.Folders, filed.Items, filed.Bytes, filed.HeadersOnly));

        // Never listed: the source's own count is all that is known. Nothing is guessed, and nothing was fetched for the estimate.
        var archive = result.Mappings.Single(m => m.MappingId == "m-archive");
        Assert.Equal((2, 3L), (archive.Folders, archive.Items));
        Assert.Null(archive.Bytes);
        Assert.Null(archive.HeadersOnly);
        Assert.Null(archive.Oversized);
        Assert.Contains("Sizes are known only after", archive.Note);
        Assert.Contains("copies only part of it", archive.Note);                      // a date range does not take everything
        Assert.Equal(0, f.Host.Store.Db.Scalar<long>("SELECT COUNT(*) FROM tracked_item i JOIN source_folder s ON s.id=i.folder_id WHERE s.path LIKE 'Archive%'"));

        // Destination facts already on record.
        var facts = Assert.Single(result.Mailboxes);
        Assert.Equal(("dst", "user@new.example", "connected"), (facts.MailboxId, facts.Address, facts.State));
        Assert.True(facts.Capabilities!.Move);
        Assert.Null(facts.WriteProbe);

        // With a size limit on record the oversized messages are counted against it.
        var mailbox = (await client.MailboxesAsync()).Single().Mailbox;
        mailbox.Settings["maxMessageBytes"] = "5000";
        await client.CallAsync<TargetMailbox>(Api.MailboxesSave, mailbox);
        inbox = (await client.CallAsync<PreflightResult>(Api.SetsPreflight, new ValidateArgs(sets[0].Set, sets[0].Mappings))).Mappings.Single(m => m.MappingId == "m-Inbox");
        Assert.Equal((5000L, 1L, 1L), (inbox.MessageSizeLimitBytes, inbox.Oversized, inbox.HeadersOnly));

        // A mapping whose folder is not in the folder list: everything unknown, and it says why.
        var unknown = sets[0].Mappings[0] with { Id = "m-unknown", SourceFolderId = "no-such-folder", SourcePath = "Gone" };
        var lost = (await client.CallAsync<PreflightResult>(Api.SetsPreflight, new ValidateArgs(sets[0].Set, [unknown]))).Mappings.Single();
        Assert.Equal((0, null, null, null, null), (lost.Folders, lost.Items, lost.Bytes, lost.HeadersOnly, lost.Oversized));
        Assert.Contains("not in the folder list", lost.Note);
    }

    [Fact]
    public async Task The_users_own_entra_client_id_can_be_read_and_set_and_survives_a_restart()
    {
        await using var f = new HostFixture();
        const string mine = "aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee";
        await using (var client = await f.ClientAsync())
        {
            var before = await client.CallAsync<SignInConfig>(Api.SignInGet);
            Assert.Equal(("", before.MachineClientId), (before.EntraClientId, before.EffectiveClientId));

            Assert.Equal(IpcErrors.Invalid, (await Assert.ThrowsAsync<IpcException>(() => client.CallAsync<SignInConfig>(Api.SignInSet, new SignInConfigArgs("my-app")))).Code);
            var set = await client.CallAsync<SignInConfig>(Api.SignInSet, new SignInConfigArgs(" " + mine.ToUpperInvariant() + " "));
            Assert.Equal((mine.ToUpperInvariant(), mine.ToUpperInvariant()), (set.EntraClientId, set.EffectiveClientId));
            Assert.Equal(1, f.Audits("signin.change"));
        }
        await f.StopHostAsync();
        f.StartHost();
        await using (var client = await f.ClientAsync())
        {
            Assert.Equal(mine, (await client.CallAsync<SignInConfig>(Api.SignInGet)).EntraClientId, ignoreCase: true);
            var cleared = await client.CallAsync<SignInConfig>(Api.SignInSet, new SignInConfigArgs(""));
            Assert.Equal(("", cleared.MachineClientId), (cleared.EntraClientId, cleared.EffectiveClientId));
        }
    }
}

public class LocalStateApiTests
{
    [Fact]
    public async Task The_preview_warns_and_lists_what_would_go_and_what_stays_without_changing_anything()
    {
        await using var f = new HostFixture();
        await using var client = await f.ClientAsync();
        await f.ConfigureAsync(client);
        f.Source.Deliver("Inbox", Mime.Build("Copied"), notify: true);
        await f.WaitAsync(() => f.Mailbox.Count("INBOX") == 1, "the copy");

        var preview = await client.CallAsync<LocalStatePreview>(Api.LocalStatePreview);
        Assert.Equal(LocalState.ConfirmationText, preview.ConfirmationText);
        Assert.Equal("DELETE MIGRATION STATE", preview.ConfirmationText);
        Assert.Contains("ownership and duplicate detection are lost", preview.Warning);
        Assert.Contains("No mailbox content is touched", preview.Warning);
        Assert.Equal(f.Paths.UserData, preview.DataDirectory);
        Assert.Contains(preview.Items, i => i.Path == f.Paths.Database && i.Bytes > 0);
        Assert.Contains(preview.Items, i => i.Path == f.Paths.Logs && i.Files >= 1);
        Assert.All(preview.Items, i => Assert.StartsWith(f.Paths.UserData, i.Path));     // nothing outside this user's MailBridge folder
        Assert.DoesNotContain(preview.Items, i => i.Path.StartsWith(f.Paths.Reports));
        Assert.Contains(preview.Kept, k => k.Contains("reports"));
        Assert.Contains(preview.Kept, k => k.Contains("Microsoft 365"));

        Assert.True(File.Exists(f.Paths.Database));
        Assert.Equal(1, (await client.StatusAsync()).Copied);
    }

    [Theory]
    [InlineData("")]
    [InlineData("delete migration state")]
    [InlineData("DELETE MIGRATION STATE!")]
    [InlineData(" DELETE MIGRATION STATE")]
    public async Task The_api_removes_nothing_without_the_exact_confirmation_text(string confirmation)
    {
        await using var f = new HostFixture();
        await using var client = await f.ClientAsync();
        await f.ConfigureAsync(client);
        var ex = await Assert.ThrowsAsync<IpcException>(() => client.CallAsync<LocalStateRemoved>(Api.LocalStateRemove, new RemoveLocalStateArgs(confirmation)));
        Assert.Equal(IpcErrors.Invalid, ex.Code);
        Assert.Contains("Nothing was removed", ex.Message);
        await Assert.ThrowsAsync<IpcException>(() => client.CallAsync<LocalStateRemoved>(Api.LocalStateRemove));        // no arguments at all
        Assert.True(File.Exists(f.Paths.Database));
        Assert.False(f.Host.Service.ShutdownRequested.Task.IsCompleted);
        Assert.NotNull(f.Secrets.Get(SourceFactory.SecretKey("src")));
        Assert.Single(await client.SetsAsync());                                         // still working
    }

    [Fact]
    public async Task After_a_confirmed_removal_the_agent_answers_nothing_else_and_asks_to_exit()
    {
        await using var f = new HostFixture();
        await using var client = await f.ClientAsync();
        await f.ConfigureAsync(client);
        f.Source.Deliver("Inbox", Mime.Build("Copied"), notify: true);
        await f.WaitAsync(() => f.Mailbox.Count("INBOX") == 1, "the copy");

        var removed = await client.CallAsync<LocalStateRemoved>(Api.LocalStateRemove, new RemoveLocalStateArgs(LocalState.ConfirmationText));
        Assert.Empty(removed.Remaining);
        Assert.Contains(removed.Removed, r => r.Contains(f.Paths.Database));
        Assert.Contains("No mailbox content was touched", removed.Note);
        Assert.False(File.Exists(f.Paths.Database));
        Assert.Equal(IpcErrors.Unavailable, (await Assert.ThrowsAsync<IpcException>(() => client.StatusAsync())).Code);
        await f.Host.Service.ShutdownRequested.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await f.StopHostAsync();
        Assert.False(Directory.Exists(f.Paths.Logs));                                    // stopping afterwards writes nothing back
        Assert.False(File.Exists(f.Paths.Database));
        Assert.Equal(1, f.Mailbox.Count("INBOX"));

        // A later start begins from nothing: no configuration, no ledger.
        f.StartHost();
        await using var again = await f.ClientAsync();
        Assert.Empty(await again.SetsAsync());
        Assert.Empty(await again.SourcesAsync());
        Assert.Equal(0, (await again.StatusAsync()).Copied);
    }
}
