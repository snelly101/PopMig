using System.Diagnostics;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using MailBridge.Connectors.Imap;
using MailKit.Net.Imap;

namespace MailBridge.IntegrationTests;

/// <summary>
/// Starts a private Dovecot (real IMAP4rev1 + POP3 server with UIDPLUS, MOVE, IDLE, SPECIAL-USE) on loopback with
/// TLS from a throw-away certificate authority that is trusted only for the duration of the test run.
/// These tests prove protocol behaviour against a genuine server. They are NOT Exchange Online and never claim to be.
/// </summary>
public sealed class DovecotFixture : IAsyncLifetime
{
    public const string Password = "integration-test-only";
    private Process? _process;
    private X509Certificate2? _ca;
    public string Dir { get; } = Path.Combine(Path.GetTempPath(), "mailbridge-dovecot-" + Guid.NewGuid().ToString("N")[..8]);
    public int ImapPort { get; private set; }
    public int Pop3Port { get; private set; }
    /// <summary>Second IMAP listener would need another instance; instead a second Dovecot hides UIDPLUS and MOVE.</summary>
    public bool Available { get; private set; }
    public string? UnavailableReason { get; private set; }

    public static string? FindDovecot() => new[] { "/usr/sbin/dovecot", "/usr/local/sbin/dovecot", "/usr/bin/dovecot" }.FirstOrDefault(File.Exists);

    private static int FreePort()
    {
        var l = new TcpListener(System.Net.IPAddress.Loopback, 0);
        l.Start();
        var p = ((System.Net.IPEndPoint)l.LocalEndpoint).Port;
        l.Stop();
        return p;
    }

