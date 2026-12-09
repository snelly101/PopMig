using System.Net;
using System.Reflection;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using MailBridge.Auth;
using MailBridge.Connectors.Imap;
using MailBridge.Core;
using MailBridge.Hosting;
using MailKit;
using MailKit.Security;

namespace MailBridge.Host.Tests;

/// <summary>
/// A mail server connection that records what a client presents when it authenticates, and does nothing else.
/// It stands where MailKit's IMAP or POP3 client would be after the TLS connection is open.
/// </summary>
public class RecordingMailService : DispatchProxy
{
    public List<(string User, string Secret, bool OAuth)> Presented { get; } = [];

    public static (IMailService Service, RecordingMailService Record) Create()
    {
        var service = Create<IMailService, RecordingMailService>();
        return (service, (RecordingMailService)(object)service);
    }

    protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
    {
        if (targetMethod?.Name == nameof(IMailService.AuthenticateAsync) && args != null)
        {
            if (args[0] is SaslMechanism sasl) Presented.Add((sasl.Credentials.UserName, sasl.Credentials.Password, sasl is SaslMechanismOAuth2));
            else if (args.OfType<ICredentials>().FirstOrDefault() is NetworkCredential credential) Presented.Add((credential.UserName, credential.Password, false));
            else if (args.Length >= 2 && args[0] is string user && args[1] is string password) Presented.Add((user, password, false));
            else if (args.Length >= 3 && args[1] is string user2 && args[2] is string password2) Presented.Add((user2, password2, false));
            return Task.CompletedTask;
        }
        var type = targetMethod?.ReturnType;
        if (type == null || type == typeof(void)) return null;
        if (type == typeof(Task)) return Task.CompletedTask;
        return type.IsValueType ? Activator.CreateInstance(type) : null;
    }
}

public class SourceOAuthTests
{
    private const string Mailbox = "shared@old.example", Identity = "alice@old.example";

