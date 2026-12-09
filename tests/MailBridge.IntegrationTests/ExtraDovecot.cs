using System.Diagnostics;
using System.Net.Sockets;
using MailBridge.Connectors.Imap;
using MailKit.Net.Imap;

namespace MailBridge.IntegrationTests;

/// <summary>
/// A second, differently configured Dovecot for the cases the shared one cannot show:
///   * no folder carries a special-use mark (so nothing identifies a Deleted Items folder);
///   * the quota plugin is loaded, so the server really answers GETQUOTAROOT;
///   * it advertises APPENDLIMIT (Dovecot 2.3 does not enforce one; the value is configured here only so that
///     "reports what the server advertises" can be observed);
///   * POP3 is offered on a plain port with mandatory STLS instead of TLS from the first byte.
/// It uses the certificate of the shared fixture, which is already trusted for the test run.
/// </summary>
public sealed class ExtraDovecot : IAsyncDisposable
{
    public const long AdvertisedAppendLimit = 36_700_160;
    public const string StorageQuota = "64M";

    private readonly DovecotFixture _main;
    private Process? _process;
    public string Dir { get; } = Path.Combine(Path.GetTempPath(), "mailbridge-dovecot-extra-" + Guid.NewGuid().ToString("N")[..8]);
    public int ImapPort { get; private set; }
    public int Pop3StartTlsPort { get; private set; }

    private ExtraDovecot(DovecotFixture main) => _main = main;

    public MailEndpoint Imap => new("localhost", ImapPort, TransportSecurity.Tls, 30) { CheckRevocation = false };
    public MailEndpoint Pop3StartTls => new("localhost", Pop3StartTlsPort, TransportSecurity.StartTlsRequired, 30) { CheckRevocation = false };

    public static async Task<ExtraDovecot> StartAsync(DovecotFixture main)
    {
        var extra = new ExtraDovecot(main);
        try { await extra.RunAsync(); }
        catch { await extra.DisposeAsync(); throw; }
        return extra;
    }

    private static int FreePort()
    {
        var l = new TcpListener(System.Net.IPAddress.Loopback, 0);
        l.Start();
        var p = ((System.Net.IPEndPoint)l.LocalEndpoint).Port;
        l.Stop();
        return p;
    }

    private static string GroupOf(string user)
    {
        try
        {
            using var p = Process.Start(new ProcessStartInfo("id", "-gn " + user) { RedirectStandardOutput = true, UseShellExecute = false })!;
            var g = p.StandardOutput.ReadToEnd().Trim();
            p.WaitForExit();
            return g.Length > 0 ? g : user;
        }
        catch { return user; }
    }

    private static void Run(string file, string args)
    {
        using var p = Process.Start(new ProcessStartInfo(file, args) { UseShellExecute = false, RedirectStandardError = true });
        p!.WaitForExit();
    }

    private async Task RunAsync()
    {
        var dovecot = DovecotFixture.FindDovecot() ?? throw new InvalidOperationException("Dovecot is not installed.");
        Directory.CreateDirectory(Path.Combine(Dir, "mail"));
        ImapPort = FreePort();
        Pop3StartTlsPort = FreePort();

        // Same arrangement as the shared fixture: as root, Dovecot's own service accounts and an unprivileged mail owner.
        var root = Environment.UserName == "root";
        var user = root ? "dovecot" : Environment.UserName;
        var loginUser = root ? "dovenull" : Environment.UserName;
        var mailUser = root ? "mail" : Environment.UserName;
        if (root)
        {
            Run("chown", $"-R mail:mail {Dir}/mail");
            Run("chmod", $"755 {Dir}");
        }
        File.WriteAllText(Path.Combine(Dir, "dovecot.conf"), $$"""
            base_dir = {{Dir}}/run
            state_dir = {{Dir}}/state
            instance_name = mailbridge-extra-{{Path.GetFileName(Dir)}}
            log_path = {{Dir}}/dovecot.log
            protocols = imap pop3
            listen = 127.0.0.1
            ssl = required
            ssl_cert = <{{_main.Dir}}/server.crt
            ssl_key = <{{_main.Dir}}/server.key
            ssl_min_protocol = TLSv1.2
            disable_plaintext_auth = yes
            auth_mechanisms = plain login
            default_internal_user = {{user}}
            default_login_user = {{loginUser}}
            default_internal_group = {{GroupOf(user)}}
            mail_location = maildir:~/Maildir
            mail_privileged_group =
            first_valid_uid = 0
            first_valid_gid = 0
            mail_max_userip_connections = 100
            pop3_uidl_format = %08Xu%08Xv
            mail_plugins = quota
            imap_capability = +APPENDLIMIT={{AdvertisedAppendLimit}}
            passdb {
              driver = static
              args = password={{DovecotFixture.Password}}
            }
            userdb {
              driver = static
              args = uid={{mailUser}} gid={{GroupOf(mailUser)}} home={{Dir}}/mail/%u
            }
            protocol imap {
              mail_plugins = $mail_plugins imap_quota
            }
            plugin {
              quota = maildir:User quota
              quota_rule = *:storage={{StorageQuota}}
            }
            service imap-login {
              chroot =
              inet_listener imap {
                port = 0
              }
              inet_listener imaps {
                port = {{ImapPort}}
                ssl = yes
              }
            }
            service pop3-login {
              chroot =
              inet_listener pop3 {
                port = {{Pop3StartTlsPort}}
              }
              inet_listener pop3s {
                port = 0
              }
            }
            service anvil {
              chroot =
            }
            namespace inbox {
              inbox = yes
              separator = /
            }
            """);

        _process = Process.Start(new ProcessStartInfo(dovecot, $"-F -c {Dir}/dovecot.conf") { RedirectStandardError = true, RedirectStandardOutput = true, UseShellExecute = false });
        var deadline = DateTime.UtcNow.AddSeconds(15);
        while (DateTime.UtcNow < deadline)
        {
            if (_process is { HasExited: true }) break;
            try
            {
                using var c = new TcpClient();
                await c.ConnectAsync("127.0.0.1", ImapPort);
                return;
            }
            catch (SocketException) { await Task.Delay(200); }
        }
        var log = File.Exists(Path.Combine(Dir, "dovecot.log")) ? File.ReadAllText(Path.Combine(Dir, "dovecot.log")) : "";
        var err = _process is { HasExited: true } ? await _process.StandardError.ReadToEndAsync() : "";
        throw new InvalidOperationException($"The second Dovecot did not start: {err} {log}");
    }

    public IMailAuthenticator Auth(string user) => new PasswordAuthenticator(user, () => DovecotFixture.Password);

    public async Task<ImapClient> UserClientAsync(string user)
    {
        var client = new ImapClient { CheckCertificateRevocation = false };
        await client.ConnectAsync("localhost", ImapPort, MailKit.Security.SecureSocketOptions.SslOnConnect);
        await client.AuthenticateAsync(user, DovecotFixture.Password);
        return client;
    }

    public ValueTask DisposeAsync()
    {
        try { if (_process is { HasExited: false }) { _process.Kill(true); _process.WaitForExit(5000); } } catch { /* already gone */ }
        _process?.Dispose();
        try { Directory.Delete(Dir, true); } catch { /* best effort */ }
        return ValueTask.CompletedTask;
    }
}
