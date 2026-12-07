using System.Collections.Concurrent;
using System.Security.Cryptography.X509Certificates;
using MailBridge.Core;
using Microsoft.Identity.Client;
using Microsoft.Identity.Client.Broker;
using Microsoft.Identity.Client.Extensions.Msal;

namespace MailBridge.Auth;

public sealed record SignInResult(string TenantId, string Username, string HomeAccountId);

/// <summary>
/// Microsoft identity for Exchange Online IMAP. Independent of Outlook: no Outlook profile, licence or
/// account for the destination is needed. Delegated sign-in uses the Windows broker (WAM) or the system
/// browser with a loopback redirect; tokens are cached per Windows user, encrypted with DPAPI.
/// The optional app-only mode uses a certificate that stays in the Windows certificate store.
/// </summary>
public sealed class MicrosoftIdentity(EntraOptions options, string cacheDirectory) : ITokenAcquirer
{
    private static readonly string[] DelegatedScopes = [EntraOptions.ImapScope];
    private static readonly string[] AppOnlyScopes = [EntraOptions.AppOnlyScope];
    private readonly ConcurrentDictionary<string, Task<IPublicClientApplication>> _public = new();
    private readonly ConcurrentDictionary<string, IConfidentialClientApplication> _confidential = new();

    /// <summary>Window that owns the sign-in dialog. Set by the desktop application; the background agent has none and never prompts.</summary>
    public Func<IntPtr>? ParentWindow { get; set; }

    private Task<IPublicClientApplication> PublicAppAsync(string clientId, string tenantId) =>
        _public.GetOrAdd(clientId + "|" + tenantId, _ => BuildAsync(clientId, tenantId));

    private async Task<IPublicClientApplication> BuildAsync(string clientId, string tenantId)
    {
        var builder = PublicClientApplicationBuilder.Create(clientId)
            .WithAuthority(AzureCloudInstance.AzurePublic, EntraOptions.TenantSegment(tenantId));
        var broker = options.UseBroker && OperatingSystem.IsWindows();
        if (broker)
        {
            builder = builder.WithBroker(new BrokerOptions(BrokerOptions.OperatingSystems.Windows) { Title = "SnelsonServer MailBridge" }).WithDefaultRedirectUri();
            if (ParentWindow != null) builder = builder.WithParentActivityOrWindow(ParentWindow);
        }
        else builder = builder.WithRedirectUri("http://localhost");   // secured loopback, system browser
        var app = builder.Build();

        if (OperatingSystem.IsWindows())
        {
            // DPAPI (current user) encrypted file. On other platforms nothing is persisted: there is no plain-text fallback.
            Directory.CreateDirectory(cacheDirectory);
            var storage = new StorageCreationPropertiesBuilder("identity.cache", cacheDirectory).Build();
            var helper = await MsalCacheHelper.CreateAsync(storage).ConfigureAwait(false);
            helper.RegisterCache(app.UserTokenCache);
        }
        return app;
    }

    /// <summary>Interactive sign-in. Only ever called from the desktop application in response to a user action.</summary>
    public async Task<SignInResult> SignInAsync(string clientId, string tenantId, string? loginHint, CancellationToken ct)
    {
        var app = await PublicAppAsync(clientId, tenantId).ConfigureAwait(false);
        try
        {
            var request = app.AcquireTokenInteractive(DelegatedScopes).WithPrompt(Prompt.SelectAccount);
            if (!string.IsNullOrWhiteSpace(loginHint)) request = request.WithLoginHint(loginHint);
            if (ParentWindow != null) request = request.WithParentActivityOrWindow(ParentWindow());
            var result = await request.ExecuteAsync(ct).ConfigureAwait(false);
            return new SignInResult(result.TenantId, result.Account.Username, result.Account.HomeAccountId.Identifier);
        }
        catch (MsalClientException ex) when (ex.ErrorCode == MsalError.AuthenticationCanceledError)
        {
            throw new OperationCanceledException("Sign-in was cancelled.", ex);
        }
        catch (MsalException ex)
        {
            throw new AuthenticationRequiredException(Explain(ex), ex);
        }
    }

