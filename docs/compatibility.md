# SnelsonServer MailBridge – compatibility and platform research

Research date: **2026-12-06** (the research session ran across midnight UTC into 2026-12-07; every source below was fetched in that one session, except where a later date is given). Additions of **2026-12-09** – the throttling text in section 2.3, the MailKit source checks in section 6.1, Outlook accounts, profiles and folder classes in section 7.5.1 and S/MIME storage in section 7.7 – carry that date in their own headings.

This document records what the official documentation says about each platform MailBridge depends on. It is a research record, not a test report: nothing here has been exercised against a live Exchange Online tenant, a real Outlook installation or a Windows machine.

## How to read the tables

Every row carries a status and the source it came from. The final column header gives the date the source was checked.

| Status | Meaning |
| --- | --- |
| **D** | Documented – stated on the linked page as fetched on the research date. |
| **LV** | Needs live validation – plausible or implied, but must be confirmed against a real tenant, Outlook or Windows installation before the design relies on it. |
| **NC** | Not confirmed – no fetched official page states this. Treat as unknown. |

Scope strings, cmdlet names, GUIDs and API names are quoted exactly as they appear in the source. Version numbers come from the NuGet registration API (`api.nuget.org`) unless stated otherwise.

---

## 1. Exchange Online IMAP/POP OAuth (XOAUTH2)

