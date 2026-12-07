# Using SnelsonServer MailBridge

A walkthrough of the desktop application of *SnelsonServer MailBridge – Microsoft 365 Email
Migration* for the engineer who carries out a migration. Installation is covered in
[installation.md](installation.md); the source connectors in
[outlook-connector.md](outlook-connector.md) and [pst-connector.md](pst-connector.md); the reports
in [reports.md](reports.md).

> **Status.** The application was written and unit-tested on a Linux host, where a Windows desktop
> window cannot be shown. The logic behind every page is tested (including against the real
> background agent), but the windows themselves have **not yet been seen or clicked on Windows**.
> Layout details described here are the intended ones; check them on a test machine before relying
> on this guide for customer work.

## What MailBridge does, in one example

A customer moves from an old mail service to Microsoft 365.

* `sales@old.example` is mapped to `sales@new.example`: **Inbox**, **Sent Items** and
  **Customers** with its subfolders, policy *Mirror Moves*.
* `accounts@old.example` is mapped to `finance@new.example` in the same job, at the same time.

A message arrives in the old Inbox and MailBridge copies it to the new Inbox. Later the user files
it under `Customers/ABC Ltd` in the old mailbox. MailBridge recognises that it is the same message
that moved, and moves its copy in Microsoft 365 to `Customers/ABC Ltd` **server-side**; it is not
uploaded a second time. If the user had *copied* the message instead, so that it is in both
folders, it stays in both folders in Microsoft 365 as well.

Three rules hold throughout:

* **One way.** Mail goes from the source into Microsoft 365, never back.
* **The source is only read.** MailBridge never changes, moves or deletes anything at the source.
* **Nothing is deleted automatically.** The only removal MailBridge can ever make is a recoverable
  soft delete of its own copies, under the *Full Mirror* policy, with deletion handling switched
  on, and only after an engineer approves each batch.

## How the application runs

MailBridge has two parts per Windows user: a background agent that does the work, and the window
described here. The window starts the agent when it is not running and shows only what the agent
reports. If the agent cannot be reached the window says **"MailBridge is not running"** with the
reason and a **Try again** button; it never shows made-up figures.

MailBridge runs only while the computer is switched on, awake, and the user is signed in to
Windows. A sleeping, switched-off or signed-out computer cannot monitor mail. When it returns,
MailBridge catches up by itself, and the Dashboard states the period in which monitoring was not
running.

Only one window per user can be open; starting MailBridge again brings the existing window forward.

### The notification area (tray) icon

Closing the window does **not** stop MailBridge. The window is hidden and MailBridge keeps running
in the notification area; the first time this happens a message says so. The icon's colour follows
the state, and its tooltip shows the current headline. Its menu offers:

| Menu item | What it does |
| --- | --- |
| **Open MailBridge** | Shows the window (double-clicking the icon does the same). |
| *Status line* | The current headline, for example "Up to date — Monitoring". Not clickable. |
| **Pause** / **Resume** | Pauses or resumes all replication sets. |
| **Delta now** | Rescans every mapped folder immediately. |
| **Errors and warnings** | Opens the window on that page. |
| **Exit…** | Asks for confirmation, explains that monitoring and migration stop for this Windows user until MailBridge is started again, then stops the agent and closes. Nothing is removed. |

Notifications (sign-in required, items failed, connection restored, mailbox full, up to date) are
shown from the icon only when **Settings → Show notifications** is on. Each is shown once, when
the situation arises.

### Starting at sign-in

The installation starts MailBridge for every user at Windows sign-in, minimised to the notification
area. For a user who has never configured MailBridge, or who switched **Start MailBridge when I
sign in to Windows** off in Settings, that automatic start ends immediately without doing
anything.

### Finding your way with the keyboard

Every page is reachable from the navigation bar on the left with Alt and the underlined letter
(Alt+D Dashboard, Alt+S Source Accounts, Alt+M Microsoft 365 Accounts, Alt+F Folder Mappings,
Alt+Q Migration Queue, Alt+A Live Activity, Alt+E Errors and Warnings, Alt+V Verification and
Reports, Alt+T Settings). Alt+P pauses, Alt+R resumes and Alt+N runs a delta from anywhere. Tab
moves through the controls of a page; tables are navigated with the arrow keys. In the folder
tree, **Space** ticks or unticks the selected folder.

The window follows the Windows light or dark setting, or the theme chosen in Settings.

## First launch: the set-up guide