    public async Task<TokenResult> AcquireSilentAsync(TargetMailbox mailbox, CancellationToken ct)
    {
        var clientId = EntraOptions.ClientIdFor(mailbox, options);
        if (mailbox.AuthMode == TargetAuthMode.Certificate) return await AppOnlyAsync(mailbox, clientId, ct).ConfigureAwait(false);

        var app = await PublicAppAsync(clientId, mailbox.TenantId).ConfigureAwait(false);
        var accounts = await app.GetAccountsAsync().ConfigureAwait(false);
        var homeId = mailbox.Setting("homeAccountId");
        var account = accounts.FirstOrDefault(a => homeId.Length > 0 && a.HomeAccountId?.Identifier == homeId)
                      ?? accounts.FirstOrDefault(a => string.Equals(a.Username, mailbox.SignedInIdentity, StringComparison.OrdinalIgnoreCase));
        if (account == null)
            throw new AuthenticationRequiredException($"Nobody is signed in for '{mailbox.Name}'. Open Microsoft 365 Accounts and sign in as {mailbox.SignedInIdentity}.");
        try
        {
            var result = await app.AcquireTokenSilent(DelegatedScopes, account).ExecuteAsync(ct).ConfigureAwait(false);
            return new TokenResult(result.AccessToken, result.TenantId, result.Account.Username, result.ExpiresOn, result.Account.HomeAccountId?.Identifier);
        }
        catch (MsalUiRequiredException ex)
        {
            // Password change, revoked session, new Conditional Access requirement, MFA due: only the user can fix this.
            throw new AuthenticationRequiredException($"Microsoft 365 needs '{mailbox.SignedInIdentity}' to sign in again. {Explain(ex)}", ex);
        }
        catch (MsalServiceException ex) when (ex.StatusCode is 429 or >= 500)
        {
            throw new ProviderUnavailableException($"The Microsoft sign-in service is temporarily unavailable ({ex.StatusCode}).", ex);
        }
        catch (MsalException ex) when (ex is not MsalUiRequiredException)
        {
            if (ex.InnerException is HttpRequestException or System.Net.Sockets.SocketException || ex.ErrorCode == "request_timeout")
                throw new ProviderUnavailableException("The Microsoft sign-in service could not be reached.", ex);
            throw new AuthenticationRequiredException(Explain(ex), ex);
        }
    }

    private async Task<TokenResult> AppOnlyAsync(TargetMailbox mailbox, string clientId, CancellationToken ct)
    {
        if (!Guid.TryParse(mailbox.TenantId, out _))
            throw new AuthenticationRequiredException($"'{mailbox.Name}' uses certificate sign-in, which needs the tenant id (a GUID).");
        var thumbprint = mailbox.Setting("certThumbprint").Replace(" ", "");
        var app = _confidential.GetOrAdd(clientId + "|" + mailbox.TenantId + "|" + thumbprint, _ =>
            ConfidentialClientApplicationBuilder.Create(clientId)
                .WithAuthority(AzureCloudInstance.AzurePublic, mailbox.TenantId)
                .WithCertificate(FindCertificate(thumbprint, mailbox.Name))
                .Build());
        try
        {
            var result = await app.AcquireTokenForClient(AppOnlyScopes).ExecuteAsync(ct).ConfigureAwait(false);
            return new TokenResult(result.AccessToken, result.TenantId ?? mailbox.TenantId, "", result.ExpiresOn, null);
        }
        catch (MsalServiceException ex) when (ex.StatusCode is 429 or >= 500)
        {
            throw new ProviderUnavailableException($"The Microsoft sign-in service is temporarily unavailable ({ex.StatusCode}).", ex);
        }
        catch (MsalException ex)
        {
            throw new AuthenticationRequiredException($"Certificate sign-in for '{mailbox.Name}' was refused. {Explain(ex)}", ex);
        }
    }

