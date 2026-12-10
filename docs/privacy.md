# Privacy and data handling

What *SnelsonServer MailBridge* stores, where, what leaves the computer and how to remove it.
Derived from the code: the database schema (`src/MailBridge.Storage/Migrations.cs`), the hosting
layer and the connectors.

> **Validation status.** Developed and tested on Linux with synthetic accounts and a local
> Dovecot server. Nothing here has been validated on Windows, with Outlook or against Exchange
> Online. In particular the DPAPI protection, the pipe access control and the Health folder
> permissions are implemented but have never been exercised on Windows. The desktop application
> (`MailBridge.UI.exe`) is not in this repository; its handling of data is not covered.

See also: [admin-guide.md](admin-guide.md) · [permissions-matrix.md](permissions-matrix.md) ·
[database-schema.md](database-schema.md) · [reports.md](reports.md)

## Summary

* MailBridge has **no backend**. There is no vendor service, no telemetry, no update check and no
  licence check in the code. Mail goes from the source directly to Exchange Online.
* Everything MailBridge keeps is on the computer it runs on, under the Windows user's profile,
  plus one small health file per user in a machine folder.
* Message bodies, attachments and raw MIME are never written to the database, the log, the
  control channel, the health snapshot or a report.

> **Folders outside the selection.** MailBridge reads only the folders that are mapped, with one exception:
> for a replication set in *Full Mirror* with deletion handling on, before a deletion is proposed MailBridge
> lists the source account's other folders and reads message headers there to check that the message was not
> simply filed outside the selection. Those headers are compared in memory and never stored; the check runs at
> most once per full-reconciliation interval per set. With the default policy (*Mirror Moves*) and with
> *Copy Only*, unmapped folders are never read.

## 1. What is stored locally

### State database: `%LocalAppData%\SnelsonServer\MailBridge\state.db` (SQLite, not encrypted)

| Kind of data | Where (table) | Notes |
| --- | --- | --- |
| Configuration: account names, mail addresses, server host, port and login name, Outlook profile/store id and store file path, PST path, tenant id, signed-in identity (UPN), mailbox address, MSAL home-account id, certificate thumbprint, replication sets and mappings with folder paths | `source_account`, `target_mailbox`, `replication_set`, `mapping`, `mapping_revision` | JSON. No passwords, tokens or keys. |
| Job details: customer, engineer, reference, notes; engine settings | `meta` | Printed on reports. |
| Source folder catalogue: provider folder id, path, special-folder role, item count, scan times, last error text | `source_folder`, `scan`, `set_folder` | |
| One row per tracked source message occurrence: provider item id (IMAP UID, Outlook EntryID, POP3 UIDL, PST node id), correlation key (hash), header fingerprint (hash), content fingerprint (hash, once the message has been uploaded or compared), **Message-ID**, size, received date, Date header, flags, body-available flag, state, decision and reason | `tracked_item`, `observation` | Hashes are truncated SHA-256 values. The header fingerprint is computed from Message-ID, Date, From, To, Cc and Subject; those values themselves are not stored, except the Message-ID. |
| **Subject** of a tracked message | `tracked_item.subject`, `activity.subject` | **Only when subject logging is switched on** (below). Otherwise always empty. |
| Destination index: for every message in a mapped destination folder, whether MailBridge created it or not: UID, header fingerprint, Message-ID, size, internal date | `target_folder`, `target_index` | Needed to recognise existing messages and MailBridge's own writes. No content. |
| Bindings: which destination message (mailbox, folder path, UIDVALIDITY, UID) belongs to which source item, ownership, verification level, fingerprints, size; evidence notes | `binding`, `evidence` | |
| Operation ledger and write journal: kind, state, attempts, folder paths, sizes, fingerprints, internal date, error class and error text | `operation`, `attempt` | |
| Approvals, conflicts, issues: summaries naming folder paths, account names and mailbox addresses; provider and server error texts; the engineer's reasons | `approval`, `conflict`, `issue` | Free text from servers and connectors is stored as received (trimmed). |
| Activity: time, account name, folder path, action, outcome, duration, size, detail (for example the destination mailbox address and path) | `activity` | Pruned after `activityRetentionDays` (default 30). |
| Audit trail: actor, action, detail (ids, counts, reasons) | `audit` | Not pruned. The actor recorded for control-channel requests is the fixed text `user`. |
| Verification runs and per-folder results (counts, paths, discrepancy texts) | `verification_run`, `verification_result` | |

The database is protected by the file permissions of the user profile only. Anyone who can read
the profile can read it.

### Never stored

| Data | Where it exists instead |
| --- | --- |
| Message bodies, attachments, raw MIME | In transit only: a temporary spool file (below) and the TLS connections. |
| Correspondents' addresses (From/To/Cc) | Only inside the hashed header fingerprint. Not stored in clear by the engine. |
| Passwords, access tokens, refresh tokens, private keys | Section 2. |

### Temporary spool files: `%LocalAppData%\SnelsonServer\MailBridge\spool\`

