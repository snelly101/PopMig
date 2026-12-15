# Architecture and decisions

SnelsonServer MailBridge copies mail one way, from sources on a user's Windows computer into Exchange
Online, and keeps following filing actions afterwards. Everything runs on the endpoint. There is no backend.

Status of this document: it describes the code in this repository. Nothing here has yet been validated on
Windows, against Classic Outlook or against Exchange Online; see [test-matrix.md](test-matrix.md).

## Processes

| Process | Project | Role |
|---|---|---|
| `MailBridge.UI.exe` | `src/MailBridge.App` (+ `MailBridge.App.ViewModels`) | WPF desktop application and tray icon. Starts at sign-in (`--startup`), starts the agent, performs interactive Microsoft sign-in. Holds no migration logic. |
| `MailBridge.Agent.exe` | `src/MailBridge.Agent` → `MailBridge.Hosting` | Per-user background process. Owns the SQLite database, the engine, the connectors and the control channel. Refuses to run without an interactive session or as SYSTEM. |
| `MailBridge.exe` | `src/MailBridge.Cli` | Command line for engineers and RMM tools. Talks to the agent of the user it runs as, or reads health snapshots. |
| `MailBridge.OutlookHelper.exe` (x86 and x64) | `src/MailBridge.OutlookHelper` | Small STA process whose bitness matches the installed Outlook. Attaches to the running Outlook, reads only, speaks JSON lines on stdin/stdout to the agent. |

The UI, the CLI and the agent talk over one named pipe per Windows user
(`SnelsonServer.MailBridge.<user SID>`), restricted to that user with the NETWORK SID denied, one JSON
document per line (`src/MailBridge.Ipc`). No TCP or HTTP listener exists anywhere in the product. The only
loopback use is MSAL's system-browser redirect when the Windows broker is not used.

## Libraries

| Project | Contents |
|---|---|
| `MailBridge.Core` | Domain types, connector interfaces, mapping engine, the pure correlator, fingerprints, MAPI→MIME fallback builder. No I/O. |
| `MailBridge.Storage` | SQLite schema and typed store ([database-schema.md](database-schema.md)). |
| `MailBridge.Engine` | Scanning, correlation, the journalled executor, destination index, verification, status. |
| `MailBridge.Connectors.Imap` | Read-only IMAP and POP3 sources (MailKit). |
| `MailBridge.Connectors.Outlook` | Client for the Outlook helper and the Outlook source connector ([outlook-connector.md](outlook-connector.md)). |
| `MailBridge.Connectors.Pst` | Standalone PST source ([pst-connector.md](pst-connector.md)). |
| `MailBridge.ExchangeOnline` | The destination: IMAP APPEND / UID MOVE with OAuth. |
| `MailBridge.Auth` | MSAL public client (WAM or system browser), DPAPI token cache, tenant and identity binding, optional certificate flow. |
| `MailBridge.Reporting` | PDF, CSV and JSON reports ([reports.md](reports.md)). |
| `MailBridge.Hosting` | Paths, DPAPI secret store, production factories, scrubbed log, agent API, health snapshot. |

## Decisions

### ADR-1 Destination transport is IMAP APPEND with OAuth

Exchange Online offers no supported API that imports an existing message with its original bytes, dates
and flags into an arbitrary folder for a delegated user other than IMAP APPEND (Graph creates drafts or
needs MIME import paths that do not preserve all of these; EWS is being retired). IMAP APPEND takes the
original RFC 5322 bytes, an INTERNALDATE and flags. SMTP is never used. Consequences: IMAP must be enabled
for the mailbox; the server's capabilities decide whether `APPENDUID` and `UID MOVE` are available, so the
engine must work without either (ADR-6, ADR-7). Sources: [compatibility.md](compatibility.md) §1–3.

### ADR-2 Microsoft sign-in is MailBridge's own, independent of Outlook

MSAL public client, scope `https://outlook.office.com/IMAP.AccessAsUser.All`, Windows broker (WAM) with
system-browser fallback, token cache encrypted with DPAPI for the Windows user. No client secret exists.
The destination needs no Outlook profile, licence activation or account in local Outlook. Every token is
checked against the tenant and identity the mailbox was configured with before it is used
(`MailboxTokenProvider.Validate`). The SASL user name is the mailbox address, so a shared mailbox is
reached with the delegate's token. An optional app-only mode uses a certificate that stays in the Windows
certificate store.

