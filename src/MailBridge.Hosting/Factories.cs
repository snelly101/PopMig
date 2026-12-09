using MailBridge.Auth;
using MailBridge.Connectors.Imap;
using MailBridge.Core;
using MailBridge.ExchangeOnline;
using MailBridge.Ipc;

namespace MailBridge.Hosting;

/// <summary>Finds stores or accounts of one kind on this computer (Outlook profiles' data files, for example).</summary>
public interface ISourceDiscovery
{
    SourceKind Kind { get; }
    Task<IReadOnlyList<DiscoveredSource>> DiscoverAsync(CancellationToken ct);
}

/// <summary>
/// The only mail servers a Microsoft sign-in token is ever presented to. They are the IMAP/POP3 endpoints
/// Microsoft documents for Exchange Online (the references and the date they were checked are in
/// docs/entra-setup.md, section 7). Anything else is refused when an account is saved and again before a
/// connection is opened, so a mistyped or malicious host name can never receive a token.
/// </summary>
public static class MicrosoftMailHosts
{
    /// <summary>Microsoft 365 worldwide, including GCC.</summary>
    public const string Worldwide = "outlook.office365.com";

    public static readonly IReadOnlyList<string> Allowed =
    [
        Worldwide,
        "outlook.office365.us",        // Microsoft 365 US Government GCC High
        "outlook-dod.office365.us",    // Microsoft 365 US Government DoD
        "webmail.apps.mil",            // Microsoft 365 US Government DoD
        "partner.outlook.cn",          // Microsoft 365 operated by 21Vianet
    ];

    public static bool IsAllowed(string host) => Allowed.Contains(host.Trim(), StringComparer.OrdinalIgnoreCase);

    public static string Refusal(string host) =>
        $"'{host}' is not a Microsoft 365 mail server. A Microsoft sign-in is only ever used with {string.Join(", ", Allowed)}.";
}

/// <summary>Creates the real source connectors. Each kind is registered by the host; there are no stand-ins.</summary>
/// <param name="fetchConnections">
/// How many messages may be downloaded from one IMAP account at once (the engine's "connections per source account"
/// setting). Read when a connector is created; the agent recreates IMAP connectors when the setting changes.
/// </param>
public sealed class SourceFactory(ISecretStore secrets, string tempDir, SourceTokenProvider? tokens = null, Func<int>? fetchConnections = null) : ISourceConnectorFactory
{
    private readonly Dictionary<SourceKind, Func<SourceAccount, ISourceConnector>> _creators = new();
    private readonly Dictionary<SourceKind, ISourceDiscovery> _discovery = new();

    public static string SecretKey(string accountId) => "src:" + accountId;

    public SourceFactory WithNetworkConnectors()
    {
        _creators[SourceKind.Imap] = a => new ImapSourceConnector(MailEndpoint.FromSettings(a, 993, 143), AuthenticatorFor(a), tempDir, fetchConnections?.Invoke() ?? 1);
        _creators[SourceKind.Pop3] = a => new Pop3SourceConnector(MailEndpoint.FromSettings(a, 995, 110), AuthenticatorFor(a), tempDir);
        return this;
    }

    public SourceFactory Register(SourceKind kind, Func<SourceAccount, ISourceConnector> create, ISourceDiscovery? discovery = null)
    {
        _creators[kind] = create;
        if (discovery != null) _discovery[kind] = discovery;
        return this;
    }

    /// <summary>
    /// What is wrong with the sign-in settings of an IMAP or POP3 account, or null. Used when the account is
    /// saved and again before every connection.
    /// </summary>
    public static string? SignInSettingsProblem(SourceAccount account)
    {
        var mode = SourceAuth.Mode(account);
        if (mode == SourceAuth.Password) return null;
        if (mode != SourceAuth.MicrosoftOAuth)
            return $"Sign-in method '{account.Setting(SourceAuth.Setting)}' is not known. Use '{SourceAuth.Password}' or '{SourceAuth.MicrosoftOAuth}'.";
        if (account.Kind is not (SourceKind.Imap or SourceKind.Pop3)) return "Only IMAP and POP3 accounts can sign in with Microsoft.";
        var host = account.Setting("host");
        if (!MicrosoftMailHosts.IsAllowed(host)) return MicrosoftMailHosts.Refusal(host) + " Use a password for other servers.";
        var expectedPort = account.Kind == SourceKind.Imap ? "993" : "995";
        var port = account.Setting("port").Trim();
        if (!account.Setting("security", "tls").Equals("tls", StringComparison.OrdinalIgnoreCase) || (port.Length > 0 && port != expectedPort))
            return "Microsoft 365 mail servers are reached with TLS from the first byte (security 'tls'), on port 993 for IMAP and 995 for POP3.";
        if (account.Setting("user", account.Address).Trim().Length == 0) return "Enter the address of the mailbox to read.";
        var tenant = account.Setting(SourceAuth.TenantSetting);
        if (tenant.Length > 0 && !Guid.TryParse(tenant, out _)) return "The tenant id must be a GUID, or empty to accept the tenant of the first sign-in.";
        var clientId = account.Setting(SourceAuth.ClientIdSetting);
        if (clientId.Length > 0 && !Guid.TryParse(clientId, out _)) return "The Entra application (client) id must be a GUID, or empty to use the installation's.";
        return null;
    }