    private static SourceAccount Account(SourceKind kind = SourceKind.Imap, string host = "outlook.office365.com", bool bound = true, Action<Dictionary<string, string>>? change = null)
    {
        var settings = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["host"] = host, ["auth"] = SourceAuth.MicrosoftOAuth, ["user"] = Mailbox };
        if (bound) { settings[SourceAuth.TenantSetting] = HostFixture.Tenant; settings[SourceAuth.IdentitySetting] = Identity; settings[SourceAuth.HomeAccountSetting] = "home-1"; }
        change?.Invoke(settings);
        return new SourceAccount { Id = "o365", Name = "Old tenant mailbox", Kind = kind, Address = Mailbox, Settings = settings };
    }

    private static (SourceFactory Factory, FakeTokens Tokens, MemorySecretStore Secrets) Factory()
    {
        var tokens = new FakeTokens();
        var secrets = new MemorySecretStore();
        return (new SourceFactory(secrets, Path.GetTempPath(), new SourceTokenProvider(tokens)).WithNetworkConnectors(), tokens, secrets);
    }

    [Theory]
    [InlineData(SourceKind.Imap)]
    [InlineData(SourceKind.Pop3)]
    public async Task A_microsoft_hosted_source_presents_a_token_of_its_bound_identity_for_the_mailbox_it_reads(SourceKind kind)
    {
        var (factory, tokens, _) = Factory();
        tokens.Next = FakeTokens.Token("Alice@OLD.example", value: "token-for-the-source");
        var account = Account(kind);
        var (service, record) = RecordingMailService.Create();

        await factory.AuthenticatorFor(account).AuthenticateAsync(service, CancellationToken.None);

        // XOAUTH2 with the mailbox as SASL user (a shared mailbox here) and the signed-in identity's token.
        Assert.Equal((Mailbox, "token-for-the-source", true), Assert.Single(record.Presented));
        Assert.Equal(1, tokens.Calls);
        Assert.IsAssignableFrom<ISourceConnector>(factory.Create(account));          // and the real connector is built with it
    }

    [Fact]
    public void Each_protocol_asks_for_its_own_delegated_scope()
    {
        Assert.Equal("https://outlook.office.com/IMAP.AccessAsUser.All", SourceAuth.ScopeFor(SourceKind.Imap));
        Assert.Equal("https://outlook.office.com/POP.AccessAsUser.All", SourceAuth.ScopeFor(SourceKind.Pop3));
        Assert.Equal(EntraOptions.ImapScope, SourceAuth.ScopeFor(SourceKind.Imap));  // the destination uses the same IMAP scope
        Assert.Throws<ArgumentException>(() => SourceAuth.ScopeFor(SourceKind.Pst));
    }

    [Fact]
    public async Task An_account_nobody_signed_in_for_gets_no_token_and_needs_authentication()
    {
        var (factory, tokens, _) = Factory();
        tokens.Next = FakeTokens.Token(Identity);
        var (service, record) = RecordingMailService.Create();
        var ex = await Assert.ThrowsAsync<AuthenticationRequiredException>(() => factory.AuthenticatorFor(Account(bound: false)).AuthenticateAsync(service, CancellationToken.None));
        Assert.Contains("sign in", ex.Message);
        Assert.Equal(0, tokens.Calls);                                               // not even asked
        Assert.Empty(record.Presented);

        // A tenant entered in advance is not a sign-in either.
        var expectedOnly = Account(bound: false, change: s => s[SourceAuth.TenantSetting] = HostFixture.Tenant);
        await Assert.ThrowsAsync<AuthenticationRequiredException>(() => factory.AuthenticatorFor(expectedOnly).AuthenticateAsync(service, CancellationToken.None));
        Assert.Equal(0, tokens.Calls);
    }

    [Fact]
    public async Task A_token_of_another_tenant_another_identity_or_an_expired_one_never_reaches_the_server()
    {
        var (factory, tokens, _) = Factory();
        var (service, record) = RecordingMailService.Create();
        var auth = factory.AuthenticatorFor(Account());

        tokens.Next = FakeTokens.Token(Identity, HostFixture.OtherTenant);
        Assert.Contains("different Microsoft 365 tenant", (await Assert.ThrowsAsync<AuthenticationRequiredException>(() => auth.AuthenticateAsync(service, CancellationToken.None))).Message);
        tokens.Next = FakeTokens.Token("mallory@old.example");
        Assert.Contains("different account", (await Assert.ThrowsAsync<AuthenticationRequiredException>(() => auth.AuthenticateAsync(service, CancellationToken.None))).Message);
        tokens.Next = FakeTokens.Token(Identity) with { ExpiresOn = DateTimeOffset.UtcNow.AddMinutes(-1) };
        Assert.Contains("expired", (await Assert.ThrowsAsync<AuthenticationRequiredException>(() => auth.AuthenticateAsync(service, CancellationToken.None))).Message);
        tokens.Next = FakeTokens.Token(Identity, "not-a-tenant");
        await Assert.ThrowsAsync<AuthenticationRequiredException>(() => auth.AuthenticateAsync(service, CancellationToken.None));

        Assert.Empty(record.Presented);
        Assert.Equal(4, tokens.Calls);
    }

    [Fact]
    public async Task When_renewal_needs_a_person_the_account_asks_for_authentication_and_recovers_after_sign_in()
    {
        var (factory, tokens, _) = Factory();
        var (service, record) = RecordingMailService.Create();
        var auth = factory.AuthenticatorFor(Account());

        tokens.Throw = new AuthenticationRequiredException("Microsoft 365 needs 'alice@old.example' to sign in again.");
        var ex = await Assert.ThrowsAsync<AuthenticationRequiredException>(() => auth.AuthenticateAsync(service, CancellationToken.None));
        Assert.Equal(ErrorClass.Auth, ErrorClass.Classify(ex));                      // what the engine shows as "authentication required"
        Assert.Empty(record.Presented);

        // Silent renewal works again once the engineer has signed in: nothing else has to change.
        tokens.Throw = null;
        tokens.Next = FakeTokens.Token(Identity, value: "renewed");
        await auth.AuthenticateAsync(service, CancellationToken.None);
        tokens.Next = FakeTokens.Token(Identity, value: "renewed-again");
        await auth.AuthenticateAsync(service, CancellationToken.None);
        Assert.Equal(["renewed", "renewed-again"], record.Presented.Select(p => p.Secret));

        // A sign-in service that is merely unreachable is an outage, not a request to sign in.
        tokens.Throw = new ProviderUnavailableException("The Microsoft sign-in service could not be reached.");
        Assert.Equal(ErrorClass.Unavailable, ErrorClass.Classify(await Assert.ThrowsAsync<ProviderUnavailableException>(() => auth.AuthenticateAsync(service, CancellationToken.None))));
    }

    [Theory]
    [InlineData("imap.gmail.com")]
    [InlineData("mail.old.example")]
    [InlineData("outlook.office365.com.evil.example")]
    [InlineData("evil.example/outlook.office365.com")]
    [InlineData("outlook.office365.com:993@evil.example")]
    [InlineData("")]
    public void A_microsoft_token_is_never_offered_to_another_server(string host)
    {
        var (factory, tokens, _) = Factory();
        tokens.Next = FakeTokens.Token(Identity);
        var account = Account(host: host);
        Assert.NotNull(SourceFactory.SignInSettingsProblem(account));
        var ex = Assert.Throws<ProviderUnavailableException>(() => factory.AuthenticatorFor(account));
        if (host.Length > 0) Assert.Contains("not a Microsoft 365 mail server", ex.Message);
        Assert.Throws<ProviderUnavailableException>(() => factory.Create(account));
        Assert.Equal(0, tokens.Calls);
    }

    [Fact]
    public void Sign_in_settings_are_checked_before_anything_connects()
    {
        Assert.Null(SourceFactory.SignInSettingsProblem(Account()));
        Assert.Null(SourceFactory.SignInSettingsProblem(Account(SourceKind.Pop3, "Outlook.Office365.com", change: s => s["port"] = "995")));
        Assert.Null(SourceFactory.SignInSettingsProblem(Account(host: "outlook.office365.us")));
        Assert.Contains("TLS", SourceFactory.SignInSettingsProblem(Account(change: s => s["security"] = "starttls")));
        Assert.Contains("993", SourceFactory.SignInSettingsProblem(Account(change: s => s["port"] = "143")));
        Assert.Contains("GUID", SourceFactory.SignInSettingsProblem(Account(change: s => s[SourceAuth.TenantSetting] = "contoso")));
        Assert.Contains("GUID", SourceFactory.SignInSettingsProblem(Account(change: s => s[SourceAuth.ClientIdSetting] = "my-app")));
        Assert.Contains("not known", SourceFactory.SignInSettingsProblem(Account(change: s => s["auth"] = "google-oauth")));   // other providers' OAuth is not implemented
        var outlook = new SourceAccount { Id = "o", Name = "o", Kind = SourceKind.Outlook, Settings = { ["auth"] = SourceAuth.MicrosoftOAuth } };
        Assert.Contains("IMAP and POP3", SourceFactory.SignInSettingsProblem(outlook));
    }

    [Fact]
    public async Task Password_sources_are_unchanged_and_may_use_any_server()
    {
        var (factory, tokens, secrets) = Factory();
        var account = new SourceAccount { Id = "pw", Name = "Hosted IMAP", Kind = SourceKind.Imap, Address = "bob@old.example", Settings = { ["host"] = "mail.old.example", ["user"] = "bob" } };
        secrets.Set(SourceFactory.SecretKey("pw"), "correct horse");
        var (service, record) = RecordingMailService.Create();
        await factory.AuthenticatorFor(account).AuthenticateAsync(service, CancellationToken.None);
        Assert.Equal(("bob", "correct horse", false), Assert.Single(record.Presented));
        Assert.Equal(0, tokens.Calls);
        Assert.Null(SourceFactory.SignInSettingsProblem(account));
        Assert.Null(SourceFactory.SignInSettingsProblem(account with { Settings = new(account.Settings, StringComparer.OrdinalIgnoreCase) { ["auth"] = "password" } }));
    }
}

