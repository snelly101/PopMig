using System.IO.Pipes;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using MailBridge.Hosting;
using MailBridge.Ipc;

namespace MailBridge.Host.Tests;

/// <summary>
/// Behaviour that only exists on Windows (DPAPI, pipe access control). On other systems these return at
/// once and prove nothing; the Windows build runs them for real.
/// </summary>
public class WindowsOnlyTests
{
    [Fact]
    public void Dpapi_secret_store_round_trips_and_never_writes_plain_text()
    {
        if (!OperatingSystem.IsWindows()) return;
        var dir = Path.Combine(Path.GetTempPath(), "mailbridge-dpapi-" + Guid.NewGuid().ToString("N"));
        try
        {
            var store = new DpapiSecretStore(dir);
            const string secret = "correct horse battery staple £ü";
            store.Set("src:one", secret);
            Assert.True(store.Has("src:one"));
            Assert.Equal(secret, new DpapiSecretStore(dir).Get("src:one"));
            foreach (var file in Directory.GetFiles(dir))
            {
                var bytes = File.ReadAllBytes(file);
                Assert.DoesNotContain("correct horse", Encoding.UTF8.GetString(bytes));
                Assert.DoesNotContain("correct horse", Encoding.Unicode.GetString(bytes));
            }
            store.Set("src:one", "replaced");
            Assert.Equal("replaced", store.Get("src:one"));
            store.Remove("src:one");
            Assert.Null(store.Get("src:one"));
            Assert.False(store.Has("src:one"));
        }
        finally { try { Directory.Delete(dir, true); } catch (IOException) { } }
    }

    [Fact]
    public void Control_pipe_allows_only_the_current_user_and_denies_network_clients()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var server = IpcProtocol.CreateServer("mailbridge-acl-" + Guid.NewGuid().ToString("N"));
        var me = WindowsIdentity.GetCurrent().User!;
        var network = new SecurityIdentifier(WellKnownSidType.NetworkSid, null);
        var rules = server.GetAccessControl().GetAccessRules(true, false, typeof(SecurityIdentifier)).Cast<PipeAccessRule>().ToList();
        Assert.Contains(rules, r => r.AccessControlType == AccessControlType.Deny && r.IdentityReference.Equals(network));
        Assert.Contains(rules, r => r.AccessControlType == AccessControlType.Allow && r.IdentityReference.Equals(me));
        // Nobody else is allowed in: no Everyone, Authenticated Users, Users or Anonymous allow rule.
        var broad = new[] { WellKnownSidType.WorldSid, WellKnownSidType.AuthenticatedUserSid, WellKnownSidType.BuiltinUsersSid, WellKnownSidType.AnonymousSid }
            .Select(t => new SecurityIdentifier(t, null)).ToList();
        Assert.DoesNotContain(rules, r => r.AccessControlType == AccessControlType.Allow && broad.Contains((SecurityIdentifier)r.IdentityReference));
    }

    [Fact]
    public void Per_user_pipe_name_contains_the_users_sid()
    {
        if (!OperatingSystem.IsWindows()) return;
        Assert.EndsWith(WindowsIdentity.GetCurrent().User!.Value, IpcProtocol.PipeName());
    }

    [Fact]
    public async Task Client_connects_to_its_own_agent_pipe_and_trusts_only_its_own_user_or_administrators()
    {
        if (!OperatingSystem.IsWindows()) return;
        var name = "mailbridge-trust-" + Guid.NewGuid().ToString("N");
        using var server = IpcProtocol.CreateServer(name);
        var accept = server.WaitForConnectionAsync();
        using var client = new NamedPipeClientStream(".", name, PipeDirection.InOut, IpcProtocol.ClientOptions);
        await client.ConnectAsync(5000);
        await accept;
        Assert.True(IpcProtocol.ServerIsTrusted(client));

        var me = WindowsIdentity.GetCurrent().User!;
        Assert.True(IpcProtocol.OwnerIsTrusted(me, me));
        Assert.True(IpcProtocol.OwnerIsTrusted(new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null), me));
        Assert.False(IpcProtocol.OwnerIsTrusted(new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null), me));
        Assert.False(IpcProtocol.OwnerIsTrusted(new SecurityIdentifier(WellKnownSidType.BuiltinUsersSid, null), me));
        Assert.False(IpcProtocol.OwnerIsTrusted(new SecurityIdentifier("S-1-5-21-1-2-3-1001"), me));
        Assert.False(IpcProtocol.OwnerIsTrusted(null, me));
    }
}
