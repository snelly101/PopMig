using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using MailBridge.Core;
using Microsoft.Identity.Client;
using Microsoft.Identity.Client.Broker;
using Microsoft.Identity.Client.Extensions.Msal;

namespace MailBridge.Auth;

public sealed record SignInResult(string TenantId, string Username, string HomeAccountId);

/// <summary>
/// Microsoft identity for Exchange Online IMAP (and, for sources hosted by Microsoft 365, IMAP or POP3).
/// Independent of Outlook: no Outlook profile, licence or account for the destination is needed. Delegated
/// sign-in uses the Windows broker (WAM) or the system browser with a loopback redirect; tokens are cached per
/// Windows user, encrypted with DPAPI. The optional app-only mode uses a certificate that stays in the Windows
/// certificate store and whose private key must not be exportable.
/// </summary>
public sealed class MicrosoftIdentity : ITokenAcquirer, ISourceTokenAcquirer
{
    private static readonly string[] DelegatedScopes = [EntraOptions.ImapScope];
    private static readonly string[] AppOnlyScopes = [EntraOptions.AppOnlyScope];
    private readonly Func<EntraOptions> _options;
    private readonly string _cacheDirectory;
    private readonly ConcurrentDictionary<string, Task<IPublicClientApplication>> _public = new();
    private readonly ConcurrentDictionary<string, IConfidentialClientApplication> _confidential = new();

    public MicrosoftIdentity(EntraOptions options, string cacheDirectory) : this(() => options, cacheDirectory) { }

    /// <param name="options">Read at every use, so a client id changed in the settings applies without a restart.</param>
    public MicrosoftIdentity(Func<EntraOptions> options, string cacheDirectory)
    {
        _options = options;
        _cacheDirectory = cacheDirectory;
    }

    /// <summary>Window that owns the sign-in dialog. Set by the desktop application; the background agent has none and never prompts.</summary>
    public Func<IntPtr>? ParentWindow { get; set; }

    private Task<IPublicClientApplication> PublicAppAsync(string clientId, string tenantId)
    {
        var broker = _options().UseBroker && OperatingSystem.IsWindows();
        return _public.GetOrAdd(clientId + "|" + tenantId + "|" + broker, _ => BuildAsync(clientId, tenantId, broker));
    }