public class DestinationHostTests
{
    private static (ExchangeOnlineFactory Factory, FakeTokens Tokens) Factory(MailEndpoint? endpoint = null)
    {
        var tokens = new FakeTokens { Next = FakeTokens.Token("user@new.example") };
        return (new ExchangeOnlineFactory(new MailboxTokenProvider(tokens), endpoint), tokens);
    }

    private static TargetMailbox WithHost(string? host, string? port = null)
    {
        var mailbox = HostFixture.NewMailbox();
        if (host != null) mailbox.Settings["host"] = host;
        if (port != null) mailbox.Settings["port"] = port;
        return mailbox;
    }

    [Theory]
    [InlineData(null)]                               // default: outlook.office365.com
    [InlineData("outlook.office365.com")]            // worldwide, including GCC
    [InlineData("OUTLOOK.Office365.com")]
    [InlineData("outlook.office365.us")]             // US Government GCC High
    [InlineData("outlook-dod.office365.us")]         // US Government DoD
    [InlineData("webmail.apps.mil")]                 // US Government DoD
    [InlineData("partner.outlook.cn")]               // operated by 21Vianet
    public async Task The_documented_microsoft_365_imap_hosts_are_accepted(string? host)
    {
        var (factory, _) = Factory();
        var mailbox = WithHost(host, "993");
        factory.Validate(mailbox);
        await using var destination = factory.Create(mailbox);
        Assert.NotNull(destination);
    }

