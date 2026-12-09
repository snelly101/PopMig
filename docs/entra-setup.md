# Microsoft Entra set-up

MailBridge signs in to Microsoft 365 by itself; it does not use Outlook's sign-in and needs no Outlook
profile for the destination mailbox. It needs one Entra app registration (a *public client*: there is no
secret) and IMAP enabled on the destination mailboxes.

> Not yet validated live. These steps follow Microsoft's documentation as recorded in
> [compatibility.md](compatibility.md) §1, §4 and §5 and in the references at the end of this document.
> Items that Microsoft does not document, and that therefore must be confirmed in a test tenant, are
> marked **(confirm)**.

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

## 2. API permissions

**API permissions → Add a permission → APIs my organisation uses → Office 365 Exchange Online →
Delegated permissions**:

| Permission | Needed for | Scope MailBridge requests |
|---|---|---|
| `IMAP.AccessAsUser.All` | every destination mailbox; an IMAP **source** hosted by Microsoft 365 (section 8) | `https://outlook.office.com/IMAP.AccessAsUser.All` |
| `POP.AccessAsUser.All` | only if a POP3 **source** hosted by Microsoft 365 is used (section 8) | `https://outlook.office.com/POP.AccessAsUser.All` |

MailBridge requests exactly one of these per sign-in, the one the connection needs (plus the refresh
token that MSAL asks for). It requests no Graph mail permissions, no SMTP and no EWS. The scope names
were checked against reference [R1] on 2026-12-09.

Consent: where users are allowed to consent to applications, each user consents at first sign-in. Where
user consent is restricted (common), an administrator grants tenant-wide consent once: **Enterprise
applications → SnelsonServer MailBridge → Permissions → Grant admin consent**, or from the app
registration's **API permissions** page in a single-tenant set-up. **(confirm)** whether the delegated
permission requires admin consent in your tenant's policy.

## 3. Give MailBridge the client ID

Any one of:

- at deployment: `Install-MailBridge.ps1 -InstallerPath … -EntraClientId <guid>` writes
  `HKLM\SOFTWARE\SnelsonServer\MailBridge\EntraClientId` for all users of the computer. The script
  records it also when the package is already installed, so it can be run again just to set or change
  the ID;
- by hand or by policy: create that registry value (a string holding the GUID; 64-bit registry view);
- per Windows user: a user-wide override through the agent API `signin.set` (stored in that user's
  migration state; the change is audited). The **Settings** page of the application also offers a client
  ID override; at the time of writing it stores it on each of the user's mailboxes instead;
- per mailbox or per source account: when a customer insists on their own registration, enter the client
  ID on that account.

The most specific one wins: account, then user, then computer. The MSI itself takes no client ID (it has
no such property), and there is no machine-wide configuration file: the registry value is the only
machine-wide place, because every user can read it and only administrators can change it.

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
mail and the tenant ID (a GUID; **Entra admin centre → Overview → Tenant ID**), then **Sign in**. For a
shared mailbox, type the shared mailbox's address and sign in as the delegate.

MailBridge records the tenant and the identity that signed in. From then on:

- a token from any other tenant or any other account is refused before a connection is made; the tenant
  check is never skipped;
- the tenant, the identity and the sign-in mode of an existing mailbox cannot be changed by an ordinary
  save. Changing them is a deliberate act that the application asks about and that is written to the
  audit trail (`target.identity-change`);
- a mailbox cannot be saved without a tenant ID in GUID form.

Sign-in uses the Windows account broker when available, otherwise the system browser with a redirect to
`http://localhost`. Tokens are cached under `%LocalAppData%\SnelsonServer\MailBridge\identity`, encrypted
with DPAPI for the Windows user. **Sign out** removes the cached account.

## 6. Optional: certificate (app-only) sign-in

For unattended set-ups where no user can sign in. This grants the application access to mailboxes without
a user, so it needs deliberate administrative steps (compatibility.md §1.4):

1. Add the **application** permission *Office 365 Exchange Online → `IMAP.AccessAsApp`* and grant admin
   consent.
