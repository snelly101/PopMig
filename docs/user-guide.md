# Using SnelsonServer MailBridge

A walkthrough of the desktop application of *SnelsonServer MailBridge – Microsoft 365 Email
Migration* for the engineer who carries out a migration. Installation is covered in
[installation.md](installation.md); the source connectors in
[outlook-connector.md](outlook-connector.md) and [pst-connector.md](pst-connector.md); the reports
in [reports.md](reports.md).

> **Status.** The application is written and tested on a Linux host, where a Windows desktop
> window cannot be shown. The logic behind every page is tested, most of it against the real
> background agent. The layout was revised after screenshots of an earlier build, taken on Windows
> by the automated rendering test, had been reviewed; the revised windows themselves have **not yet
> been seen or clicked on Windows**. Layout details described here are the intended ones; check
> them on a test machine before relying on this guide for customer work.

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
The window is laid out for 1366 × 768 and remains usable down to 1024 × 640: a page whose content
does not fit scrolls, and a table that is wider than the window scrolls sideways inside itself.
Text that is cut short in a table cell ends in an ellipsis and is shown in full as a tooltip.

### The notification area (tray) icon

Closing the window does **not** stop MailBridge. The window is hidden and MailBridge keeps running
in the notification area; the first time this happens a message says so (**Settings → Show the
closing reminder again** brings that message back). The icon's colour follows the state, and its
tooltip shows the current headline. Its menu offers:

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
Reports, Alt+T Settings; Alt+G the set-up guide while one is open). Alt+P pauses, Alt+R resumes
and Alt+N runs a delta from anywhere. Tab moves through the controls of a page; tables are
navigated with the arrow keys. Every input has a visible caption, and a screen reader announces
the entry of the navigation bar that is current.

The window follows the Windows light or dark setting, or the theme chosen in Settings. State
colours (connected, warning, error) change with the theme, and the text of a selected table row
keeps the row's own text colour so that it stays readable.

## First launch: the set-up guide

When no replication set exists, MailBridge opens a guide instead of the pages. The guide uses the
same forms as the pages, so anything set up here can be changed there later.

While the guide is on screen the navigation bar shows an entry **Set-up guide**, and that entry –
not a page – is marked as current. Choosing a page from the navigation bar shows that page; the
guide is not closed but waits, and a bar at the top says at which step it is waiting, with
**Return to the guide** and **Leave the guide**. Nothing entered in the guide is lost until it is
finished or left on purpose. **Leave the guide** closes it; the **Set-up guide…** button on the
Dashboard opens it again.

1. **Customer** – customer, engineer, ticket or reference, notes. All optional; they are printed
   on reports.
2. **Sources** – add at least one source (see *Source Accounts* below).
3. **Microsoft 365** – add at least one mailbox and sign in (see *Microsoft 365 Accounts*).
4. **Map folders** – tick source folders, choose a destination, **Map selected →** (see *Folder
   Mappings*).
5. **Behaviour** – name of the set, policy, which changes to follow, and the history mode applied
   to every mapping.
6. **Preflight** – **Run preflight** tests every account now, validates the mappings, and shows
   where each folder will go, the estimated volume for each mapping, what is known about each
   destination mailbox (state, what the server offers, the write test) and what is not carried.
   No mail is read for the estimate and nothing is copied. A figure MailBridge does not know yet
   is shown as **"not known yet"**, never as zero. Errors block; warnings must be ticked as read.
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

* figures: copied, moved, duplicates skipped, intentional copies, queue sizes (including history
  that is waiting for room in the queue), failures, speed and the estimated time left;
* **Monitoring freshness** (last successful scan, oldest folder scan, last verification) and
  **Cutover readiness** with its reasons;
* tables of source accounts, Microsoft 365 mailboxes and every mapping with its progress.