    [Theory]
    [InlineData("imap.gmail.com")]
    [InlineData("localhost")]
    [InlineData("127.0.0.1")]
    [InlineData("outlook.office365.com.attacker.example")]
    [InlineData("attacker.example#outlook.office365.com")]
    [InlineData("outlook.office365.com.")]
    [InlineData("smtp.office365.com")]
    [InlineData("xoutlook.office365.com")]
    public void Any_other_destination_host_is_refused_when_saving_and_when_connecting_and_never_sees_a_token(string host)
    {
        var (factory, tokens) = Factory();
        var mailbox = WithHost(host);
        Assert.Contains("not a Microsoft 365 mail server", Assert.Throws<ArgumentException>(() => factory.Validate(mailbox)).Message);
        var ex = Assert.Throws<ProviderUnavailableException>(() => factory.Create(mailbox));      // a database edited by hand gets no further
        Assert.Equal(ErrorClass.Unavailable, ErrorClass.Classify(ex));
        Assert.Equal(0, tokens.Calls);

        // A server injected through the constructor (how tests reach a local IMAP server) does not open the setting up.
        var (injected, _) = Factory(new MailEndpoint("127.0.0.1", 10993, TransportSecurity.Tls));
        Assert.Throws<ArgumentException>(() => injected.Validate(mailbox));
        Assert.Throws<ProviderUnavailableException>(() => injected.Create(mailbox));
    }

    [Fact]
    public async Task Only_port_993_and_only_a_tenant_that_is_a_guid()
    {
        var (factory, _) = Factory();
        Assert.Contains("993", Assert.Throws<ArgumentException>(() => factory.Validate(WithHost(null, "143"))).Message);
        Assert.Contains("GUID", Assert.Throws<ArgumentException>(() => factory.Validate(HostFixture.NewMailbox(tenant: ""))).Message);
        Assert.Contains("GUID", Assert.Throws<ArgumentException>(() => factory.Validate(HostFixture.NewMailbox(tenant: "contoso.onmicrosoft.com"))).Message);
        Assert.Contains("thumbprint", Assert.Throws<ArgumentException>(() => factory.Validate(HostFixture.NewMailbox() with { AuthMode = TargetAuthMode.Certificate })).Message);

        // With a server injected by a test, a mailbox with ordinary settings is created against that server.
        var (injected, _) = Factory(new MailEndpoint("127.0.0.1", 10993, TransportSecurity.Tls));
        await using var destination = injected.Create(HostFixture.NewMailbox());
        Assert.NotNull(destination);
    }
}

