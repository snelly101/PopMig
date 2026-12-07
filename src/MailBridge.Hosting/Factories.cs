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

/// <summary>Creates the real source connectors. Each kind is registered by the host; there are no stand-ins.</summary>
public sealed class SourceFactory(ISecretStore secrets, string tempDir) : ISourceConnectorFactory
{
    private readonly Dictionary<SourceKind, Func<SourceAccount, ISourceConnector>> _creators = new();
    private readonly Dictionary<SourceKind, ISourceDiscovery> _discovery = new();

    public static string SecretKey(string accountId) => "src:" + accountId;

    public SourceFactory WithNetworkConnectors()
    {
        _creators[SourceKind.Imap] = a => new ImapSourceConnector(MailEndpoint.FromSettings(a, 993, 143), Password(a), tempDir);
        _creators[SourceKind.Pop3] = a => new Pop3SourceConnector(MailEndpoint.FromSettings(a, 995, 110), Password(a), tempDir);
        return this;
    }

    public SourceFactory Register(SourceKind kind, Func<SourceAccount, ISourceConnector> create, ISourceDiscovery? discovery = null)
    {
        _creators[kind] = create;
        if (discovery != null) _discovery[kind] = discovery;
        return this;
    }

    private IMailAuthenticator Password(SourceAccount a) =>
        new PasswordAuthenticator(a.Setting("user", a.Address), () => secrets.Get(SecretKey(a.Id)));

    public bool Supports(SourceKind kind) => _creators.ContainsKey(kind);
    public ISourceDiscovery? Discovery(SourceKind kind) => _discovery.GetValueOrDefault(kind);

    public ISourceConnector Create(SourceAccount account) =>
        _creators.TryGetValue(account.Kind, out var create)
            ? create(account)
            : throw new ProviderUnavailableException($"{account.Kind} sources are not available in this installation.");
}

/// <summary>
/// The only destination is Exchange Online over IMAP with OAuth. There is no password path here at all, and no
/// dependency on Outlook: the token comes from MailBridge's own sign-in.
/// </summary>
public sealed class ExchangeOnlineFactory(MailboxTokenProvider tokens) : IDestinationFactory
{
    public const string DefaultHost = "outlook.office365.com";

    public IDestinationMailbox Create(TargetMailbox mailbox)
    {
        var host = mailbox.Setting("host", DefaultHost);
        var port = int.TryParse(mailbox.Setting("port"), out var p) ? p : 993;
        var endpoint = new MailEndpoint(host, port, TransportSecurity.Tls, 100);
        // The SASL user selects the mailbox (for a shared mailbox, its own address); the token belongs to the signed-in identity.
        var auth = new OAuthAuthenticator(mailbox.MailboxAddress, ct => tokens.AccessTokenAsync(mailbox, ct));
        return new ImapDestination(endpoint, auth, mailbox.MailboxAddress);
    }
}
