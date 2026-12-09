using MailBridge.Core;

namespace MailBridge.Auth;

/// <summary>
/// The Entra app registration MailBridge signs in with. It is a public client: there is no client secret
/// anywhere in the product. The client id is supplied at installation (see docs/entra-setup.md) and can be
/// overridden per Windows user, per mailbox and per source account for customers who insist on their own
/// single-tenant registration.
/// </summary>
public sealed record EntraOptions
{
    /// <summary>Delegated scope for IMAP (destination mailboxes, and IMAP sources hosted by Microsoft 365). See docs/entra-setup.md for the reference.</summary>
    public const string ImapScope = "https://outlook.office.com/IMAP.AccessAsUser.All";
    /// <summary>Delegated scope for POP3 sources hosted by Microsoft 365.</summary>
    public const string PopScope = "https://outlook.office.com/POP.AccessAsUser.All";
    public const string AppOnlyScope = "https://outlook.office365.com/.default";

    /// <summary>Application (client) id of the registration. Empty until configured.</summary>
    public string ClientId { get; init; } = "";
    /// <summary>Use the Windows account broker (WAM). Falls back to the system browser on loopback when false or unavailable.</summary>
    public bool UseBroker { get; init; } = true;

    public const string NoClientIdMessage =
        "No Entra application (client) id is configured. Install with Install-MailBridge.ps1 -EntraClientId <guid>, or enter it under Settings → Microsoft 365 sign-in. See docs/entra-setup.md.";

    public static string ClientIdFor(TargetMailbox mailbox, EntraOptions options) => Checked(mailbox.Setting("clientId", options.ClientId));

    public static string ClientIdFor(SourceAccount account, EntraOptions options) => Checked(account.Setting(SourceAuth.ClientIdSetting, options.ClientId));

    private static string Checked(string id) => Guid.TryParse(id, out _) ? id : throw new AuthenticationRequiredException(NoClientIdMessage);

    /// <summary>Authority tenant segment: the tenant when known, otherwise any work or school tenant.</summary>
    public static string TenantSegment(string tenantId) => Guid.TryParse(tenantId, out _) ? tenantId : "organizations";
}

/// <summary>
/// How an IMAP or POP3 source account signs in. <c>auth = password</c> (the default) uses the stored password;
/// <c>auth = microsoft-oauth</c> uses a Microsoft sign-in, for mailboxes hosted by Microsoft 365. OAuth of other
/// providers (Google and so on) is not implemented.
/// </summary>
public static class SourceAuth
{
    public const string Setting = "auth";
    public const string Password = "password";
    public const string MicrosoftOAuth = "microsoft-oauth";

    /// <summary>Expected Entra tenant (a GUID). Set by the engineer in advance or by the first completed sign-in.</summary>
    public const string TenantSetting = "tenantId";
    /// <summary>User principal name of the identity that signed in. Set only by a completed sign-in.</summary>
    public const string IdentitySetting = "identity";
    /// <summary>MSAL's account identifier, used to find the cached account. Not a secret; left out of configuration exports.</summary>
    public const string HomeAccountSetting = "homeAccountId";
    public const string ClientIdSetting = "clientId";

    public static string Mode(SourceAccount account) => account.Setting(Setting, Password).Trim().ToLowerInvariant();

    public static bool IsMicrosoftOAuth(SourceAccount account) => Mode(account) == MicrosoftOAuth;

    /// <summary>The one delegated scope a source of this kind needs. Only IMAP and POP3 sources can use OAuth.</summary>
    public static string ScopeFor(SourceKind kind) => kind switch
    {
        SourceKind.Imap => EntraOptions.ImapScope,
        SourceKind.Pop3 => EntraOptions.PopScope,
        _ => throw new ArgumentException($"{kind} sources do not sign in with Microsoft OAuth."),
    };
}