    public async Task InitializeAsync()
    {
        var dovecot = FindDovecot();
        if (dovecot == null) { UnavailableReason = "Dovecot is not installed (apt-get install dovecot-imapd dovecot-pop3d)."; return; }
        if (!OperatingSystem.IsLinux()) { UnavailableReason = "The Dovecot fixture only runs on Linux."; return; }
        Directory.CreateDirectory(Dir);
        Directory.CreateDirectory(Path.Combine(Dir, "mail"));
        ImapPort = FreePort();
        Pop3Port = FreePort();

        // Throw-away CA and server certificate for "localhost". Validation in the product stays fully on.
        using var caKey = RSA.Create(2048);
        // A name of its own for every run: two runs on one machine at the same time each trust only their own authority,
        // and a server certificate is never matched to the other run's authority by name.
        var caReq = new CertificateRequest($"CN=MailBridge Test CA {Guid.NewGuid():N}", caKey, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        caReq.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, false, 0, true));
        caReq.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.KeyCertSign | X509KeyUsageFlags.CrlSign, true));
        caReq.CertificateExtensions.Add(new X509SubjectKeyIdentifierExtension(caReq.PublicKey, false));
        using var caWithKey = caReq.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(30));
        using var key = RSA.Create(2048);
        var req = new CertificateRequest("CN=localhost", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        var san = new SubjectAlternativeNameBuilder();
        san.AddDnsName("localhost");
        req.CertificateExtensions.Add(san.Build());
        req.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, true));
        req.CertificateExtensions.Add(X509AuthorityKeyIdentifierExtension.CreateFromCertificate(caWithKey, includeKeyIdentifier: true, includeIssuerAndSerial: false));
        req.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature | X509KeyUsageFlags.KeyEncipherment, true));
        req.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension([new Oid("1.3.6.1.5.5.7.3.1")], false));
        using var cert = req.Create(caWithKey, DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(29), RandomNumberGenerator.GetBytes(8));
        File.WriteAllText(Path.Combine(Dir, "server.crt"), cert.ExportCertificatePem() + "\n" + caWithKey.ExportCertificatePem() + "\n");
        File.WriteAllText(Path.Combine(Dir, "server.key"), key.ExportPkcs8PrivateKeyPem());
        _ca = X509CertificateLoader.LoadCertificate(caWithKey.Export(X509ContentType.Cert));
        using (var store = new X509Store(StoreName.Root, StoreLocation.CurrentUser))
        {
            store.Open(OpenFlags.ReadWrite);
            store.Add(_ca);
        }

        // Dovecot refuses to run login processes as root. As root, use its packaged service accounts and an
        // unprivileged mail owner; as an ordinary developer, run everything as that user.
        var root = Environment.UserName == "root";
        var user = root ? "dovecot" : Environment.UserName;
        var loginUser = root ? "dovenull" : Environment.UserName;
        var mailUser = root ? "mail" : Environment.UserName;
        if (root)
        {
            Run("chown", $"-R mail:mail {Dir}/mail");
            Run("chmod", $"755 {Dir}");
            Run("chmod", $"644 {Dir}/server.crt");
            Run("chmod", $"600 {Dir}/server.key");
        }
        File.WriteAllText(Path.Combine(Dir, "dovecot.conf"), $$"""
            base_dir = {{Dir}}/run
            state_dir = {{Dir}}/state
            log_path = {{Dir}}/dovecot.log
            protocols = imap pop3
            listen = 127.0.0.1
            ssl = required
            ssl_cert = <{{Dir}}/server.crt
            ssl_key = <{{Dir}}/server.key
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
            passdb {
              driver = static
              args = password={{Password}}
            }
            userdb {
              driver = static
              args = uid={{mailUser}} gid={{GroupOf(mailUser)}} home={{Dir}}/mail/%u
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
                port = 0
              }
              inet_listener pop3s {
                port = {{Pop3Port}}
                ssl = yes
              }
            }
            service anvil {
              chroot =
            }
            namespace inbox {
              inbox = yes
              separator = /
              mailbox "Sent Items" {
                special_use = \Sent
                auto = create
              }
              mailbox "Deleted Items" {
                special_use = \Trash
                auto = create
              }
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
                Available = true;
                return;
            }
            catch (SocketException) { await Task.Delay(200); }
        }
        var log = File.Exists(Path.Combine(Dir, "dovecot.log")) ? File.ReadAllText(Path.Combine(Dir, "dovecot.log")) : "";
        var err = _process is { HasExited: true } ? await _process.StandardError.ReadToEndAsync() : "";
        UnavailableReason = $"Dovecot did not start: {err} {log}";
    }

    private static void Run(string file, string args)
    {
        using var p = Process.Start(new ProcessStartInfo(file, args) { UseShellExecute = false, RedirectStandardError = true });
        p!.WaitForExit();
    }

    private static string GroupOf(string user)
    {
        try
        {
            var p = Process.Start(new ProcessStartInfo("id", "-gn " + user) { RedirectStandardOutput = true, UseShellExecute = false })!;
            var g = p.StandardOutput.ReadToEnd().Trim();
            p.WaitForExit();
            return g.Length > 0 ? g : user;
        }
        catch { return user; }
    }

    public MailEndpoint Imap => new("localhost", ImapPort, TransportSecurity.Tls, 30) { CheckRevocation = false };
    public MailEndpoint Pop3 => new("localhost", Pop3Port, TransportSecurity.Tls, 30) { CheckRevocation = false };
    public IMailAuthenticator Auth(string user) => new PasswordAuthenticator(user, () => Password);

    /// <summary>A plain MailKit client that plays "the user's own mail program" acting on a mailbox.</summary>
    public async Task<ImapClient> UserClientAsync(string user)
    {
        var client = new ImapClient { CheckCertificateRevocation = false };
        await client.ConnectAsync("localhost", ImapPort, MailKit.Security.SecureSocketOptions.SslOnConnect);
        await client.AuthenticateAsync(user, Password);
        return client;
    }

    public static string NewUser(string prefix) => $"{prefix}-{Guid.NewGuid():N}"[..(prefix.Length + 9)] + "@test.example";

    public Task DisposeAsync()
    {
        try { if (_process is { HasExited: false }) { _process.Kill(true); _process.WaitForExit(5000); } } catch { /* already gone */ }
        if (_ca != null)
        {
            try
            {
                using var store = new X509Store(StoreName.Root, StoreLocation.CurrentUser);
                store.Open(OpenFlags.ReadWrite);
                store.Remove(_ca);
            }
            catch { /* best effort */ }
            _ca.Dispose();
        }
        try { Directory.Delete(Dir, true); } catch { /* best effort */ }
        return Task.CompletedTask;
    }
}

[CollectionDefinition("dovecot")]
public class DovecotCollection : ICollectionFixture<DovecotFixture>;

/// <summary>Runs only where a Dovecot binary exists; otherwise the test is reported as skipped with the reason.</summary>
public sealed class DovecotFactAttribute : FactAttribute
{
    public DovecotFactAttribute()
    {
        if (DovecotFixture.FindDovecot() == null || !OperatingSystem.IsLinux())
            Skip = "Requires a local Dovecot on Linux (apt-get install dovecot-imapd dovecot-pop3d).";
    }
}
