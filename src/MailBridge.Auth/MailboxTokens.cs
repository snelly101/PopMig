using MailBridge.Core;

namespace MailBridge.Auth;

/// <summary>What the identity platform returned. The access token itself is never logged or persisted by MailBridge.</summary>
public sealed record TokenResult(string AccessToken, string TenantId, string Username, DateTimeOffset ExpiresOn, string? HomeAccountId);

/// <summary>Obtains tokens without showing any user interface. Throws <see cref="AuthenticationRequiredException"/> when interaction is needed.</summary>
public interface ITokenAcquirer
{
    Task<TokenResult> AcquireSilentAsync(TargetMailbox mailbox, CancellationToken ct);
}

/// <summary>The same for an IMAP or POP3 source hosted by Microsoft 365 (<see cref="SourceAuth.MicrosoftOAuth"/>).</summary>
public interface ISourceTokenAcquirer
{
    Task<TokenResult> AcquireSilentAsync(SourceAccount account, CancellationToken ct);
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

    /// <summary>
    /// The tenant check is never skipped: a mailbox without a tenant id is bound to nothing and gets no token.
    /// For delegated sign-in the identity check is not skipped either.
    /// </summary>
    public static void Validate(TargetMailbox mailbox, TokenResult token)
    {
        if (!Guid.TryParse(mailbox.TenantId, out var expected))
            throw new AuthenticationRequiredException(
                $"'{mailbox.Name}' has no tenant id (a GUID), so a sign-in cannot be checked against it. Open the mailbox, sign in again or enter the tenant id, and save.");
        if (!Guid.TryParse(token.TenantId, out var actual) || actual != expected)
            throw new AuthenticationRequiredException(
                $"The sign-in for '{mailbox.Name}' belongs to a different Microsoft 365 tenant than the one this mailbox was set up with. Sign in again with an account from the expected tenant.");
        // App-only (certificate) tokens carry no user name; the tenant binding above is the check that applies.
        if (mailbox.AuthMode == TargetAuthMode.Delegated)
        {
            if (mailbox.SignedInIdentity.Length == 0)
                throw new AuthenticationRequiredException($"'{mailbox.Name}' has no signed-in identity recorded. Open the mailbox and sign in.");
            if (!string.Equals(mailbox.SignedInIdentity, token.Username, StringComparison.OrdinalIgnoreCase))
                throw new AuthenticationRequiredException(
                    $"'{mailbox.Name}' is set up to sign in as {mailbox.SignedInIdentity}, but the available sign-in is for a different account. Sign in again as {mailbox.SignedInIdentity}.");
        }
        if (token.ExpiresOn <= DateTimeOffset.UtcNow)
            throw new AuthenticationRequiredException($"The sign-in for '{mailbox.Name}' has expired. Sign in again.");
    }
}

/// <summary>
/// The same binding for source accounts that sign in with Microsoft OAuth: the token must come from the tenant
/// and the identity recorded when the engineer signed in for this account. An account that was never signed in
/// is bound to nothing and gets no token at all.
/// </summary>
public sealed class SourceTokenProvider(ISourceTokenAcquirer acquirer)
{
    public async Task<string> AccessTokenAsync(SourceAccount account, CancellationToken ct)
    {
        RequireBound(account);
        var token = await acquirer.AcquireSilentAsync(account, ct);
        Validate(account, token);
        return token.AccessToken;
    }

    public static void RequireBound(SourceAccount account)
    {
        if (!Guid.TryParse(account.Setting(SourceAuth.TenantSetting), out _) || account.Setting(SourceAuth.IdentitySetting).Length == 0)
            throw new AuthenticationRequiredException($"Nobody has signed in to Microsoft 365 for the source account '{account.Name}' yet. Open Source Accounts and sign in.");
    }

    public static void Validate(SourceAccount account, TokenResult token)
    {
        RequireBound(account);
        var expected = Guid.Parse(account.Setting(SourceAuth.TenantSetting));
        if (!Guid.TryParse(token.TenantId, out var actual) || actual != expected)
            throw new AuthenticationRequiredException(
                $"The sign-in for the source account '{account.Name}' belongs to a different Microsoft 365 tenant than the one it was set up with. Sign in again with an account from the expected tenant.");
        var identity = account.Setting(SourceAuth.IdentitySetting);
        if (!string.Equals(identity, token.Username, StringComparison.OrdinalIgnoreCase))
            throw new AuthenticationRequiredException(
                $"The source account '{account.Name}' is set up to sign in as {identity}, but the available sign-in is for a different account. Sign in again as {identity}.");
        if (token.ExpiresOn <= DateTimeOffset.UtcNow)
            throw new AuthenticationRequiredException($"The sign-in for the source account '{account.Name}' has expired. Sign in again.");
    }
}
