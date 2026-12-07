# Troubleshooting

Symptom → cause → action, built from the issue codes, error texts and exit codes in the code.

> **Validation status.** Nothing has been validated on Windows, with Outlook or against Exchange
> Online. The engine behaviour in this document was exercised on Linux against synthetic sources
> and a local Dovecot server. Which exact error Exchange Online or Outlook returns in each
> situation is **not verified**; rows that depend on it say so. Installer problems are in
> [installation.md](installation.md#troubleshooting).

Where to look first:

| Source | How |
| --- | --- |
| State, queue, readiness reasons | `MailBridge.exe --status` (add `--json` for everything) |
| Open issues, each with a remediation text | The application's issue list (agent API `issues.list`); also in reports |
| Conflicts and approvals | The application (agent API `conflicts.list`, `approvals.list`) |
| Log | `%LocalAppData%\SnelsonServer\MailBridge\logs\mailbridge-yyyyMMdd.log` |
| Fleet view | `deploy\Get-MailBridgeHealth.ps1` or `MailBridge.exe --health-check` |

Several actions below (approve, acknowledge, resolve a conflict, retry or cancel a queued
operation, safety stop) exist only in the agent API used by the desktop application; the command
line has no switch for them. See [admin-guide.md](admin-guide.md#9-command-line-reference-mailbridgeexe).

## 1. States and exit codes

### Engine state (`--status`)

| State | Text shown | Meaning |
| --- | --- | --- |
| `idle` | No active mappings | Nothing is mapped (or every mapping is paused or unresolved). |
| `paused` | Paused — monitoring is not running | Global pause. Source changes are not being observed. |
| `auth-required` | Waiting for sign-in | A source or destination needs credentials. Other accounts continue. |
| `offline` | An account is unavailable — unaffected accounts continue | A source or destination cannot be reached. Nothing is inferred about it meanwhile. |
| `backfilling` | Backfilling history — new mail has priority | Historical uploads are queued, or a mapped folder has not had its first complete scan. |
| `reconciling` | Reconciling changes | Work is queued or being correlated, or scans are not current. |
| `attention` | Waiting for engineer review | Only blocked operations, open conflicts or failed operations remain. |
| `monitoring` | Up to date — Monitoring | Nothing outstanding. |

When history import is held back by a device condition the text also says why (configured
hours, on battery, metered connection).

### Health state (snapshot) and CLI exit codes

| Health `state` | Condition |
| --- | --- |
| `paused` | Global pause |
| `attention` | Sign-in required, open conflicts, or blocked operations |
| `error` | Open (unacknowledged) errors or failed operations |
| `idle` | Up to date |
| `syncing` | Anything else |
| `stopped` | Written once when the agent exits cleanly |

| Exit code | Meaning | Typical action |
| --- | --- | --- |
| 0 | OK | – |
| 1 | Error (also: unreadable snapshot in the PowerShell health script) | Read the message; check the log. |
| 2 | Invalid arguments / unknown set or mapping id | Check the command line. |
| 3 | Not running, or no user session | Section 2. Normal when the user is signed out. |
| 4 | Attention: errors, failed operations, conflicts, blocked operations | Sections 3–6. |
| 5 | Sign-in required | Section 3. |
| 6 | Stale heartbeat (snapshot older than 10 minutes) | Section 2. |
| 7 | `--verify` found discrepancies; or `Get-MailBridgeHealth.ps1 -RequireCutoverReady` and not ready | [cutover-checklist.md](cutover-checklist.md). |

## 2. Agent, health and monitoring

| Symptom | Cause | What to do |
| --- | --- | --- |
| CLI prints "MailBridge is not running for this user…" (exit 3) | No agent in this Windows session. The CLI only reaches the agent of the user it runs as. From SYSTEM there is never one. | Run the command as the migrating user, in their session. Start MailBridge from the Start menu. |
| `MailBridge.Agent.exe` exits immediately with code 3 | It was started without an interactive session or as SYSTEM. By design. | Start it in the user's desktop session. Never as a service or scheduled SYSTEM task. |
| Agent exits with code 1 | Start-up failed; the last log line says "Agent failed to start: …". | Read the log. A database from a newer version gives "…at schema version N, but this build only understands up to M": install the newer version. |
| Health check exit 3, "stopped" or no information | The agent exited cleanly, the user is signed out, or MailBridge was never started for the user. | Expected for signed-out users. Otherwise start MailBridge. |
| Health check exit 6, "no heartbeat for N minute(s)" | The snapshot is older than 10 minutes: the agent hung, crashed or was killed without a clean stop, or the computer was asleep with the user signed in. | Ask the user to open MailBridge; check the log. After a restart the engine recovers by itself (interrupted writes are inspected before retry). |
| No snapshot file is ever written | The Health folder does not exist (it is created only by the installer), or snapshots are switched off (`healthSnapshotEnabled`, or registry `HealthSnapshots` = 0). The log shows "Health snapshot could not be written" for permission problems. | Repair the installation; check the two switches. |
| "health snapshot unreadable" (exit 4 from the CLI, 1 from the script) | A snapshot file is damaged or unreadable. | Delete it; the agent rewrites it within 30 seconds. |
| Status shows a monitoring gap (`monitoringGapFrom`/`To`), activity "gap-detected" | At agent start the last heartbeat was older than the larger of 180 s and three poll intervals: MailBridge was not running in between (shutdown, sign-out, crash, or sleep that ended with an agent restart). Every folder has been flagged for a complete rescan. | Let the rescans finish; moves and deletions made during the gap are worked out from the complete listings. Run a verification afterwards. The gap stays in the status and in reports as a record. |
| Computer slept and resumed while the agent kept running | **No gap is recorded in this case**: the gap check runs only when the agent starts. After resume the elapsed poll and reconcile intervals make every monitored folder due for a scan. | If the outage mattered, request a delta (`--delta`) and verify. |
| "The local state database failed its integrity check" (`database-integrity`) | SQLite reported corruption at start. | Stop MailBridge. Restore the data folder from a backup, or start a new migration state. Ownership cannot be rebuilt from content alone; see [admin-guide.md](admin-guide.md#12-backup-and-moving-a-job-to-another-computer). |
| History is not being imported although the state is healthy | Backfill is held back: outside `backfillHours`, on battery with `pauseOnBattery`, or on a metered connection with `pauseOnMetered`. New mail and moves still run. | Change the setting or wait. |
| Uploads stop, issue `disk` "The local disk is full or nearly full." | Less than `minFreeDiskBytes` (default 512 MiB) free on the drive holding the spool folder, or a disk-full error while spooling. Retried every 5 minutes. | Free space. Work resumes by itself. |

## 3. Sign-in to Microsoft 365 (`auth-required`, exit code 5)

Issue text: "Sign-in is required for …". Remediation: "Open the account and choose
Reauthenticate. Other accounts keep working." The explanations below are the ones the code adds
for known Entra error codes; anything else shows the first line of Microsoft's message.

| Message contains | Cause | What to do |
| --- | --- | --- |
| "No Entra application (client) id is configured." | No client id in the registry, `config.json`, per-user setting or mailbox setting. | Install with `Install-MailBridge.ps1 -EntraClientId <guid>` or set it in the application. |
| "Consent has not been granted for MailBridge in this tenant." (AADSTS65001) | No user or admin consent for the delegated IMAP permission. | A tenant administrator grants consent for the app registration. |
| "An administrator must approve MailBridge for this user or tenant." (AADSTS50105, 90094, 90093) | User not assigned to the application, or admin approval required. | Assign the user / grant admin consent in Entra. |
| "A Conditional Access policy blocked the sign-in (device compliance, location or app restrictions)." (AADSTS53003, 53000, 53001) | Conditional Access. | Sign in from a compliant device/location, or have the policy adjusted. How Conditional Access classifies the IMAP session itself is not verified ([compatibility.md](compatibility.md) §2.4). |
| "Multi-factor authentication is required; sign in interactively." (AADSTS50076, 50079, 50158) | MFA due. | Sign in again in the application. The agent never prompts by itself. |
| "The Entra application (client) id is not known in this tenant." (AADSTS700016) | Wrong client id, or a single-tenant registration from another tenant. | Correct the client id, or use a multi-tenant registration / one in this tenant. |
| "This account does not belong to the tenant being signed in to." (AADSTS50020, 90072) | Wrong account for the mailbox's tenant. | Sign in with an account of the expected tenant. |
| "The saved sign-in has expired or was revoked (for example after a password change)." (AADSTS50173, 700082, 50078) | Refresh token no longer valid. | Sign in again. |
| "The app registration's redirect URIs are incomplete." (AADSTS7000218, 500113, 50011) | Missing `http://localhost` and/or the broker redirect URI. | Add both under *Mobile and desktop applications* ([compatibility.md](compatibility.md) §5). |
| "Nobody is signed in for '…'." | No cached account for the mailbox's signed-in identity (new profile, token cache deleted, moved to another computer). | Sign in again in the application. |
| "…belongs to a different Microsoft 365 tenant than the one this mailbox was set up with." / "…is set up to sign in as X, but the available sign-in is for a different account." | The token does not match the tenant or identity recorded for the mailbox. MailBridge refuses to write with it. | Sign in as the recorded identity. |
| "Certificate sign-in … was refused." / "…certificate … was not found in the Windows certificate store." / "…expired on …" | App-only mode: wrong thumbprint, missing private key, expired certificate, or the application permission/service principal is not set up. | Fix the certificate; check `IMAP.AccessAsApp`, admin consent and the Exchange service principal ([compatibility.md](compatibility.md) §1.4). |
| "The Microsoft sign-in service is temporarily unavailable" / "…could not be reached." | Outage or no network. Classed as *unavailable*, not as a sign-in problem. | Wait; it retries. |

### The interactive sign-in works but the mailbox still reports `auth-required`

Message: "Connecting to *mailbox*: the server rejected the sign-in. …". The token was issued but
Exchange Online refused the IMAP `AUTHENTICATE`. IMAP gives no further reason, so MailBridge
cannot tell these causes apart:

| Possible cause | Check | Status of the underlying fact |
| --- | --- | --- |
| IMAP is disabled for the mailbox | `Get-CASMailbox <mailbox> \| fl ImapEnabled`; enable with `Set-CASMailbox <mailbox> -ImapEnabled $true` | Documented by Microsoft ([compatibility.md](compatibility.md) §2.4) |
| IMAP is disabled tenant-wide by security defaults | Entra → Properties → security defaults | Documented that security defaults disable IMAP; whether that also blocks OAuth IMAP is **not verified** |
| Shared mailbox: the signed-in user has no access to it | The mailbox test adds: "For a shared mailbox the signed-in user needs Full Access to it, and IMAP must be enabled for the mailbox." | Which permission is required is **not confirmed** by Microsoft documentation for the delegated case ([compatibility.md](compatibility.md) §1.3) |
| The mailbox address is wrong (it selects the mailbox; it is never derived from the sign-in) | Compare with the primary SMTP address | – |
| App-only mode: service principal not registered in Exchange, or no `FullAccess` for it on the mailbox | `Get-ServicePrincipal`, `Get-MailboxPermission` | Documented ([compatibility.md](compatibility.md) §1.4); the token scope to use is flagged there as needing a live test |
| A Conditional Access "block legacy authentication" policy applies to the IMAP session | Entra sign-in logs | **Not verified** |

After fixing the cause, test the mailbox in the application (or sign in again): that clears the
circuit breaker and retries at once. Otherwise the queued operations retry every 30 seconds.

## 4. Source accounts

### IMAP and POP3

| Message contains | Cause | What to do |
| --- | --- | --- |
| "No password is stored for this account." | Secret missing: new profile, data folder moved to another user/computer (DPAPI), or never entered. | Enter the password again. |
| "…the server rejected the sign-in." / `AUTHENTICATIONFAILED` | Wrong user name or password; provider requires an app password. | Correct the credentials. |
| "…the TLS certificate or handshake was not accepted. MailBridge never falls back to an unencrypted connection." | Expired, self-signed or wrong-name certificate; revocation endpoint unreachable; old TLS version. | Fix the server certificate or the host name. For a private CA without revocation endpoints only, set `checkRevocation=false` on the account. Chain and name checks cannot be switched off. |
| "Security must be TLS or STARTTLS. Unencrypted connections are not supported." | Account saved with another security value. | Use `tls` (993/995) or `starttls` (143/110). |
| "…connection lost or server unreachable." | Network, firewall, server down, time-out. | Check connectivity; raise `timeoutSeconds` for slow servers. Scanning resumes automatically. |
| "The POP3 mailbox is in use by another mail client; it will be tried again shortly." | Server allows one POP3 session at a time. | None; retried. |
| "Folder '…' can no longer be opened on the server." | The folder was renamed or deleted (IMAP folders are identified by name). | The next discovery shows it as a new folder plus a missing one; items are matched as moves where they can be proven. Review the mapping. |
| Issue `source-unavailable`: "Its state is unknown, so nothing is inferred: no moves, no departures." | Any of the above while scanning. | Fix the cause. No source item is treated as deleted or moved while the account is unreachable. |
| Messages already downloaded and removed by a POP3 client are missing | POP3 only offers what the server still holds. | Use the Outlook connector (or the PST) for mail that exists only locally. |
| IMAP source folder's identifiers were reset (UIDVALIDITY changed) | The server rebuilt the folder. | Nothing. On the next scan tracked items are re-identified by correlation key; the event is recorded as an `epoch-reset` observation. Unmatched old rows are treated as vanished, unmatched new ones as new observations. |

### Classic Outlook

Helper error codes and what the agent does with them (from `OutlookProtocol.cs`; behaviour
against a real Outlook is unverified, see [outlook-connector.md](outlook-connector.md) §11):

| Code / message | Cause | What to do |
| --- | --- | --- |
| `outlook-not-running` | Outlook is closed. MailBridge attaches to a running Outlook and never starts it. | Start Classic Outlook as the same user. Copying resumes when the helper re-attaches (it checks every 3 seconds). |
| "Outlook cannot be reached" although it is running | Outlook and MailBridge run at different elevation ("as administrator") or as different users. | Run both normally, as the same user. |
| `new-outlook-unsupported`; "Only the new Outlook for Windows is installed. It has no COM automation interface…" | Only new Outlook (`olk.exe`) is present or running, or Classic Outlook is toggled to new Outlook. | Use Classic Outlook, or a direct IMAP/POP3 connection, or add the PST file directly. |
| "Classic Outlook is not installed on this computer." | No Classic Outlook. | As above. |
| "The Outlook helper is missing from the installation. Repair MailBridge from Apps & features." | `OutlookHelper\x86` or `\x64` is absent. | Repair the installation. |
| Every message arrives with a fidelity note that it was rebuilt | The native converter is unavailable: helper bitness does not match Outlook, the converter could not be created, or Outlook's message object is not usable from the helper process (an open question). The fallback conversion is in use. | Check that the installed helper for Outlook's bitness exists. Review fidelity notes; see [outlook-connector.md](outlook-connector.md) §7. |
| `store-unavailable` | The data file is detached, the profile's store could not be read completely, or the PST/OST is offline. | Re-attach or repair the store in Outlook. |
| `profile-changed` | Outlook is running with a different profile from the one the account was set up with. | Restart Outlook with the original profile. |
| `folder-not-found` | The folder no longer exists in the store. | Review the mapping after the next discovery. |
| `outlook-busy` | Outlook did not answer in time: busy, or showing a modal dialogue (possibly the programmatic-access security prompt). | Dismiss dialogues in Outlook. Retried automatically. |
| `security-prompt-denied` | The security prompt was answered Deny, or policy forbids programmatic access. Classed as *permission*; retried with back-off until the retry budget is used. | Allow access; check antivirus status and the Outlook programmatic-access policy. |
| "The Outlook helper stopped unexpectedly and will be restarted in N s." | Helper crashed or was killed. | None; it is restarted with back-off and writes are retry-safe. Repeated crashes: collect a diagnostics bundle. |
| "The Outlook helper speaks protocol version X, but this agent needs version Y." | Mixed program versions after a partial upgrade. | Repair or finish the upgrade (restart if msiexec returned 3010). |
| `item-not-found` | The item moved or was deleted between scan and upload. Not an error. | None; the folder is rescanned and correlation finds the new location. |

### Headers-only items (`body-not-downloaded`)

| Symptom | Cause | What to do |
| --- | --- | --- |
| Warning `body-not-downloaded`; operation shows "waiting for the full message to be downloaded at the source" | Outlook's IMAP cache holds only the headers of the message (helper code `body-not-available`). MailBridge never asks Outlook to download it. The upload waits and is tried again every 5 minutes **without** using up its retry budget. | "Open the message in the mail program, or set the account to download full items, so that the complete message is available." The issue clears itself when the upload succeeds. Better: migrate IMAP accounts with the direct IMAP connector while the old server is reachable. |

### PST files

| Message | Cause | What to do |
| --- | --- | --- |
| "The PST file is open in another program, most likely attached in Outlook. A PST that is attached in Outlook must be migrated through the Outlook connector…" | The file is locked. MailBridge never parses a live PST behind Outlook's back. | Close the PST in Outlook (or close Outlook), or add it as an Outlook source instead. |
| "…is an offline cache (OST), not a personal folders file." | OST files are refused. | Migrate through the Outlook connector. |
| "…uses an unknown encryption method (N); it cannot be read." | Not one of the PST encodings the reader handles. | Open it in Outlook and migrate through the Outlook connector, or export to a new PST. |
| Warning "The file uses 'high encryption'…" | Handled by the reader, but not validated live. | Verify a sample of the migrated messages. |
| A PST password is set | The PST password is not encryption; content is readable without it. A warning is shown. | Make sure you are authorised to migrate the file. |
| "…is truncated" / "…the "!BDN" signature is missing" / "…unsupported Outlook data file version" / "…could not be opened… run the Inbox Repair Tool (scanpst.exe) on a copy." | Damaged or foreign file. | Repair a **copy** with `scanpst.exe`, then add the repaired copy. |
| "Access to the PST file … was denied" / "…does not exist or is not reachable." | Permissions, or a network/removable drive that is away. | Fix access; the account resumes by itself. |
| Warning about an ANSI PST | Non-ASCII text in very old PSTs may be decoded wrongly by the reader. | Check a sample; consider the Outlook connector. |
| Categories are missing on migrated PST mail | Named properties are not readable with the reader used. Known limitation. | Use the Outlook connector if categories matter. |

## 5. Destination (Exchange Online) and per-item problems

| Issue code / symptom | Cause | What happens | What to do |
| --- | --- | --- | --- |
| `quota`: "The mailbox … is full or over quota" | The server refused with a quota-type message. | Mailbox state `quota`; uploads to it pause for 30 minutes at a time and resume automatically. | "Free space or raise the quota in Exchange Online." |
| "server asked to slow down" on operations | The server answered with a throttling/back-off/"too many"/rate-limit message. | That mailbox pauses for the time the server asked, or `circuitBreakerCooldownSeconds`; operations retry with back-off. Other mailboxes continue. | Usually nothing. Persistent: lower `perMailboxConcurrency`, set `bandwidthBytesPerSecond`. Exchange Online's real IMAP throttling behaviour is **not verified**. |
| `item-rejected`: "Message is N MB, larger than the M MB the destination accepts." or "the server refused the message as too large" | The message exceeds the limit the server advertises (APPENDLIMIT), else the mailbox setting `maxMessageBytes`, else 150 MB; or the server refused it. | The operation is *Failed*; it is not retried automatically. | "Review it at the source; acknowledge the exception if it is acceptable." The effective Exchange Online limit for IMAP APPEND (documented general limit 35/36 MB unless raised) is not verified. |
| `move-unsupported`: "The destination server does not offer UID MOVE. MailBridge never falls back to copy-and-delete." | No MOVE capability on the connection. The mailbox test also warns about this. | Moves are *Blocked*; the copy stays in its previous folder. | Move by hand in Microsoft 365 if needed, or use Copy Only. Whether Exchange Online advertises MOVE is **not confirmed** ([compatibility.md](compatibility.md) §2.1). |
| No UIDPLUS (mailbox test warning) | The server does not return the UID of an appended message. | Each upload is identified afterwards by inspecting the folder; slower, equally safe. | Nothing. |
| `target-folder-missing` | The destination folder does not exist and `autoCreateFolders` is off for the mapping. | Operation *Blocked*. | Create the folder in Microsoft 365 or enable automatic creation. |
| `target-uidvalidity`: "Microsoft 365 reset the identifiers of folder '…'" | The destination folder's UIDVALIDITY changed. | Bindings are re-located by header fingerprint where exactly one candidate exists, and **all are downgraded to not-owned**: MailBridge will no longer move or soft-delete them. | "No action is needed for the mail itself. Run a verification to confirm coverage." |
| `target-unavailable` | Connection to the mailbox lost or refused. | Work for that mailbox pauses and resumes. | Check connectivity. |
| `retries-exhausted`: "An operation failed N times" | A temporary or permission error persisted for `maxAttempts` attempts. | Operation *Failed*. | "Check the account's connection, then use Retry." |
| Operation state *Uncertain* | A write was interrupted (connection drop, crash) so its outcome is unknown. | Before anything else is written to that mailbox the destination folder is inspected: found once → recorded; not there → retried; ambiguous → *Blocked* with an `UncertainWrite` conflict. | Normally nothing. See conflicts below. |
| `fidelity` / `fidelity-malformed` / `fidelity-no-date` warnings | The message was rebuilt or could not be parsed, or has no date (its arrival time becomes the migration time). | The message was uploaded. | Compare at source and destination if it matters; acknowledge. |
| `deep-mismatch` warning | Deep verification found differences between source and destination content. | Nothing is changed. | "Open both messages and compare. Transport normalisation of headers is expected; missing parts are not." |
| `folder-renamed` (information) | A source folder was renamed and its destination path changed; `folderRenames` is off. | Existing copies stay; new mail goes to the new path. | Enable *Folder renames* for the set if copies should follow, then review the approval. |

## 6. Conflicts

Conflicts are decisions only a person may take. An open conflict keeps cutover readiness at
*Not ready*. Approval-type conflicts are decided by approving or rejecting; the others by
`copy` or `dismiss`, each with a reason.

| Kind | Meaning | Options |
| --- | --- | --- |
| `BulkChangeApproval`, `FolderRestructure`, `SoftDeleteApproval` | An approval is pending ([admin-guide.md](admin-guide.md#6-approvals)). | Approve or reject. |
| `AmbiguousMove` | A message appeared and several identical ones disappeared elsewhere; the move cannot be proven. Closes by itself if a later scan settles it. | `copy`: treat the held occurrence as an independent copy and upload it. `dismiss`: record the exception. |
| `DestinationChanged` | The migrated copy was moved, deleted or replaced in Microsoft 365 by someone else. MailBridge keeps that change and neither re-creates nor moves the copy. | `dismiss` once reviewed. |
| `CrossMailboxMove` | A message moved to a folder that maps to another mailbox. A new copy was uploaded there; the earlier copy was kept. | Remove the earlier copy by hand if unwanted, then `dismiss`. |
| `UncertainMatch` | Duplicate policy *Review uncertain*: a message without Message-ID looks like one already in the destination folder. The upload is *Blocked*. | See the note below. |
| `UncertainWrite` | An interrupted upload or move could not be reconciled unambiguously. The operation is frozen so that no duplicate is created. | Inspect the destination folder (the conflict detail lists candidate UIDs). See the note below. |

> **Note on `UncertainMatch` and `UncertainWrite` (current behaviour of the code).** Closing
> the conflict, with either option, does **not** release the blocked operation: it stays
> *Blocked* and keeps readiness at *Not ready* until it is cancelled from the queue. A cancelled
> upload then shows as *missing* in verification; re-queuing it runs the same duplicate check
> again. There is no "upload anyway" or "accept the existing message" action for a single item.
> Practical routes: for `UncertainMatch`, change the mapping's duplicate policy (`SkipExisting`
> to accept the existing message, `CopyAll` to upload regardless), cancel the blocked operation
> and re-queue missing items from a verification; for `UncertainWrite`, check the destination by
> hand first so that the choice does not create a duplicate.

## 7. Mapping validation messages

Errors block saving; warnings must be acknowledged.

| Code | Severity | Meaning |
| --- | --- | --- |
| `duplicate-in-set` | Error | A source folder is mapped twice in one set. Put each target in its own set. |
| `duplicate-store` | Error | Two accounts that are the same underlying store are mapped in one set. |
| `self-copy`, `loop` | Error | Source and destination are the same Exchange Online folder, or the target lies inside the monitored source. |
| `target-path` | Error | Empty path or segment, a segment over 255 characters, or control characters. |
| `range-empty`, `range-inverted` | Error | Date range without bounds, or ending before it starts. |
| `set-missing`, `source-missing`, `target-missing` | Error | The mapping refers to something that no longer exists. |
| `source-folder-unknown` | Warning | The source folder was not in the latest discovery (renamed, deleted or temporarily unavailable). |
| `alias-store`, `same-mailbox`, `case-collision`, `conflicting-fan-in`, `full-mirror` | Warning | Same store under two accounts; source and destination in one mailbox; targets differing only by case; one target fed by sets with different policies; Full Mirror reminder. |
| `flatten`, `override`, `fan-in` | Information | Explanations of how the mapping resolves. |

Other refusals when saving: "This is the same mail store as the account '…'. Adding it twice
would migrate its mail twice."; "The mailbox … is already set up as '…'."; "Mail has been mapped
to this mailbox. Its address cannot be changed…"; "This account is used by N folder
mapping(s). Remove those mappings first."; "Full Mirror can remove mail from Microsoft 365 after
approval. A reason is required to enable it."

## 8. Collecting information for support

Export a diagnostics bundle from the application (agent API `diagnostics.export`). Its contents
are listed in [admin-guide.md](admin-guide.md#11-logs-and-the-diagnostics-bundle). It holds no
passwords, tokens, subjects or message content, but it does hold addresses and folder paths.
