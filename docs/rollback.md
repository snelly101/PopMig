# Stopping and backing out

How to stop MailBridge at each stage, what it has written, and how to undo it.

> **Validation status.** Nothing has been validated on Windows, with Outlook or against Exchange
> Online. Development and testing were on Linux with synthetic accounts and a local Dovecot
> server. Statements about Exchange Online behaviour (Deleted Items retention, recovery) refer
> to Microsoft's product, not to anything tested with MailBridge.

## 1. The principle

| Fact | Consequence for rollback |
| --- | --- |
| The source is never modified. IMAP folders are opened read-only; POP3 never issues DELE; Outlook is read through the object model; PST files are opened read-only. | **The old system is the fallback at every stage.** Stopping MailBridge leaves the source exactly as its users left it. |
| On the destination MailBridge only appends messages, moves copies it created itself (when the policy allows), changes read/flag state on its own copies (when switched on), and creates folders. | Backing out the destination means removing appended copies and created folders. Nothing that existed before is altered. |
| Full Mirror moves its own copies to Deleted Items, only after an approval. It never expunges or purges. | Those items are recoverable from Deleted Items in Microsoft 365. |
| MailBridge has **no bulk-delete or "undo migration" function**. This is deliberate. | Removing migrated copies is a manual action in Microsoft 365 (section 4). |
| MailBridge never changes DNS, MX records, accounts, licences or Outlook profiles. | Anything of that kind done at cutover is rolled back by whoever did it. |

## 2. Stop controls, mildest first

| Control | How | What stops | What continues | Undo |
| --- | --- | --- | --- | --- |
| Pause one mapping | `MailBridge.exe --pause --mapping <id>` | Scanning of that mapping's folders; its uploads and moves wait. | Everything else. Approved soft-deletes for the set are **not** held by a mapping pause. | `--resume --mapping <id>` |
| Pause one replication set | `MailBridge.exe --pause --set <id>` | Every queued operation of the set. | Other sets. | `--resume --set <id>` |
| Disable a replication set | Application (agent API `sets.save` with `enabled` false) | Scanning and all operations of the set. Queue and ledger are kept. | Other sets. | Enable it again. |
| Pause everything | `MailBridge.exe --pause` | All scans and all destination writes. A write already in flight finishes or is reconciled later. | The agent keeps running and reporting health (`paused`). | `--resume` |
| Safety stop | Application (agent API `control.safetyStop`); no command-line switch | **Every write to Microsoft 365**: uploads, folder creation, moves, read/flag updates and soft-deletes are held back and stay queued. | Source scanning and classification (sources are only ever read), verification reads, status and health. The engineer keeps seeing what would be done. | Release it in the application; held-back operations then continue. |
| Reject an approval | Application (agent API `approvals.decide`), with a reason | The operations waiting on that approval are cancelled. | Everything else. | None needed; nothing was written. A later detection may propose again. |
| Cancel queued operations | Application (agent API `queue.cancel`), with a reason | Operations that are planned, waiting to retry, blocked or failed. In-flight and uncertain writes cannot be cancelled; they are reconciled first. | – | A verification with "queue missing" plans cancelled uploads again. |
| Stop MailBridge | `MailBridge.exe --shutdown` as the user (stops the desktop application and the agent and keeps them stopped; exit code 0 once both have gone, 8 if one is still running after 30 seconds), **Exit** in the notification-area menu, or sign the user out | Everything. | Nothing. State is on disk. Ending only the agent in Task Manager is not a stop: the desktop application starts it again. | Start MailBridge. Interrupted writes are inspected before anything is retried; a monitoring gap is recorded and every folder rescanned. |
| Remove a replication set | Application (agent API `sets.delete`) | Its mappings are deleted and its waiting operations cancelled. | Copies already in Microsoft 365 stay. | Not reversible as such: a new set re-inventories the source and, with the default duplicate policy, recognises existing destination messages by Message-ID instead of uploading them again. |

Pause, resume, safety stop, approval decisions and cancellations are written to the audit trail
with the Windows user name.

While paused, source changes are not observed. They are picked up by complete scans after
resume; nothing is inferred from the gap itself.

## 3. Backing out by stage

| Stage | State of the destination | To back out |
| --- | --- | --- |
| Installed, nothing configured | Untouched | Uninstall (section 6). |
| Accounts and mappings saved, first inventory running | Untouched until uploads start. With history mode *New mail only* the existing mail is only recorded as a baseline. | Pause or remove the set. |
| Backfill in progress | Copies of source mail appended into the mapped folders; folders created where `autoCreateFolders` is on. | Pause. Decide whether to keep or remove the copies (section 4). |
| Monitoring (delta) | As above, plus copies moved between folders to follow source moves (policies *Mirror moves* and *Full mirror*), and read/flag state if switched on. | Pause, or engage the safety stop to halt every write to Microsoft 365 while still watching the source. Moves already made are not reversed automatically; move items back by hand if needed. |
| Bulk move or folder restructure awaiting approval | Not yet applied | Reject the approval. |
| Soft-delete awaiting approval (Full Mirror) | Not yet applied | Reject the approval. |
| Soft-delete approved and executed | Affected copies are in the mailbox's Deleted Items folder | Restore them (section 5). Switch `deletionHandling` off or change the policy to stop further proposals. |
| Cutover check done, monitoring still running | No additional change: the check only scans, drains the queue and verifies | Nothing to undo. |
| After cutover (MX changed, users on Microsoft 365) | Complete | MailBridge has no reverse direction. New mail that arrived in Microsoft 365 after cutover is not copied back to the old system. Rolling back the cutover itself is outside MailBridge. |