A message being uploaded, fingerprinted or deep-verified is written to a `*.tmp` file here (the
IMAP, POP3 and PST connectors always spool to a file; the Outlook helper writes the MIME file the
agent names, and in its fallback path a private `mbh-*` work folder for attachments). Lifetime:

* the files are opened delete-on-close and disappear when the operation finishes;
* anything left behind by a crash or power loss is deleted at the next agent start;
* the `mbh-*` folder is deleted after each conversion (per [outlook-connector.md](outlook-connector.md) §3).

The spool is not encrypted by MailBridge. Uploads wait when the drive has less than
`minFreeDiskBytes` free.

### Subject logging (opt-in)

`settings.logSubjects` is **off by default**. When on:

* the subject of each newly observed source message is stored in `tracked_item.subject`;
* activity rows for uploads, duplicate skips, moves and soft deletions carry the subject;
* the queue view returned over the control channel includes the subject.

Whether on or off: subjects are never written to the log file, the health snapshot, reports or
the diagnostics bundle. Switching the setting off again stops new subjects being recorded and
hides them in the queue view, but **does not erase** subjects already stored in the database.

### Logs: `%LocalAppData%\SnelsonServer\MailBridge\logs\`

One text file per day, deleted after 14 days. Engine log lines are written with operation ids,
account/mailbox ids, error classes and exception type names. Every line, whatever its origin,
passes a scrubber that replaces:

* `Bearer …` / `Basic …` credentials,
* JWT-shaped strings (`eyJ….….…`),
* `password`, `passwd`, `pwd`, `secret`, `token`, `refresh_token`, `access_token`,
  `client_secret`, `authorization` followed by `=` or `:` and a value,
* runs of 120 or more base64 characters,

and flattens line breaks. The agent start line contains the Windows user name. The scrubber is
a safety net; it does not remove mail addresses or folder names if a message contains them.

## 2. Where secrets live

| Secret | Location | Protection |
| --- | --- | --- |
| Source IMAP/POP3 passwords | `…\MailBridge\secrets\<hash>.bin` | Windows DPAPI, current-user scope, with a fixed application entropy value. The file name is a hash of the account key. There is no plain-text mode; on a platform without DPAPI nothing is persisted. A file copied to another user or computer cannot be decrypted and the password is simply asked for again. |
| Microsoft sign-in tokens (delegated) | `…\MailBridge\identity\identity.cache` | Written by the MSAL cache helper, which encrypts with DPAPI for the current user on Windows ([compatibility.md](compatibility.md) §4). When the Windows account broker is used, how much is held by the broker rather than this file is **not verified**. |
| Microsoft sign-in tokens of a source hosted by Microsoft 365 (`auth` = `microsoft-oauth`) | The same `identity.cache` | As above. No password exists for such an account. |
| Certificate private key (optional app-only mode) | Windows certificate store (`CurrentUser\My`, then `LocalMachine\My`) | Never copied into MailBridge files; the configuration holds the thumbprint only. A key that Windows reports as exportable is refused, so the key cannot leave the computer through an export. |
| Access token in use | Process memory | Never logged or persisted by MailBridge itself. |
| Entra client id, tenant id | Registry / `state.db` | Not secrets. The app registration is a public client; the product contains no client secret. |

## 3. What crosses the local control channel

The pipe `SnelsonServer.MailBridge.<user SID>` connects the agent with the desktop application
and the CLI of the same Windows user. It is created for the current user only, and network
(remote) clients are denied explicitly.

