# Cutover checklist

A printable checklist for the final synchronisation and the decision to cut over. It follows
what the code does in the cutover check (`MigrationEngine.CutoverCheckAsync`) and how readiness
is computed (`StatusBuilder`).

> **Validation status.** Nothing has been validated on Windows, with Outlook or against Exchange
> Online. The cutover check was exercised on Linux with synthetic accounts and a local Dovecot
> server. Treat a first real cutover as a pilot: use deep verification and spot-check by hand.

MailBridge reports; the engineer decides. A readiness of *Ready* means the conditions below are
met for what MailBridge can see. It is not a statement about DNS, clients, licences or anything
else outside the tool.

## What MailBridge never does at cutover

- [ ] Understood: it does **not** change DNS or MX records.
- [ ] Understood: it does **not** remove, disable or reconfigure source accounts or Outlook profiles.
- [ ] Understood: it does **not** stop monitoring by itself. It keeps running until paused, shut down or uninstalled.
- [ ] Understood: it does **not** uninstall itself or delete its state.
- [ ] Understood: it does **not** copy anything from Microsoft 365 back to the source.

## How the check is run

| Route | Level | Notes |
| --- | --- | --- |
| `MailBridge.exe --export-report all --kind cutover --out <folder>` | Standard (fixed) | Runs a fresh cutover check and writes the report. The exit code is 0 whenever the report is written, **whatever the readiness**: read the report or `--status`. |
| Application (agent API `cutover.check`) | Standard by default; Quick or Deep selectable | Returns readiness, reasons, checkpoint, late arrivals and the verification. |
| `MailBridge.exe --verify --level deep` then `--status` | Any | Not a cutover check (no drain, no late-arrival recheck), but the way to get a deep verification from the command line. |

There is no dedicated command-line switch for the cutover check.

What the check does, in order:

1. Records a checkpoint time.
2. Forces a scan of every mapped folder and runs until nothing is left to do (correlation settled, queue drained as far as it can be).
3. Verifies all mappings at the chosen level.
4. Forces a second scan and drain. Source items first seen in this pass are **late arrivals**.
5. If there were late arrivals, verifies again.
6. Computes readiness and writes a `cutover-check` entry to the audit trail.

It changes nothing else. In particular it does not pause anything.

## Before