When no replication set exists, MailBridge opens a guide instead of the pages. The guide uses the
same forms as the pages, so anything set up here can be changed there later. **Leave the guide**
closes it at any time; the **Set-up guide…** button on the Dashboard opens it again.

1. **Customer details** – customer, engineer, ticket or reference, notes. All optional; they are
   printed on reports.
2. **Source accounts** – add at least one source (see *Source Accounts* below).
3. **Microsoft 365** – add at least one mailbox and sign in (see *Microsoft 365 Accounts*).
4. **Map folders** – tick source folders, choose a destination, **Map selected →** (see *Folder
   Mappings*).
5. **Behaviour** – name of the set, policy, which changes to follow, and the history mode applied
   to every mapping.
6. **Preflight** – **Run preflight** tests every account, validates the mappings and shows the
   preview of destination paths with the estimated volume. Errors block; warnings must be ticked
   as read.
7. **Start** – **Save and start migrating** saves the replication set and starts. New mail is
   always handled before history.

For the example above: add `sales@old.example` and `accounts@old.example` in step 2 and
`sales@new.example` and `finance@new.example` in step 3. In step 4 choose `sales@old.example`,
tick Inbox, Sent Items and Customers, choose mailbox `sales@new.example` and press **Map selected
→** with no destination folder chosen (folders keep their names). Then choose
`accounts@old.example`, press **Whole mailbox** with `finance@new.example` chosen. Keep *Mirror
Moves* in step 5.

## Dashboard

The Dashboard shows one headline state with an explanation. **"Up to date — Monitoring"** appears
only when the agent itself reports that every mapped folder has been scanned recently and nothing
is waiting; otherwise the headline says what is going on (importing existing mail, reconciling,
paused, sign-in needed, offline, Outlook not available, safety stop, attention needed).

Below it:

* figures: copied, moved, duplicates skipped, intentional copies, queue sizes, failures, speed and
  the estimated time left;
* **Cutover readiness** with its reasons, the last successful scan, the oldest folder scan and the
  last verification;
* tables of source accounts, Microsoft 365 mailboxes and every mapping with its progress.

Buttons: **Start / Resume**, **Pause**, **Delta** (rescan now), **Verify** (opens Verification and
runs a standard verification), **Export report** (a redacted PDF summary) and **Set-up guide…**.

## Source Accounts

Lists every source with its type, state, last success, last error and warnings.

* **Add Outlook…** lists the mail stores of the Classic Outlook profile of this Windows user;
  choose one. See [outlook-connector.md](outlook-connector.md).
* **Add IMAP…** / **Add POP3…** ask for server, port, user name and password. Only encrypted
  connections exist: **TLS** or **STARTTLS**. Certificate revocation checking is on by default.
* **Add PST file…** asks for the file. See [pst-connector.md](pst-connector.md).
* **Edit…**, **Enable / disable**, **Test connection** and **Remove…**. Removing an account removes
  its configuration from MailBridge; no mail is removed anywhere.

Passwords are write-only. A password is typed once, stored protected for the Windows user and
never shown again; the list only says whether one is stored. **Replace password** stores a new
one.

POP3 has a single folder and no sent mail, and a message that disappears from a POP3 server says
nothing about where it went. MailBridge therefore cannot follow moves for POP3 and never removes
anything at the destination because of it; the form says so.

## Microsoft 365 Accounts

Lists every destination mailbox with its address, whether it is a user or shared mailbox, the
signed-in identity, tenant, state and capabilities.

* **Add mailbox…** – give a friendly name and **always type the mailbox address**. It is never
  taken from the sign-in: for a shared mailbox, the person who signs in is a delegate with Full
  Access and the mailbox address is different. Leave the tenant id empty to accept the tenant of
  the first sign-in, or enter it to have any other tenant rejected.
* **Sign in and save** opens the Microsoft sign-in window. MailBridge signs in to Exchange Online
  itself; no Outlook profile for the destination mailbox is needed or used. If the sign-in turns
  out to be for a different tenant than the one entered, nothing is saved.
* **Certificate (app-only)** is for unattended access with an app registration and a certificate
  from the Windows certificate store; it needs the tenant id and the thumbprint.
* **Sign in / Reauthenticate** after a password change, expiry or a revoked session; **Sign out**;
  **Test connection**; **Edit…**; **Remove…**.

Sign-in needs an Entra application (client) id. It normally comes with the installation. Where it
does not, the page says so, and the id can be entered under **Settings → Microsoft sign-in** (kept
for this Windows user) or in a mailbox's form.