| Direction | Content |
| --- | --- |
| Client → agent | Commands; configuration (accounts, sets, mappings, settings, job details); reasons for approvals and acknowledgements; **a source-account password when an account is saved** (`sources.save`, write-only); what a completed Microsoft sign-in reported (tenant id, user name and MSAL's account identifier, never a token). |
| Agent → client | Status and counters, account and mailbox lists (with `hasSecret` true/false, never the secret), folder lists, queue, activity, issues, conflicts, approvals, verification results, file paths of exports. Subjects only with subject logging on. |

No request returns a password or token, and no request accepts or returns message content.
Microsoft tokens do not cross the pipe: the agent reads them from the shared per-user token
cache. Note that the comment in `IpcProtocol` says no credentials ever cross the channel; the
source password on `sources.save` is the one exception, and it stays on the local machine
between two processes of the same user.

## 4. Health snapshot

`%ProgramData%\SnelsonServer\MailBridge\Health\<DOMAIN_user>.json`, rewritten every 30 seconds.
Fields are listed in [admin-guide.md](admin-guide.md#10-health-snapshot): version, the Windows
user name, heartbeat time, state, counts (accounts, mappings, items, bytes, queue, conflicts,
errors), last successful scan time, sign-in-required flag, cutover readiness.

It contains **no** mail address, folder name, subject, credential or content. It is the only
MailBridge data readable outside the user's profile: by that user, administrators and SYSTEM
(the RMM). It can be switched off per user (`healthSnapshotEnabled`) or per machine
(`HealthSnapshots` = 0).

## 5. Reports

Details and the redaction rules are in [reports.md](reports.md).

* Reports never contain subjects, Message-IDs or message content, redacted or not.
* A **full** report contains account names, mail addresses, folder paths, device name, Windows
  user name, job details and free text such as error messages.
* A **redacted** report (the CLI default; `--full` switches it off) replaces the local part of
  addresses, account labels, deeper folder path segments, mapping ids, device name and user
  names with stable tokens. Domains, top-level folder names, customer, engineer, reference and
  set names stay readable by design. Redaction is pseudonymisation, not encryption: the tokens
  can be recomputed by anyone who has the state database.
* Reports are written only to a local folder: the user's `reports\` folder unless another is
  given. MailBridge does not send them anywhere.

The **diagnostics bundle** and the **configuration export** are not redacted in this sense:
they contain addresses, host names, folder paths and error texts, but no passwords, tokens,
subjects or content (the MSAL home-account id is removed from the configuration export). See
[admin-guide.md](admin-guide.md#11-logs-and-the-diagnostics-bundle).

## 6. Network endpoints contacted

| Endpoint | Purpose | By |
| --- | --- | --- |
| The configured source IMAP/POP3 server (`host`:`port` of each account) | Read mail. TLS from the first byte or mandatory STARTTLS; certificate chain and host name always validated; no unencrypted mode. | Agent |
| `login.microsoftonline.com` (Microsoft identity platform, through MSAL; the system browser or the Windows account broker during interactive sign-in) | Obtain and refresh tokens for the scope `https://outlook.office.com/IMAP.AccessAsUser.All` (for a POP3 source hosted by Microsoft 365, `https://outlook.office.com/POP.AccessAsUser.All`; in certificate mode, `https://outlook.office365.com/.default`). The exact set of Microsoft hosts MSAL and the broker contact is theirs to define and **not verified** here. | Agent (silent), desktop application (interactive) |
| `outlook.office365.com:993` (or another Exchange Online host from the fixed list in [entra-setup.md](entra-setup.md) §7) | IMAP over TLS with OAuth: index folders, APPEND, UID MOVE, flag updates, verification reads. A Microsoft token is never presented to a host outside that list; the rule is applied when an account is saved and again before each connection. | Agent |
| The same hosts, port 993 or 995, for a **source** hosted by Microsoft 365 | Read mail over IMAP or POP3 with a Microsoft sign-in (scope `IMAP.AccessAsUser.All` or `POP.AccessAsUser.All`). | Agent |
| Certificate revocation and trust infrastructure (CRL/OCSP/AIA URLs named in the server certificates) | Made by the operating system's TLS stack because revocation checking is on by default. Per source account it can be switched off with `checkRevocation=false`. | Windows, on the agent's behalf |

Nothing else. The Outlook connector uses no network itself: it reads what Outlook has locally
and never asks Outlook to download anything. The PST connector reads a local file. The
deployment scripts download only the installer location they are given.

## 7. What is written to Microsoft 365

Copies of the source messages (as they are, or as rebuilt MIME for Outlook/PST sources), with
the read, flagged, answered and draft flags and the original received time. MailBridge adds no
marker header and no tracking data to the messages. See [rollback.md](rollback.md).

## Removing data

| Data | How to remove |
| --- | --- |
| One user's state (database, stored source passwords, cached sign-ins, logs, spool) | As that user: `MailBridge.exe --remove-local-state --confirm "DELETE MIGRATION STATE"`. It stops MailBridge, signs the user out, deletes those items and says what it removed. Exported reports in `reports\` and the window preferences are kept; delete them by hand if they must go too. Nothing happens without the exact confirmation text. Read the warning in [installation.md](installation.md#removing-mailbridge) first: this destroys the ownership and duplicate-prevention record. No mailbox content is touched. |
| All per-user state of every profile on the computer (including default reports) | `Uninstall-MailBridge.ps1 -RemoveUserData -ConfirmRemoveUserData 'DELETE MIGRATION STATE'`, or, with MailBridge stopped, delete `%LocalAppData%\SnelsonServer\MailBridge\` by hand. The same warning applies. |
| A single source password | Removing the source account removes its secret file. (An account that still has mappings cannot be removed.) |
| Health snapshots | Removed by uninstall; a running agent rewrites its own. |
| Deployment logs | `%ProgramData%\SnelsonServer\MailBridge\Logs\`, by hand after uninstall. |
| Exported reports, diagnostics bundles, configuration exports saved elsewhere | By hand; MailBridge keeps no list of them beyond audit entries. |
| Subjects already recorded | No function removes them selectively; they go with the database. |
| Microsoft sign-in | Deleting `identity\` removes MailBridge's token cache. Sign-in state held by Windows (account broker) and the consent recorded in the tenant are outside MailBridge; revoke them in Windows account settings and in Entra. |
| Certificates | Remove from the Windows certificate store by hand. |

Uninstalling, or deleting state, never deletes mailbox content in Outlook, PST files, the source
server or Microsoft 365.