Buttons: **Start / Resume**, **Pause**, **Delta** (rescan now), **Verify**, **Export report** (a
redacted PDF summary, saved in MailBridge's report folder, which is then opened) and **Set-up
guide…**. **Verify** opens Verification and Reports and runs a *standard* verification of all
mappings of all replication sets, whatever level or scope was last chosen on that page.

## Source Accounts

Lists every source with its type, state, **sign-in** (not needed, password stored or missing,
Microsoft sign-in, sign-in required), last success, and what MailBridge tracks for it: the number
of **mapped folders**, the **items** it follows in them, their **size**, and the size of the
**copies** it has made. Selecting an account shows the details below the list: the result of the
last test, warnings, the last error, how it signs in and how many mappings use it.

* **Add Outlook…** lists the mail stores of the Classic Outlook profile of this Windows user;
  choose one. See [outlook-connector.md](outlook-connector.md).
* **Add IMAP…** / **Add POP3…** ask for server, port, user name and how to sign in. Only
  encrypted connections exist: **TLS** or **STARTTLS**. Certificate revocation checking is on by
  default.
* **Add PST file…** asks for the file. See [pst-connector.md](pst-connector.md).
* **Edit…**, **Enable** / **Disable**, **Test connection** and **Remove…**. Removing an account
  removes its configuration from MailBridge; no mail is removed anywhere. The result of a
  connection test is shown for the account it was run on and disappears when another account is
  selected.

**Sign-in method** for IMAP and POP3:

* **Password** – typed once, stored protected for the Windows user and never shown again; the
  list only says whether one is stored. **Replace password** stores a new one. The password boxes
  are emptied whenever a form is opened, saved or cancelled and whenever another account is
  selected, and MailBridge refuses to send a password that was typed for a different account.
* **Microsoft 365 sign-in (no password)** – for a mailbox hosted by Microsoft 365, for example the
  old tenant in a tenant-to-tenant move. Only Microsoft's own mail servers are accepted, with TLS.
  **Save and sign in** saves the account and opens the Microsoft sign-in window; the first sign-in
  binds the account to that tenant and identity. No password is stored. The *user name* is the
  address of the mailbox to read; for a shared mailbox it differs from the person who signs in.
  **Sign in with Microsoft** signs in again (after a password change or an expired session),
  **Sign out** removes the cached sign-in, and **Sign in as a different identity…** lets another
  person or tenant take over – MailBridge then shows what changes and asks for confirmation before
  anything is recorded.

POP3 has a single folder and no sent mail, and a message that disappears from a POP3 server says
nothing about where it went. MailBridge therefore cannot follow moves for POP3 and never removes
anything at the destination because of it; the form says so.

## Microsoft 365 Accounts

Lists every destination mailbox with its address, whether it is a user or shared mailbox, the
signed-in identity, state, last success, and the mapped folders, items, size and copied size.
The details below the list show the tenant, what the server offers (for example whether it can
move messages server-side, its message size limit and quota) and the result of the write test.

* **Add mailbox…** – give a friendly name and **always type the mailbox address**. It is never
  taken from the sign-in: for a shared mailbox, the person who signs in is a delegate with Full
  Access and the mailbox address is different. Leave the tenant id empty to accept the tenant of
  the first sign-in, or enter it to have any other tenant rejected.
* **Sign in and save** opens the Microsoft sign-in window. MailBridge signs in to Exchange Online
  itself; no Outlook profile for the destination mailbox is needed or used. If the sign-in turns
  out to be for a different tenant than the one entered, nothing is saved.
* **Certificate (app-only)** is for unattended access with an app registration and a certificate
  from the Windows certificate store; it needs the tenant id and the thumbprint. For such a
  mailbox **Sign in** and **Sign out** are disabled, and the page explains why: the agent signs in
  by itself with the certificate, so there is no interactive sign-in and no cached sign-in to
  remove.
* **Sign in / Reauthenticate** after a password change, expiry or a revoked session; **Sign out**;
  **Enable** / **Disable**; **Test connection**; **Edit…**; **Remove…**.
* **Sign in as a different identity…**, or editing the tenant or sign-in mode of an existing
  mailbox, changes who MailBridge is for that mailbox. MailBridge lists exactly what would change
  and asks for confirmation; without it nothing is saved. The change is recorded in the audit
  trail.

**Write test…** proves that MailBridge may write to the mailbox, which a connection test does not.
It runs only with your explicit consent, and the prompt says exactly what will be written: in a
test folder (by default `MailBridge Test`, never a folder that mappings write to) it creates the
folder if needed, stores one small test message, reads it back, changes a flag, and moves the
message into a subfolder on the server. **Nothing is deleted: the test message stays in the test
folder**, and every further test adds one more; you can delete the folder by hand afterwards. The
result lists each step with yes or no, is kept with the mailbox, and is shown here, in the
preflight, in the cutover wizard and in reports.

Sign-in needs an Entra application (client) id. It normally comes with the installation. Where it
does not, the page says so, and the id can be entered under **Settings → Microsoft 365 sign-in**
(kept by the agent for this Windows user) or, when one customer uses its own app registration, in
that mailbox's form.

## Folder Mappings

A **replication set** is a group of mappings that share a policy. The page lists the sets and,
below, the mappings of the selected set: the source folder **and where it is now** (a mapping
follows its folder when the folder is renamed or moved at the source), the destination, history
mode, options, priority, progress and state. **Pause set**, **Resume set**, **Pause mapping** and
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
* **Changes to follow**: item moves, folder renames, read state, flags, and (Full Mirror only, off
  by default) deletion handling. **Outlook categories are not carried over**: the mail travels
  into Exchange Online over IMAP, which cannot represent categories, so there is no switch for
  them.
* **Advanced**: settle time before acting on a change (seconds), the number of moves that needs
  approval and the period over which they are counted (seconds), and the soft-delete grace period
  (hours). When more moves than that number are detected within the period they are held as one
  batch until approved or rejected under Migration Queue.

### Mapping folders

The left tree shows the folders of the chosen source account, the right tree those of the chosen
mailbox. Each has a labelled search box.

* Tick source folders. Several can be chosen at once: tick each one; or hold **Ctrl** and click
  folders to tick or untick them; or tick one and hold **Shift** while clicking another to tick
  every folder in between. On the keyboard **Space** ticks the selected folder and **Shift+Space**
  ticks the range from the folder ticked last. With **Include subfolders** on, ticking a folder
  ticks its subfolders; **untick a subfolder to exclude it**.
* Choose a destination folder on the right, or type a **destination path**, or choose nothing so
  folders keep their names and special folders go to their Microsoft 365 equivalent (Inbox to
  Inbox, Sent to Sent Items).
* Press **Map selected →**, or drag a source folder onto a destination folder; dragging a ticked
  folder takes all ticked folders with it. One ticked folder is mapped onto the destination;
  several each become a subfolder of it.
* **Bulk mapping**: **Whole mailbox** (every top-level folder with its subfolders except Deleted
  Items, Junk and Outbox), **By special folder**, **By same name**.

Options, for the mappings created next or for the mapping selected in the grid:

* **Include subfolders**; **Discover new subfolders** – when on, subfolders created later at the
  source are included automatically; when off, only the subfolders that exist when the mapping is
  saved are included and later ones are left out; **Flatten into one folder**; **Create missing
  folders**;
* **History**: *Full history*, *New mail only*, *Historical only* or *Date range*, with presets
  for the last 7, 30 and 90 days and the last 12 months, and a time zone for the range;
* **Keep monitoring afterwards**, **Duplicates** policy and **Priority**: within the same kind of
  work (new mail, moves, history) a mapping with a higher number is handled first; a lower
  priority is slower but never starved – it still gets a regular turn.

*New mail only* first records what is already in the folder and copies none of it. Only messages
that appear afterwards are copied. An older message later moved or copied into a mapped folder
from outside the mapped folders counts as a new arrival and is copied; a baseline message that
merely moves between mapped folders stays excluded.

### Validation and preview

While you edit, the agent validates the mappings and the page lists the findings: errors (which
block saving) and warnings (which must be acknowledged with the tick box). Below them:

* **What this edit changes** (when editing a saved set) – each folder the edit adds, removes or
  sends to a different destination, compared with what is saved, and what that means for mail
  already copied. Mail copied so far is never reorganised because a mapping changed: it stays
  where it is, later mail goes to the new destination, and verification reports the earlier copies
  as *stale location*.
* **Where each folder will go** – the destination of every covered folder.
* **Estimated volume per mapping** – folders, items, size, messages held as headers only and
  messages larger than the mailbox accepts. The item counts are the sources' own figures and the
  sizes come from folders MailBridge has listed before; whatever is not known is shown as "not
  known yet".
* **Destination mailboxes** – state, what the server offers and the write test.
* **What is not carried, or needs attention**, and **What saving does**: saving queues copies
  only, one upload for each message in scope, new mail first. It never queues a move; a move
  happens later, and only when a message is proven to have moved between mapped folders at the
  source. MailBridge does not offer a count of expected moves in advance.

A reason for the change is recorded in the audit trail; for Full Mirror it must be entered.

## Migration Queue

Shows the operations the engine has planned, in tabs: **All waiting**, **Live** (new mail, always
handled first), **Historical**, **Moves**, **Retry**, **Verification** (copies queued by *Queue
confirmed missing* after a reviewed verification), **Uncertain**, **Blocked**, **Failed**,
**Cancelled** and **Completed**. Each tab explains what it holds. The list is paged, 200 at a
time. The Subject column appears only when subject logging is on.

The column **Next action and reason** says for every operation what happens to it next: retried
at a stated time and which attempt that will be; held because MailBridge, its replication set or
its mapping is paused, because its mailbox is disabled, or by the safety stop; waiting because its
mailbox needs a sign-in, is full or cannot be reached; waiting for an approval, for an engineer's
decision or for a fix outside MailBridge; given up after the configured number of attempts; or
finished.
While everything is held, a line above the list says why.

* Tick operations, then **Retry ticked** or **Cancel ticked…**. **Retry all failed…** queues every
  failed and retrying operation again.
* **A cancelled copy stays cancelled.** MailBridge does not plan it again by itself; the message
  is then not migrated, and it is listed as an exception in the cutover result and on reports.
  It can be undone: open the **Cancelled** tab, tick the operation and choose **Retry ticked**.
* In-progress and **uncertain** writes cannot be cancelled: an uncertain write is one whose
  outcome is unknown (for example the connection dropped), and MailBridge checks the mailbox
  before doing anything further with it.

**Approvals** at the bottom list bulk moves, folder restructures and soft-delete batches.
MailBridge never carries these out on its own authority. **Approve…** or **Reject…** each ask for
a reason, which is mandatory and recorded.

## Live Activity

What the engine did, newest first: time, account and folder, action, outcome, duration, size and
detail. Filter by **period**, **account**, **folder**, **action** and **outcome**; **Clear
filters** resets them. The folder filter takes a path such as `Customers/ABC Ltd` and shows the
entries that concern that folder or one beneath it, at the source or in Microsoft 365. Message
subjects are not recorded and the Subject column is not shown unless subject logging has been
switched on in Settings.

## Errors and Warnings

The top table groups issues by cause (code), worst first, with what to do about each. Select a
group to see its issues in the middle table, or **Show all causes**.

* **Retry ticked** / **Retry all failed** queue the failed operations again.
* **Acknowledge ticked…** records that an engineer accepts the exception. A reason is mandatory.
  The issue then reads **"Accepted exception — not migrated"**; it is never shown as migrated and
  counts as an acknowledged exception in the cutover result.
* **Export CSV…** writes what is listed, with the same CSV rules as the reports: cells that a
  spreadsheet would treat as a formula are neutralised.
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
still confirmed missing for copying (they appear on the queue's Verification tab). Nothing is
deleted or overwritten.

**Reports**: choose the report – *Summary* (uses the last verification), *Verification* (verifies
first) or *Cutover* (runs the cutover check first) – the format (PDF, CSV, JSON or all three) and
optionally a folder, then **Export report**. Every report includes the accepted and open
exceptions and the audit trail; MailBridge chooses the file name. **Open report folder** opens
where the last report was saved.

Reports are **redacted by default**. Redaction replaces the part of every mail address before the
@, account names that are not addresses, every folder name below the top level, the device name
and the Windows user by stable tokens, also inside messages and reasons. Mail domains, top-level
folder names, the customer, engineer, reference and replication set names, counts, sizes and times
stay readable. It is pseudonymisation for sharing, not encryption: the same value always gets the
same token, and someone who has the state database can work a token out. Message subjects and
message identifiers are left out of every report, redacted or not. **Full report (not redacted)**
asks for confirmation first.

### Cutover wizard

**Cutover wizard…** walks through the final checks; its steps are shown across the top. It only
checks and reports. **It never changes DNS or MX records, never removes accounts or mail, and
never uninstalls MailBridge**; those remain your decisions, made outside this tool.

1. **Connections, scope and permissions** – every enabled source and mailbox is tested now; the
   saved mappings are validated; the scope is listed per mapping with what is known about its
   volume; and for each mailbox the wizard shows what proves that MailBridge may write to it: a
   passed write test, or mail it has already copied there.
2. **Final delta** – every mapped folder is rescanned so the last changes are picked up. The
   rescan only reads the source.
3. **Wait for the delta and the queue** – the step is done only when **every requested rescan has
   finished** *and* the queue is empty. Folders still to be rescanned are listed with the time
   they were last listed completely. The step refreshes by itself; **Retry failures** is available
   here. If MailBridge is paused or the safety stop is on, the step says so instead of waiting
   for ever.
4. **Verify every mapping** – Standard or Deep.
5. **Cutover check** – the engine's own decision: *Ready*, *Ready with acknowledged exceptions*
   or *Not ready*, with the reasons.
6. **Decision** – shows the result, when it was verified, whether mail arrived after the
   checkpoint (late arrivals), whether the source is still active, and any **monitoring gap**: a
   period in which monitoring was not running (computer asleep, switched off or signed out). A gap
   is *closed* once every monitored folder has been listed completely since; an *unresolved* gap
   means changes made in that period may not have been seen yet, and it blocks a clean result.
   **Stop monitoring…** is the one action: after confirmation it pauses every replication set.
   Nothing is removed, the configuration is kept and monitoring can be resumed under Folder
   Mappings. If the result is *Not ready*, the source is still active or a gap is unresolved, the
   confirmation says what that means first.

A step must have been run before **Next** is available.

## Settings and About

Changes apply when **Save** is chosen. **Discard changes** reloads; **Restore defaults…** puts the
default values into the form (job details, accounts, mappings and migration state are not
affected) and still needs Save. Every figure states its unit, and a value outside its limits is
refused with a message that names them.

* **Start-up and appearance** – start at sign-in, theme (System, Light, Dark).
* **Notification area (tray)** – what closing the window does, notifications on or off, and
  **Show the closing reminder again**.
* **Job details** – customer, engineer, reference, notes.
* **Monitoring intervals** – check for new mail (seconds), look for new folders (seconds), light
  reconciliation (seconds) and full reconciliation (hours).
* **Retry** – attempts before an operation is marked failed, first and longest retry delay
  (seconds), and how many failures in a row rest an account and for how long (seconds), so that
  one failing account does not hold the others up.
* **Limits** – connections per Microsoft 365 mailbox (1 to 8); writes at once across all
  mailboxes of one tenant (1 to 16); **connections per source account** (1 to 8: an IMAP source
  downloads that many messages at once, while POP3, Outlook and PST sources read one message at a
  time whatever is set); the most uploads that wait per replication set (further history stays in
  the inventory and is queued as the queue drains – nothing is dropped and new mail is never held
  back); how many new-mail operations run before a history operation gets its turn; bandwidth
  limit (kB per second); and the free disk space below which copying stops (MB).
* **Working hours and power** – one daily window for importing history, in local time (it may run
  past midnight); pause on battery or on a metered connection. New mail and moves are not limited
  by it. There is no weekday schedule.
* **Privacy and logging** – **record message subjects** (off by default; switching it on shows a
  privacy warning and asks for confirmation), activity retention (days), health snapshot file.
* **Safety** – the **safety stop** halts every write to Microsoft 365 at once, for all
  replication sets: no copy, move, folder creation, flag change or soft delete is carried out
  until it is switched off. **Scanning continues**, so nothing that happens meanwhile is missed,
  and writes whose outcome was uncertain are still checked against the mailbox. Queued operations
  wait and say so in the Migration Queue.
* **Microsoft 365 sign-in** – the Entra application (client) id of this Windows user (empty means
  the one installed for the computer). It is a public identifier, not a secret, and is kept by the
  background agent. **Sign out of Microsoft everywhere…** removes the cached sign-in of every
  mailbox and of every source that signs in with Microsoft, after confirmation; each then needs a
  new sign-in.
* **Where MailBridge keeps its data, and how it is protected** – the location and size of the
  state database, the logs, the stored source passwords, the cached Microsoft sign-ins and the
  other folders, each with **Open folder**. The location is set by the installation and cannot be
  changed here. Source passwords are encrypted with Windows data protection for this Windows user;
  Microsoft sign-ins are kept in a token cache encrypted the same way; a certificate stays in the
  Windows certificate store. None of them is ever displayed, logged or exported, and the state
  database holds no passwords, tokens or message content.
* **Export and support** – **Export configuration** (no passwords or tokens), **Export
  diagnostics** (status, issues, activity without subjects, configuration without secrets,
  scrubbed logs).
* **Local migration state** – see below.
* **About** – version, the running agent, **Open the third-party licences** (the folder of licence
  texts that is installed with MailBridge).

### Removing the local migration state

The state records which messages were copied and which messages in Microsoft 365 MailBridge
created and owns. Removing it is rarely right: a later migration of the same mailboxes then starts
from nothing, can no longer move or tidy the copies made so far, and has to recognise them by
comparison, with a higher risk of duplicates. Removing a source account, a mailbox or a
replication set never needs it.

**Remove local migration state…** first shows the warning in full, exactly what would be deleted
(each item with its folder and size) and what is kept (for example exported reports). The removal
is enabled only after the confirmation text shown there has been typed exactly. **No mailbox
content is touched**: nothing is deleted from Outlook, PST files, the source mail server or
Microsoft 365. Afterwards the background agent stops and the window closes; MailBridge is not
started again for this Windows user until it is opened by hand, and then starts as on a new
computer, with the set-up guide. **Cancel: remove nothing** leaves everything as it is.

## What you will never find in MailBridge

* A way to write to, tidy or delete from the source.
* Automatic deletion in Microsoft 365.
* A displayed password or token. Passwords are write-only; sign-in tokens are held in the
  protected cache of the Windows user.
* A success tick on something that was not migrated. Accepted exceptions stay labelled as such.
* A figure that is a guess shown as a fact: what MailBridge does not know is shown as "not known
  yet".
