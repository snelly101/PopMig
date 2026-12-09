# Permissions matrix

Every permission MailBridge needs, why, and what it deliberately does not need.

> **Validation status.** Nothing has been validated on Windows, with Outlook or against Exchange
> Online. The Windows, Outlook, Entra and Exchange Online rows describe what the code requests
> and what Microsoft documents ([compatibility.md](compatibility.md)); whether those permissions
> are sufficient in a real tenant is **not verified**. Rows marked *unverified* say so
> explicitly.

## 1. Summary

| Area | Needed | Not needed |
| --- | --- | --- |
| Windows | Standard user at run time. Administrator or SYSTEM only to install, upgrade or uninstall the MSI. | No service, no scheduled task, no driver, no run-time elevation. |
| Outlook | Read access through the object model of the user's own running Classic Outlook. | No add-in, no profile change, no starting or automating Outlook's send/receive, no write access. |
| Source IMAP / POP3 | The mailbox's own credentials; read-only use. | No delete, flag or move rights are used. |
| Microsoft Entra | Delegated `IMAP.AccessAsUser.All` (Office 365 Exchange Online); `POP.AccessAsUser.All` only if a POP3 source is itself hosted by Microsoft 365. | No Microsoft Graph mail permissions, no EWS, no SMTP, no directory permissions, no client secret. |
| Exchange Online | IMAP enabled on the target mailbox; for a shared mailbox, access for the signed-in user. | No Exchange admin role for the migrating user, no impersonation, no mailbox-import role. |
| Network | Outbound TLS to the source server, Microsoft sign-in and `outlook.office365.com:993`. | No inbound ports. No vendor backend, telemetry or update service. |

## 2. Windows