2. Create the certificate **with a private key that cannot be exported** (below) and upload its
   **public** part to the app registration. The private key stays in the Windows certificate store of the
   computer (`CurrentUser\My` or `LocalMachine\My`); MailBridge never copies it.
3. Register the service principal in Exchange Online and grant it the mailbox:
   `New-ServicePrincipal -AppId <app id> -ObjectId <enterprise application object id>` then
   `Add-MailboxPermission -Identity <mailbox> -User <service principal id> -AccessRights FullAccess`.
4. In MailBridge choose **Certificate** for the mailbox, and enter the tenant ID and certificate thumbprint.

MailBridge requests `https://outlook.office365.com/.default` for this mode. **(confirm)**: MailKit's
guide uses `https://ps.outlook.com/.default` for IMAP; which of the two the IMAP endpoint accepts must be
tested.

### The private key must not be exportable

Whoever holds the certificate *and* its private key can read and write the mailbox from any computer.
MailBridge therefore refuses a certificate whose private key Windows reports as exportable ("… has an
exportable private key"). Where Windows does not say (some smart cards and hardware tokens) the
certificate is accepted.

To create a suitable certificate on the computer that will run MailBridge, as the Windows user who runs
it **(confirm: these commands were written from the cmdlet's documentation and not run here)**:

```powershell
$certificate = New-SelfSignedCertificate -Subject 'CN=SnelsonServer MailBridge' `
    -CertStoreLocation 'Cert:\CurrentUser\My' -KeyExportPolicy NonExportable `
    -KeyAlgorithm RSA -KeyLength 2048 -HashAlgorithm SHA256 -KeyUsage DigitalSignature `
    -NotAfter (Get-Date).AddYears(1)
Export-Certificate -Cert $certificate -FilePath .\MailBridge-public.cer   # the public part, for upload
$certificate.Thumbprint
```

`-KeyExportPolicy NonExportable` is the point: without it the cmdlet creates an exportable key. Adding
`-Provider 'Microsoft Platform Crypto Provider'` keeps the key in the computer's TPM, where it cannot be
exported at all. Do not create the certificate elsewhere and import it from a `.pfx` file: a key that
arrived in a file exists in that file. A certificate issued by your own certificate authority is equally
acceptable if its template marks the private key as not exportable.

When the certificate expires or the computer is replaced, create a new one the same way and upload its
public part; nothing has to be moved.

## 7. Which servers MailBridge will talk to

A Microsoft access token is only ever presented to a known Exchange Online mail server. Both when an
account is saved and again when a connection is opened, the host must be one of:

| Host | Service | Source, as read on 2026-12-09 |
|---|---|---|
| `outlook.office365.com` | Microsoft 365 worldwide (including GCC); IMAP 993, POP3 995 | [R2]; worldwide endpoint list [R3] |
| `outlook.office365.us` | Microsoft 365 US Government GCC High | [R4] |
| `outlook-dod.office365.us`, `webmail.apps.mil` | Microsoft 365 US Government DoD | [R5] |
| `partner.outlook.cn` | Microsoft 365 operated by 21Vianet | [R6], [R7] |

Anything else is refused with "… is not a Microsoft 365 mail server". For a destination mailbox the
port must be 993; implicit TLS is always used and the server certificate is always validated.

**National clouds are listed but not usable yet.** The host list accepts them so that the rule does
not have to change later, but MailBridge signs in against the worldwide Microsoft Entra authority
only. Mailboxes in GCC High, DoD or 21Vianet therefore cannot be signed in to with this release.

## 8. Sources hosted by Microsoft 365 (IMAP or POP3 with Microsoft sign-in)

For a source mailbox that is itself in Microsoft 365 (for example a move between two tenants) a
password cannot be used, because Exchange Online no longer accepts basic authentication. Such a source
signs in with Microsoft instead.

> **Status.** Implemented in the agent: the connection, the binding to tenant and identity, silent
> renewal and the *authentication required* state, tested with a stand-in for Microsoft's sign-in
> service. It has not been run against a live tenant. The source form of the desktop application does
> not offer the choice yet; until it does, the account setting below has to be made through the agent
> API (`sources.save`, then an interactive sign-in recorded with `sources.signedIn`).

1. Add the source as **IMAP** or **POP3** with host `outlook.office365.com`, security `tls`, port 993
   (IMAP) or 995 (POP3), and the account setting `auth` = `microsoft-oauth`.
   Other hosts, STARTTLS and other ports are refused for this mode; see section 7.
2. The app registration needs the matching delegated permission from section 2, consented in the
   **source** tenant, and IMAP or POP must be enabled for the source mailbox
   (`Set-CASMailbox <mailbox> -ImapEnabled $true` or `-PopEnabled $true`).
3. **Sign in** on the account. MailBridge asks for the one permission that protocol needs, then binds the
   account to the tenant and the identity that signed in. If a tenant ID was entered beforehand, a
   sign-in from any other tenant is refused.
4. For a shared mailbox, enter the shared mailbox's address as the account's user and sign in as a user
   who has Full Access to it [R1].

Afterwards tokens are renewed silently. When that stops being possible (password changed, consent
withdrawn, Conditional Access) the account shows **authentication required** and waits; it does not
retry with stale credentials. The source is still only ever read.

Not covered:

- **Other providers' OAuth** (Google Workspace, Gmail, Yahoo and others) is not implemented. Those
  sources need a password or an app password, where the provider still offers one.
- **Personal Microsoft accounts** (outlook.com, hotmail.com) have not been tested and are not expected
  to work with this set-up: the sign-in is made against work or school tenants.
- Password sources are unchanged: nothing in this section applies to them.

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
| "… is not a Microsoft 365 mail server" | The host of the account is not in the list in section 7 |
| "… has an exportable private key" | Certificate sign-in with a key that could be copied; see section 6 |
| "No Entra application (client) id is configured" | Section 3 |

## References

Read on 2026-12-09. Where a page shows its own date, it is given.

- **[R1]** Microsoft Learn, *Authenticate an IMAP, POP or SMTP connection using OAuth* (page dated
  2025-10-17): <https://learn.microsoft.com/en-us/exchange/client-developer/legacy-protocols/how-to-authenticate-an-imap-pop-smtp-application-by-using-oauth>.
  Scope strings for IMAP and POP, SASL XOAUTH2, and the user name to give for a shared mailbox.
- **[R2]** Microsoft Learn, *POP3 and IMAP4 in Exchange Online* (page dated 2026-12-04):
  <https://learn.microsoft.com/en-us/exchange/clients-and-mobile-in-exchange-online/pop3-and-imap4/pop3-and-imap4>.
  Server name `outlook.office365.com`, ports 993 and 995.
- **[R3]** Microsoft Learn, *Microsoft 365 URLs and IP address ranges* (worldwide; last updated
  2026-10-30): <https://learn.microsoft.com/en-us/microsoft-365/enterprise/urls-and-ip-address-ranges>.
- **[R4]** Microsoft Learn, *Microsoft 365 U.S. Government GCC High endpoints* (last updated 2026-07-01):
  <https://learn.microsoft.com/en-us/microsoft-365/enterprise/microsoft-365-u-s-government-gcc-high-endpoints>.
  `outlook.office365.us` with the mail ports 143, 25, 587, 993 and 995.
- **[R5]** Microsoft Learn, *Microsoft 365 U.S. Government DoD endpoints* (last updated 2026-09-02):
  <https://learn.microsoft.com/en-us/microsoft-365/enterprise/microsoft-365-u-s-government-dod-endpoints>.
  `outlook-dod.office365.us` and `webmail.apps.mil`.
- **[R6]** Microsoft Support, *Settings for POP and IMAP access for Microsoft 365 operated by 21Vianet*
  (no date shown):
  <https://support.microsoft.com/en-US/Office/settings-for-pop-and-imap-access-for-microsoft-365-operated-by-21vianet>.
  IMAP server `partner.outlook.cn`, port 993.
- **[R7]** Microsoft Learn, *URLs and IP address ranges for Microsoft 365 operated by 21Vianet* (last
  updated 2026-07-31):
  <https://learn.microsoft.com/en-us/microsoft-365/enterprise/urls-and-ip-address-ranges-21vianet>.
