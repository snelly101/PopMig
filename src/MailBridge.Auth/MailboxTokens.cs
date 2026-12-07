using MailBridge.Core;

namespace MailBridge.Auth;

/// <summary>What the identity platform returned. The access token itself is never logged or persisted by MailBridge.</summary>
public sealed record TokenResult(string AccessToken, string TenantId, string Username, DateTimeOffset ExpiresOn, string? HomeAccountId);

/// <summary>Obtains tokens without showing any user interface. Throws <see cref="AuthenticationRequiredException"/> when interaction is needed.</summary>
public interface ITokenAcquirer
{
    Task<TokenResult> AcquireSilentAsync(TargetMailbox mailbox, CancellationToken ct);
}

/// <summary>
/// Binds every token to the mailbox it was configured for. A token from another tenant or another signed-in
/// identity is refused before it gets anywhere near a connection, so mail can never be written with the wrong
/// account because of a stale cache or a mistaken sign-in.
/// </summary>
public sealed class MailboxTokenProvider(ITokenAcquirer acquirer)
{
    public async Task<string> AccessTokenAsync(TargetMailbox mailbox, CancellationToken ct)
    {
        var token = await acquirer.AcquireSilentAsync(mailbox, ct);
        Validate(mailbox, token);
        return token.AccessToken;
    }

    public static void Validate(TargetMailbox mailbox, TokenResult token)
    {
        if (mailbox.TenantId.Length > 0 && !string.Equals(mailbox.TenantId, token.TenantId, StringComparison.OrdinalIgnoreCase))
            throw new AuthenticationRequiredException(
                $"The sign-in for '{mailbox.Name}' belongs to a different Microsoft 365 tenant than the one this mailbox was set up with. Sign in again with an account from the expected tenant.");
        // App-only (certificate) tokens carry no user name; the tenant binding above is the check that applies.
        if (mailbox.AuthMode == TargetAuthMode.Delegated && mailbox.SignedInIdentity.Length > 0 &&
            !string.Equals(mailbox.SignedInIdentity, token.Username, StringComparison.OrdinalIgnoreCase))
            throw new AuthenticationRequiredException(
                $"'{mailbox.Name}' is set up to sign in as {mailbox.SignedInIdentity}, but the available sign-in is for a different account. Sign in again as {mailbox.SignedInIdentity}.");
        if (token.ExpiresOn <= DateTimeOffset.UtcNow)
            throw new AuthenticationRequiredException($"The sign-in for '{mailbox.Name}' has expired. Sign in again.");
    }
}