- [ ] Engineer, customer and reference are filled in under job details (they appear in the report).
- [ ] MailBridge is running in the user's session and **not paused** (`--status`). While globally paused the check cannot scan or write and will simply report *Not ready*.
- [ ] Every source is reachable: Classic Outlook is open (Outlook sources), the old server is reachable (IMAP/POP3), PST files are closed in Outlook and present.
- [ ] No account is in `auth-required`, `unavailable` or `quota`.
- [ ] The safety stop is **released**. While it is engaged nothing is written to Microsoft 365, so the queue cannot drain and the check will report *Not ready*.
- [ ] Optional, once per mailbox and with the customer's consent: the destination write test has been run and passed. It creates the folder `MailBridge Test` and one small message in it, proves folder creation, upload, flags, dates and server-side moves before the real work depends on them, and is recorded in the report. Remove the test folder afterwards if the customer does not want to see it.
- [ ] Backfill is finished or nearly so: state `monitoring` or `reconciling`, not `backfilling`. Check that backfill is not being held back by hours, battery or metered-connection settings.
- [ ] Open conflicts have been decided, approvals approved or rejected ([troubleshooting.md](troubleshooting.md#6-conflicts)).
- [ ] Failed operations have been retried, or acknowledged with a reason.
- [ ] Open errors have been resolved, or acknowledged with a reason.
- [ ] Blocked operations have been dealt with (cancelled, or their cause removed). Note: closing an `UncertainMatch` or `UncertainWrite` conflict does not release its blocked operation.
- [ ] If Full Mirror is in use: pending soft-delete approvals have been decided.
- [ ] A monitoring gap shown in the status has been followed by complete scans (run `--delta` if unsure).
- [ ] Users have been told when to stop using the old system.
- [ ] The parts of the cutover outside MailBridge (MX/DNS, client profiles, licences) are planned and owned by someone.

## During

- [ ] Users stop working in the old system (or accept that later changes are late arrivals).
- [ ] For POP3/IMAP sources that still receive mail: decide when inbound mail is redirected. MailBridge cannot see mail that has not reached a monitored folder.
- [ ] Optional final delta: `MailBridge.exe --delta`, then wait until `--status` shows no pending work. The cutover check forces its own scans, so this is only useful to shorten the check.
- [ ] Run the cutover check (table above).
- [ ] Read the result:

| Result field | Meaning | Action |
| --- | --- | --- |
| Readiness | See the next section. | – |
| Reasons | Every blocking condition, in words. | Clear each one, then run the check again. |
| Late arrivals / source still active | New source items appeared during the check. They were processed and verification was repeated, but the source is evidently still in use. | Find out why (users still working, mail still being delivered). Repeat the check after the source is quiet. This field does not itself change the readiness. |
| Checkpoint, verified at | When the check started and when the last verification finished. | Record them. |

- [ ] For a first cutover, or where content fidelity matters: run a **deep** verification as well.
- [ ] Spot-check by hand: a recent message, an old message, one with attachments, one from each mapped folder, in Outlook on the web.

### Readiness states

| State | Meaning |
| --- | --- |
| **Ready** | No blocking reason and no acknowledged exception. |
| **ReadyWithAcknowledgedExceptions** | No blocking reason, but there are acknowledged conflicts, acknowledged failed items, or acknowledged warnings/errors. Each is listed. The engineer accepts them by cutting over. |
| **NotReady** | At least one blocking reason. |

`Get-MailBridgeHealth.ps1 -RequireCutoverReady` passes only on *Ready*; a computer that is
*ReadyWithAcknowledgedExceptions* exits with 7 there and must be judged from the report.

### Conditions that block (readiness *NotReady*)

| Reason text | Clears when |
| --- | --- |
| "No folders are mapped." | A mapping exists. |
| "Account '…' is auth-required / unavailable / quota." | The account works again. |
| "N mapped folder(s) have never been scanned completely." | Each mapped folder has had one complete listing. |
| "Source scans are not current; there may be changes MailBridge has not seen." | The oldest complete scan of a monitored folder is no older than the larger of 2 × `lightReconcileSeconds` and 5 × `incrementalPollSeconds`. |
| "N source change(s) are still being correlated." | Correlation has settled (see `settlementSeconds`). |
| "N operation(s) are still queued." | The queue is drained. |
| "N write(s) have an uncertain outcome." | Each interrupted write has been reconciled. |
| "N operation(s) are waiting for an engineer decision." | Blocked operations are approved, rejected or cancelled. |
| "N conflict(s) are open." | Each conflict is resolved or acknowledged. |
| "N failed operation(s) have not been retried or acknowledged." | Retried successfully, or the item's issue acknowledged. |
| "N error(s) are neither resolved nor acknowledged." | Resolved or acknowledged. |
| "No verification of all mappings has been run." | A verification of **all** mappings has been run. A verification limited to one set or mapping replaces the stored result and brings this reason back. |
| "Mail was copied or moved after the last verification; verify again." | A verification is newer than the last destination write. With monitoring still running, any later upload brings this reason back. |
| "Only a quick ledger check was run; run a standard or deep verification." | A standard or deep verification has been run. |
| "The last verification found mail that is missing, unverified or different in the destination." | The verification finds no missing, unverified or content-mismatched mail and every folder could be listed. Acknowledged exceptions never excuse this. |
| "The last verification reported discrepancies." | The verification is clean, or its remaining discrepancies (failed items, destination changes by the user, items awaiting a decision) are acknowledged as exceptions. Always read the verification itself. |

### What each verification level proves

| Level | What is checked | What it proves | What it does not prove |
| --- | --- | --- | --- |
| Quick | The local ledger only. No connection to source or destination. | Every in-scope source item that MailBridge has seen has a recorded destination copy, and nothing is pending, failed or awaiting a decision. | That the copies still exist. Not sufficient for readiness. |
| Standard | As Quick, and every recorded destination copy is looked up by UID in its Microsoft 365 folder. | The copies exist where the ledger says, at the time of the check. Missing ones are reported (and recorded as changed by someone else); they are never re-created automatically. | That the content is identical. |
| Deep | As Standard, and each message is fetched from source and destination and the decoded content is compared. | Bodies and attachments match after decoding. Differences are reported as `deep-mismatch` warnings. | Byte identity of headers (transport normalisation is expected). It needs the source online and takes as long as reading everything twice. |

A folder is *clean* when it has no missing, pending, failed, unverified, destination-changed,
awaiting-decision or deep-mismatch items and its source scan is current. No level can prove
anything about source mail MailBridge has never been able to list (for example mail a POP3
client already removed from the server, or folders that are not mapped).

## After

- [ ] Export the cutover report in all formats and file it with the job: `MailBridge.exe --export-report all --kind cutover --out <folder>`. `--out` is a folder, not a file name: MailBridge names the files itself (without a format it writes the PDF only). Reports are redacted by default; `--full` shows addresses, folder paths, device and user names in clear (never subjects or content; see [privacy.md](privacy.md)).
- [ ] Record the readiness state, the checkpoint time, and who decided to cut over.
- [ ] Carry out the external cutover steps (MX/DNS, client profiles). Not MailBridge's work.
- [ ] Decide how long monitoring continues. While the source can still receive or change mail, leaving MailBridge running catches stragglers; each upload after the last verification returns readiness to *NotReady* until verification is repeated. This is expected.
- [ ] When the source is confirmed quiet: run a last verification and export a final report.
- [ ] **Engineer decision: stop monitoring.** Pause (`--pause`) or shut down (`--shutdown`, which stops the desktop application and the agent for that user and returns 0 only when both have gone) and then uninstall. Until then MailBridge continues to act on source changes: with *Mirror moves* a tidy-up of the old mailbox would be mirrored into Microsoft 365, and with *Full mirror* deletions at the source would be proposed for soft-delete. Stop monitoring **before** the old mailbox is cleared or decommissioned.
- [ ] Uninstall when the job is closed; decide whether the per-user state is kept or deleted ([rollback.md](rollback.md#6-uninstalling)). Deleting it (`MailBridge.exe --remove-local-state --confirm "DELETE MIGRATION STATE"` for one user, or the uninstall script's `-RemoveUserData` for all) loses MailBridge's record of which copies it owns and touches no mailbox content; export the final report first.
- [ ] Revoke what was granted for the migration: source passwords, consent/app registration if job-specific, temporary mailbox permissions ([permissions-matrix.md](permissions-matrix.md)).
- [ ] Keep the source system untouched for the agreed retention period. It is the fallback.