## Folder Mappings

A **replication set** is a group of mappings that share a policy. The page lists the sets and,
below, the mappings of the selected set. **Pause set**, **Resume set**, **Pause mapping** and
**Resume mapping** act immediately. **Delete set…** removes the set's configuration; no mail is
removed anywhere.

**New replication set…** and **Edit set and mappings…** open the editor. Nothing reaches the
engine until **Save set and mappings** succeeds.

### Set behaviour

* **Policy**
  * *Copy Only* – copies stay where they were first put; nothing is ever moved or removed in
    Microsoft 365.
  * *Mirror Moves* (default) – a message proven to have moved between mapped folders is moved in
    Microsoft 365 too, server-side. A copy stays a copy. Deletions are never propagated.
  * *Full Mirror* – Mirror Moves plus separately approved soft deletion. Choosing it shows a
    prominent warning, and a **reason is mandatory** before the set can be saved.
* **Changes to follow**: item moves, folder renames, read state, flags, categories, and (Full
  Mirror only, off by default) deletion handling.
* **Advanced**: settle time before acting on a change, the number of moves in one pass that
  needs approval, and the soft-delete grace period.

### Mapping folders

The left tree shows the folders of the chosen source account, the right tree those of the chosen
mailbox. Both have a search box.

* Tick source folders (mouse, or Space on the keyboard). With **Include subfolders** on, ticking a
  folder ticks its subfolders; **untick a subfolder to exclude it**.
* Choose a destination folder on the right, or type a **custom destination path**, or choose
  nothing so folders keep their names and special folders go to their Microsoft 365 equivalent
  (Inbox to Inbox, Sent to Sent Items).
* Press **Map selected →**, or drag a source folder onto a destination folder. Both do the same.
  One ticked folder is mapped onto the destination; several each become a subfolder of it.
* **Bulk mapping**: **Whole mailbox**, **By special folder**, **By same name**.

Options, for the mappings created next or for the mapping selected in the grid:

* **Include subfolders**, **Discover new subfolders** (folders created later at the source are
  included automatically), **Flatten into one folder**, **Create missing folders**;
* **History**: *Full history*, *New mail only*, *Historical only* or *Date range*, with presets
  for the last 7, 30 and 90 days and the last 12 months, and a time zone for the range;
* **Keep monitoring afterwards**, **Duplicates** policy and **Priority** (higher first).

*New mail only* first records what is already in the folder and copies none of it. Only messages
that appear afterwards are copied. An older message later moved or copied into a mapped folder
from outside the mapped folders counts as a new arrival and is copied; a baseline message that
merely moves between mapped folders stays excluded.

### Validation and preview

While you edit, the agent validates the mappings and the page lists the findings: errors (which
block saving) and warnings (which must be acknowledged with the tick box). The preview table shows
exactly where each source folder will go, with the estimated volume. A reason for the change is
recorded in the audit trail; for Full Mirror it must be entered.

## Migration Queue

Shows the operations the engine has planned, in tabs: **All waiting**, **Live** (new mail, always
handled first), **Historical**, **Moves**, **Retry**, **Uncertain**, **Blocked**, **Failed** and
**Completed**. Each tab explains what it holds. The list is paged, 200 at a time. The Subject
column appears only when subject logging is on.

* Tick operations, then **Retry ticked** or **Cancel ticked…**. **Retry all failed…** queues every
  failed and retrying operation again.
* Cancelling means the affected messages are not migrated by those operations. In-progress and
  **uncertain** writes cannot be cancelled: an uncertain write is one whose outcome is unknown
  (for example the connection dropped), and MailBridge checks the mailbox before doing anything
  further with it.

**Approvals** at the bottom list bulk moves, folder restructures and soft-delete batches.
MailBridge never carries these out on its own authority. **Approve…** or **Reject…** each ask for
a reason, which is mandatory and recorded.

## Live Activity

What the engine did, newest first: time, account, folder, action, outcome, duration, size and
detail. Filter by period, account, action and outcome. Message subjects are not recorded and the
Subject column is not shown unless subject logging has been switched on in Settings.

## Errors and Warnings

The top table groups issues by cause (code), worst first, with what to do about each. Select a
group to see its issues in the middle table, or **Show all causes**.

* **Retry ticked** / **Retry all failed** queue the failed operations again.
* **Acknowledge ticked…** records that an engineer accepts the exception. A reason is mandatory.
  The issue then reads **"Accepted exception — not migrated"**; it is never shown as migrated and
  counts as an acknowledged exception in the cutover result.