### ADR-3 A replication set is one independent target branch

Within a set every source folder resolves to at most one destination folder. A move between two folders
of the same set is therefore recognisable as a move. Fan-out (one source folder to several targets) is
modelled as several sets, each tracking its own copies. Fan-in (several sources into one folder) is
allowed; each occurrence is tracked separately.

### ADR-4 A tracked item is a lineage, and moves are decided by evidence

Each occurrence of a message in a mapped folder is a `tracked_item` in a set. When a new occurrence
appears, the pure function `Correlator.Decide` compares it with occurrences that share its correlation key:

1. If an existing occurrence with the same key is still present after a *fresh* scan of its folder, the
   new one is a **copy**: a second destination copy is created.
2. If an occurrence with the same key has vanished and owns a destination copy created by MailBridge, the
   new one is the same message **moved**: the lineage row is updated and one server-side move is planned.
3. If a peer's folder has not been scanned since the new occurrence was seen, the decision is **deferred**
   and that folder is scanned first. Nothing is uploaded on half the evidence.
4. If there are fewer new occurrences than vanished ones and those sit in different destination folders,
   the case is **ambiguous**: both copies are kept and a conflict is raised for a person.

5. If an earlier occurrence has vanished while its upload is still unsettled (in flight, uncertain or frozen
   for review), nobody knows yet whether a destination copy exists. The decision is **deferred** until the
   upload has an outcome: deciding sooner would either upload a second copy or miss the move.

6. If a peer's folder is not read any more (its mapping was removed or is paused, or its account is
   disabled or removed), the fresh scan of rule 3 will never come. The candidate is not held for ever:
   once it has been known for the settlement window, that peer counts as *unknown*. No move is inferred
   from it and its destination copy is not touched; the candidate is migrated on its own as a copy, and
   the reason is recorded on the item. The folder of an account that is merely unreachable is still
   waited for, because it will be read again.

Freshness is decided by a global sequence number, not by clocks, so tied or frozen timestamps cannot
produce a wrong answer. Keys are strong when the provider gives an identity that survives moves (MAPI
search key, IMAP EMAILID) or a Message-ID; a weak key (header fingerprint and size) additionally needs a
matching content fingerprint before a move is accepted. A vanished occurrence that stays unmatched for the
settlement window (default 120 s) has left the monitored scope; its destination copy is retained.

What still has to be done is **derived from the database on every pass**, never from what an earlier pass
remembered:

- A recognised move is recorded on the lineage (`tracked_item.move_pending`) in the transaction that
  relocates it. Each pass queues a move operation for every such lineage whose owned copy is not yet in the
  folder its location resolves to and that has no live move operation. A crash between the decision and the
  operation, or a second source move while the first destination move is being written, loses nothing.
- An item that is in scope, present and classified, with no destination copy and no operation, is planned
  again (its upload was put aside when it dropped out of one listing, its folder was unmapped and mapped
  again, planning was interrupted). The one exception is an upload a person cancelled or dismissed: that
  occurrence is recorded as *declined*, left out on purpose and reported as an exception at cutover.
- Reading a correlation group and acting on the decision happen in one transaction, and so do the last
  check of the ledger and the journal entry before a write (ADR-7). An upload that correlation has
  cancelled or superseded therefore never reaches the server.

More moves than a set's `BulkChangeThreshold` within its `BulkChangeWindowSeconds` (default 500 in 15
minutes) are held for approval. The count runs over the window because a rule or a mass filing action is
seen folder by folder, over several passes; moves of the same change that have not run yet are held with
the new ones. A decision on a batch starts the count again.

### ADR-5 Default policy is Mirror Moves with deletion propagation off

| Policy | New mail | Source move within the set | Source deletion |
|---|---|---|---|
| Copy Only | copied | a second copy is created in the new location; the first stays | ignored |
| Mirror Moves (default) | copied | the migrated copy is moved server-side | ignored; destination copy retained |
| Full Mirror | copied | moved | after a grace period (default 72 h) a soft-delete batch is *proposed*; only an approved batch moves owned copies to Deleted Items. Nothing is purged. |