    private async Task<IPublicClientApplication> BuildAsync(string clientId, string tenantId, bool broker)
    {
        var builder = PublicClientApplicationBuilder.Create(clientId)
            .WithAuthority(AzureCloudInstance.AzurePublic, EntraOptions.TenantSegment(tenantId));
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
            Directory.CreateDirectory(_cacheDirectory);
            var storage = new StorageCreationPropertiesBuilder("identity.cache", _cacheDirectory).Build();
            var helper = await MsalCacheHelper.CreateAsync(storage).ConfigureAwait(false);
            helper.RegisterCache(app.UserTokenCache);
        }
        return app;
    }

    /// <summary>Interactive sign-in for a destination mailbox. Only ever called from the desktop application in response to a user action.</summary>
    public Task<SignInResult> SignInAsync(string clientId, string tenantId, string? loginHint, CancellationToken ct) =>
        SignInAsync(clientId, tenantId, loginHint, DelegatedScopes, ct);

    /// <summary>Interactive sign-in for an IMAP or POP3 source hosted by Microsoft 365; asks for that protocol's scope only.</summary>
    public Task<SignInResult> SignInForSourceAsync(string clientId, string tenantId, string? loginHint, SourceKind kind, CancellationToken ct) =>
        SignInAsync(clientId, tenantId, loginHint, [SourceAuth.ScopeFor(kind)], ct);

    private async Task<SignInResult> SignInAsync(string clientId, string tenantId, string? loginHint, IReadOnlyCollection<string> scopes, CancellationToken ct)
    {
        var app = await PublicAppAsync(clientId, tenantId).ConfigureAwait(false);
        try
        {
            var request = app.AcquireTokenInteractive(scopes).WithPrompt(Prompt.SelectAccount);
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
        var clientId = EntraOptions.ClientIdFor(mailbox, _options());
        if (mailbox.AuthMode == TargetAuthMode.Certificate) return await AppOnlyAsync(mailbox, clientId, ct).ConfigureAwait(false);
        return await DelegatedSilentAsync(clientId, mailbox.TenantId, mailbox.Setting("homeAccountId"), mailbox.SignedInIdentity, DelegatedScopes,
            $"'{mailbox.Name}'", "Open Microsoft 365 Accounts and sign in", ct).ConfigureAwait(false);
    }

    public async Task<TokenResult> AcquireSilentAsync(SourceAccount account, CancellationToken ct)
    {
        var clientId = EntraOptions.ClientIdFor(account, _options());
        return await DelegatedSilentAsync(clientId, account.Setting(SourceAuth.TenantSetting), account.Setting(SourceAuth.HomeAccountSetting),
            account.Setting(SourceAuth.IdentitySetting), [SourceAuth.ScopeFor(account.Kind)],
            $"the source account '{account.Name}'", "Open Source Accounts and sign in", ct).ConfigureAwait(false);
    }

    /// <summary>Silent renewal from the protected cache. Anything that needs a person becomes <see cref="AuthenticationRequiredException"/>.</summary>
    private async Task<TokenResult> DelegatedSilentAsync(string clientId, string tenantId, string homeId, string identity, IReadOnlyCollection<string> scopes,
        string what, string whereToSignIn, CancellationToken ct)
    {
        var app = await PublicAppAsync(clientId, tenantId).ConfigureAwait(false);
        var accounts = await app.GetAccountsAsync().ConfigureAwait(false);
        var account = accounts.FirstOrDefault(a => homeId.Length > 0 && a.HomeAccountId?.Identifier == homeId)
                      ?? accounts.FirstOrDefault(a => identity.Length > 0 && string.Equals(a.Username, identity, StringComparison.OrdinalIgnoreCase));
        if (account == null)
            throw new AuthenticationRequiredException($"Nobody is signed in for {what}. {whereToSignIn}{(identity.Length > 0 ? " as " + identity : "")}.");
        try
        {
            var result = await app.AcquireTokenSilent(scopes, account).ExecuteAsync(ct).ConfigureAwait(false);
            return new TokenResult(result.AccessToken, result.TenantId, result.Account.Username, result.ExpiresOn, result.Account.HomeAccountId?.Identifier);
        }
        catch (MsalUiRequiredException ex)
        {
            // Password change, revoked session, new Conditional Access requirement, MFA due: only the user can fix this.
            throw new AuthenticationRequiredException($"Microsoft 365 needs '{identity}' to sign in again for {what}. {Explain(ex)}", ex);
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
            try { store.Open(OpenFlags.ReadOnly | OpenFlags.OpenExistingOnly); } catch (CryptographicException) { continue; }
            var found = store.Certificates.Find(X509FindType.FindByThumbprint, thumbprint, validOnly: false);
            var cert = found.FirstOrDefault(c => c.HasPrivateKey);
            if (cert == null) continue;
            if (cert.NotAfter <= DateTime.Now) throw new AuthenticationRequiredException($"The certificate for '{mailboxName}' expired on {cert.NotAfter:d}.");
            RefuseExportableKey(PrivateKeyExportable(cert), mailboxName, thumbprint);
            return cert;
        }
        throw new AuthenticationRequiredException($"The certificate for '{mailboxName}' (thumbprint ending {Tail(thumbprint)}) with its private key was not found in the Windows certificate store.");
    }

    /// <summary>
    /// A certificate whose private key can be exported can be copied to another computer together with the
    /// right to read the mailbox. Such a key is refused. <paramref name="exportable"/> is null when Windows
    /// does not say (for example some smart cards); the certificate is then accepted.
    /// </summary>
    public static void RefuseExportableKey(bool? exportable, string mailboxName, string thumbprint)
    {
        if (exportable == true)
            throw new AuthenticationRequiredException(
                $"The certificate for '{mailboxName}' (thumbprint ending {Tail(thumbprint)}) has an exportable private key. Certificate sign-in is only accepted with a key that cannot be " +
                "exported from this computer. Create a new certificate with a non-exportable key, upload its public part to the app registration and enter its thumbprint. See docs/entra-setup.md, section 6.");
    }

    /// <summary>
    /// Whether the certificate's private key may be exported from this computer: true, false, or null when that
    /// cannot be determined (no private key, a key provider that does not report it, or not Windows).
    /// </summary>
    public static bool? PrivateKeyExportable(X509Certificate2 certificate)
    {
        if (!OperatingSystem.IsWindows() || !certificate.HasPrivateKey) return null;
        try
        {
            using AsymmetricAlgorithm? key = (AsymmetricAlgorithm?)certificate.GetRSAPrivateKey() ?? certificate.GetECDsaPrivateKey();
            return key switch
            {
                RSACng rsa => Exportable(rsa.Key),
                ECDsaCng ec => Exportable(ec.Key),
                RSACryptoServiceProvider csp => csp.CspKeyContainerInfo.Exportable,
                _ => null,
            };
        }
        catch (Exception ex) when (ex is CryptographicException or PlatformNotSupportedException or NotSupportedException or InvalidOperationException) { return null; }

        static bool Exportable(CngKey key) => (key.ExportPolicy & (CngExportPolicies.AllowExport | CngExportPolicies.AllowPlaintextExport)) != 0;
    }

    private static string Tail(string s) => s.Length <= 6 ? s : s[^6..];

    public async Task SignOutAsync(TargetMailbox mailbox)
    {
        if (mailbox.AuthMode != TargetAuthMode.Delegated) return;
        await SignOutAsync(EntraOptions.ClientIdFor(mailbox, _options()), mailbox.TenantId, mailbox.Setting("homeAccountId"), mailbox.SignedInIdentity).ConfigureAwait(false);
    }

    public async Task SignOutAsync(SourceAccount account)
    {
        if (!SourceAuth.IsMicrosoftOAuth(account)) return;
        await SignOutAsync(EntraOptions.ClientIdFor(account, _options()), account.Setting(SourceAuth.TenantSetting), account.Setting(SourceAuth.HomeAccountSetting),
            account.Setting(SourceAuth.IdentitySetting)).ConfigureAwait(false);
    }

    private async Task SignOutAsync(string clientId, string tenantId, string homeId, string identity)
    {
        var app = await PublicAppAsync(clientId, tenantId).ConfigureAwait(false);
        foreach (var a in await app.GetAccountsAsync().ConfigureAwait(false))
            if ((homeId.Length > 0 && a.HomeAccountId?.Identifier == homeId) || (identity.Length > 0 && string.Equals(a.Username, identity, StringComparison.OrdinalIgnoreCase)))
                await app.RemoveAsync(a).ConfigureAwait(false);
    }

    /// <summary>
    /// Removes every cached account of the given app registrations (used when the local state is removed).
    /// Returns how many were removed. Invalid client ids are skipped; failures of the sign-in library are not
    /// fatal, because the cache file is deleted afterwards anyway.
    /// </summary>
    public async Task<int> SignOutEverythingAsync(IEnumerable<string> clientIds)
    {
        var removed = 0;
        foreach (var clientId in clientIds.Where(id => Guid.TryParse(id, out _)).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            try
            {
                var app = await PublicAppAsync(clientId, "").ConfigureAwait(false);
                foreach (var a in await app.GetAccountsAsync().ConfigureAwait(false))
                {
                    await app.RemoveAsync(a).ConfigureAwait(false);
                    removed++;
                }
            }
            catch (Exception ex) when (ex is MsalException or IOException or UnauthorizedAccessException or CryptographicException or InvalidOperationException) { }
        }
        return removed;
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
