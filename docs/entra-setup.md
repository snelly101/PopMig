# Microsoft Entra set-up

MailBridge signs in to Microsoft 365 by itself; it does not use Outlook's sign-in and needs no Outlook
profile for the destination mailbox. It needs one Entra app registration (a *public client*: there is no
secret) and IMAP enabled on the destination mailboxes.

> Not yet validated live. These steps follow Microsoft's documentation as recorded in
> [compatibility.md](compatibility.md) §1, §4 and §5. Items that Microsoft does not document, and that
> therefore must be confirmed in a test tenant, are marked **(confirm)**.

## 1. Register the application

Entra admin centre → **App registrations** → **New registration**.

| Setting | Value |
|---|---|
| Name | SnelsonServer MailBridge |
| Supported account types | *Accounts in any organisational directory* if one registration (owned by the MSP) serves many customers; *This organisational directory only* for a registration inside one customer tenant |
| Redirect URI | add under **Authentication → Add a platform → Mobile and desktop applications**: `http://localhost` and `ms-appx-web://microsoft.aad.brokerplugin/<application (client) ID>` |
| Allow public client flows | No (not needed for interactive sign-in) |
| Certificates & secrets | none |

Note the **Application (client) ID**. It is not a secret.

## 2. API permission

**API permissions → Add a permission → APIs my organisation uses → Office 365 Exchange Online →
Delegated permissions → `IMAP.AccessAsUser.All`**.

MailBridge requests exactly `https://outlook.office.com/IMAP.AccessAsUser.All` (plus the refresh token
that MSAL asks for). It requests no Graph mail permissions, no SMTP and no EWS.

Consent: where users are allowed to consent to applications, each user consents at first sign-in. Where
user consent is restricted (common), an administrator grants tenant-wide consent once: **Enterprise
applications → SnelsonServer MailBridge → Permissions → Grant admin consent**, or from the app
registration's **API permissions** page in a single-tenant set-up. **(confirm)** whether the delegated
permission requires admin consent in your tenant's policy.

## 3. Give MailBridge the client ID

Any one of:

- at deployment: `Install-MailBridge.ps1 -InstallerPath … -EntraClientId <guid>` (writes
  `HKLM\SOFTWARE\SnelsonServer\MailBridge\EntraClientId` for all users of the computer);
- by hand: create that registry value (string), or put `{"entraClientId":"<guid>"}` in
  `%ProgramData%\SnelsonServer\MailBridge\config.json`;
- per mailbox: when a customer insists on their own registration, enter the client ID on that mailbox in
  **Microsoft 365 Accounts**.

## 4. Exchange Online prerequisites

| Requirement | How to check or set |
|---|---|
| IMAP enabled for the mailbox | `Get-CASMailbox <mailbox> \| fl ImapEnabled`; `Set-CASMailbox <mailbox> -ImapEnabled $true` |
| Shared mailbox: the signing-in user has access | `Add-MailboxPermission <shared> -User <delegate> -AccessRights FullAccess` **(confirm** that Full Access is what IMAP login needs; Microsoft does not state it for the delegated case) |
| Conditional Access allows the sign-in from the device | A policy that requires a compliant device, a location or an approved client app applies to MailBridge like any other desktop app |
| Message size | Exchange Online's default limit applies to APPEND (see compatibility.md §2.2); larger messages are reported as permanent item failures, not retried for ever |

Basic authentication is not used and cannot be: Exchange Online no longer accepts it.

## 5. Sign in

In MailBridge: **Microsoft 365 Accounts → Add**, type the address of the mailbox that should receive the
mail, then **Sign in**. For a shared mailbox, type the shared mailbox's address and sign in as the
delegate. MailBridge records the tenant and the identity that signed in; afterwards a token from any other
tenant or account is refused before a connection is made.

Sign-in uses the Windows account broker when available, otherwise the system browser with a redirect to
`http://localhost`. Tokens are cached under `%LocalAppData%\SnelsonServer\MailBridge\identity`, encrypted
with DPAPI for the Windows user. **Sign out** removes the cached account.

## 6. Optional: certificate (app-only) sign-in

For unattended set-ups where no user can sign in. This grants the application access to mailboxes without
a user, so it needs deliberate administrative steps (compatibility.md §1.4):

1. Add the **application** permission *Office 365 Exchange Online → `IMAP.AccessAsApp`* and grant admin
   consent.
2. Upload the **public** certificate to the app registration. The private key stays in the Windows
   certificate store of the computer (`CurrentUser\My` or `LocalMachine\My`); MailBridge never copies it.
3. Register the service principal in Exchange Online and grant it the mailbox:
   `New-ServicePrincipal -AppId <app id> -ObjectId <enterprise application object id>` then
   `Add-MailboxPermission -Identity <mailbox> -User <service principal id> -AccessRights FullAccess`.
4. In MailBridge choose **Certificate** for the mailbox, and enter the tenant ID and certificate thumbprint.

MailBridge requests `https://outlook.office365.com/.default` for this mode. **(confirm)**: MailKit's
guide uses `https://ps.outlook.com/.default` for IMAP; which of the two the IMAP endpoint accepts must be
tested.

## Common sign-in errors

| Message contains | Meaning |
|---|---|
| AADSTS65001 | Consent has not been granted in this tenant |
| AADSTS50105, AADSTS90094 | An administrator must approve the app for this user or tenant |
| AADSTS53003 | Blocked by Conditional Access |
| AADSTS50076, AADSTS50079 | Multi-factor authentication required: sign in interactively |
| AADSTS700016 | The client ID is unknown in this tenant (wrong ID, or a single-tenant registration from elsewhere) |
| AADSTS50011, AADSTS500113 | Redirect URIs are missing from the registration (step 1) |
| "IMAP … AUTHENTICATE failed" after a successful sign-in | IMAP is disabled for the mailbox, or the signed-in user has no access to that mailbox |
