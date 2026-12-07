using MailBridge.Core;

namespace MailBridge.Auth;

/// <summary>
/// The Entra app registration MailBridge signs in with. It is a public client: there is no client secret
/// anywhere in the product. The client id is supplied at installation (see docs/entra-setup.md) and can be
/// overridden per mailbox for customers who insist on their own single-tenant registration.
/// </summary>
public sealed record EntraOptions
{
    public const string ImapScope = "https://outlook.office.com/IMAP.AccessAsUser.All";
    public const string AppOnlyScope = "https://outlook.office365.com/.default";

    /// <summary>Application (client) id of the registration. Empty until configured.</summary>
    public string ClientId { get; init; } = "";
    /// <summary>Use the Windows account broker (WAM). Falls back to the system browser on loopback when false or unavailable.</summary>
    public bool UseBroker { get; init; } = true;

    public static string ClientIdFor(TargetMailbox mailbox, EntraOptions options)
    {
        var id = mailbox.Setting("clientId", options.ClientId);
        if (!Guid.TryParse(id, out _))
            throw new AuthenticationRequiredException(
                "No Entra application (client) id is configured. Enter it under Settings → Microsoft 365 sign-in, or install with ENTRA_CLIENT_ID=<guid>. See docs/entra-setup.md.");
        return id;
    }

    /// <summary>Authority tenant segment: the mailbox's tenant when known, otherwise any work or school tenant.</summary>
    public static string TenantSegment(string tenantId) => Guid.TryParse(tenantId, out _) ? tenantId : "organizations";
}