    /// <summary>The private key never leaves the Windows certificate store and is never copied into MailBridge files.</summary>
    private static X509Certificate2 FindCertificate(string thumbprint, string mailboxName)
    {
        if (thumbprint.Length == 0) throw new AuthenticationRequiredException($"'{mailboxName}' uses certificate sign-in but no certificate thumbprint is configured.");
        foreach (var location in new[] { StoreLocation.CurrentUser, StoreLocation.LocalMachine })
        {
            using var store = new X509Store(StoreName.My, location);
            try { store.Open(OpenFlags.ReadOnly | OpenFlags.OpenExistingOnly); } catch (System.Security.Cryptography.CryptographicException) { continue; }
            var found = store.Certificates.Find(X509FindType.FindByThumbprint, thumbprint, validOnly: false);
            var cert = found.FirstOrDefault(c => c.HasPrivateKey);
            if (cert == null) continue;
            if (cert.NotAfter <= DateTime.Now) throw new AuthenticationRequiredException($"The certificate for '{mailboxName}' expired on {cert.NotAfter:d}.");
            return cert;
        }
        throw new AuthenticationRequiredException($"The certificate for '{mailboxName}' (thumbprint ending {Tail(thumbprint)}) with its private key was not found in the Windows certificate store.");
    }

    private static string Tail(string s) => s.Length <= 6 ? s : s[^6..];

    public async Task SignOutAsync(TargetMailbox mailbox)
    {
        if (mailbox.AuthMode != TargetAuthMode.Delegated) return;
        var app = await PublicAppAsync(EntraOptions.ClientIdFor(mailbox, options), mailbox.TenantId).ConfigureAwait(false);
        foreach (var a in await app.GetAccountsAsync().ConfigureAwait(false))
            if (a.HomeAccountId?.Identifier == mailbox.Setting("homeAccountId") || string.Equals(a.Username, mailbox.SignedInIdentity, StringComparison.OrdinalIgnoreCase))
                await app.RemoveAsync(a).ConfigureAwait(false);
    }

    /// <summary>Plain-language explanation of the commonest Entra failures. Never contains tokens.</summary>
    public static string Explain(MsalException ex)
    {
        var text = ex.Message;
        string? hint = null;
        if (text.Contains("AADSTS65001")) hint = "Consent has not been granted for MailBridge in this tenant. An administrator must grant consent (docs/entra-setup.md).";
        else if (text.Contains("AADSTS50105") || text.Contains("AADSTS90094") || text.Contains("AADSTS90093")) hint = "An administrator must approve MailBridge for this user or tenant.";
        else if (text.Contains("AADSTS53003") || text.Contains("AADSTS53000") || text.Contains("AADSTS53001")) hint = "A Conditional Access policy blocked the sign-in (device compliance, location or app restrictions).";
        else if (text.Contains("AADSTS50076") || text.Contains("AADSTS50079") || text.Contains("AADSTS50158")) hint = "Multi-factor authentication is required; sign in interactively.";
        else if (text.Contains("AADSTS700016")) hint = "The Entra application (client) id is not known in this tenant. Check the client id and that the registration is multi-tenant or exists in this tenant.";
        else if (text.Contains("AADSTS50020") || text.Contains("AADSTS90072")) hint = "This account does not belong to the tenant being signed in to.";
        else if (text.Contains("AADSTS50173") || text.Contains("AADSTS700082") || text.Contains("AADSTS50078")) hint = "The saved sign-in has expired or was revoked (for example after a password change).";
        else if (text.Contains("AADSTS7000218") || text.Contains("AADSTS500113") || text.Contains("AADSTS50011")) hint = "The app registration's redirect URIs are incomplete. Add http://localhost and the WAM broker URI (docs/entra-setup.md).";
        var code = string.IsNullOrEmpty(ex.ErrorCode) ? "" : $" [{ex.ErrorCode}]";
        var firstLine = text.Split('\n')[0].Trim();
        if (firstLine.Length > 240) firstLine = firstLine[..240];
        return hint != null ? $"{hint}{code}" : $"{firstLine}{code}";
    }
}