| What | Permission | Why | Notes |
| --- | --- | --- | --- |
| Install / upgrade / uninstall (`msiexec`, `deploy\*.ps1`) | Local administrator or SYSTEM | Per-machine MSI: writes `Program Files`, `HKLM`, `ProgramData`. | Typical RMM context. Setup never touches a user profile. |
| Agent, CLI, desktop application, Outlook helper | **Standard user**, interactive session | They work on the signed-in user's own mail, credentials and profile. | The agent refuses to run without an interactive session or as SYSTEM (exit code 3). |
| Elevation | Must **match Outlook's** (normally: not elevated) | COM cannot attach across elevation levels or users. | Do not start MailBridge "as administrator". |
| `%LocalAppData%\SnelsonServer\MailBridge\` | The user's own profile permissions | State database, logs, spool, DPAPI-protected secrets, token cache. | Created by the application on first use. No ACL changes are made. |
| DPAPI (current user) | Implicit | Encrypts stored source passwords and the token cache. | Secrets cannot be read by another user or on another computer. |
| `HKLM\Software\SnelsonServer\MailBridge` | Read | Install folder, version, health directory, optional `EntraClientId`. | Written only by setup or the deployment script (elevated). |
| `HKLM\…\CurrentVersion\Run` | – (setup writes it) | Starts MailBridge at sign-in for every user. | No per-user write is needed. |
| Outlook-related registry keys in `HKLM` and `HKCU` (installation, bitness, new-Outlook toggle) | Read | Detect Classic Outlook, its bitness and whether only new Outlook is present. | Read-only. |
| Certificate store `CurrentUser\My`, `LocalMachine\My` | Read, and use of the private key | **Only** in optional certificate (app-only) mode. | Not used in the default delegated mode. |

### File system ACLs set by the installer

| Path | ACL (from `installer/Package.wxs`) | Effect |
| --- | --- | --- |
| `C:\Program Files\SnelsonServer\MailBridge\` | Inherited defaults | Users read and execute; only administrators write. |
| `C:\ProgramData\SnelsonServer\MailBridge\` | `O:BAD:P(A;OICI;FA;;;SY)(A;OICI;FA;;;BA)(A;;0x1200a9;;;BU)` | SYSTEM and Administrators full control; Users read and traverse this folder only (not inherited). |
| `C:\ProgramData\SnelsonServer\MailBridge\Health\` | `O:BAD:P(A;OICI;FA;;;SY)(A;OICI;FA;;;BA)(A;OIIO;FA;;;CO)(A;;0x1000a2;;;AU)` | Any signed-in user's agent may create its own snapshot file and owns it; users cannot list the folder or read one another's files; SYSTEM and Administrators (the RMM agent) read all. |
| `C:\ProgramData\SnelsonServer\MailBridge\Logs\` | Created by the deployment scripts | Deployment logs; written elevated. |

### Local control channel

| Object | ACL | Effect |
| --- | --- | --- |
| Named pipe `SnelsonServer.MailBridge.<user SID>` | Full control for the current user; explicit deny for the Network SID; current-user-only option | Only processes of the same Windows user on the same computer can control the agent. An administrator's or SYSTEM's CLI does not reach another user's agent; RMM monitoring uses the health snapshot files instead. |
| Named mutex `SnelsonServer.MailBridge.Agent.<user key>` and named event `SnelsonServer.MailBridge.UI.Shutdown.<user key>` | Created for the current user and the current session only | The mutex makes the agent single-instance per user; the event is how `MailBridge.exe --shutdown` tells that user's desktop application to stop. Another user cannot open either, so nobody can stop somebody else's MailBridge this way. |

### Deleting user data as SYSTEM

Only `Uninstall-MailBridge.ps1 -RemoveUserData` (with its exact confirmation text) ever writes
inside a user profile with elevated rights. It deletes
`<profile>\AppData\Local\SnelsonServer\MailBridge` and nothing else, never follows a junction or
symbolic link, and verifies the real location of every item through its open handle before
deleting it through that handle ([installation.md](installation.md#removing-mailbridge)).

## 3. Classic Outlook (source)

| Permission | Why | What is not done |
| --- | --- | --- |
| Attach to the **already running** Outlook of the same user (`GetActiveObject`) | Enumerate stores and folders, read item properties, export messages. | Outlook is never started, and no profile is opened or created. |
| Programmatic access to the object model (Object Model Guard) | Reading addresses and bodies can raise Outlook's security prompt when antivirus status is not healthy or policy demands it. If denied, items fail with a *permission* error. | MailBridge does not suppress or click the prompt and changes no Outlook security setting. |
| Read access to the stores in the profile (PST, OST-backed accounts, IMAP/POP3 caches) | Source of the mail. | No item is saved, moved, deleted, marked or sent; no folder is created; no send/receive is triggered; headers-only items are not downloaded. See [outlook-connector.md](outlook-connector.md) §3. |
| Helper of Outlook's bitness (`OutlookHelper\x86` or `\x64`) | In-process MAPI conversion needs matching bitness. | – |

PST files added directly: read access to the file. It is opened read-only, and refused while
another program holds it open.

## 4. Source IMAP and POP3 servers

| Permission | Why | What is not done |
| --- | --- | --- |
| Sign-in with the mailbox's user name and password (stored with DPAPI) | Basic IMAP/POP3 sign-in; the default (`auth` = `password`). | The password is not sent anywhere except to that server over TLS. |
| Microsoft sign-in for a source **hosted by Microsoft 365** (`auth` = `microsoft-oauth`): delegated `IMAP.AccessAsUser.All` for an IMAP source, `POP.AccessAsUser.All` for a POP3 source | Exchange Online accepts no password. One scope per sign-in, the one the protocol needs; the account is bound to the tenant and identity that signed in. See [entra-setup.md](entra-setup.md) §8. | The token is presented only to the Exchange Online hosts listed in [entra-setup.md](entra-setup.md) §7, over implicit TLS. No password is stored. OAuth of other providers (Google and others) is not implemented. |
| IMAP: list folders, `EXAMINE` (read-only select), `FETCH` | Inventory and reading. Fetching uses `BODY.PEEK`, which does not set `\Seen`. | Never `SELECT` read-write, `STORE`, `EXPUNGE`, `COPY`, `MOVE`, `APPEND`, `CREATE`, `DELETE` or `RENAME` on the source. |
| POP3: `UIDL`, `LIST`, `TOP`, `RETR` | Inventory and reading. | Never `DELE`. Note that some servers apply their own "delete after download" policy to `RETR`; that is server configuration, not a MailBridge action. |
| TLS (implicit or STARTTLS) | Mandatory. | No unencrypted connection; chain and host-name validation cannot be disabled. |

A read-only or app-specific password is sufficient where the provider offers one.

## 5. Microsoft Entra app registration

MailBridge ships with no client id. The registration is created by the MSP or the customer and
its client id supplied at install time. Step-by-step set-up is in
[entra-setup.md](entra-setup.md); the requirements below are what the code uses, with
Microsoft's documentation summarised in [compatibility.md](compatibility.md) §1 and §5.

### Default: delegated (signed-in user)

| Item | Value | Why |
| --- | --- | --- |
| Platform | *Mobile and desktop applications* (public client). **No client secret.** | Desktop application; nothing confidential is embedded. |
| Redirect URIs | `http://localhost` and `ms-appx-web://microsoft.aad.brokerplugin/<client id>` | System-browser sign-in and Windows account broker (WAM). Missing URIs produce the "redirect URIs are incomplete" error. |
| API permission (delegated) | `IMAP.AccessAsUser.All` — requested as scope `https://outlook.office.com/IMAP.AccessAsUser.All` | The scope for every destination mailbox and for an IMAP source hosted by Microsoft 365. IMAP access to mailboxes the signed-in user can open. |
| API permission (delegated), only for a POP3 source hosted by Microsoft 365 | `POP.AccessAsUser.All` — requested as scope `https://outlook.office.com/POP.AccessAsUser.All` | Requested only by the sign-in of such a source, never for a destination. Leave it off the registration when no such source is used. |
| `offline_access` (and the standard sign-in scopes) | Added by MSAL, not listed in the code | Refresh token, so the agent can renew silently. |
| Consent | User consent where the tenant allows it; otherwise tenant-wide admin consent | Many tenants restrict user consent. Missing consent appears as AADSTS65001 ([troubleshooting.md](troubleshooting.md#3-sign-in-to-microsoft-365-auth-required-exit-code-5)). |
| Supported account types | Single-tenant (customer's own) or multi-tenant (MSP's) | Design choice. The authority used is the mailbox's tenant when a tenant id is set. |
| Conditional Access | Whatever the tenant enforces for this sign-in | MailBridge supports interactive MFA and the broker. How Conditional Access treats the IMAP session is *unverified*. |

Checks made by the code after sign-in: the token's tenant must equal the tenant recorded for
the mailbox, and its account must equal the recorded signed-in identity; otherwise MailBridge
refuses to write. The tenant check is never skipped: a mailbox cannot be saved without a tenant
id (a GUID), and the recorded tenant, identity and sign-in mode can only be changed by a request
that says so explicitly, which is audited. The token is only ever presented to a known Exchange
Online mail host ([entra-setup.md](entra-setup.md) §7).

### Optional: app-only with a certificate

Used only when a mailbox's `authMode` is set to app-only. Not needed for normal use.

| Item | Value | Why |
| --- | --- | --- |
| API permission (application) | `IMAP.AccessAsApp` (Office 365 Exchange Online), with **admin consent** | Client-credentials flow. |
| Credential | Certificate with private key in `CurrentUser\My` or `LocalMachine\My`; thumbprint in the mailbox setting `certThumbprint`. Client secrets are not supported. **The private key must not be exportable**: a key Windows reports as exportable is refused ([entra-setup.md](entra-setup.md) §6). | Nothing secret is stored by MailBridge, and the right to read the mailbox cannot be copied to another computer with the key. |
| Tenant | Tenant id (GUID) must be set on the mailbox | Authority for the token request. |
| Token scope requested | `https://outlook.office365.com/.default` | As in Microsoft's documentation. [compatibility.md](compatibility.md) §1.4 records a discrepancy with MailKit's guidance; which scope the IMAP endpoint accepts is *unverified*. |
| Exchange Online | Service principal registered with `New-ServicePrincipal`; `Add-MailboxPermission -AccessRights FullAccess` for it on each target mailbox | Documented by Microsoft; needs an Exchange administrator once. |

### Deliberately not requested

| Not used | Why not |
| --- | --- |
| Microsoft Graph `Mail.ReadWrite`, `Mail.Send` or any other Graph permission | Import is done over IMAP APPEND. No Graph call exists in the code. See [compatibility.md](compatibility.md) §3. |
| EWS (`EWS.AccessAsUser.All`, `full_access_as_app`) | Not used. |
| `SMTP.Send` | MailBridge never sends mail. |
| `POP.AccessAsUser.All` for destinations | The destination is only ever written over IMAP. (The permission is used solely to *read* a POP3 source hosted by Microsoft 365, see above.) |
| Directory or user permissions (`User.Read.All`, `Directory.*`) | The mailbox address is entered by the engineer; nothing is looked up in the directory. |
| A client secret | Public client; certificate only in the optional app-only mode. |
| Global Administrator, Exchange Administrator or any admin role **at run time** | The migrating user signs in as themselves. Admin roles are needed only for one-off set-up: granting consent, enabling IMAP, mailbox permissions. |

## 6. Exchange Online (destination)

| Requirement | Who sets it | Why | Status |
| --- | --- | --- | --- |
| IMAP enabled for the target mailbox (`Set-CASMailbox <mailbox> -ImapEnabled $true`) | Exchange administrator | The only write channel MailBridge uses. | Documented; enabled by default per mailbox unless turned off. |
| Tenant not blocking IMAP (security defaults, authentication policies, Conditional Access) | Entra / Exchange administrator | A token alone is not enough if the protocol is blocked. | Security defaults are documented to disable IMAP; the effect on OAuth IMAP is *unverified*. |
| Own mailbox: the signed-in user is the mailbox owner | – | Normal case. The mailbox address is used as the IMAP user name. | – |
| Shared mailbox, or another user's mailbox: the signed-in user has access to it (the application's hint names **Full Access**) | Exchange administrator | The delegate's token is used with the shared mailbox's address. | Microsoft documents the mechanism but not which permission is required for the delegated case: **documented-but-unverified** ([compatibility.md](compatibility.md) §1.3). |
| Mailbox quota and message size limits adequate | Exchange administrator | Over-quota and oversize messages are reported, not worked around. | Enforcement on IMAP APPEND is *unverified*. |
| A licence / active mailbox | Customer | The mailbox must exist. MailBridge creates no mailboxes. | – |

What MailBridge does with that access: lists and creates folders, reads message metadata for
duplicate detection and verification, `APPEND`s messages, `UID MOVE`s its own copies, sets
`\Seen`/`\Flagged` on its own copies when those switches are on. It never issues `EXPUNGE`,
never deletes a folder, and never renames one. With the engineer's explicit consent it can also
run a write test in a dedicated folder of its own (default `MailBridge Test`; never the Inbox, a
special folder or a mapped folder), which creates that folder and stores one small test message
there ([admin-guide.md](admin-guide.md#2-how-it-starts-and-runs)).

Not needed: *Send As* / *Send on Behalf*, ApplicationImpersonation, the Mailbox Import Export
role, retention or compliance roles.

## 7. Network egress

Outbound only. No listening network port is opened (the control channel is a local named pipe;
the sign-in redirect uses a loopback address on the local computer during interactive sign-in).

| Destination | Port / protocol | When |
| --- | --- | --- |
| Source IMAP server | 993 (TLS) or 143 (STARTTLS), or as configured | IMAP sources |
| Source POP3 server | 995 (TLS) or 110 (STARTTLS), or as configured | POP3 sources |
| `login.microsoftonline.com` and the other Microsoft identity endpoints MSAL, the browser or the Windows account broker use | 443 | Sign-in and token renewal. The full host list is Microsoft's and is *not verified* here. |
| `outlook.office365.com` (or another Exchange Online host from the fixed list in [entra-setup.md](entra-setup.md) §7; no other host is accepted for a mailbox) | 993 (TLS) | All destination work; also 993 or 995 for a source hosted by Microsoft 365 |
| CRL / OCSP / AIA hosts named in server certificates | 80 / 443 | Certificate revocation checking by Windows |
| The installer download location given to the deployment script | 443 | Installation only |

Outlook and PST sources need no network access from MailBridge. A TLS-inspecting proxy that
replaces server certificates will work only if its CA is trusted by Windows; certificate
validation cannot be switched off.

## 8. Clearing up after the job

| Granted for the migration | Remove by |
| --- | --- |
| Source passwords stored on the computer | Deleting the per-user state ([privacy.md](privacy.md#removing-data)), and changing the password if it was shared. |
| Consent for the app registration | Entra → Enterprise applications → remove the application or its grants. |
| Shared-mailbox / Full Access permission granted only for the migration | `Remove-MailboxPermission`. |
| IMAP enabled only for the migration | `Set-CASMailbox <mailbox> -ImapEnabled $false`. |
| App-only mode: service principal, mailbox permissions, certificate | Remove each. |

MailBridge removes none of these itself.