How an occurrence was found to be gone is recorded (`tracked_item.departure_cause`). A soft-delete batch
only ever contains items that were absent from a complete listing of their folder, on a source where
absence means something, and whose folder is still visible. Mail that a POP3 server merely stopped
offering, and mail in a folder that is no longer listed (deleted, hidden, permission lost), never
qualifies, whatever the policy. A folder that disappears is reported as an error until it returns or the
engineer acknowledges it.

Being gone from its own folder is not enough. An item is put into a batch only when all of this holds:

1. **Everything the set covers has been seen completely since the item departed.** Every source account
   the set maps is configured, enabled and reachable and has had a successful folder discovery, every
   mapping's folder is visible, and every folder the set covers has completed a listing — each of them
   begun after the item was recorded as departed. Folders of paused mappings and folders that were never
   inventoried count like any other, so while one of them has not been listed, nothing is proposed. "After"
   is decided by the global sequence number (`tracked_item.departed_seq` against `source_folder.start_seq`
   and the position of the discovery), not by clocks. An account that cannot be read is *unknown*, and
   unknown is never taken for absence.
2. **Its correlation key is nowhere in the set**: no occurrence with that key is present, or still being
   decided, in any covered folder. (Found again in a covered folder, it is a move and the lineage continues.)
3. **It has been looked for outside the selection.** A message moved out of the selection is not a
   deletion. The other folders of the set's source accounts — the ones no mapping of the set covers,
   Deleted Items included — are listed and their message headers read, in memory, to compare correlation
   keys; nothing about the mail in them is stored. A message found there is recorded as *moved outside the
   selection* (`departure_cause` 4), its copy is retained, and it is never proposed. Because this reads
   folders nobody mapped, it is done at most once per full-reconciliation interval per set, and only when
   there is something to decide.

The text of a batch says exactly what is known. "No longer in any mapped source folder" is always true of
its items. "Looked for in every other folder of the set's source accounts and not found there either" is
said only of items for which every one of those folders could be read completely; for the rest the batch
says that it is not known whether they still exist in a folder that is not mapped. It never says that a
message no longer exists: another account, or a store that is not configured at all, is beyond what
MailBridge can see.

### ADR-6 Ownership: only what MailBridge created is ever moved or soft-deleted

Every destination copy has a `binding` with an ownership: `Created` (uploaded by MailBridge),
`MatchedExisting` (already there, matched by the duplicate policy), `Unknown` (identity lost, for example
after a UIDVALIDITY change) or `UserModified` (the user moved or changed it in Microsoft 365). Only
`Created` and active bindings are eligible for a move, a soft delete or a flag update, and for each of
these the folder's identifiers are checked and the message at that UID is re-read and compared with the
stored fingerprint under the folder lock immediately before the write. Pre-existing and user-touched mail
is never moved, changed or deleted.

A copy that is not in the folder its mapping now names (the mapping was edited, a move is waiting or was
rejected, the copy is not owned) is a *stale location*. It is never repaired silently. It makes a
verification unclean and blocks cutover until the engineer acknowledges the notice raised for that folder.

Verification runs beside the workers, so the list of a destination folder that it takes once per run can
be older than a copy MailBridge has uploaded or moved since. A copy that is not in that list is therefore
never concluded to be gone. Verification takes the lock a write to the folder would hold, reads the
binding again and looks the message up on the server at the identity recorded then; a binding that moved
meanwhile is followed to its new folder. Only the server's own answer downgrades a copy to *changed by
someone else* and raises the conflict. A copy whose move is in flight or uncertain is reported as
unverified in that run, one whose move was frozen for review as awaiting a decision; neither is blamed on
anyone.

Read and flagged state are copied only when their switches are on. Categories are not synchronised: IMAP
has no representation for them, and validation says so when the switch is on.

### ADR-7 The ledger is journalled; an uncertain write is inspected before any retry