    /// <summary>How this account proves its identity to its server: the stored password, or a Microsoft sign-in bound to its tenant and identity.</summary>
    public IMailAuthenticator AuthenticatorFor(SourceAccount account)
    {
        if (SignInSettingsProblem(account) is { } problem) throw new ProviderUnavailableException($"Source account '{account.Name}': {problem}");
        if (!SourceAuth.IsMicrosoftOAuth(account))
            return new PasswordAuthenticator(account.Setting("user", account.Address), () => secrets.Get(SecretKey(account.Id)));
        if (tokens == null) throw new ProviderUnavailableException("Microsoft sign-in is not available in this installation.");
        // The SASL user selects the mailbox (for a shared mailbox, its own address); the token belongs to the signed-in identity.
        return new OAuthAuthenticator(account.Setting("user", account.Address).Trim(), ct => tokens.AccessTokenAsync(account, ct));
    }

    public bool Supports(SourceKind kind) => _creators.ContainsKey(kind);
    public ISourceDiscovery? Discovery(SourceKind kind) => _discovery.GetValueOrDefault(kind);

    public ISourceConnector Create(SourceAccount account) =>
        _creators.TryGetValue(account.Kind, out var create)
            ? create(account)
            : throw new ProviderUnavailableException($"{account.Kind} sources are not available in this installation.");
}

/// <summary>Optional capability of a destination factory: refuse mailbox settings that this destination can never work with.</summary>
public interface IDestinationSettingsValidator
{
    /// <summary>Throws <see cref="ArgumentException"/> with a message for the engineer when the mailbox cannot be saved as it is.</summary>
    void Validate(TargetMailbox mailbox);
}

/// <summary>
/// The only destination is Exchange Online over IMAP with OAuth. There is no password path here at all, and no
/// dependency on Outlook: the token comes from MailBridge's own sign-in. The server is always one of
/// <see cref="MicrosoftMailHosts.Allowed"/> on port 993.
/// </summary>
/// <param name="tokens">Supplies tokens bound to the mailbox's tenant and identity.</param>
/// <param name="endpoint">
/// A fixed server to connect to instead of the Microsoft host named by the mailbox. It exists for tests against a
/// local IMAP server and is deliberately not reachable from any setting, file or command line: the mailbox's own
/// <c>host</c> setting is still checked against the allow-list.
/// </param>
/// <param name="tempDir">Where messages read back for verification are spooled (delete-on-close files); the agent passes its own spool folder.</param>
public sealed class ExchangeOnlineFactory(MailboxTokenProvider tokens, MailEndpoint? endpoint = null, string? tempDir = null) : IDestinationFactory, IDestinationSettingsValidator
{
    public const string DefaultHost = MicrosoftMailHosts.Worldwide;
    public const int ImapPort = 993;

    private static string HostOf(TargetMailbox mailbox) => mailbox.Setting("host").Trim() is { Length: > 0 } h ? h : DefaultHost;

    public void Validate(TargetMailbox mailbox)
    {
        var host = HostOf(mailbox);
        if (!MicrosoftMailHosts.IsAllowed(host)) throw new ArgumentException(MicrosoftMailHosts.Refusal(host));
        var port = mailbox.Setting("port").Trim();
        if (port.Length > 0 && port != ImapPort.ToString()) throw new ArgumentException($"Microsoft 365 accepts IMAP over TLS on port {ImapPort} only.");
        if (!Guid.TryParse(mailbox.TenantId, out _))
            throw new ArgumentException("The tenant id must be a GUID (Entra admin centre → Overview → Tenant ID). It is recorded by the sign-in; without it a sign-in cannot be checked against the mailbox.");
        var clientId = mailbox.Setting("clientId").Trim();
        if (clientId.Length > 0 && !Guid.TryParse(clientId, out _)) throw new ArgumentException("The Entra application (client) id must be a GUID, or empty to use the installation's.");
        if (mailbox.AuthMode == TargetAuthMode.Certificate && mailbox.Setting("certThumbprint").Replace(" ", "").Length == 0)
            throw new ArgumentException("Certificate sign-in needs the thumbprint of the certificate.");
        var limit = mailbox.Setting("maxMessageBytes").Trim();
        if (limit.Length > 0 && (!long.TryParse(limit, out var bytes) || bytes <= 0)) throw new ArgumentException("maxMessageBytes must be a positive number of bytes.");
    }

    public IDestinationMailbox Create(TargetMailbox mailbox)
    {
        // Checked again here: a database edited by hand or restored from elsewhere must not be able to redirect a token.
        try { Validate(mailbox); }
        catch (ArgumentException ex) { throw new ProviderUnavailableException($"'{mailbox.Name}' cannot be used as it is configured: {ex.Message}", ex); }
        var target = endpoint ?? new MailEndpoint(HostOf(mailbox), ImapPort, TransportSecurity.Tls, 100);
        // The SASL user selects the mailbox (for a shared mailbox, its own address); the token belongs to the signed-in identity.
        var auth = new OAuthAuthenticator(mailbox.MailboxAddress, ct => tokens.AccessTokenAsync(mailbox, ct));
        return new ImapDestination(target, auth, mailbox.MailboxAddress, tempDir);
    }
}