* **Export CSV…** writes what is listed. Cells that a spreadsheet would treat as a formula are
  neutralised.
* **Show resolved** includes issues that have gone away.

**Conflicts** at the bottom are cases MailBridge will not decide by itself, such as a message
that could be the moved version of more than one candidate. **Resolve as copy…** treats the held
message as an independent copy and uploads it; **Keep both…** changes nothing in Microsoft 365
and records the exception. Both need a reason; neither removes anything. Approval-type conflicts
are decided under Migration Queue.

## Verification and Reports

**Run verification** compares the source with Microsoft 365 for all sets, one set or one mapping:

* *Quick* – MailBridge's own ledger only. Fast, not enough for cutover.
* *Standard* – every migrated item is checked against the destination folder index.
* *Deep* – Standard plus a comparison of decoded content and attachment fingerprints. Slowest.

The evidence table has one row per folder: at source, migrated, matched existing, missing,
pending, failed, excluded, unverified, stale location, changed at destination, extra, awaiting
decision, deep checked and deep mismatch. Selecting a row lists its discrepancies.

Verification only compares and reports. The one repair action is **Queue confirmed missing…**:
after you have reviewed the discrepancies it verifies again in the same scope and queues the items
still confirmed missing for copying. Nothing is deleted or overwritten.

**Reports**: choose the report (summary, verification, exceptions, audit trail, cutover), the
format (PDF, CSV, JSON or all three) and optionally a folder, then **Export report**. Reports are
**redacted by default** – addresses and folder names are masked. **Full report (not redacted)**
asks for confirmation first. **Open report folder** opens where the last report was saved.

### Cutover wizard

**Cutover wizard…** walks through the final checks. It only checks and reports. **It never
changes DNS or MX records, never removes accounts or mail, and never uninstalls MailBridge**;
those remain your decisions, made outside this tool.

1. **Test connections and sign-ins** – every enabled source and mailbox is tested now.
2. **Final delta** – every mapped folder is rescanned so the last changes are picked up.
3. **Wait for the queue to drain** – refreshes by itself; **Retry failures** is available here.
4. **Verify every mapping** – Standard or Deep.
5. **Cutover check** – the engine's own decision: *Ready*, *Ready with acknowledged exceptions*
   or *Not ready*, with the reasons.
6. **Decision** – shows the result, when it was verified, whether mail arrived after the
   checkpoint (late arrivals) and whether the source is still active. **Stop monitoring…** is the
   one action: after confirmation it pauses every replication set. Nothing is removed, the
   configuration is kept and monitoring can be resumed under Folder Mappings. If the result is
   *Not ready* or the source is still active, the confirmation says what that means first.

A step must have been run before **Next** is available.

## Settings and About

Changes apply when **Save** is chosen. **Discard changes** reloads; **Restore defaults…** puts the
default values into the form (job details, accounts, mappings and migration state are not
affected) and still needs Save.

* **General** – start at sign-in, notifications, theme (System, Light, Dark).
* **Job details** – customer, engineer, reference, notes.
* **Monitoring intervals** – check for new mail, look for new folders, light and full
  reconciliation.
* **Retry and limits** – attempts, retry delays, connections per mailbox and per source,
  bandwidth limit, working hours for importing history, pause on battery or metered connection.
* **Privacy and logging** – **record message subjects** (off by default; switching it on shows a
  privacy warning and asks for confirmation), activity retention, health snapshot file.
* **Safety** – **Safety stop** halts every write to Microsoft 365 at once until switched off.
* **Microsoft sign-in** – the Entra application (client) id override for this Windows user.
* **Export and support** – **Export configuration** (no passwords or tokens), **Export
  diagnostics** (status, issues, activity without subjects, configuration without secrets,
  scrubbed logs), **Open data folder**.
* **About** – version, the running agent, **Third-party licences**.

There is deliberately **no button to remove MailBridge's local state**. The state records which
messages MailBridge itself created in Microsoft 365 and what has already been migrated; without
it a later run cannot tell its own copies from the user's mail. If the state really must go,
uninstall with the documented "remove user data" option in [installation.md](installation.md).

## What you will never find in MailBridge

* A way to write to, tidy or delete from the source.
* Automatic deletion in Microsoft 365.
* A displayed password or token. Passwords are write-only; sign-in tokens are held in the
  protected cache of the Windows user.
* A success tick on something that was not migrated. Accepted exceptions stay labelled as such.