Operations go through `Planned → InFlight → Verified`, with `Retryable`, `Blocked`, `Uncertain`, `Failed`
and `Cancelled`. Before each APPEND or MOVE a journal row records the destination folder, UIDVALIDITY,
UIDNEXT and the message fingerprint. If the process dies or the connection drops mid-write, the operation
becomes `Uncertain` and the destination folder is searched (UID ≥ journalled UIDNEXT, same fingerprint,
not already claimed) before anything is sent again. The same path handles servers that do not return
`APPENDUID`. There is one active operation per item and kind (unique index), and one destination-folder
lock per write. A move is never emulated with copy-and-delete: without `UID MOVE` the operation is
blocked and reported.

**What an upload costs on the wire.** The destination folder is looked at before every write, under its lock:
one `STATUS` gives UIDVALIDITY and UIDNEXT. When UIDNEXT is the value the local index expects, nothing has
arrived since the index was brought up to date, so the folder is not opened and its tail is not read; when the
server is ahead (someone else put mail there, or it is the first look) the folder is opened and read from the
first unindexed UID. That shortcut is for the look before a write only: working out what a write of unknown
outcome did (a lost answer, a crash, a move) always opens the folder and reads its end, so a counter that has
not caught up can never make a stored message look unsent. A connection remembers the folders it has located instead of listing the path again for
every command; an entry the server no longer knows is dropped and looked up afresh, and everything remembered
is dropped after any failure and with the connection. In a bulk upload into one folder that is one `STATUS` and
one `APPEND` per message (counted on the wire against the test server by
`Bulk_upload_into_one_nested_folder_costs_one_status_and_one_append_per_message`; before 2026-12-15 it was
fourteen commands per message for a folder three levels deep: nine `LIST`, `UNSELECT`, `STATUS`, `EXAMINE`,
`UID FETCH`, `APPEND`). The activity list records, for every upload, the time spent reading the source, waiting
for the folder and writing.

Ownership after an inspection is claimed only on proof:

| Situation | Candidate found by inspection | Result |
|---|---|---|
| The server acknowledged the APPEND but returned no UID | exactly one new unclaimed message with the journalled headers | owned (`Created`, *Reconciled*) |
| The outcome of the APPEND is unknown | journalled headers **and** exact size **and** internal date **and** decoded content | owned (`Created`, *Reconciled*) |
| The outcome is unknown | journalled headers, but size or internal date differ | recorded as `Unknown`: counted as a copy that exists, never moved or deleted; issue `upload-unconfirmed` |
| The outcome is unknown, no Message-ID | same date, participants and subject, different content | not this message: frozen for review |
| Nothing matches and nothing similar was added | | the write did not happen: retried |

The same mail can reach the mailbox by another route while both systems run (forwarding, dual delivery),
which is why headers alone prove nothing after an uncertain write. If the inspection itself fails (the
mailbox cannot be reached), the operation stays *Uncertain* and is inspected again later; it is never
turned into a plain retry. After a move the new message is identified by the returned UID or, failing
that, by the size and internal date read just before the move.

An operation that is *Blocked* by something outside MailBridge (destination folder missing with automatic
creation off, no `UID MOVE`, no Deleted Items folder) is released by **Retry** and by saving the mapping,
and blocks again if the cause is still there. Operations waiting for an approval or a review decision are
not released that way.

### ADR-8 Read-only sources

IMAP folders are opened with EXAMINE and fetched with `BODY.PEEK`. POP3 sessions issue only
UIDL/LIST/TOP/RETR, never DELE, and a message that is no longer offered is not treated as deleted. Outlook
is reached through the object model by attaching to the running instance; the helper never starts or
terminates Outlook, never saves, sends, moves or marks items, and is never run from Session 0. PST files
are opened read-only.

### ADR-9 Per-user agent, not a Windows service

Outlook automation and the Windows account broker both need the user's interactive session, and DPAPI
secrets belong to the user. So the engine runs as the signed-in user and only while that user is signed
in. A sleeping, switched-off or signed-out computer does not migrate; on return the engine detects the
heartbeat gap, records it, forces a full reconciliation and catches up. The heartbeat has its own timer,
so slow work elsewhere in the engine is never mistaken for a gap. The gap stays in status, and blocks
cutover, until every monitored folder has completed a listing that started after it ended; the activity
log keeps it (`gap-detected`, `gap-closed`). The daily full reconciliation is due by a time kept in the
database, so restarts do not postpone it, and its verification runs beside scanning, not in its place.
RMM tools read a health snapshot file; they are never given credentials or message content.