Primary source: [Authenticate an IMAP, POP or SMTP connection using OAuth](https://learn.microsoft.com/en-us/exchange/client-developer/legacy-protocols/how-to-authenticate-an-imap-pop-smtp-application-by-using-oauth) (page metadata `updated_at` 2025-10-17), referred to below as **[EXO-OAUTH]**.

### 1.1 Delegated (interactive user) flow

| Fact | Status | Source (checked 2026-12-06) |
| --- | --- | --- |
| IMAP delegated scope string is `https://outlook.office.com/IMAP.AccessAsUser.All`. | D | [EXO-OAUTH] |
| POP delegated scope string is `https://outlook.office.com/POP.AccessAsUser.All`. | D | [EXO-OAUTH] |
| SMTP AUTH delegated scope string is `https://outlook.office.com/SMTP.Send` (not needed by MailBridge; listed for completeness). | D | [EXO-OAUTH] |
| The page says: "Ensure to specify the full scopes, including Outlook resource URLs, when authorizing your application and requesting an access token." | D | [EXO-OAUTH] |
| `offline_access` may additionally be requested; when approved "your app can receive refresh tokens from the Microsoft identity platform token endpoint". | D | [EXO-OAUTH] |
| Supported interactive flows named on the page: OAuth2 authorization code flow and OAuth2 device authorization grant flow. | D | [EXO-OAUTH] |
| OAuth for IMAP/POP/SMTP "is available for both Microsoft 365 (which includes Office on the web) and Outlook.com users". | D | [EXO-OAUTH] |
| Microsoft Graph also lists delegated permissions named `IMAP.AccessAsUser.All` (id `652390e4-393a-48de-9484-05f9b1212954`) and `POP.AccessAsUser.All` (id `d7b7f2d9-0f45-4ea1-9d42-e50810c06991`), both with `AdminConsentRequired` = No. | D | [Graph permissions reference](https://learn.microsoft.com/en-us/graph/permissions-reference) |
| Whether a token issued for the Microsoft Graph resource (rather than `https://outlook.office.com/`) is accepted by the Exchange Online IMAP endpoint. The Exchange page only documents the `https://outlook.office.com/` scope strings, so MailBridge should request exactly those. | NC | – |
| Whether the `https://outlook.office.com/` delegated permissions themselves require admin consent. The Graph-listed equivalents do not; the Exchange page is silent for the delegated case. | LV | – |
| Access token lifetime and refresh behaviour during a long APPEND run (token expiry mid-session, need to re-authenticate the IMAP connection). | LV | – |

### 1.2 SASL XOAUTH2 wire format

| Fact | Status | Source (checked 2026-12-06) |
| --- | --- | --- |
| Format is `base64("user=" + userName + "^Aauth=Bearer " + accessToken + "^A^A")` where `^A` is Control+A (`%x01`). | D | [EXO-OAUTH] |
| IMAP command: `AUTHENTICATE XOAUTH2 <base64 string in XOAUTH2 format>`; success response shown as `A01 OK AUTHENTICATE completed.`, failure as `A01 NO AUTHENTICATE failed.` | D | [EXO-OAUTH] |
| POP command: `AUTH XOAUTH2` then the base64 string on a second line after the `+` continuation. | D | [EXO-OAUTH] |
| Server advertises `AUTH=XOAUTH2` in the CAPABILITY response (shown in the page's sample exchange). | D | [EXO-OAUTH] |
| Whether Exchange Online also accepts `OAUTHBEARER` (RFC 7628). Only XOAUTH2 is documented, so MailBridge should use MailKit's `SaslMechanismOAuth2`. | NC | – |

### 1.3 Shared mailbox with a delegate's token

| Fact | Status | Source (checked 2026-12-06) |
| --- | --- | --- |
| Exact wording: "In case of shared mailbox access using OAuth, an application needs to obtain the access token on behalf of a user but replace the **userName** field in the SASL XOAUTH2 encoded string with the email address of the shared mailbox." So: token = the delegate's, `user=` = the shared mailbox's SMTP address. | D | [EXO-OAUTH] |
| MailKit's FAQ notes that "Some users have reported that they need to use `"username@custom-domain.com\\sharedMailboxName"` as their username instead of `"sharedMailboxName@custom-domain.com"`." This is a community report, not Microsoft documentation. | LV | [MailKit FAQ](https://github.com/jstedfast/MailKit/blob/master/FAQ.md#office365-shared-mailboxes) |
| Which mailbox permission the delegate needs (for example Full Access) for shared-mailbox IMAP login to succeed. The Exchange page does not say for the delegated case. | NC | – |
| Microsoft points to a test script (`Get-IMAPAccessToken.ps1`) for checking IMAP OAuth "including the shared mailbox use case". | D | [Deprecation of Basic authentication in Exchange Online](https://learn.microsoft.com/en-us/exchange/clients-and-mobile-in-exchange-online/deprecation-of-basic-authentication-exchange-online) |

### 1.4 Client-credentials (app-only) flow

| Fact | Status | Source (checked 2026-12-06) |
| --- | --- | --- |
| Application permissions are added under **APIs my organization uses** → "*Office 365 Exchange Online*" → **Application permissions**: `IMAP.AccessAsApp`, `POP.AccessAsApp`, `SMTP.SendAsApp`. | D | [EXO-OAUTH] |
| Tenant admin consent is required: "your Entra application must get tenant admin consent for each tenant". | D | [EXO-OAUTH] |
| For a multi-tenant registration, the admin-consent URL uses `scope=https://ps.outlook.com/.default` for POP and IMAP (and `https://outlook.office365.com/.default` "only for SMTP"). | D | [EXO-OAUTH] |
| Token request: "You must use `https://outlook.office365.com/.default` in the `scope` property in the body payload for the access token request." | D | [EXO-OAUTH] |
| **Discrepancy:** MailKit's Exchange guide uses `https://ps.outlook.com/.default` as the *token* scope for IMAP and POP3 and `https://outlook.office365.com/.default` for SMTP. Microsoft's page says `https://outlook.office365.com/.default` for the token request without distinguishing protocols. Which one the IMAP endpoint accepts must be tested. | LV | [MailKit ExchangeOAuth2.md](https://github.com/jstedfast/MailKit/blob/master/ExchangeOAuth2.md) |
| Service principal registration: `New-ServicePrincipal -AppId <APPLICATION_ID> -ObjectId <OBJECT_ID> [-Organization <ORGANIZATION_ID>]` after `Connect-ExchangeOnline -Organization <tenantId>`. | D | [EXO-OAUTH] |
| The `OBJECT_ID` is the Object ID of the **Enterprise Application**, "**not** the Object ID from the Overview page of the App Registrations node. Using the incorrect Object ID will cause an authentication failure." | D | [EXO-OAUTH] |
| Per-mailbox grant: `Add-MailboxPermission -Identity "john.smith@contoso.com" -User <SERVICE_PRINCIPAL_ID> -AccessRights FullAccess`. | D | [EXO-OAUTH] |
| The resulting tokens are used "via SASL XOAUTH2 format as described previously"; MailKit's sample passes the target mailbox address as the user name. | D | [EXO-OAUTH], [MailKit ExchangeOAuth2.md](https://github.com/jstedfast/MailKit/blob/master/ExchangeOAuth2.md) |
| Certificate credentials: the Exchange page does not mention certificates or secrets at all; it defers to the generic client-credentials flow article. MailKit's sample shows `.WithCertificate (certificate) // or .WithClientSecret (clientSecret)` on `ConfidentialClientApplicationBuilder`. | D (MailKit sample) / NC (Exchange page) | [MailKit ExchangeOAuth2.md](https://github.com/jstedfast/MailKit/blob/master/ExchangeOAuth2.md) |

### 1.5 Basic authentication

| Fact | Status | Source (checked 2026-12-06) |
| --- | --- | --- |
| "Basic authentication is now disabled in all tenants." and "Now no one (you or Microsoft support) can re-enable Basic authentication in your tenant." | D | [Deprecation of Basic authentication in Exchange Online](https://learn.microsoft.com/en-us/exchange/clients-and-mobile-in-exchange-online/deprecation-of-basic-authentication-exchange-online) (updated 2026-07-16) |
| Basic authentication was removed for "Exchange ActiveSync (EAS), POP, IMAP, Remote PowerShell (RPS), Exchange Web Services (EWS), Offline Address Book (OAB), Autodiscover, Outlook for Windows, and Outlook for Mac". | D | same |
| App passwords stop working too: the deprecation "also prevents the use of app passwords with apps that don't support two-step verification". | D | same |
| "There's no plan for Outlook clients to support OAuth for POP and IMAP" – i.e. Classic Outlook cannot itself be pointed at Exchange Online over IMAP with OAuth. | D | same |

---

## 2. Exchange Online IMAP capabilities and limits

### 2.1 Endpoint and capabilities

| Fact | Status | Source (checked 2026-12-06) |
| --- | --- | --- |
| IMAP4: `Outlook.office365.com`, port 993, SSL/TLS. POP3: `Outlook.office365.com`, port 995, SSL/TLS. | D | [POP3 and IMAP4 in Exchange Online](https://learn.microsoft.com/en-us/exchange/clients-and-mobile-in-exchange-online/pop3-and-imap4/pop3-and-imap4) (updated 2026-12-04) |
| IDLE: the page says "If the IMAP4 client supports the IMAP4 IDLE command, email transfers to and from the Exchange Online mailbox might occur in nearly real time." This implies server support but is not a capability listing. | D (implied) / LV | same |
| UIDPLUS (`APPENDUID` / `COPYUID`) advertised by Exchange Online. No fetched Microsoft page lists it. | NC – needs live validation via `CAPABILITY` | – |
| MOVE (RFC 6851) advertised by Exchange Online. | NC – needs live validation via `CAPABILITY` | – |
| SPECIAL-USE (RFC 6154) advertised by Exchange Online. | NC – needs live validation via `CAPABILITY` | – |
| LITERAL+ (RFC 7888) advertised by Exchange Online. | NC – needs live validation via `CAPABILITY` | – |
| Whether APPEND honours the supplied internal date and flags, and whether an appended message is ever shown as a draft. | LV | – |
| Connections go through a proxy: "that user will experience a delay of several seconds. The delay results from using a proxy server, which introduces an additional hop for authentication." Connection reuse therefore matters. | D | same |

**Design consequence:** MailBridge must not assume `APPENDUID`. The duplicate-detection and resume logic has to work when `IMailFolder.Append` returns `null` (see section 6), for example by searching on a MailBridge-stamped header or `Message-ID` after the append.

### 2.2 Message and mailbox limits

Source for all rows unless noted: [Exchange Online limits](https://learn.microsoft.com/en-us/office365/servicedescriptions/exchange-online-service-description/exchange-online-limits) (page `ms.date` 2026-11-11, updated 2026-11-23). Values are for the Microsoft 365 / Office 365 plan columns, which were identical across plans for these rows.

| Fact | Status | Source (checked 2026-12-06) |
| --- | --- | --- |
| "The default maximum message size for Microsoft mailboxes is 35 MB for sending and 36 MB for receiving. Microsoft administrators can specify a custom limit between 1 MB and 150 MB." | D | Exchange Online limits |
| "Message size limit - migration" is 150 MB, but footnote 4 restricts it: "This limit applies to move-based migrations using any supported Exchange Mailbox Replication Service. Other migration methods (Cutover, Staged, IMAP, PST) and other third-party tools are limited by the general message size limit." MailBridge is a third-party tool, so the general limit applies. | D | Exchange Online limits |
| Which of the two general limits (35 MB send or 36 MB receive, or the per-mailbox `MaxReceiveSize`) is enforced on IMAP APPEND, whether the size is measured on the MIME stream or the converted item, and the exact error returned. | LV | – |
| Message header size limit: "The current limit is 256 KB. Individual headers are limited to 32KB each." | D | Exchange Online limits |
| Subject length limit: 255 characters. | D | Exchange Online limits |
| File attachments limit: 250 attachments (controlled by the multipart message limit). | D | Exchange Online limits |
| Maximum number of messages per mailbox folder: 1 million (warning at 900,000). | D | Exchange Online limits |
| Maximum number of subfolders per mailbox folder: 10,000 – "There can be only 10,000 direct child folders for any given parent. This applies regardless of migration or other clients creating folders." (The standalone Exchange Online Plan columns show 1000.) | D | Exchange Online limits |
| Maximum folder hierarchy depth: 300 (warning at 250). | D | Exchange Online limits |
| Whether header, subject, attachment-count and folder limits are enforced on IMAP APPEND/CREATE and how violations are reported. | LV | – |
| Microsoft's own IMAP migration service (a different product) migrates at most 500,000 items per mailbox and "The biggest email you can migrate is 35 MB." Useful as a comparator only. | D | [What you need to know about migrating your IMAP mailboxes](https://learn.microsoft.com/en-us/exchange/mailbox-migration/migrating-imap-mailboxes/migrating-imap-mailboxes) |

### 2.3 Connection limits and throttling

| Fact | Status | Source (checked 2026-12-06) |
| --- | --- | --- |
| A published IMAP concurrent-connection limit or IMAP throttling budget for Exchange Online. The Exchange Online limits page contains no IMAP connection or throttling entry, and the archived "Exchange Online Throttling and Limits FAQ" blog has no IMAP figure. | NC | [Exchange Online limits](https://learn.microsoft.com/en-us/office365/servicedescriptions/exchange-online-service-description/exchange-online-limits), [archived FAQ](https://learn.microsoft.com/en-us/archive/blogs/exchangedev/exchange-online-throttling-and-limits-faq) |
| Actual behaviour under sustained APPEND load (back-off responses, disconnects, per-user or per-IP caps). | LV | – |
| **Wording of the throttling answer.** No Microsoft documentation page that states the text of the IMAP throttling response was found (searched 2026-12-09: Microsoft Learn, the Exchange Online limits page, the archived throttling FAQ). | NC (official) | – |
| The text as IMAP clients report receiving it from Exchange Online is `Request is throttled. Suggested Backoff Time: <n> milliseconds`, sent both as a tagged `BAD` and as a tagged `NO`. Reported values: 165839, 284482 and 299961 milliseconds (roughly three to five minutes). | D (client reports, not Microsoft documentation) | [Microsoft Tech Community post, "The IMAP server replied to the 'EXAMINE' command with a 'NO' response: Request is throttled"](https://techcommunity.microsoft.com/t5/office-365/the-imap-server-replied-to-the-examine-command-with-a-no/td-p/2347133) (user post of 2021-05-11, no Microsoft reply); [Atlassian knowledge base, "A3 BAD Request is throttled. Suggested Backoff Time…"](https://support.atlassian.com/jira/kb/a3-bad-request-is-throttled-suggested-backoff-time-when-using-jira-with-office365/) (updated 2025-09-26); [Microsoft Q&A, "Outlook Mail fetching issues with IMAP"](https://learn.microsoft.com/en-us/answers/questions/463758/outlook-mail-fetching-issues-with-imap) (text truncated there). All checked 2026-12-09. |
| Whether the unit is always milliseconds, whether POP3 uses the same text, and whether honouring the suggested time is sufficient to be served again. | LV | – |

**Design consequence:** default to one IMAP connection per target mailbox, serial APPENDs, exponential back-off on `NO`/`BAD`/disconnect, and make concurrency a configurable setting rather than a constant.

**Implemented (2026-12-09):** `MailErrors.SuggestedBackoff` reads the number after "Suggested Backoff Time" (case-insensitive; milliseconds unless the server writes seconds or minutes; capped at one hour) and `MailErrors.Translate` puts it into `ThrottledException.RetryAfter`, which the engine's circuit breaker already honours. Without a readable time the breaker's own cool-down applies, as before. Because the wording is not documented by Microsoft, a throttling answer in other words is still recognised as throttling (by "throttl", "backoff", "too many", "rate limit") but carries no time.

### 2.4 Controls that can block IMAP

| Fact | Status | Source (checked 2026-12-06) |
| --- | --- | --- |
| "By default, POP3 and IMAP4 are enabled for all users in Exchange Online." | D | [POP3 and IMAP4 in Exchange Online](https://learn.microsoft.com/en-us/exchange/clients-and-mobile-in-exchange-online/pop3-and-imap4/pop3-and-imap4) |
| Per-mailbox switch: `Set-CASMailbox -ImapEnabled` ("`$true`: Access to the mailbox using IMAP4 is enabled. This value is the default."); `-PopEnabled` likewise. Applicable to Exchange Online. | D | [Set-CASMailbox](https://learn.microsoft.com/en-us/powershell/module/exchangepowershell/set-casmailbox?view=exchange-ps) |
| The same switch is exposed in the admin centre under "Manage settings for email apps" (IMAP / POP3 toggles). | D | [Enable or Disable POP3 or IMAP4 access for a user](https://learn.microsoft.com/en-us/exchange/clients-and-mobile-in-exchange-online/pop3-and-imap4/enable-or-disable-pop3-or-imap4-access) |
| Security defaults: "If you've enabled *security defaults* in your organization, POP3 and IMAP4 are automatically disabled in Exchange Online." | D | [POP3 and IMAP4 in Exchange Online](https://learn.microsoft.com/en-us/exchange/clients-and-mobile-in-exchange-online/pop3-and-imap4/pop3-and-imap4) |
| Security defaults describe legacy authentication as including "Any client that uses older mail protocols such as IMAP, SMTP, or POP3". | D | [Security defaults in Microsoft Entra ID](https://learn.microsoft.com/en-us/entra/fundamentals/security-defaults) |
| Whether security defaults block IMAP **with OAuth 2.0** (as the Exchange page's wording suggests) or only Basic-auth IMAP. The two pages are not explicit about the OAuth case. This is a likely first-run failure for small tenants and must be tested. | LV | – |
| Exchange Online authentication policies control **Basic** authentication per protocol (`AllowBasicAuthImap`, `AllowBasicAuthPop`); they are not documented as blocking OAuth IMAP. | D | [Disable Basic authentication in Exchange Online](https://learn.microsoft.com/en-us/exchange/clients-and-mobile-in-exchange-online/disable-basic-authentication-in-exchange-online) |
| Conditional Access "block legacy authentication" policy targets client apps **Exchange ActiveSync clients** and **Other clients**. | D | [Block legacy authentication with Conditional Access](https://learn.microsoft.com/en-us/entra/identity/conditional-access/policy-block-legacy-authentication) |
| Whether an OAuth-authenticated IMAP session is classified under "Other clients" and therefore blocked by that policy; and how device-compliance, location or MFA Conditional Access policies apply to the MSAL sign-in that precedes the IMAP session. | LV | – |

---

## 3. Why not Microsoft Graph (or EWS) for import

| Fact | Status | Source (checked 2026-12-06) |
| --- | --- | --- |
| `POST /me/messages` (and the `/mailFolders/{id}/messages` variants): "Create a draft of a new message in either JSON or MIME format." MIME upload is supported (base64 body, `Content-Type: text/plain`), but the documented response shows `"isDraft": true` for JSON and MIME alike. Permission: `Mail.ReadWrite`. | D | [Create message – Graph v1.0](https://learn.microsoft.com/en-us/graph/api/user-post-messages?view=graph-rest-1.0) |
| `isDraft` is described as "Indicates whether the message is a draft. A message is a draft if it hasn't been sent yet." It is not documented as writable on create. | D | [message resource type](https://learn.microsoft.com/en-us/graph/api/resources/message?view=graph-rest-1.0) |
| The widely cited workaround – setting `PidTagMessageFlags` (`Integer 0x0E07`) through `singleValueExtendedProperties` at creation so the item is not a draft – does **not** appear on any fetched official Graph page. It is known only from community posts and Microsoft Q&A threads, where results are mixed (some report MIME-created messages remain drafts). Status: unofficial, unsupported, not confirmed. | NC | community only, e.g. [Microsoft Q&A thread](https://learn.microsoft.com/en-gb/answers/questions/2106197/microsoft-graph-api)is-any-option-create-message-f) |
| Message update restricts many properties to drafts (for example `internetMessageId`: "Updatable only if **isDraft** = `true`"), so fixing an item up after creation is constrained. | D | [Update message – Graph v1.0](https://learn.microsoft.com/en-us/graph/api/message-update?view=graph-rest-1.0) |
| Mailbox import/export APIs exist in Graph **v1.0**: `POST /admin/exchange/mailboxes/{mailboxId}/exportItems` and `.../createImportSession`, followed by a POST to the returned opaque `importUrl`. | D | [mailbox: exportItems](https://learn.microsoft.com/en-us/graph/api/mailbox-exportitems?view=graph-rest-1.0), [mailbox: createImportSession](https://learn.microsoft.com/en-us/graph/api/mailbox-createimportsession?view=graph-rest-1.0) |
| The API name `importExchangeMailboxItem` used in older notes is **not** the current name; the documented operations are `exportItems`, `createImportSession` and the `importItem` upload URL. | D | [Import an Exchange mailbox item](https://learn.microsoft.com/en-us/graph/import-exchange-mailbox-item) |
| Export format: "This API exports each item as an opaque stream. The data stream isn't intended for parsing, but can be used to import an item back into an Exchange mailbox." Up to 20 items per export request. | D | [mailbox: exportItems](https://learn.microsoft.com/en-us/graph/api/mailbox-exportitems?view=graph-rest-1.0) |
| Import payload: `Data` is "Data that represents an item in a base64 encoded FTS format" (FastTransfer stream, [MS-OXCFXICS]). There is no documented way to import MIME through this API. | D | [Import an Exchange mailbox item](https://learn.microsoft.com/en-us/graph/import-exchange-mailbox-item) |
| Permissions: `MailboxItem.Export` / `MailboxItem.ImportExport` (delegated), `MailboxItem.Export.All` / `MailboxItem.ImportExport.All` (application). Import requires `MailboxItem.ImportExport` or `MailboxItem.ImportExport.All`. Personal Microsoft accounts not supported. | D | same pages |
| Availability: global service only (not US Government L4/L5, not China 21Vianet). | D | same pages |
| Microsoft states the import/export APIs "aren't designed for mailbox backup and restore". | D | [Overview of the mailbox import and export APIs](https://learn.microsoft.com/en-us/graph/mailbox-import-export-concept-overview) |
| EWS in Exchange Online: "EWS will be disabled in Exchange Online in October 2026". The Learn page defers to the Exchange Team blog for the current timeline. | D | [Deprecation of Exchange Web Services in Exchange Online](https://learn.microsoft.com/en-us/exchange/clients-and-mobile-in-exchange-online/deprecation-of-ews-exchange-online) |
| Current EWS timeline (blog last updated 2026-10-27): from 1 October 2026 EWS is disabled by default (`EWSEnabled=False`) unless the tenant set `EWSEnabled` to True with an AppID allow list; "Starting with April 1, 2027, EWS will be fully and permanently disabled" and "There will be no exceptions past April 2027." Roll-out is staged, so individual tenants see the change at different times. | D | [Exchange Online EWS, Your Time is Almost Up](https://techcommunity.microsoft.com/blog/exchange/exchange-online-ews-your-time-is-almost-up/4492361) |

**Conclusion:** as of the research date EWS is already off by default and permanently gone from April 2027, Graph message creation yields drafts, and Graph import accepts only an opaque FastTransfer stream that MailBridge cannot produce from MIME. IMAP APPEND with OAuth remains the only documented route that takes RFC 5322/MIME input and stores a normal (non-draft) message – subject to the live validations listed in section 2.

---

## 4. MSAL.NET public client on Windows

| Fact | Status | Source (checked 2026-12-06) |
| --- | --- | --- |
| `Microsoft.Identity.Client` latest stable: **4.93.0**, published 2026-12-01, licence MIT. Assets: `net462`, `net472`, `net8.0`, `net8.0-android34.0`, `net8.0-ios18.0`, `netstandard2.0`. There is no `net10.0` asset in 4.93.0; a .NET 10 application consumes the `net8.0` asset. | D | [NuGet: Microsoft.Identity.Client](https://www.nuget.org/packages/Microsoft.Identity.Client) |
| `Microsoft.Identity.Client.Broker` latest stable: **4.93.0**, published 2026-12-01, MIT. Assets: `net462`, `netstandard2.0`; depends on `Microsoft.Identity.Client.NativeInterop` (>= 0.20.7). | D | [NuGet: Microsoft.Identity.Client.Broker](https://www.nuget.org/packages/Microsoft.Identity.Client.Broker) |
| `Microsoft.Identity.Client.Extensions.Msal` latest stable: **4.93.0**, published 2026-12-01, MIT. Assets: `net8.0`, `netstandard2.0`; depends on `System.Security.Cryptography.ProtectedData`. | D | [NuGet: Microsoft.Identity.Client.Extensions.Msal](https://www.nuget.org/packages/Microsoft.Identity.Client.Extensions.Msal) |
| Repository licence: MIT ("MIT License / Copyright (c) Microsoft Corporation"). | D | [MSAL.NET LICENSE](https://github.com/AzureAD/microsoft-authentication-library-for-dotnet/blob/main/LICENSE) |
| .NET 10: the repository README states ".NET 8 and .NET 10 are modern .NET build targets" and that .NET 8 assets are retained while downstream SDKs migrate. An explicit "supported on .NET 10" statement for the published 4.93.0 packages was not found; running the `net8.0`/`netstandard2.0` assets on .NET 10 relies on normal forward compatibility. | D (README) / LV (runtime behaviour, especially NativeInterop on .NET 10 x64/x86/Arm64) | [MSAL.NET README](https://github.com/AzureAD/microsoft-authentication-library-for-dotnet/blob/main/README.md) |
| WAM requires "MSAL.NET 4.52.0 or higher" and is available "on Windows 10 (Version 1703 - Creators Update) and above, as well as Windows Server 2019 and above. MSAL will automatically fallback to a browser if WAM cannot be used." | D | [Using MSAL.NET with Web Account Manager (WAM)](https://learn.microsoft.com/en-us/entra/msal/dotnet/acquiring-tokens/desktop-mobile/wam) (updated 2026-11-02) |
| Enabling WAM: reference `Microsoft.Identity.Client.Broker`, add `using Microsoft.Identity.Client.Broker;`, then `new BrokerOptions(BrokerOptions.OperatingSystems.Windows)` passed to `.WithBroker(options)` on `PublicClientApplicationBuilder`, together with `.WithDefaultRedirectUri()` and `.WithParentActivityOrWindow(...)`. | D | same |
| Parent window handle is mandatory: "To use the broker, it is now required to provide the window handle to which the WAM modal dialog be parented using `WithParentActivityOrWindow` APIs." For WPF, obtain the HWND as described in "Retrieve a window handle (HWND)". | D | same |
| WAM redirect URI to register (under **Mobile and desktop applications**): `ms-appx-web://microsoft.aad.brokerplugin/{client_id}`. "WAM redirect URIs do not need to be configured in MSAL, but they must be configured in the app registration." | D | same |
| WAM limitations: "WAM supports only Microsoft Entra ID and does not work with third-party identity providers"; B2C and ADFS authorities fall back to a browser. | D | same |
| WAM needs an interactive session: "your application MUST be running in the context of an active, interactive Windows user session and be able to display UI"; running as a Windows service, under Task Scheduler (unless as the logged-in user) or via `runas` "will result in errors by design". | D | same |
| System browser: default for .NET 6+; "System browser requires `http://localhost` redirect URI." MSAL "needs to listen on `http://localhost:port`"; configure with `.WithRedirectUri("http://localhost")` and `.WithUseEmbeddedWebView(false)`. | D | [Using web browsers (MSAL.NET)](https://learn.microsoft.com/en-us/entra/msal/dotnet/acquiring-tokens/using-web-browsers) (updated 2026-11-02) |
| Embedded web view on modern .NET requires `Microsoft.Identity.Client.Desktop` and `WithWindowsDesktopFeatures`; not needed if MailBridge uses WAM with system-browser fallback. | D | same |
| Token cache: "In desktop applications, we recommend that you use the cross-platform token cache", provided by `Microsoft.Identity.Client.Extensions.Msal` (`StorageCreationPropertiesBuilder`, `MsalCacheHelper.CreateAsync`, `cacheHelper.RegisterCache(pca.UserTokenCache)`). | D | [Token cache serialization in MSAL.NET](https://learn.microsoft.com/en-us/entra/msal/dotnet/how-to/token-cache-serialization) |
| On Windows the extension encrypts the cache file with DPAPI in the current-user scope: the source's `DpApiEncryptedFileAccessor` calls `ProtectedData.Protect(data, optionalEntropy: null, scope: DataProtectionScope.CurrentUser)` and is selected when `SharedUtilities.IsWindowsPlatform()` is true. | D (source code) | [DpApiEncryptedFileAccessor.cs](https://github.com/AzureAD/microsoft-authentication-library-for-dotnet/blob/main/src/client/Microsoft.Identity.Client.Extensions.Msal/Accessors/DpApiEncryptedFileAccessor.cs), [Storage.cs](https://github.com/AzureAD/microsoft-authentication-library-for-dotnet/blob/main/src/client/Microsoft.Identity.Client.Extensions.Msal/Storage.cs) |
| How tokens obtained through WAM are cached (WAM holds them itself, so the DPAPI file cache may only matter on the browser fallback path). | LV | – |
| WAM error "At least one scope needs to be requested for this authentication flow" occurs if only OIDC scopes such as `offline_access` are requested; a resource scope must be included. | D | WAM page above |
| Requesting scopes for two resources (for example IMAP and POP, both `https://outlook.office.com/`) in one call is fine as they share a resource; mixing with Graph scopes in one request is not documented on the fetched pages. | NC | – |

---

## 5. Entra app registration requirements

| Fact | Status | Source (checked 2026-12-06) |
| --- | --- | --- |
| Supported account types map to `signInAudience`: single tenant `AzureADMyOrg`; multi-tenant `AzureADMultipleOrgs`; multi-tenant plus personal `AzureADandPersonalMicrosoftAccount`; personal only `PersonalMicrosoftAccount`. | D | [Validation differences by supported account types](https://learn.microsoft.com/en-us/entra/identity-platform/supported-accounts-validation) (updated 2026-12-05) |
| With WAM, a per-tenant authority (`WithTenantId`) or an audience excluding personal accounts suppresses the Windows account picker and shows "a generic Microsoft authentication prompt". | D | [WAM page](https://learn.microsoft.com/en-us/entra/msal/dotnet/acquiring-tokens/desktop-mobile/wam) |
| For a product installed at many customers, a multi-tenant registration (`AzureADMultipleOrgs`) owned by the publisher is the natural fit; a per-customer single-tenant registration is the alternative. Neither is prescribed by the fetched pages – this is a design choice. | NC (design choice) | – |
| "Allow public client flows" should be **disabled** unless the app uses device code flow, ROPC, Windows Integrated Auth or Native Authentication. Interactive authorisation-code sign-in (WAM or system browser) is not in that list, so MailBridge does not need it unless a device-code fallback is added. | D | [Public client and confidential client applications](https://learn.microsoft.com/en-us/entra/identity-platform/msal-client-applications) (updated 2026-12-05) |
| Redirect URIs go under the **Mobile and desktop applications** platform: `ms-appx-web://microsoft.aad.brokerplugin/{client_id}` for WAM and `http://localhost` for the system browser. | D | [WAM page](https://learn.microsoft.com/en-us/entra/msal/dotnet/acquiring-tokens/desktop-mobile/wam), [Using web browsers](https://learn.microsoft.com/en-us/entra/msal/dotnet/acquiring-tokens/using-web-browsers) |
| Loopback rule: "the port component (for example, `:5001` or `:443`) is ignored for the purposes of matching a localhost redirect URI", and `http` is acceptable for localhost "because the redirect never leaves the device". | D | [Redirect URI (reply URL) best practices and limitations](https://learn.microsoft.com/en-us/entra/identity-platform/reply-url) (updated 2026-12-05) |
| API permissions: Microsoft's instructions add IMAP/POP permissions from "*Office 365 Exchange Online*" under **APIs my organization uses** (documented explicitly for the application permissions `IMAP.AccessAsApp` / `POP.AccessAsApp`). | D | [EXO-OAUTH] |
| Delegated `IMAP.AccessAsUser.All` / `POP.AccessAsUser.All` are also listed under Microsoft Graph with admin consent not required. Which API entry the delegated permission should be added from in the portal so that the `https://outlook.office.com/...` scope string is honoured is not spelled out on the Exchange page. | LV | [Graph permissions reference](https://learn.microsoft.com/en-us/graph/permissions-reference) |
| User consent default: "By default, all users are allowed to consent to applications for permissions that don't require administrator consent." Microsoft recommends tenants restrict user consent to apps from a verified publisher. | D | [Configure how users consent to applications](https://learn.microsoft.com/en-us/entra/identity/enterprise-apps/configure-user-consent) (updated 2026-08-04) |
| Consequence: in tenants that have restricted user consent (common), a multi-tenant MailBridge registration will need an administrator to grant tenant-wide consent before users can sign in, and publisher verification will matter. Exact behaviour per tenant policy. | LV | – |
| App-only access additionally needs admin consent, `New-ServicePrincipal` and per-mailbox `Add-MailboxPermission` (section 1.4). | D | [EXO-OAUTH] |

---

## 6. MailKit / MimeKit

**Important:** MailKit 5.0.0 (2026-11-10) is a major release with breaking changes relative to 4.x. Code and examples written for 4.x need checking against the [porting guide](https://github.com/jstedfast/MailKit/blob/master/PortingGuide.md).

| Fact | Status | Source (checked 2026-12-06) |
| --- | --- | --- |
| `MailKit` latest stable: **5.0.0**, published 2026-11-10, licence MIT. Assets: `net462`, `net47`, `net48`, `net8.0`, `net10.0`, `netstandard2.0`, `netstandard2.1`. | D | [NuGet: MailKit](https://www.nuget.org/packages/MailKit) |
| `MimeKit` latest stable: **5.0.0**, published 2026-11-10, MIT; now a meta-package over `MimeKit.Core` and `MimeKit.Cryptography`. MailKit depends on `MimeKit.Core` (>= 5.0.0) only. | D | [NuGet: MimeKit](https://www.nuget.org/packages/MimeKit), [MailKit release notes](https://github.com/jstedfast/MailKit/blob/master/ReleaseNotes.md) |
| "MailKit no longer depends on BouncyCastle"; `MailKitLite` is retired. Applications using S/MIME, PGP/MIME, DKIM or ARC must reference `MimeKit.Cryptography` and call `CryptographyModule.Initialize ()`. MailBridge copies messages as opaque MIME and should not need this. | D | [MailKit release notes](https://github.com/jstedfast/MailKit/blob/master/ReleaseNotes.md) |
| Licence text: "MIT License / Copyright (C) 2013-2026 .NET Foundation and Contributors". | D | [MailKit README](https://github.com/jstedfast/MailKit/blob/master/README.md) |
| Supported platforms: ".NET 8.0 and later, .NET Framework 4.6.2 and later, and any platform that implements .NET Standard 2.0 or 2.1". | D | MailKit README |
| SASL: README lists OAUTHBEARER and XOAUTH2. For Exchange the documented class is `SaslMechanismOAuth2 (userName, accessToken)` passed to `client.AuthenticateAsync (oauth2)` after `ConnectAsync ("outlook.office365.com", 993, SecureSocketOptions.SslOnConnect)`. | D | [MailKit ExchangeOAuth2.md](https://github.com/jstedfast/MailKit/blob/master/ExchangeOAuth2.md) |
| `SaslMechanismOAuthBearer` class name and constructor in 5.0.0. Not checked against 5.0 source; Exchange is only documented for XOAUTH2 in any case. | NC | – |
| IMAP extensions implemented by the client include LITERAL+, IDLE, NAMESPACE, UIDPLUS, CONDSTORE, SPECIAL-USE / CREATE-SPECIAL-USE, MOVE, LITERAL-. | D | MailKit README |
| Append: `UniqueId? Append (IAppendRequest request, CancellationToken cancellationToken = default)` and `Task<UniqueId?> AppendAsync (...)`; overloads taking `FormatOptions`; batch form `IList<UniqueId> Append (IList<IAppendRequest> requests, ...)`. | D | [IMailFolder.cs (master)](https://github.com/jstedfast/MailKit/blob/master/MailKit/IMailFolder.cs) |
| `IAppendRequest` members: `Message`, `Flags`, `Keywords`, `InternalDate` (`DateTimeOffset?`), `Annotations`, `TransferProgress`. `AppendRequest` constructors include `(MimeMessage message, MessageFlags flags, DateTimeOffset internalDate)`. | D | [IAppendRequest.cs](https://github.com/jstedfast/MailKit/blob/master/MailKit/IAppendRequest.cs), [AppendRequest.cs](https://github.com/jstedfast/MailKit/blob/master/MailKit/AppendRequest.cs) |
| The nullable `UniqueId?` return is populated from the server's `APPENDUID` response code; 5.0 notes "Append and Replace callbacks report the UID of the new message (if available)". When the server lacks UIDPLUS the result is `null`. | D ("if available") / LV (behaviour against Exchange Online) | [MailKit release notes](https://github.com/jstedfast/MailKit/blob/master/ReleaseNotes.md) |
| 5.0 breaking change: `CopyTo` / `MoveTo` / `Expunge (IList<UniqueId>)` on `IMailFolder` now take `ICopyRequest` / `IMoveRequest` / `IExpungeRequest`; the 4.x overloads taking an `IMailFolder destination` "are now extension methods in `IMailFolderExtensions`, so most calling code should continue to compile unchanged". `MoveTo` returns `UniqueIdMap`. | D | release notes, [IMailFolder.cs](https://github.com/jstedfast/MailKit/blob/master/MailKit/IMailFolder.cs) |
| MOVE emulation: "When `ImapFolder` emulates an operation the server does not natively support (e.g. `MOVE` without the `MOVE` extension or `MULTIAPPEND`), the callbacks are still invoked once per logical operation." | D | release notes |
| 5.0 breaking change: capabilities are now a set – `client.Capabilities.Contains (ImapCapability.Idle)` replaces `client.Capabilities.HasFlag (ImapCapabilities.Idle)`. Use the same pattern to test for UIDPLUS, MOVE and so on (exact enum member names for those not checked). | D (pattern) / NC (other member names) | [PortingGuide.md](https://github.com/jstedfast/MailKit/blob/master/PortingGuide.md) |
| IDLE: 5.0 adds `ImapIdleSession` via `client.CreateIdleSession ()` with `WaitForChangesAsync ()`; it re-issues IDLE automatically and "If the server does not support `IDLE`, the session polls with `NOOP`." `ImapClient.Idle()` still exists in the history; whether it is deprecated in 5.0 was not checked. | D / NC (deprecation) | release notes |
| Read-only open: `FolderAccess Open (FolderAccess access, CancellationToken cancellationToken = default)`. In `ImapFolder` the command is chosen by `access == FolderAccess.ReadOnly ? "EXAMINE" : "SELECT"`. So `FolderAccess.ReadOnly` issues `EXAMINE` (a read-only selection in IMAP; the RFC itself was not re-read for this document). | D (source) | [ImapFolder.cs](https://github.com/jstedfast/MailKit/blob/master/MailKit/Net/Imap/ImapFolder.cs) |
| Fetching does not mark messages read: every message, header, body-part and stream fetch command in `ImapFolderFetch.cs` uses `BODY.PEEK[...]` (for example `"UID FETCH %u (BODY.PEEK[])\r\n"`). Marking as read is a separate explicit `AddFlags (uids, MessageFlags.Seen, true)`. | D (source and FAQ) | [ImapFolderFetch.cs](https://github.com/jstedfast/MailKit/blob/master/MailKit/Net/Imap/ImapFolderFetch.cs), [MailKit FAQ](https://github.com/jstedfast/MailKit/blob/master/FAQ.md) |
| POP3: `GetMessageUid (int, CancellationToken)` and `GetMessageUids (CancellationToken)` on `IMailSpool` (UIDL); the docs say UIDL support should be checked before using them. POP3 extensions listed: TOP, UIDL and others. | D | [IMailSpool.cs](https://github.com/jstedfast/MailKit/blob/master/MailKit/IMailSpool.cs), MailKit README |
| TLS validation: the property is `ServerCertificateValidationCallback` (type `RemoteCertificateValidationCallback?`) on `IMailService`. There is **no** property named `SslCertificateValidationCallback`. | D | [IMailService.cs](https://github.com/jstedfast/MailKit/blob/master/MailKit/IMailService.cs) |
| Revocation: `bool CheckCertificateRevocation { get; set; }` on `IMailService`; the FAQ shows `client.CheckCertificateRevocation = false;` as the opt-out. MailBridge should leave it enabled by default. | D | IMailService.cs, MailKit FAQ |
| Also on `IMailService`: `SslProtocols` (default `SslProtocols.None`, i.e. OS-chosen) and `ClientCertificates`. | D | IMailService.cs |
| 5.0 change: message sizes, offsets and counts are now 64-bit (`long`). | D | release notes |
| A `ProtocolLogger` can be passed to the client constructor; it must be configured so that bearer tokens are not written to logs (redaction behaviour in 5.0 not checked). | D (exists) / NC (redaction) | MailKit README |

#### 6.1 Checked against the 5.0.0 source on 2026-12-09

Every row below was read in the MailKit source at tag `5.0.0` (`https://github.com/jstedfast/MailKit/tree/5.0.0`) on 2026-12-09 and, where a test is named, exercised against Dovecot 2.3.21.

| Fact | Status | Source (checked 2026-12-09) | Consequence in MailBridge |
| --- | --- | --- | --- |
| **POP3 downloads are buffered in memory.** `Pop3Client.GetStream(Async)` returns a `MemoryBlockStream` that `DownloadStreamContext.Parse(Async)` fills with the whole RETR answer; `GetMessage(Async)` parses from the same data. There is no overload that writes to a caller's stream. | D (source) | [Pop3Client.cs, `DownloadStreamContext`](https://github.com/jstedfast/MailKit/blob/5.0.0/MailKit/Net/Pop3/Pop3Client.cs) | To keep a large message out of memory MailBridge issues RETR itself (`Pop3Wire.RetrieveAsync`) and writes the answer straight into a delete-on-close file. Everything else is still done by MailKit over the same connection. Test: `A_download_is_written_straight_to_a_self_deleting_file_and_is_exactly_what_the_server_holds`. |
| `Pop3Client.ConnectAsync(Stream stream, string host, int port, SecureSocketOptions options, …)` uses a stream supplied by the caller. With `SecureSocketOptions.None` the stream is used as it is: no STLS is sent and no TLS is negotiated on top of it. The greeting is read from that stream. | D (source) | [AsyncPop3Client.cs, `ConnectAsync (Stream …)` and `PostConnectAsync`](https://github.com/jstedfast/MailKit/blob/5.0.0/MailKit/Net/Pop3/AsyncPop3Client.cs) | `Pop3Wire` establishes TCP and TLS itself (`SslStream.AuthenticateAsClientAsync` with the operating system's default validation: chain and host name; revocation as configured; no validation callback) and hands MailKit the already-encrypted stream with `None`. For STARTTLS it sends STLS itself before TLS (RFC 2595 §4) and replays the greeting to MailKit, because the server sends no second one. A server that refuses STLS gets no credentials. Tests: `Starttls_is_completed_before_anything_else_is_said`, `A_server_that_refuses_starttls_gets_no_credentials_and_no_unencrypted_session`, `A_certificate_for_another_name_is_refused_with_no_fallback`. |
| `Pop3Stream` applies no time limit of its own to asynchronous reads (`await Stream.ReadAsync (input, start, end - start, cancellationToken)`); the limit set with `Pop3Client.Timeout` is enforced inside MailKit's own `MailKit.Net.NetworkStream`, which a caller-supplied stream bypasses. | D (source) | [Pop3Stream.cs, `ReadAheadAsync`](https://github.com/jstedfast/MailKit/blob/5.0.0/MailKit/Net/Pop3/Pop3Stream.cs), [NetworkStream.cs](https://github.com/jstedfast/MailKit/blob/5.0.0/MailKit/Net/NetworkStream.cs) | The stream MailBridge hands to MailKit applies the configured limit to every asynchronous read and write itself (`Pop3Wire.ClientStream`), so a server that falls silent is given up. Test: `A_server_that_falls_silent_is_given_up_after_the_time_limit_instead_of_being_waited_for_for_ever`. |
| **UIDL is only probed on a non-empty mailbox.** After authentication `ProbeCapabilitiesAsync` asks `UIDL 1` when CAPA did not list UIDL, but only `if (total > 0)`. On success `Pop3Capability.UIDL` is added to `Capabilities`; `SupportsUids` is `Capabilities.Contains (Pop3Capability.UIDL)`. | D (source) | [AsyncPop3Client.cs, `ProbeCapabilitiesAsync`](https://github.com/jstedfast/MailKit/blob/5.0.0/MailKit/Net/Pop3/AsyncPop3Client.cs), [Pop3Client.cs, `OnUidlComplete`](https://github.com/jstedfast/MailKit/blob/5.0.0/MailKit/Net/Pop3/Pop3Client.cs) | "This server has no UIDL" is only concluded from a session whose mailbox held a message. Test: `An_empty_mailbox_does_not_decide_that_the_server_has_no_uidl`. |
| `ImapFolder.GetStreamAsync (UniqueId uid, long offset, long count, …)` fetches `BODY.PEEK[]<offset.count>`; the returned stream holds that range only. | D (source, XML documentation of the package) | [ImapFolderFetch.cs](https://github.com/jstedfast/MailKit/blob/5.0.0/MailKit/Net/Imap/ImapFolderFetch.cs) | Source downloads and the destination's read-back (`ImapSessions.DownloadToTempFileAsync`) fetch in 4 MiB ranges into a delete-on-close file. Test: `Destination_reads_a_large_message_back_through_a_file_that_removes_itself`. |
| The `UniqueId` returned by `AppendAsync` comes from `APPENDUID`; its `Validity` is the UIDVALIDITY the server put into that response code (`ParseUidSet (token, append.UidValidity, …)`). The destination UIDs of `MoveToAsync` come from `COPYUID` in the same way. | D (source) | [ImapFolder.cs, `ProcessAppendResponse`](https://github.com/jstedfast/MailKit/blob/5.0.0/MailKit/Net/Imap/ImapFolder.cs), [ImapEngine.cs](https://github.com/jstedfast/MailKit/blob/5.0.0/MailKit/Net/Imap/ImapEngine.cs) | `AppendResult.UidValidity` and `MoveResult.DestUidValidity` report that value, not the one the connection remembered for the folder. Test: `Append_and_move_report_the_uidvalidity_the_server_returned_not_one_remembered_from_before`. |
| `ImapClient.GetFolder (SpecialFolder)` throws `NotSupportedException` when the server advertises neither SPECIAL-USE nor XLIST and returns null when no folder carries the mark. Folder attributes from LIST are available as `IMailFolder.Attributes` (`FolderAttributes.Trash` …). | D (source) | [ImapClient.cs, `GetFolder (SpecialFolder folder)`](https://github.com/jstedfast/MailKit/blob/5.0.0/MailKit/Net/Imap/ImapClient.cs) | Deleted Items is found by the `\Trash` mark only; no name is ever tried. Test: `Deleted_items_is_only_ever_found_by_the_servers_special_use_mark_never_by_its_name`. |
| `ImapCapability.ObjectID` and `MessageSummaryItems.EmailId` exist; `IMessageSummary.EmailId` is filled from the `EMAILID` fetch item (RFC 8474). MailKit adds `EMAILID` to a FETCH only when the server advertises OBJECTID, even if the caller asked for it. | D (source) | [ImapFolderFetch.cs](https://github.com/jstedfast/MailKit/blob/5.0.0/MailKit/Net/Imap/ImapFolderFetch.cs) | The IMAP source asks for `EmailId` when (and only when) the server announces OBJECTID and uses it as the strong part of the correlation key. Dovecot 2.3.21 has no OBJECTID, so the positive case is **not** covered by an integration test (LV: Fastmail, Cyrus 3.x or another OBJECTID server). `MAILBOXID` is not used: folders are still identified by name. |
| MOVE and UIDPLUS are optional. A relay that removes both from the capability list, strips `APPENDUID`/`COPYUID` and refuses `UID MOVE` shows what the destination does without them. | D (test) | `tests/MailBridge.IntegrationTests/ImapSpyProxy.cs` | Test: `Write_test_on_a_server_without_uidplus_and_move_says_so_and_never_copies_and_deletes`. |

Standards relied on in the same change: POP3 multi-line responses and byte-stuffing, [RFC 1939 §3](https://www.rfc-editor.org/rfc/rfc1939#section-3); STLS, [RFC 2595 §4](https://www.rfc-editor.org/rfc/rfc2595#section-4); special-use mailboxes, [RFC 6154](https://www.rfc-editor.org/rfc/rfc6154); OBJECTID, [RFC 8474](https://www.rfc-editor.org/rfc/rfc8474); quota resources in units of 1024 octets, [RFC 9208 §5.1](https://www.rfc-editor.org/rfc/rfc9208#section-5.1). RFC 9208 §5.1 ("the physical space estimate, in units of 1024 octets") and RFC 8474 §5.1 were fetched on 2026-12-09; the others are cited from the RFCs as published and were not re-fetched.

RFC 8474 §5.1 on EMAILID: it "uniquely identifies the content of a single message"; after COPY or MOVE the server MUST return "the same EMAILID as the source message for the matching destination message"; it "MAY assign the same EMAILID as an existing message upon APPEND". A copy therefore shares the EMAILID of its original, exactly as a copy made in Outlook shares `PR_SEARCH_KEY` (section 7.3): it is a key for a message's lineage, not for one stored occurrence, and the engine tells a copy from a move by whether the original is still in its folder. One consequence for an existing ledger: items of an OBJECTID server that were recorded before 2026-12-09 have correlation keys without EMAILID, so a move of such an item seen afterwards is treated as "new here, gone there" (the old destination copy is kept and a new one is made), not as a move.

---

## 7. Classic Outlook object model / MAPI

### 7.1 Supportability

| Fact | Status | Source (checked 2026-12-06) |
| --- | --- | --- |
| "Microsoft does not currently recommend, and does not support, Automation of Microsoft Office applications from any unattended, non-interactive client application or component (including ASP, ASP.NET, DCOM, and NT Services), because Office may exhibit unstable behavior and/or deadlock when Office is run in this environment." Office applications "assume an interactive desktop and user profile". MailBridge's Outlook source must therefore run in the signed-in user's interactive session, never as a Windows service. | D | [Considerations for server-side Automation of Office](https://support.microsoft.com/en-us/topic/considerations-for-server-side-automation-of-office-48bcfe93-8a89-47f1-0bce-017433ad79e2) |
| New Outlook for Windows: "In new Outlook for Windows, COM add-ins aren't supported." | D | [Overview of the new Outlook for Windows](https://learn.microsoft.com/en-us/microsoft-365-apps/outlook/overview-new-outlook-windows) (`ms.date` 2026-09-11) |
| "VSTO and COM add-ins aren't supported in the new Outlook on Windows." and "VSTO and COM add-ins are still supported in classic Outlook on Windows." | D | [Develop Outlook add-ins for the new Outlook on Windows](https://learn.microsoft.com/en-us/office/dev/add-ins/outlook/one-outlook) (`ms.date` 2026-06-23) |
| COM add-ins are "in maintenance mode". | D | [Identify COM add-ins in your organization](https://learn.microsoft.com/en-us/microsoft-365-apps/outlook/get-started/state-of-com-add-ins) |
| An explicit official sentence that **out-of-process COM automation** (`Outlook.Application` created from another process) and Extended MAPI are unsupported in new Outlook. The fetched official pages speak of COM/VSTO *add-ins* only; new Outlook is described as WebView2-based. The lack of an object model is asserted in Microsoft Q&A and community answers but was not found as an official statement. | NC (official wording) – treat new Outlook as unsupported and detect it | – |
| How to detect reliably that only new Outlook is installed, or that the user has toggled to it, before attempting COM activation. | LV | – |

### 7.2 Events and their limits

| Fact | Status | Source (checked 2026-12-06) |
| --- | --- | --- |
| `Items.ItemAdd`: "Occurs when one or more items are added to the specified collection. This event does not run when a large number of items are added to the folder at once." | D | [Items.ItemAdd event](https://learn.microsoft.com/en-us/office/vba/api/outlook.items.itemadd) |
| The specific threshold of "more than 16 items" is **not** in the current documentation. It comes from an old knowledge-base article (KB 249156, Outlook 2000 era) that could not be retrieved, and from third-party write-ups. Do not rely on any particular number. | NC | – |
| `Items.ItemChange`: "Occurs when an item in the specified collection is changed." No bulk caveat is documented, but the same reliability concern should be assumed. | D / LV | [Items.ItemChange event](https://learn.microsoft.com/en-us/office/vba/api/outlook.items.itemchange) |
| `Folder.BeforeItemMove(Item, MoveTo, Cancel)`: fires when an item is about to be moved or deleted. "It does not fire during auto-archiving or synchronizing operations." For a permanent delete `MoveTo` is Null. | D | [Folder.BeforeItemMove event](https://learn.microsoft.com/en-us/office/vba/api/outlook.folder.beforeitemmove) |
| `Folder.BeforeFolderMove(MoveTo, Cancel)`: same pattern and the same exclusion for auto-archiving and synchronising. | D | [Folder.BeforeFolderMove event](https://learn.microsoft.com/en-us/office/vba/api/outlook.folder.beforefoldermove) |
| Events are only delivered while Outlook and MailBridge are both running and the event source objects are kept alive. | LV | – |

**Design consequence:** events are hints only. Correctness must come from periodic full reconciliation of each folder against the MailBridge ledger.

### 7.3 Property tags and identity

Property names for `PropertyAccessor` use the form `http://schemas.microsoft.com/mapi/proptag/0xIIIITTTT` (the Microsoft example reads `PR_TRANSPORT_MESSAGE_HEADERS` as `.../proptag/0x007D001E`). Type suffixes: `0102` = PT_BINARY, `001F` = PT_UNICODE, `001E` = PT_STRING8, `0040` = PT_SYSTIME.

| Fact | Status | Source (checked 2026-12-06) |
| --- | --- | --- |
| `PropertyAccessor` is the documented way "to get and set item-level properties that are not explicitly exposed in the Outlook object model". | D | [PropertyAccessor object](https://learn.microsoft.com/en-us/office/vba/api/outlook.propertyaccessor) |
| `PR_SEARCH_KEY`: identifier `0x300B`, PT_BINARY → tag `0x300B0102`. "Contains a binary-comparable key that identifies correlated objects for a search." Not changed in a copy operation; unique within "Entire world"; binary comparable. | D | [PidTagSearchKey](https://learn.microsoft.com/en-us/office/client-developer/outlook/mapi/pidtagsearchkey-canonical-property) |
| Caveat for `PR_SEARCH_KEY`: because it is **not** changed by a copy, a copy of a message shares its search key – it identifies a message *lineage*, not a single stored item. It is also "Changeable by client after a copy". | D | same |
| `PR_ENTRYID`: identifier `0x0FFF`, PT_BINARY. "Changed in a copy operation: Yes"; not binary comparable ("use IMAPISupport::CompareEntryIDs"); can be a short-term or long-term identifier. | D | [PidTagEntryId](https://learn.microsoft.com/en-us/office/client-developer/outlook/mapi/pidtagentryid-canonical-property) |
| Whether `EntryID` changes when an item is **moved** between folders in the same store, or between stores (PST ↔ OST ↔ IMAP store). The canonical-property page documents only the copy case. Widely reported to change for PST and cross-store moves; MailBridge must not use EntryID as a durable key. | LV | – |
| `PR_INTERNET_MESSAGE_ID`: identifier `0x1035`, PT_STRING8/PT_UNICODE → Unicode tag `0x1035001F`. "These properties should be present on all email messages." In practice drafts and some locally created items lack it. | D / LV | [PidTagInternetMessageId](https://learn.microsoft.com/en-us/office/client-developer/outlook/mapi/pidtaginternetmessageid-canonical-property) |
| `PR_TRANSPORT_MESSAGE_HEADERS`: identifier `0x007D`, PT_STRING8/PT_UNICODE → Unicode tag `0x007D001F`. "The transport provider can generate the message header information for inbound messages." Not present on sent or locally composed items. | D | [PidTagTransportMessageHeaders](https://learn.microsoft.com/en-us/office/client-developer/outlook/mapi/pidtagtransportmessageheaders-canonical-property) |
| `PR_MESSAGE_DELIVERY_TIME`: identifier `0x0E06`, PT_SYSTIME → tag `0x0E060040`. "This property describes the time the message was stored at the server, rather than the download time". Suitable source for the IMAP internal date of received mail. | D | [PidTagMessageDeliveryTime](https://learn.microsoft.com/en-us/office/client-developer/outlook/mapi/pidtagmessagedeliverytime-canonical-property) |
| Size limits on `PropertyAccessor.GetProperty` for large binary/string properties, and which properties trigger Object Model Guard prompts. | LV | – |

### 7.4 MAPI → MIME conversion (`IConverterSession`)

| Fact | Status | Source (checked 2026-12-06) |
| --- | --- | --- |
| `CLSID_IConverterSession` = `{4e3a7680-b77a-11d0-9da5-00c04fd65685}`; `IID_IConverterSession` = `{4b401570-b77b-11d0-9da5-00c04fd65685}`. | D | [MAPI constants](https://learn.microsoft.com/en-us/office/client-developer/outlook/mapi/mapi-constants) |
| `HRESULT IConverterSession::MAPIToMIMEStm(LPMESSAGE pmsg, LPSTREAM pstm, ULONG ulFlags);` – "Converts a MAPI message to a MIME stream." Remarks: "Supported only for standard Outlook message types." | D | [IConverterSession::MAPIToMIMEStm](https://learn.microsoft.com/en-us/office/client-developer/outlook/mapi/iconvertersession-mapitomimestm) |
| Flag values: `CCSF_SMTP` 0x0002, `CCSF_NOHEADERS` 0x0004, `CCSF_USE_TNEF` 0x0010, `CCSF_INCLUDE_BCC` 0x0020, `CCSF_8BITHEADERS` 0x0040, `CCSF_USE_RTF` 0x0080, `CCSF_PLAIN_TEXT_ONLY` 0x1000, `CCSF_NO_MSGID` 0x4000, `CCSF_GLOBAL_MESSAGE` 0x00200000. | D | MAPI constants |
| `CCSF_SMTP`: "The converter is being passed an SMTP message. This flag must always be set." `CCSF_INCLUDE_BCC`: "BCC recipients of the MAPI message should be included in the MIME stream." `CCSF_NO_MSGID`: "Do not include Message-Id field in outgoing messages." `CCSF_EMBEDDED_MESSAGE`: "Sent/unsent information is persisted in X-Unsent." | D | MAPIToMIMEStm page |
| Vtable order matters for a hand-written COM interop definition: `SetAdrBook`, `SetEncoding`, placeholder, `MIMEToMAPI`, `MAPIToMIMEStm`, three placeholders, `SetTextWrapping`, `SetSaveFormat`, placeholder, `SetCharSet`. "Call **SetEncoding** before using **MAPIToMIMEStm** to perform conversion." | D | [IConverterSession : IUnknown](https://learn.microsoft.com/en-us/office/client-developer/outlook/mapi/iconvertersessioniunknown) |
| Bitness must match: "the bitness of the MAPI application must be the same as the bitness of the MAPI subsystem on the computer that the application is targeted to run on" (the only exception named is Simple MAPI `MAPISendMail`). `IConverterSession` is provided by Outlook's MAPI, so the process that calls it must match Outlook's bitness. | D | [Building MAPI applications on 32-bit and 64-bit platforms](https://learn.microsoft.com/en-us/office/client-developer/outlook/mapi/building-mapi-applications-on-32-bit-and-64-bit-platforms) |
| The documentation's "Applies to" line is "Outlook 2013 | Outlook 2016". Behaviour with current Microsoft 365 Apps builds, whether the message's original `Message-ID`/`Date`/`Received` headers are preserved, and fidelity for non-mail item types. | LV | – |
| Obtaining the `IMessage` for `MAPIToMIMEStm` from the object model via `MailItem.MAPIOBJECT`, and using it from managed code. Not covered by the fetched pages. | NC | – |

### 7.5 Stores, accounts and bitness detection

| Fact | Status | Source (checked 2026-12-06) |
| --- | --- | --- |
| `Store.IsDataFileStore`: true for an Outlook data file "which is either a Personal Folders File (.pst) or an Offline Folder File (.ost)". **But:** "**IsDataFileStore** supports only Exchange stores, and will return **False** for HTTP-type stores such as Hotmail and MSN, and for IMAP stores." It also returns False for Exchange stores not in Cached Exchange mode. It "does not indicate whether the store is located on a local hard drive". | D | [Store.IsDataFileStore](https://learn.microsoft.com/en-us/office/vba/api/outlook.store.isdatafilestore) |
| `Store.ExchangeStoreType` distinguishes "primary Exchange mailbox, Exchange mailbox, Public Folder store, or non-Exchange store" but "does not distinguish among every type of store including Hotmail, HTTP, IMAP". Use `Account.AccountType` for the server type (Exchange, HTTP, IMAP, POP3). | D | [Store.ExchangeStoreType](https://learn.microsoft.com/en-us/office/vba/api/outlook.store.exchangestoretype) |
| `Account.DeliveryStore`: "Returns a **Store** object that represents the default delivery store for the account." Returns Null if the account has no default delivery store. | D | [Account.DeliveryStore](https://learn.microsoft.com/en-us/office/vba/api/outlook.account.deliverystore) |
| Design consequence: classify a store by combining `Account.AccountType`, `Account.DeliveryStore`, `Store.ExchangeStoreType` and `Store.FilePath`, not `IsDataFileStore` alone – a POP3 account's PST and an IMAP account's local cache behave differently under that property. Exact matrix of return values per account type. | LV | – |
| Office bitness rules: Outlook's bitness always equals Office's on the same machine; "The default installation of Office on a 64-bit version of the Windows operating system is 32-bit Office" (statement from a 2015-dated page; current Microsoft 365 defaults may differ). | D (as dated) | [Building MAPI applications on 32-bit and 64-bit platforms](https://learn.microsoft.com/en-us/office/client-developer/outlook/mapi/building-mapi-applications-on-32-bit-and-64-bit-platforms) |
| Registry `Bitness` value: documented for Outlook 2010 only – path `HKEY_LOCAL_MACHINE\Software\Microsoft\Office\14.0\Outlook`, value name `Bitness`, data "either x86 or x64"; comments note the `Wow6432Node` location for 32-bit Office on 64-bit Windows. | D (Outlook 2010, archived blog) | [Bitness: How to identify Outlook 2010 installation is a 32-bit or 64-bit?](https://learn.microsoft.com/en-us/archive/blogs/deva/bitness-how-to-identify-outlook-2010-installation-is-a-32-bit-or-64-bit) |
| The same `Bitness` value under `...\Office\16.0\Outlook` for Outlook 2016/2019/2021/Microsoft 365, including Click-to-Run installs. No official page for 16.0 was found. | NC – needs live validation | – |
| Microsoft's own samples detect bitness differently: via `MsiProvideQualifiedComponent` with the `outlook.x64.exe` qualifier, or by probing known `outlook.exe` install paths (MSI and C2R). Inspecting the PE header of the located `outlook.exe` is a robust fallback. | D | [Check the version of Outlook](https://learn.microsoft.com/en-us/office/client-developer/outlook/mapi/how-to-check-the-version-of-outlook), [Sample – Detecting installed Outlook and its bitness](https://learn.microsoft.com/en-us/archive/blogs/webdav_101/sample-detecting-installed-outlook-and-its-bitness) |

#### 7.5.1 Accounts, delivery folders, profiles and local-only folders (checked 2026-12-09)

| Fact | Status | Source (checked 2026-12-09) |
| --- | --- | --- |
| The `Account` object has exactly these properties: `AccountType`, `Application`, `AutoDiscoverConnectionMode`, `AutoDiscoverXml`, `Class`, `CurrentUser`, `DeliveryStore`, `DisplayName`, `ExchangeConnectionMode`, `ExchangeMailboxServerName`, `ExchangeMailboxServerVersion`, `Parent`, `Session`, `SmtpAddress`, `UserName`; and the methods `GetAddressEntryFromID`, `GetRecipientFromID`. "All properties of the Account object are read-only" (comment in the page's sample). **There is no member for an account's delivery folder.** | D | [Account object (Outlook)](https://learn.microsoft.com/en-us/office/vba/api/outlook.account) (page `updated_at` 2024-03-15) |
| Consequence: the object model tells MailBridge which *store* a POP3 account delivers into, not which *folder*. The helper reports the Inbox of the delivery store (`Store.GetDefaultFolder(olFolderInbox)`), which is where a POP3 account delivers unless the user chose another folder with *Account Settings → Change Folder*. That choice is not visible through the object model. | D (absence of a member) / LV (that the Inbox is the delivery folder in every other case; behaviour of `GetDefaultFolder` on a PST without an Inbox) | same |
| Where Outlook keeps the delivery folder a user chose, and whether it can be read without the object model (for example through the account management API). Not researched; MailBridge does not read it. | NC | – |
| `Application.DefaultProfileName`: "Returns a **String** representing the name of the default profile name. Read-only." "Returns an empty string if no profile has been configured or if there is no default profile for Outlook." | D | [Application.DefaultProfileName property](https://learn.microsoft.com/en-us/office/vba/api/outlook.application.defaultprofilename) (page `updated_at` 2024-03-15) |
| The default profile is a MAPI concept: it "is the profile that is used if you do not explicitly specify one"; it is set with `IProfAdmin::SetDefaultProfile`. MailBridge never calls it. | D | [Setting a Default Profile](https://learn.microsoft.com/en-us/office/client-developer/outlook/mapi/setting-a-default-profile) (applies to Outlook 2013, Outlook 2016) |
| **Profile list in the registry.** Profiles are subkeys of `HKEY_CURRENT_USER\Software\Microsoft\Office\16.0\Outlook\Profiles` for Outlook 2016/2019/2021/Microsoft 365 (`15.0` for Outlook 2013), and of `HKEY_CURRENT_USER\Software\Microsoft\Windows NT\CurrentVersion\Windows Messaging Subsystem\Profiles` for Outlook 2010 and earlier; the default profile's name is the value `DefaultProfile`. No Microsoft reference page that documents these keys was found; the paths appear in Microsoft Q&A answers and community articles only. MailBridge reads the subkey names and `DefaultProfile` (read-only, current user) and treats an empty result as "could not be read". | NC (official) / LV | [Microsoft Q&A, "Outlook profile file path"](https://learn.microsoft.com/en-sg/answers/questions/1048108/outlook-profile-file-path) (community answer) |
| Folders that Outlook synchronises with an IMAP server have the container class `IPF.Imap` (`PR_CONTAINER_CLASS`, tag `0x3613001E`/`001F`). Microsoft documents this for folders that keep that class after an IMAP mailbox was imported into Exchange ("the folders in the Exchange mailbox were created by using an unrecognized class of type `IPF.Imap`"; the fix is to change it to `IPF.Note`). | D | [Cannot view mailbox folders after IMAP migration](https://learn.microsoft.com/en-us/troubleshoot/exchange/move-or-migrate-mailboxes/cannot-view-mailbox-folders-after-imap-migration) (original KB 3050475, `updated_at` 2025-06-25) |
| That a folder of an IMAP account's store whose class is **not** `IPF.Imap` exists only on the computer (Outlook's "This computer only" folders: a local Sent Items, Calendar, Contacts). This is the inference the helper's `HelperLogic.LocalOnly` makes. No Microsoft page states it; a search for an official description of "(This computer only)" on Windows found none. | NC (official) / LV – must be confirmed before the note is trusted | – |

### 7.6 Object Model Guard

| Fact | Status | Source (checked 2026-12-06) |
| --- | --- | --- |
| "The Object Model Guard warns users and prompts users for confirmation when untrusted applications attempt to use the object model to obtain email address information, store data outside of Outlook, execute certain actions, and send email messages." | D | [Security Behavior of the Outlook Object Model](https://learn.microsoft.com/en-us/office/vba/outlook/how-to/security/security-behavior-of-the-outlook-object-model) |
| For cross-process callers (MailBridge's case): "By default, Outlook relies on the existence and the status of an appropriate antivirus software on the client computer to trust cross-process applications: if Outlook detects that antivirus software is running with an acceptable status, Outlook will disable security warnings for the end user." Group Policy programmatic-access settings can override this. | D | same |
| In-process COM add-ins are trusted by default only when they use the `Application` object passed to `OnConnection`. Not applicable to an external agent. | D | same |
| Which of the properties and methods MailBridge uses (`PropertyAccessor.GetProperty` on header and address properties, `SaveAs`, `MAPIOBJECT`) are on the protected list, and prompt behaviour on machines where Windows Security Center does not report healthy antivirus. | LV | [Protected Properties and Methods](https://learn.microsoft.com/en-us/office/vba/outlook/how-to/security/protected-properties-and-methods) (linked, not fetched) |

### 7.7 How signed and encrypted mail is stored (S/MIME)

Source for the first four rows: [MS-OXOSMIME] sections [2.1.3.1 Clear-Signed Message](https://learn.microsoft.com/en-us/openspecs/exchange_server_protocols/ms-oxosmime/6d0deda8-4e31-4949-bdd6-8c2e54d04736) and [2.1.3.2 Opaque-Signed and Encrypted S/MIME Message](https://learn.microsoft.com/en-us/openspecs/exchange_server_protocols/ms-oxosmime/58b44f9e-af38-4068-b100-fcfc8fae91a1) (pages `updated_at` 2024-04-16), fetched 2026-12-09.

| Fact | Status | Source (checked 2026-12-09) |
| --- | --- | --- |
| Clear-signed: message class "SHOULD be set to "IPM.Note.SMIME.MultipartSigned"; otherwise, it MAY be set to "IPM.Note.SMIME"". "The Message object MUST contain exactly one Attachment object." Its content "MUST be set as the entire outer content of a multipart/signed message MIME entity, including a **Content-Type** header field … with the value "multipart/signed" and any original parameters. All other message entity header fields SHOULD be excluded." `PidTagAttachMimeTag` "MUST be set to a value of "multipart/signed""; the file name is "SMIME.txt" or "SMIME.p7m" or not set. | D | [MS-OXOSMIME] 2.1.3.1 |
| "It is important to preserve the entire original outer content of the first body part within a multipart/signed MIME entity without modification, as it is protected by a message signature in its original form, and any modification will invalidate the message signature." | D | [MS-OXOSMIME] 2.1.3.1 |
| Opaque-signed or encrypted: message class "SHOULD have a value of "IPM.Note.SMIME""; "The message body SHOULD NOT be set"; "The message MUST contain exactly one Attachment object", whose content "MUST be set as the inner content of a message MIME entity. Any Content-Transfer-Encoding applied to a MIME entity body MUST be removed". `PidTagAttachMimeTag` "MUST be set to match the media type of a message MIME entity", which "usually has the media type "application/pkcs7-mime" or "application/x-pkcs7-mime"" and can be "application/octet-stream" when the file name ends in ".p7m". | D | [MS-OXOSMIME] 2.1.3.2 |
| The original `Content-Type` header of an opaque message (with its `smime-type`) is kept in a named property (`PS_INTERNET_HEADERS`, name "Content-Type"). MailBridge's PST reader cannot read named properties, and the Outlook fallback does not read this one. | D (exists) / not used | [MS-OXOSMIME] 2.1.3.2 |
| `smime-type` is optional: "The Content-Type header field of all application/pkcs7-mime objects SHOULD include the optional "smime-type" parameter." Values: `enveloped-data` for EnvelopedData, `signed-data` for SignedData (and `certs-only` for a certificate-only SignedData). Example: `Content-Type: application/pkcs7-mime; smime-type=signed-data; name=smime.p7m`. | D | [RFC 8551](https://www.rfc-editor.org/rfc/rfc8551) §3.2, §3.2.2, §3.5.2 |
| What the Outlook object model shows for such an item (the single stored attachment, or the attachments of the decoded message; whether `Body` can be read at all for an encrypted item). | LV | – |
| Whether Exchange Online accepts the rebuilt message by IMAP APPEND and Outlook then verifies the signature. | LV | – |

**Implemented (2026-12-09), `MapiMimeBuilder`:** an `IPM.Note.SMIME*` item with exactly one readable attachment of one of the media types above is no longer rebuilt as "text body plus attachment". For `multipart/signed` the stored entity is parsed only to find its parts and becomes the message body with every byte written out as stored; for the opaque types the CMS object becomes the single body part (base64), with `smime-type` added only for a `.p7m` object whose first bytes are a SignedData or EnvelopedData `ContentInfo`. Nothing is decrypted or verified. That MimeKit 5.0.0 writes a parsed entity back with the signed part unchanged (`MimeEntity.Load` with `MimeContentStorage.Source`, then `MimeMessage.WriteTo`) is asserted by the test, which compares the bytes; it is not taken from MimeKit's documentation, and it has not been confirmed by verifying a real signature. An S/MIME item of any other shape is rebuilt as ordinary mail with a fidelity note. Independently of S/MIME, a file attachment whose stored media type is `multipart/*` or `message/*` is written as `application/octet-stream` with identical bytes (and a note): a leaf part cannot carry a structural media type. Tests: `tests/MailBridge.Pst.Tests/MimeTests.cs` (`Clear_signed_…`, `Encrypted_or_opaque_signed_…`, `Smime_item_that_does_not_have_the_documented_shape_…`, `File_attachment_labelled_with_a_structural_media_type_…`).

---

## 8. PST reading libraries for .NET (closed files, read-only)

| Option | Facts | Status | Source (checked 2026-12-06) |
| --- | --- | --- | --- |
| **[MS-PST] specification** | "[MS-PST]: Outlook Personal Folders (.pst) File Format" – "provides the necessary technical information required to read and write the contents of a Personal Folders File". Published version 11.2, dated 2/18/2025. | D | [[MS-PST]](https://learn.microsoft.com/en-us/openspecs/office_file_formats/ms-pst/141923d5-15ab-4ef1-a524-6dce75aae546) |
| **XstReader.Api** (NuGet) | Latest version **1.0.6**, published **2022-12-13**; licence expression **MS-PL**; target `netstandard2.0`; dependencies `Microsoft.CSharp`, `System.Security.Cryptography.Pkcs`; project URL `https://github.com/iluvadev/XstReader`. | D | [NuGet: XstReader.Api](https://www.nuget.org/packages/XstReader.Api) |
| **XstReader** (iluvadev fork) | "Distributed under the MS-PL license." Fork and evolution of Dijji/XstReader. Opens `.ost` and `.pst` files; exports to HTML, `.msg` or original body format. No release since the 2022 NuGet package was found; last commit date and archive status were not visible. | D (licence, features) / NC (maintenance activity) | [iluvadev/XstReader](https://github.com/iluvadev/XstReader) |
| **XstReader** (Dijji original) | Licence file is "Microsoft Public License (Ms-PL)"; README: "written entirely in C#, requiring only .Net Framework 4, and with no dependency on any Microsoft Office components"; "Distributed under the MS-PL license." | D | [Dijji/XstReader README](https://github.com/Dijji/XstReader/blob/master/README.md), [license.md](https://github.com/Dijji/XstReader/blob/master/license.md) |
| **PSTFileFormat** (Tal Aloni) | The repository `github.com/TalAloni/PSTFileFormat` returned HTTP 404 on the research date and no NuGet package with that id exists. Licence, capabilities and availability could **not** be confirmed. Do not plan around it. | NC | – |
| **Aspose.Email for .NET** | Latest NuGet version 26.11.0 (published 2026-11-30); assets include `net6.0`, `netstandard2.0`. Commercial, proprietary licence; a "Developer Small Business License" covers one developer and one physical deployment location, so redistribution inside an installed product needs one of the OEM-type licences. Prices not recorded. | D | [NuGet: Aspose.Email](https://www.nuget.org/packages/Aspose.Email), [Aspose licence types](https://purchase.aspose.com/policies/license-types/) |
| **Independentsoft PST .NET** | NuGet `Independentsoft.Pst` 2.0.360, `netstandard2.0`, last updated 2026-12-04; described as a library that can create, open, edit and read `.pst` files and export items as `.msg`. Commercial; licence terms and price were not retrieved. | D (existence) / NC (licence terms) | [NuGet: Independentsoft.Pst](https://www.nuget.org/packages/Independentsoft.Pst), [Independentsoft PST .NET](https://www.independentsoft.de/pst/index.html) |

### Recommendation

**Least licence risk for a redistributable product: XstReader.Api (MS-PL).** MS-PL is a permissive licence that allows commercial use and binary redistribution; its conditions (retain notices; any source redistribution of the MS-PL portion stays MS-PL; patent-claim termination clause) should be reviewed by whoever owns licensing for MailBridge. The risk with XstReader is **maintenance**, not licence: the last package release was December 2022, so MailBridge should treat it as code it may have to fork and maintain, wrap it behind its own interface, and pin the version.

If XstReader's fidelity proves insufficient, the fallback is a commercial library (Aspose.Email or Independentsoft) with an OEM/redistribution licence, or reading PSTs through Classic Outlook itself (mounting the PST in a profile and using the section 7 path), which gives Microsoft's own MAPI→MIME conversion at the cost of requiring Outlook.

### Limitations to plan for (all need validation with real files)

| Limitation | Status |
| --- | --- |
| **No MIME reconstruction.** A PST stores MAPI properties, not the original RFC 5322 message. Any pure-.NET reader yields properties, bodies (plain/HTML/RTF) and attachments; MailBridge must synthesise MIME itself (MimeKit), using `PR_TRANSPORT_MESSAGE_HEADERS` where present. The result will not be byte-identical to the original and DKIM signatures will not verify. XstReader has no documented EML/MIME export. | LV |
| **ANSI vs Unicode PST.** [MS-PST] covers both formats. Whether XstReader.Api reads ANSI (Outlook 97–2002) PSTs correctly, including code-page handling, was not confirmed from the fetched pages. | NC |
| **"Compressible" encryption.** [MS-PST] defines the encoding modes; whether XstReader.Api handles compressible and high encryption was not confirmed from the fetched pages. The fork states it opens files "protected by an unknown password". | NC |
| **RTF-only bodies, embedded messages, OLE attachments, named properties, S/MIME items.** XstReader's README notes RTF body support is tied to Windows-specific code in its portable build; fidelity through the API is untested. | LV |
| **Large and damaged PSTs** (multi-gigabyte files, files needing `scanpst`), and memory behaviour on .NET 10. | LV |
| **File must be closed.** A PST open in Outlook is locked; MailBridge must detect this and refuse rather than read a file in flux. | LV |

---

## 9. .NET 10 LTS, WPF and Windows

| Fact | Status | Source (checked 2026-12-06) |
| --- | --- | --- |
| ".NET 10 is a Long Term Support (LTS) release and will be supported ... for three years from November 11, 2025 to November 14, 2028." | D | [.NET 10 release notes README](https://github.com/dotnet/core/blob/main/release-notes/10.0/README.md) |
| Release index on the research date: channel 10.0, release type `lts`, support phase `active`, latest runtime **10.0.15** (2026-11-10), latest SDK **10.0.404**, EOL date 2028-11-14. (.NET 9 reached EOL on 2026-11-10; .NET 11 is the current STS.) | D | [releases-index.json](https://github.com/dotnet/core/blob/main/release-notes/releases-index.json) |
| Policy: "**LTS** releases are supported for three years"; "**Maintenance** support is provided for the last six months of support." | D | [.NET release policies](https://github.com/dotnet/core/blob/main/release-policies.md) |
| WPF ships in .NET 10 and has a "What's new in WPF for .NET 10" article (it describes performance improvements among other changes). | D | [What's new in WPF for .NET 10](https://learn.microsoft.com/en-us/dotnet/desktop/wpf/whats-new/net100) |
| Self-contained publish: `dotnet publish -c Release -r <RID> --self-contained true` produces a folder including "the .NET runtime required to run the app". | D | [.NET application publishing overview](https://learn.microsoft.com/en-us/dotnet/core/deploying/) (updated 2026-12-04) |
| Self-contained caveat: "Publishing an SCD creates an app that doesn't roll forward to the latest available .NET security patch." MailBridge must therefore ship its own updates for each .NET servicing release. | D | same |
| Single-file publish (`-p:PublishSingleFile=true`) exists; trimming WPF applications and Native AOT for WPF were not researched. | D / NC | same |
| Supported Windows client versions for .NET 10 (list last updated 2026-09-28): "11 26H1, 11 25H2, 11 24H2 (IoT), 11 24H2 (E), 11 24H2, 11 23H2 (E), 10 21H2 (E), 10 21H2 (IoT), 10 1809 (E), 10 1607 (E)" on Arm64, x64 and x86. | D | [.NET 10 supported OS versions](https://github.com/dotnet/core/blob/main/release-notes/10.0/supported-os.md) |
| "Windows 10 support is limited to Long-Term Servicing Channel (LTSC) and Enterprise editions only." Windows 10 Home/Pro 22H2 is **not** in the .NET 10 supported list. | D | [Install .NET on Windows](https://learn.microsoft.com/en-us/dotnet/core/install/windows) (`ms.date` 2026-11-11) |
| Windows 10 Home and Pro: "Windows 10 will reach end of support on October 14, 2025. The current version, 22H2, will be the final version of Windows 10". Retirement date listed as 10/15/2025 6:59:59 AM (Pacific-time table). So Windows 10 Home/Pro has been out of support for over a year on the research date. | D | [Windows 10 Home and Pro lifecycle](https://learn.microsoft.com/en-us/lifecycle/products/windows-10-home-and-pro) |
| Whether Windows 10 22H2 machines enrolled in Extended Security Updates count as supported for .NET 10. Not stated on the fetched pages. | NC | – |
| Whether MailBridge actually runs on Windows 10 22H2 (it very probably does technically) and what support stance to publish. | LV / product decision | – |
| x86 and Arm64 are supported architectures, relevant because the Outlook bridge must match Outlook's bitness (section 7.4). "The x64 and x86 emulators are supported on Windows 11 Arm64." | D | supported-os.md |

---

## 10. WiX Toolset

| Fact | Status | Source (checked 2026-12-06) |
| --- | --- | --- |
| Current major version: **WiX v7**. NuGet `wix` (the .NET tool) and `WixToolset.Sdk` are both at **7.0.1**, published 2026-10-26. | D | [NuGet: wix](https://www.nuget.org/packages/wix), [NuGet: WixToolset.Sdk](https://www.nuget.org/packages/WixToolset.Sdk) |
| "WiX v3, v4 and v5 are out of community support". | D | [wixtoolset.org](https://wixtoolset.org/) |
| Source licence: Microsoft Reciprocal License (MS-RL) – "This software is released under the Microsoft Reciprocal License (MS-RL)". MS-RL applies to the WiX toolset itself, not to the MSI packages it produces (the latter point is the conventional reading and was not stated on a fetched page). | D / NC (output licensing) | [WiX LICENSE.TXT](https://github.com/wixtoolset/wix/blob/main/LICENSE.TXT) |
| Open Source Maintenance Fee: "use of the WiX Toolset requires an Open Source Maintenance Fee. While the source code is freely available under the terms of the LICENSE, all other aspects of the project--including opening or commenting on issues, participating in discussions and downloading releases--require adherence to the Maintenance Fee." "In short, if you use this project to generate revenue, the Maintenance Fee is required." Payment is by sponsoring the `wixtoolset` GitHub organisation. | D | [WiX README](https://github.com/wixtoolset/wix/blob/main/README.md) |
| EULA terms (OSMFEULA.txt): the fee covers the **Binary Release**. "The Fee applies only to Users that use the Software as part of revenue-generating activities and have an annual gross revenue greater than or equal to US$10,000. Users whose annual gross revenue is less than US$10,000 are exempt from this Fee." Users who pay separate support/maintenance fees to the maintainers are also exempt. | D | [OSMFEULA.txt](https://github.com/wixtoolset/wix/blob/main/OSMFEULA.txt) |
| "The Fee is not a license fee." The EULA "applies only to the Binary Release and does not limit User's ability to access, modify, or distribute the Software's source code or self-compiled binaries. User may independently compile binaries from the Software's source code without this Agreement, subject to OSI License terms." Non-payment "may result in suspending access to the Binary Release". | D | OSMFEULA.txt |
| The fee is described as monthly ("Monthly Fee and Payment Terms"), with payment terms "set forth by the Project". The **amount** and sponsorship tiers were not retrieved. | NC (amount) | – |
| Enforcement: "The Open Source Maintenance Fee was first introduced in WiX v6, but the EULA acceptance enforcement was implemented in WiX v7". With v7 the build must accept the EULA: `<AcceptEula>wix7</AcceptEula>` in the `.wixproj`, or `wix build -acceptEula wix7 ...`, or once per user/machine with `wix eula accept wix7`. EULA ID for WiX v7 is `wix7` (OSMF version v1.1). | D | [WiX docs: Open Source Maintenance Fee](https://docs.firegiant.com/wix/osmf/) |
| Exactly what a v7 build does when the EULA has not been accepted (error vs warning). | LV | – |
| SDK-style project: a minimal `.wixproj` is `<Project Sdk="WixToolset.Sdk/7.0.1"></Project>`, which "builds an MSI from the .wxs source files in the project directory". Properties such as `DefineConstants` pass values to the preprocessor. | D | [WiX docs: MSBuild](https://docs.firegiant.com/wix/tools/msbuild/) |
| Per-machine MSI authoring specifics for v7 (`Package Scope="perMachine"`, `MajorUpgrade`, `InstallerPlatform`/x86-x64-Arm64 packages, installing a self-contained WPF app plus a bitness-matched Outlook helper). Not extracted from the docs in this session. | NC – check the v7 schema docs when authoring | [WiX docs](https://docs.firegiant.com/wix/) |
| Building a `.wixproj` on the Ubuntu build host: WiX builds are Windows-only in practice (Windows Installer APIs). Not confirmed from a fetched page. | NC / LV | – |

### If the maintenance fee is a problem

MailBridge is a revenue-generating product, so unless the publisher's annual gross revenue is under US$10,000 the fee applies to using the official WiX binaries. Options, none of which were researched in depth:

| Alternative | Note | Status |
| --- | --- | --- |
| Pay the fee (sponsor `wixtoolset`) | Simplest; amount to be confirmed. | NC (amount) |
| Self-compile WiX from source under MS-RL | Explicitly permitted by the EULA; carries a build-maintenance burden. | D |
| Stay on WiX v5 or earlier | Pre-dates the fee, but "out of community support". | D |
| MSIX packaging (Windows SDK tooling) | Different install model; interaction with out-of-process Outlook COM automation and a bitness-matched helper is untested. | NC |
| Other installers (for example Inno Setup, NSIS, Advanced Installer, Visual Studio Installer Projects) | Licences and capabilities not researched; Inno Setup and NSIS produce EXE installers, not MSI. | NC |

---

## 11. Microsoft.Data.Sqlite / SQLite

| Fact | Status | Source (checked 2026-12-06) |
| --- | --- | --- |
| `Microsoft.Data.Sqlite` latest stable: **11.0.0**, published 2026-11-10, licence MIT, single target `net10.0`; depends on `Microsoft.Data.Sqlite.Core` [11.0.0, 12.0.0), `SQLitePCLRaw.bundle_e_sqlite3` (>= 3.0.5) and `SQLitePCLRaw.core` (>= 3.0.5). | D | [NuGet: Microsoft.Data.Sqlite](https://www.nuget.org/packages/Microsoft.Data.Sqlite) |
| The 10.0.x line (latest **10.0.15**, 2026-11-10, `netstandard2.0`) is the one serviced alongside .NET 10 LTS. 11.0.0 belongs to the .NET 11 (STS) wave even though it targets `net10.0`; choose deliberately which servicing line MailBridge follows. | D (versions) / design choice | same |
| `SQLitePCLRaw.bundle_e_sqlite3` 3.0.5 (published 2026-07-27) is licensed Apache-2.0 and, per its NuGet metadata, depends on `SQLitePCLRaw.config.e_sqlite3` and a package with id `SQLite` (>= 3.53.4), which indicates the bundled native SQLite engine version line 3.53.x. | D (metadata) / LV (actual `sqlite_version()` at run time) | [NuGet: SQLitePCLRaw.bundle_e_sqlite3](https://www.nuget.org/packages/SQLitePCLRaw.bundle_e_sqlite3) |
| SQLite itself: "All of the code and documentation in SQLite has been dedicated to the public domain by the authors." | D | [SQLite copyright](https://www.sqlite.org/copyright.html) |
| "Microsoft.Data.Sqlite is a lightweight ADO.NET provider for SQLite." | D | [Microsoft.Data.Sqlite overview](https://learn.microsoft.com/en-us/dotnet/standard/data/sqlite/) |
| WAL is the recommended concurrency approach: "use write-ahead logging to improve performance and concurrency", enabled with `PRAGMA journal_mode = 'wal'`. It is on by default only for databases created by EF Core, so MailBridge must issue the pragma itself. | D | [Async limitations (Microsoft.Data.Sqlite)](https://learn.microsoft.com/en-us/dotnet/standard/data/sqlite/async) |
| "Mixing shared-cache mode and write-ahead logging is discouraged. For optimal performance, remove `Cache=Shared` when the database is configured to use write-ahead logging." | D | [Connection strings (Microsoft.Data.Sqlite)](https://learn.microsoft.com/en-us/dotnet/standard/data/sqlite/connection-strings) |
| WAL restrictions: "All processes using a database must be on the same host computer; WAL does not work over a network filesystem." The ledger database must live on a local disk (for example under `%ProgramData%` or `%LocalAppData%`), never on a redirected or network profile folder. | D | [SQLite: Write-Ahead Logging](https://www.sqlite.org/wal.html) |
| WAL allows concurrent readers with a single writer ("there can only be one writer at a time"); a `-wal` and `-shm` file sit beside the database and the opening process needs write access to the directory. Backups must capture all three files or use the backup API. | D | same |
| Microsoft.Data.Sqlite's async methods are not truly asynchronous (the linked page is titled "Async limitations"); long writes should be kept off the UI thread explicitly. | D | [Async limitations](https://learn.microsoft.com/en-us/dotnet/standard/data/sqlite/async) |
| Behaviour when two MailBridge components (UI process and a 32-bit Outlook helper process) open the same WAL database concurrently on Windows, including busy-timeout tuning. | LV | – |

---

## Tested versions

No row marked "NOT YET VALIDATED LIVE" has been exercised against a real system. Fill in the result and date columns as validation is carried out.

| Component | Version | Role | Result | Date tested | Notes |
| --- | --- | --- | --- | --- | --- |
| .NET SDK on Ubuntu 24.04 | 10.0.404 | Build host | Whole solution builds, including the WPF and Outlook-helper projects (compile only; they cannot run on Linux). All automated suites pass. | 2026-12-07 | `EnableWindowsTargeting` is set in `Directory.Build.props`. |
| Dovecot | 2.3.21 | IMAP/POP3 integration-test server | Pass: byte-identical APPEND, INTERNALDATE, flags, APPENDUID, UID MOVE, read-only EXAMINE, IDLE hint, POP3 without DELE, TLS validation, full engine end to end (`tests/MailBridge.IntegrationTests`). | 2026-12-07 | Stand-in for IMAP/POP3 sources and for APPEND/MOVE semantics. It is not Exchange Online and proves nothing about it. |
| Dovecot | 2.3.21 | Same, connector fixes of 2026-12-09 | Pass: destination write test (also through a relay that removes UIDPLUS and MOVE, and against a second instance with the quota plug-in and an advertised APPENDLIMIT); UIDVALIDITY from APPENDUID/COPYUID after a folder was re-created; Deleted Items by `\Trash` only; streamed read-back of a 5.5 MB message; IDLE stopping on a rejected sign-in and restarting; two overlapping downloads with two fetch connections and none with one; POP3 with one sign-in per listing cycle, streamed RETR with dot-stuffing, implicit TLS and STLS, no-UIDL in linear time. | 2026-12-09 | Dovecot 2.3.21 has no OBJECTID and no APPENDLIMIT of its own: EMAILID is untested against a real server, and the advertised APPENDLIMIT is a configured capability word that Dovecot does not enforce. |
| MailKit | 5.0.0 | IMAP/POP3 client | Pass against Dovecot 2.3.21 (see above). | 2026-12-07 | Major version with breaking changes from 4.x. Not yet run against Exchange Online. |
| Microsoft.Identity.Client | 4.93.0 | OAuth (MSAL.NET) | Compiles; tenant/identity binding unit-tested. **Sign-in itself NOT YET VALIDATED LIVE.** | 2026-12-07 | Interactive, WAM and silent-refresh paths cannot be exercised on the Linux build host. |
| Microsoft.Data.Sqlite | 10.0.15 | Local ledger database | Pass on Linux (all engine suites use a real database file, WAL, `synchronous=FULL`). Not yet run on Windows. | 2026-12-07 | The 10.0.x servicing line was chosen to match the .NET 10 LTS runtime. |
| Exchange Online (IMAP APPEND with OAuth) | – | Migration target | **NOT YET VALIDATED LIVE** | | CAPABILITY, APPENDUID, size limits, throttling, shared mailbox login, security defaults / Conditional Access. |
| Classic Outlook (COM / MAPI, `IConverterSession`) | – | Migration source | **NOT YET VALIDATED LIVE** | | 32-bit and 64-bit; MSI and Click-to-Run; Object Model Guard prompts; event reliability. |
| Windows 11 (24H2 / 25H2 / 26H1) | – | Runtime platform | **NOT YET VALIDATED LIVE** | | WPF UI, WAM broker, DPAPI token cache, MSI install. |
| Windows 10 22H2 | – | Runtime platform (out of support) | **NOT YET VALIDATED LIVE** | | Not on the .NET 10 supported list; support stance to be decided. |
| WiX Toolset | 7.0.1 | MSI authoring | **NOT YET VALIDATED LIVE** | | Requires a Windows build agent and OSMF EULA acceptance. |
| XstReader.Api | 1.0.6 | PST reading | Loads and runs on .NET 10; adapter unit-tested with an in-memory reader. **NOT YET VALIDATED against a real PST file.** | 2026-12-07 | ANSI and Unicode PSTs, compressible encryption, large files. Opt-in test: `MAILBRIDGE_TEST_PST=<path>`. |

---

## Known limitations and unverified items

Items that could change the design are listed first.

1. **Exchange Online IMAP capabilities are undocumented.** No fetched Microsoft page lists UIDPLUS, MOVE, SPECIAL-USE or LITERAL+; IDLE is only implied. Capture a real `CAPABILITY` response (before and after authentication) and record it here. Until then MailBridge must work without `APPENDUID`.
2. **No documented IMAP connection or throttling limits for Exchange Online.** Concurrency and back-off settings are guesses until measured.
3. **Which message size limit applies to IMAP APPEND** (35 MB send, 36 MB receive, or the mailbox's configured `MaxReceiveSize`), how size is measured, and the error returned are unverified. The 150 MB "migration" limit explicitly does not apply to third-party tools.
4. **Security defaults and Conditional Access.** Microsoft states that with security defaults enabled "POP3 and IMAP4 are automatically disabled in Exchange Online"; whether that blocks OAuth IMAP too, and whether "Other clients" legacy-auth Conditional Access policies catch OAuth IMAP, is unverified. This could prevent MailBridge from working at all in default-configured small tenants.
5. **Shared mailbox login.** Documented form: delegate's token with the shared mailbox address as the XOAUTH2 `user=`. The alternative `user@domain\sharedMailboxName` form is a community report. The mailbox permission the delegate needs is not documented.
6. **App-only token scope discrepancy.** Microsoft's page says `https://outlook.office365.com/.default` for the token request; MailKit's guide uses `https://ps.outlook.com/.default` for IMAP/POP3. Test both. Certificate credentials for this flow are shown only in MailKit's sample, not on the Exchange page.
7. **Admin consent for delegated IMAP/POP scopes** is unverified for the `https://outlook.office.com/` resource; many tenants restrict user consent regardless, so plan for an admin-consent step and publisher verification.
8. **New Outlook for Windows.** Official pages say COM and VSTO *add-ins* are unsupported; no official sentence was found covering out-of-process COM automation or MAPI. Treat new Outlook as unsupported, and work out a reliable detection method.
9. **`ItemAdd` threshold.** The documentation says the event "does not run when a large number of items are added to the folder at once" but gives no number; the "more than 16" figure could not be confirmed from an official source.
10. **`EntryID` stability across moves and stores** is not documented beyond "changed in a copy operation"; `PR_SEARCH_KEY` is shared by copies. Neither is a sufficient durable identity on its own.
11. **`Store.IsDataFileStore` returns False for IMAP stores and HTTP-type stores**, so it cannot be the sole test for "is this a local data file".
12. **Registry `Bitness` value** is documented only for Outlook 2010 (`Office\14.0\Outlook`) in an archived blog; the `16.0` location is unconfirmed.
13. **`IConverterSession` on current Outlook builds** – the documentation applies to "Outlook 2013 | Outlook 2016"; header preservation, non-mail items and use from managed code via `MAPIOBJECT` are unverified.
14. **Object Model Guard prompts** for the specific calls MailBridge makes, on machines without healthy antivirus status, are unverified.
15. **MailKit 5.0.0 is a breaking major release.** `SslCertificateValidationCallback` does not exist (the property is `ServerCertificateValidationCallback`); capability checks, `MoveTo`/`CopyTo` and IDLE usage changed. `SaslMechanismOAuthBearer` naming and `ImapCapability` member names in 5.0 were not checked.
16. **MSAL.NET 4.93.0 has no `net10.0` asset.** It should run on .NET 10 via the `net8.0` asset, and the broker via `netstandard2.0` plus native interop; verify on x64, x86 and Arm64.
17. **WiX Open Source Maintenance Fee amount** was not retrieved; build behaviour when the v7 EULA is not accepted is unverified; whether WiX can build on the Linux host is unconfirmed.
18. **PSTFileFormat (Tal Aloni)** could not be found (HTTP 404) – licence and status not confirmed.
19. **XstReader.Api** – ANSI PST support, compressible/high encryption handling and maintenance activity since December 2022 are not confirmed; it provides no MIME reconstruction.
20. **Independentsoft and Aspose licence terms and prices** were not retrieved beyond the facts in section 8.
21. **Graph `PidTagMessageFlags` workaround** has no official documentation; treat as unsupported.
22. **Windows 10 22H2** is out of support and absent from the .NET 10 supported OS list; ESU status for .NET support is not confirmed.
23. **GitHub API access was unavailable** during this research, so repository metadata (last commit dates, archive flags) for XstReader and others could not be read; only raw files, NuGet metadata and rendered pages were used.
24. **Pages not fetched** although linked above as further reading: the generic OAuth client-credentials flow article, the Outlook "Protected Properties and Methods" list, and the WiX v7 schema reference.
25. **The IMAP throttling text is not documented by Microsoft.** "Request is throttled. Suggested Backoff Time: n milliseconds" is known from client reports only (section 2.3). MailBridge honours the time when the text has that form; capture a real throttled response from Exchange Online and record it here.
26. **EMAILID (RFC 8474)** is requested where a source server announces OBJECTID, but no server with OBJECTID was available for a test (section 6.1).
27. **POP3 connection set-up is MailBridge's own** (TCP, TLS or STLS, then MailKit on the encrypted stream) so that RETR can be streamed (section 6.1). It is tested against Dovecot with implicit TLS and with STLS; it has not been run against Exchange Online POP3, Gmail or an old server with APOP only.
28. **An account's delivery folder is not exposed by the Outlook object model** (section 7.5.1). The Inbox of the delivery store is marked instead; a folder chosen with *Change Folder* is not detected.
29. **The Outlook profile list comes from registry keys that Microsoft does not document on a reference page** (section 7.5.1). If the keys are absent or different, only the running profile is shown and a warning says so.
30. **"Only on this computer" folders of IMAP accounts are inferred from the folder class** (`IPF.Imap` or not); the inference is unconfirmed (section 7.5.1).
31. **S/MIME through the Outlook object model** is unverified: what `Attachments` and `Body` return for signed and encrypted items decides whether the preserved-wrapper path of section 7.7 is ever taken for the Outlook connector (it is for PST files, by the file format).

[EXO-OAUTH]: https://learn.microsoft.com/en-us/exchange/client-developer/legacy-protocols/how-to-authenticate-an-imap-pop-smtp-application-by-using-oauth