## 4. Identifying and removing what MailBridge wrote

MailBridge adds **no marker** to migrated messages: no header, no category, no keyword. A
migrated message is byte-for-byte what the source provided (or a documented reconstruction).
The record of what was written exists only in the local state database.

| Question | Where the answer is |
| --- | --- |
| Which messages did MailBridge create? | Table `binding`, rows with `ownership = 0` (created). Columns `mailbox_id`, `path`, `uidvalidity`, `uid` identify the destination message over IMAP. |
| Which already existed and were only matched? | `binding.ownership = 1` (matched existing). MailBridge never moves or soft-deletes these. |
| Which folders did MailBridge create? | Table `target_folder`, `created_by_us = 1`. |
| What did it move to Deleted Items? | `binding.state = 2` (soft-deleted), and `operation` rows of kind soft-delete. |
| Counts per mapping and folder | Verification and cutover reports (`--export-report`). Reports give counts and exceptions, not destination UIDs. |

See [database-schema.md](database-schema.md) for the tables. Read the database from a copy, or
with the agent stopped.

Example (SQLite, on a copy of `state.db`): destination messages created by MailBridge, per
folder.

```sql
SELECT mailbox_id, path, COUNT(*) AS created
FROM binding
WHERE ownership = 0 AND state IN (0, 1)
GROUP BY mailbox_id, path
ORDER BY mailbox_id, path;
```

### Removing migrated copies

There is no function for this in MailBridge. Options, all manual and all the engineer's
responsibility:

| Situation | Practical approach |
| --- | --- |
| The mapping targeted a dedicated folder tree (for example `Legacy Accounts/…`, `Historical Archive`) | Delete that folder tree in Outlook or Outlook on the web. This is the main reason to map into dedicated target folders when a back-out must be cheap. |
| The mapping targeted folders that also hold other mail (for example `Inbox` → `Inbox`) | The migrated copies are mixed with existing and newly arrived mail and carry no marker. Select them by the `binding` rows (UID per folder) with an IMAP client or script of your own, or by date range by hand. Check the folder's UIDVALIDITY against `binding.uidvalidity` before trusting UIDs. |
| A few individual messages | Delete them in Outlook. |

After copies have been removed by hand, MailBridge sees them as changed by someone else: a
standard verification marks the bindings missing and raises `DestinationChanged` conflicts. It
never re-creates them on its own. If the same MailBridge state is to be used again, expect those
conflicts; for a clean restart, start with new migration state
([privacy.md](privacy.md#removing-data)).

## 5. Restoring soft-deleted items

Soft-delete is an IMAP move of MailBridge's own copy into the mailbox's Deleted Items folder
(the folder flagged as Trash by the server, otherwise one named "Deleted Items" or "Trash").
MailBridge never empties that folder and never expunges.

| Step | Detail |
| --- | --- |
| 1. Stop further deletions | Engage the safety stop (it halts every write to Microsoft 365, deletions included), or reject pending soft-delete approvals, or switch `deletionHandling` off for the set. |
| 2. Find the items | In the mailbox's Deleted Items folder. The approval summary and the audit trail give the count and the time. |
| 3. Restore | Move them back in Outlook or Outlook on the web. How long Exchange Online keeps items in Deleted Items, and recovery after that folder is emptied, are governed by the tenant's retention settings, not by MailBridge. |
| 4. Expect a conflict | A restored item is no longer where MailBridge left it. MailBridge does not move it again. |

MailBridge does not offer an "undo soft-delete" action.

## 6. Uninstalling

| Action | Effect |
| --- | --- |
| `deploy\Uninstall-MailBridge.ps1` (or `msiexec /x`) | Removes the program files, the sign-in start entry and the registry values the installer wrote (a client ID recorded by the install script is expected to stay). **Per-user migration state is kept**: database, logs, encrypted secrets and token cache under each user's `%LocalAppData%\SnelsonServer\MailBridge`. Reinstalling continues the same job. |
| `Uninstall-MailBridge.ps1 -RemoveUserData -ConfirmRemoveUserData 'DELETE MIGRATION STATE'` | Additionally deletes the per-user state of every local profile, after a successful uninstall and only when no MailBridge process is running. Links inside the state folders are never followed. The ledger of what was created in Microsoft 365 is lost with it. |
| `MailBridge.exe --remove-local-state --confirm "DELETE MIGRATION STATE"`, run as one user while MailBridge is installed | Stops MailBridge for that user, signs the user out, and deletes that user's state database, stored source passwords, cached sign-ins, temporary files and logs. Exported reports are kept. The loss is the same: ownership of the copies and duplicate prevention. |
| Any of these | Nothing in the source systems or in Microsoft 365 is removed or changed. |

Details: [installation.md](installation.md#removing-mailbridge). Export the reports
before deleting state; they are the lasting record of the migration
([admin-guide.md](admin-guide.md)).

Not removed by MailBridge at any point: the Entra app registration, consent grants, mailbox
permissions and any `Set-CASMailbox` change made for the migration. Revoke those separately
([permissions-matrix.md](permissions-matrix.md)).