### ADR-10 Local state only

One SQLite database per Windows user (WAL, `synchronous=FULL`) holds identifiers, fingerprints, sizes,
dates, folder paths and the ledger. Message bodies are never stored in it; messages in transit are
spooled to delete-on-close temporary files that are also cleared at start-up. Subjects are stored only if
subject logging is switched on. See [privacy.md](privacy.md).

### ADR-11 Work lanes, fairness and limits

Operations are queued in lanes: Live, Move, Historical, Verification. Live mail and moves go first, but
after a burst (default four) one historical operation is taken so a backfill is never starved. Within a
group of lanes the next operation is chosen in this order:

1. the lane (live, move, verification; or historical);
2. the mapping's `Priority`, higher first. Every eighth turn goes to the longest-waiting operation of a
   lower-priority mapping, so a low priority is slower but never starved;
3. source accounts that share the mailbox take turns, so one account's backlog cannot hold up another's;
4. newest mail first.

Operations of paused or disabled sets are left out of the selection itself, so they cannot crowd out
another set's work in the same mailbox. The selection reads the first rows per account from an index in
the wanted order; its cost does not grow with the queue.

| Limit | Setting | Default |
|---|---|---|
| Write connections per destination mailbox | `PerMailboxConcurrency` (1–8) | 2 |
| Concurrent destination writes across all mailboxes of one tenant | `PerTenantConcurrency` (1–16) | 4 |
| Concurrent message fetches per source account | `PerSourceConcurrency` (1–8) | 2 |
| Planned uploads waiting per replication set and destination mailbox | `MaxQueuedUploadsPerSet` | 20,000 |
| Largest message uploaded | mailbox setting `maxMessageBytes`, or the server's `APPENDLIMIT`, the lower when both exist | 35 MiB |

The concurrency limits are read each time work asks to start, so a changed setting takes effect without a
restart.

The bound on the upload queue is kept **per replication set and destination mailbox**, and it counts only
uploads that can run. When the queue for a mailbox is at its bound, historical items stay classified in
the inventory (nothing is dropped) and are queued, newest first across their folders, as it drains; new
mail is never held back by it. Work that cannot run now never takes the places of work that can:

- A mailbox that cannot be written to (sign-in needed, over quota, unreachable, disabled) only ever fills
  its own share. Another mailbox of the same set keeps its full bound.
- Uploads of a **paused mapping** are not counted, and no further history is queued for a paused mapping:
  it waits in the inventory and is queued when the mapping runs again. The other mappings of the set keep
  flowing into the same mailbox.
- A paused or disabled set is not planned at all and is left out when the next operation is picked. The
  safety stop holds every write alike, so there is no runnable work whose place could be taken.

Items that wait are read per source folder (index `ix_item_upload_wanted`), so mail waiting for a stuck
mailbox or a paused mapping is not even read when work is queued for the others.

Each account has its own circuit breaker; authentication, quota, throttling and outage on one account do
not stop the others. A message the destination cannot take, a capability the server lacks and a full
local disk say nothing about the health of an account and do not count towards its breaker. Backfill
(never live mail) can be held by a working-hours window, battery or a metered connection.

The **safety stop** halts every write to Microsoft 365: uploads, folder creation, moves, soft deletions
and flag changes. Operations wait without failing and without using their retry budget. Scanning,
correlation and the read-only inspection of uncertain writes continue, so status stays current.

The safety stop and the global pause are looked at again **immediately before every one of those
writes**: after the operation was picked, after anything was read from the source or the destination, and
after it waited for a folder lock or a place among the tenant's writes. Creating a folder counts as a
write. The last look is taken in the transaction that journals the write, so nothing lies between it and
the write but the write itself. An operation caught this way is put aside, not failed, and runs again as
soon as the stop is released or work is resumed.

Nothing else writes around them. The consented write test of a mailbox, the one write to Microsoft 365
outside the operation queue, is refused while the safety stop or the pause is engaged. The safety stop is
changed only by its own control call (`control.safetyStop`), which is audited: saving the settings keeps
the stop as it is at that moment, whatever the saved copy says, so a settings page that was opened before
the stop was engaged cannot release it.

### ADR-12 Technology

