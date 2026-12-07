# Engineer walkthrough: the opening scenario

A user has Classic Outlook with a POP3 account `user@old.example` delivering into a local data file. The
business is moving to Microsoft 365. Outlook has **no** profile for the new mailbox. The user keeps
working in Outlook, filing mail from Inbox into `Customers`, until cutover.

This walkthrough has been exercised end to end with direct IMAP and POP3 sources against a real IMAP
server (`Opening_scenario_over_real_imap_…`). It has **not** been performed with Outlook and Exchange
Online; treat it as the script for that first live run.

## 1. Prepare

1. Entra registration and IMAP enabled on `user@new.example` ([entra-setup.md](entra-setup.md)).
2. Install MailBridge ([quick-start.md](quick-start.md)). The user signs in to Windows; the tray icon appears.

## 2. Connect both ends

1. **Microsoft 365 Accounts → Add**: `user@new.example` → **Sign in**. This is MailBridge's own sign-in;
   Outlook is not involved and gains no account. **Test** should list the mailbox folders.
2. With Outlook open, **Source Accounts → Discover**. Choose the store behind the POP3 account. **Test**.
   MailBridge only reads: nothing in Outlook is marked, moved or changed.

## 3. Map

**Folder Mappings → New replication set** "User mailbox", policy **Mirror Moves** (default; deletions are
not propagated).

| Source folder | Destination folder |
|---|---|
| Inbox | Inbox |
| Customers (include subfolders) | Customers |

**Validate** shows a preview and any warnings; acknowledge and **Save**. Choose whether to backfill all
history, a date range, or new mail only.

## 4. What happens

| The user does this in Outlook | MailBridge does this in Microsoft 365 |
|---|---|
| Nothing (history) | Uploads each message once, with its original date, read state and flags; newest work first, backfill behind live mail |
| Receives new mail in Inbox | Uploads it to Inbox |
| **Moves** a message Inbox → Customers | Sees it gone from Inbox and present in Customers, proves it is the same message, and **moves** the migrated copy server-side. Still one copy |
| **Copies** a message Inbox → Customers | Sees the original still in Inbox after a fresh scan, so uploads a **second** copy to Customers |
| Deletes a message | Nothing. The migrated copy stays |
| Moves 600 messages with a rule | Holds the batch (above the bulk-change threshold of 500) and asks an engineer to approve |
| Closes the lid for the weekend | Nothing until the user returns; then a full reconciliation catches up, including moves made meanwhile, and the gap is recorded |

If the same Inbox must also feed a shared archive mailbox, add a **second replication set** mapping
Inbox → `archive@new.example`/Inbox. It tracks its own copies independently.

## 5. Watch and fix

- **Dashboard**: state per set, queue sizes, last successful pass.
- **Errors and Warnings**: each issue says what happened, what MailBridge did, and what to do.
- Conflicts (for example the user moved a migrated message in Outlook on the web) are listed for a
  decision; MailBridge never reverses the user's change.
- From the RMM: `MailBridge.exe --health-check` or `Get-MailBridgeHealth.ps1`.

## 6. Cut over

1. **Verification and Reports → Verify (Standard)**, or `MailBridge.exe --verify`. Deep verification
   re-reads and compares content.
2. Run the **Cutover wizard**: it checks that queues are empty, verification is clean and no conflicts or
   approvals are waiting. See [cutover-checklist.md](cutover-checklist.md).
3. Export the report (PDF for the customer, CSV/JSON for the record).
4. Change MX/DNS and add the Microsoft 365 account to Outlook **by your normal process**; MailBridge
   never does either.
5. Leave MailBridge running for an agreed period to catch late POP3 arrivals, verify again, then pause
   and uninstall. Removing MailBridge or its configuration never deletes mailbox content.