public class TokenBindingTests
{
    private static readonly TargetMailbox Shared = HostFixture.NewMailbox(address: "sales@new.example", identity: "alice@new.example");

    [Fact]
    public void The_tenant_check_is_never_skipped()
    {
        var token = FakeTokens.Token("alice@new.example");
        MailboxTokenProvider.Validate(Shared, token);
        MailboxTokenProvider.Validate(Shared with { TenantId = "{" + HostFixture.Tenant.ToUpperInvariant() + "}" }, token);   // the same GUID written differently

        foreach (var tenant in new[] { "", " ", "organizations", "contoso.onmicrosoft.com" })
        {
            var ex = Assert.Throws<AuthenticationRequiredException>(() => MailboxTokenProvider.Validate(Shared with { TenantId = tenant }, token));
            Assert.Contains("tenant id", ex.Message);
        }
        Assert.Throws<AuthenticationRequiredException>(() => MailboxTokenProvider.Validate(Shared, token with { TenantId = HostFixture.OtherTenant }));
        Assert.Throws<AuthenticationRequiredException>(() => MailboxTokenProvider.Validate(Shared, token with { TenantId = "" }));
    }

    [Fact]
    public void A_delegated_mailbox_without_a_recorded_identity_gets_no_token_and_certificate_mode_is_bound_by_tenant()
    {
        var token = FakeTokens.Token("alice@new.example");
        Assert.Throws<AuthenticationRequiredException>(() => MailboxTokenProvider.Validate(Shared with { SignedInIdentity = "" }, token));
        var appOnly = Shared with { AuthMode = TargetAuthMode.Certificate, SignedInIdentity = "" };
        MailboxTokenProvider.Validate(appOnly, token with { Username = "" });
        Assert.Throws<AuthenticationRequiredException>(() => MailboxTokenProvider.Validate(appOnly, token with { Username = "", TenantId = HostFixture.OtherTenant }));
    }

    [Fact]
    public async Task A_refused_token_is_never_handed_to_the_connection()
    {
        var tokens = new FakeTokens { Next = FakeTokens.Token("mallory@new.example") };
        var provider = new MailboxTokenProvider(tokens);
        await Assert.ThrowsAsync<AuthenticationRequiredException>(() => provider.AccessTokenAsync(Shared, CancellationToken.None));
        tokens.Next = FakeTokens.Token("alice@new.example", value: "good");
        Assert.Equal("good", await provider.AccessTokenAsync(Shared, CancellationToken.None));
    }
}

public class CertificateKeyTests
{
    [Fact]
    public void A_certificate_with_an_exportable_private_key_is_refused_and_an_undetermined_one_is_not()
    {
        var ex = Assert.Throws<AuthenticationRequiredException>(() => MicrosoftIdentity.RefuseExportableKey(true, "Finance", "00112233445566778899AABBCCDDEEFF00112233"));
        Assert.Contains("exportable private key", ex.Message);
        Assert.Contains("entra-setup.md", ex.Message);
        Assert.Contains("112233", ex.Message);                        // the end of the thumbprint, to find the certificate
        Assert.DoesNotContain("00112233445566778899", ex.Message);    // never the whole thumbprint
        MicrosoftIdentity.RefuseExportableKey(false, "Finance", "00112233");
        MicrosoftIdentity.RefuseExportableKey(null, "Finance", "00112233");   // Windows does not say: accepted
    }

    [Fact]
    public void Exportability_cannot_be_determined_without_a_private_key()
    {
        using var rsa = RSA.Create(2048);
        var request = new CertificateRequest("CN=MailBridge test", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        using var withKey = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));
        using var publicOnly = X509CertificateLoader.LoadCertificate(withKey.Export(X509ContentType.Cert));
        Assert.Null(MicrosoftIdentity.PrivateKeyExportable(publicOnly));
        if (!OperatingSystem.IsWindows()) Assert.Null(MicrosoftIdentity.PrivateKeyExportable(withKey));   // only Windows key storage reports it
    }
}