C# on .NET 10 LTS, WPF with MVVM (CommunityToolkit.Mvvm), SQLite (Microsoft.Data.Sqlite), MailKit/MimeKit,
MSAL.NET, WiX 7 for the MSI, self-contained win-x64 publish with x86 and x64 Outlook helpers. Package
versions are pinned centrally (`Directory.Packages.props`) with lock files. Versions, licences and the
sources checked are in [compatibility.md](compatibility.md) and
[third-party-licences.md](third-party-licences.md).

### ADR-13 Scanning

- **One scan of a folder at a time.** A second caller waits and then takes its own listing, so an older
  listing is never applied as absence over a newer one.
- **A long inventory is committed a page at a time** (500 items). Its progress is durable, its items can
  be planned while it continues, and between pages folders that have a change notification are served.
  Within a cycle the notifications are looked at again before every turn.
- **Incomplete listings prove nothing about absence.** What was listed is migrated; the folder is listed
  again at the reconciliation interval (with a change notification, not more often than the poll
  interval), and issue `listing-incomplete` stays open until a complete listing succeeds.
- **A folder that cannot be listed does not stop its account.** A listing that fails for a reason that may
  be the folder's own (no permission any more, a damaged folder) is the outcome of that one scan: the cycle
  goes on to the other folders, and a failure in a folder that is served between the pages of a long
  inventory does not end that inventory. Sign-in failures and throttling are always the account's and end
  the cycle. When two folders in a row fail, or nothing else of the account answered in the whole cycle,
  the account is asked once (a folder discovery): if it does not answer either, the account is reported as
  unavailable and no folder is blamed. Otherwise the folder is reported (issue `source-folder-unreadable`,
  an error that blocks cutover until a listing succeeds or the engineer acknowledges it), keeps its scan
  request, and backs off by itself: it is tried again after one poll interval, then two, four and so on, up
  to the reconciliation interval. Nothing is concluded about its mail in the meantime.
- **The reconciliation listing is due by the last listing that was really fetched.** A poll answered by an
  unchanged change token confirms presence but does not postpone it.
- **A folder that cannot hold mail** (a calendar folder, an IMAP container that cannot be selected) is
  never in scope itself; its subfolders are.
- **Subfolders.** With `DiscoverNewChildren` off, only the subfolders listed in the mapping's
  `KnownChildFolderIds` (those that existed when it was saved) are in scope.
- The same source folder arriving in the same destination folder through two replication sets is a
  blocking validation error: each set would upload its own copy of every message.

### ADR-14 Lock order

The engine has few locks, and they are always taken in one order. A thread may take a lock further down
the list while it holds one further up, never the other way round.

1. **The correlation gate** (`MigrationEngine`): one correlation pass at a time.
2. **Named engine locks** (`EngineContext.LockFor`): one folder discovery per account, one scan per source
   folder, one writer per destination folder. They are held across network calls. When an operation needs
   two destination folders (a move), it takes them in the ordinal order of their names.
3. **A place among the tenant's writes** (`EngineContext.EnterTenantWriteAsync`), taken after the
   destination-folder lock, so that a place is only ever held by work that is ready to write.
4. **The database gate** (`Database`): held for one statement, or for one synchronous transaction. It is
   re-entrant for the thread that holds it. Nothing waits for a lock of levels 1 to 3 and nothing calls a
   provider while holding it: a transaction is a synchronous unit of work and cannot await.

Everything else is a leaf: a lock that is released again without anything being called while it is held
(the counter of a concurrency limit, the bandwidth meter, the retry jitter).

The **mapping cache** (`EngineContext.Mapping`, `Mappings`, `Coverage`) has no lock at all. A snapshot of
the mapping engine is immutable; when it is out of date the reader reads the folder catalogue and the
mappings from the store first, which takes the database gate like any other statement, and then publishes
the finished snapshot with one atomic exchange. A snapshot carries the version of the configuration it was
read under, taken before the rows were read, so one that missed a change is never taken for current.
Code inside a transaction (deciding a correlation group, planning an upload, the sweep) and code outside
one (a scan, folder discovery, status, a worker) can therefore read the mapping at any time without ever
waiting for each other. An earlier version held a cache lock while it queried the store; with the mapping
also being read inside transactions that was a lock-order inversion, and the reason this rule is written
down.
