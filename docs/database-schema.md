# State database schema

The per-user state database: tables, relationships, invariants, and the two state machines that
make writes to Microsoft 365 safe to interrupt. Source: `src/MailBridge.Storage/Migrations.cs`
(schema), `Store.cs`, and `src/MailBridge.Engine/Executor.cs`.

> **Validation status.** The schema and state machines were exercised on Linux with synthetic
> accounts and a local Dovecot server. Nothing has been validated on Windows, with Outlook or
> against Exchange Online.

## 1. Basics

| Property | Value |
| --- | --- |
| File | `%LocalAppData%\SnelsonServer\MailBridge\state.db` (plus `-wal` and `-shm` files) |
| Engine | SQLite, write-ahead log, `synchronous=FULL`, foreign keys on |
| Schema version | 7. Recorded in `schema_version(version, name, applied_at)`. Migrations are forward-only and applied in place at start: 1 initial schema; 2 pending moves, departure causes, listing schedule, operation ordering (new columns and indexes only; existing rows are kept, and `operation.account_id` is filled in from each item's folder); 3 upload queue bounded per set and mailbox (two indexes are rebuilt with more columns: `ix_operation_set` gains `mailbox_id`, `ix_item_upload_wanted` is ordered by folder; no data changes); 4 evidence for deletion proposals (`tracked_item.departed_seq` and `tracked_item.elsewhere`, index `ix_item_departed`; occurrences that had already departed get the current sequence position, so everything is listed again before any of them can be proposed); 5 cause recorded on operations blocked by earlier versions (operations that version 1 blocked for a missing destination folder or a missing Deleted Items folder get the `error_class` by which Retry and saving the mapping release them).; 6 deletions proposed under earlier rules withdrawn (every soft deletion that had not started is cancelled, its batch and decision request are closed, and the message is assessed again under the current rules); 7 one warning per source, not per message, for mail rebuilt from Outlook properties (the open per-message `fidelity` warnings that only say "Rebuilt from Outlook item properties…" are closed, not erased; a warning that names something about one message stays open; no table changes). |
| Newer database, older program | Refused at start: "The migration database is at schema version N, but this build only understands up to M…". There is no downgrade. |
| Timestamps | Integer, Unix milliseconds, UTC |
| Structured values | Configuration objects are stored as JSON in a `json` column, with the property names of the code (`SafetyStop`). The control channel and exported configuration use the camel-case form (`safetyStop`), which is how settings are named in this documentation. |
| Message content | Never stored. Subjects are stored (`tracked_item.subject`, `activity.subject`) only when subject logging (`logSubjects`) is switched on. See [privacy.md](privacy.md). |

Only two relationships are declared as SQL foreign keys: `mapping.set_id → replication_set(id)`
(`ON DELETE CASCADE`) and `tracked_item.folder_id → source_folder(id)`. All other references in
the diagram are by convention and are maintained by the code.

Read the database only from a copy, or with the agent stopped. It is not a supported interface;
it can change between versions.

## 2. Diagram

```mermaid
erDiagram
    replication_set ||--o{ mapping : "has (FK, cascade)"
    replication_set ||--o{ mapping_revision : "history of"
    replication_set ||--o{ set_folder : "inventoried"
    replication_set ||--o{ tracked_item : "scopes"
    source_account ||--o{ source_folder : "contains"
    source_account ||--o{ mapping : "source of"
    target_mailbox ||--o{ mapping : "target of"
    target_mailbox ||--o{ target_folder : "contains"
    target_mailbox ||--o{ binding : "holds"
    target_mailbox ||--o{ operation : "written through"
    source_folder ||--o{ scan : "scanned by"
    source_folder ||--o{ set_folder : "inventoried for"
    source_folder ||--o{ tracked_item : "location of (FK)"
    tracked_item ||--o{ observation : "history"
    tracked_item ||--o| binding : "copied as"
    tracked_item ||--o{ operation : "work for"
    tracked_item ||--o{ conflict : "about"
    tracked_item ||--o{ issue : "about"
    target_folder ||--o{ target_index : "indexed messages"
    binding ||--o{ evidence : "proof"
    binding ||--o{ operation : "acts on"
    operation ||--o{ attempt : "tries"
    operation ||--o{ issue : "raised by"
    approval ||--o{ operation : "gates"
    approval ||--o| conflict : "shown as"
    verification_run ||--o{ verification_result : "per folder"

    replication_set { text id PK
        text json }
    mapping { text id PK
        text set_id FK
        text json
        int baseline_at
        int snapshot_at
        int completed_at }
    source_account { text id PK
        text json
        text state }
    target_mailbox { text id PK
        text json
        text state
        text caps }
    source_folder { int id PK
        text account_id
        text provider_id
        text path
        text epoch
        int last_complete_finished }
    tracked_item { int id PK
        text set_id
        int folder_id FK
        text item_id
        text corr_key
        int state
        int classified
        int disposition
        int move_pending
        int upload_wanted
        int departure_cause
        int departed_seq
        int elsewhere }
    binding { int id PK
        int tracked_item_id
        text mailbox_id
        text path
        int uidvalidity
        int uid
        int ownership
        int state
        int verification }
    operation { int id PK
        int kind
        int tracked_item_id
        int binding_id
        text mailbox_id
        text account_id
        int lane
        int mapping_priority
        int state
        int attempts
        text journal
        int approval_id }
    attempt { int id PK
        int operation_id
        text outcome }
    approval { int id PK
        text kind
        text status }
    conflict { int id PK
        int kind
        int status
        int operation_id }
    issue { int id PK
        text code
        text scope
        int acknowledged
        int resolved }
    target_folder { int id PK
        text mailbox_id
        text path
        int uidvalidity
        int created_by_us }
    target_index { int folder_id PK
        int uid PK
        text header_fp }
```

## 3. Tables

### Configuration

| Table | Key columns | Purpose |
| --- | --- | --- |
| `meta` | `key`, `value` | Single values: `settings` (engine settings JSON), `job`, `paused` (global pause), `seq` (observation sequence), `heartbeat`, `monitoringGap` (`from\|to\|sequence` of a gap that is not reconciled yet; removed once every monitored folder has completed a listing that started after it), `lastFullReconcile` (when the daily full reconciliation last started), `lastVerification`, `lastScopedVerification`, `discovered:<account>` (time of the last successful folder discovery), `discoveredSeq:<account>` (its position in the sequence), `rediscover:<account>`, `lookedElsewhere:<set>` (when departed messages of a Full Mirror set were last looked for in the folders outside its selection), `entraClientId`. |
| `source_account` | `id`, `json`, `state`, `last_success`, `last_error` | One source (Outlook store, IMAP, POP3, PST). No secrets: passwords are DPAPI files outside the database. |
| `target_mailbox` | `id`, `json`, `state`, `last_success`, `last_error`, `caps` | One Exchange Online mailbox; `caps` holds the capabilities last seen (UIDPLUS, MOVE, append limit). No tokens. |
| `replication_set` | `id`, `json` | Policy, change switches, thresholds, revision. |
| `mapping` | `id`, `set_id`, `json`, `baseline_at`, `snapshot_at`, `completed_at` | One source folder (optionally with children) → one target path. Deleted with its set. `baseline_at`: when the first scan of the mapping started (the line between old and new mail for *New mail only*). `snapshot_at`: for a mapping that does not monitor, when every folder it covers had been inventoried. `completed_at`: when every in-scope item of that snapshot had a destination copy. |
| `mapping_revision` | `set_id`, `revision`, `at`, `json`, `reason` | Every saved version of a set's mappings. `UNIQUE(set_id, revision)`. |

### Source side

| Table | Key columns | Purpose |
| --- | --- | --- |
| `source_folder` | `id`, `account_id`, `provider_id`, `path`, `special`, `selectable`, `present`, `epoch`, `status_token`, `hint`, `last_scan_started`, `last_complete_started`, `last_complete_finished`, `last_listed`, `incomplete_since`, `start_seq`, `finish_seq`, `item_count`, `last_error` | Every folder discovered. `provider_id` is the connector's stable identifier (Outlook EntryID, IMAP folder name, PST node id); `epoch` is the folder's identifier generation (IMAP UIDVALIDITY). `last_complete_started` is the newest moment at which the folder's contents were confirmed (a complete listing, or a poll answered by an unchanged change token); `last_listed` only moves with a listing that was really fetched and is what the periodic reconciliation listing is due by. `incomplete_since` is set while the newest listing was incomplete. A folder with `selectable = 0` holds no mail and is never in scope. `UNIQUE(account_id, provider_id)`. |
| `scan` | `id` (the scan generation), `folder_id`, `kind`, `started`, `finished`, `complete`, `items`, `added`, `vanished`, `error` | One row per scan. Only a scan with `complete = 1` is evidence that an item is absent. |
| `set_folder` | `set_id`, `folder_id`, `inventoried_at` | Marks the first complete inventory of a folder for a set (baseline for history modes). |
| `tracked_item` | See below | One row per occurrence of a source message in a folder, per replication set. |
| `observation` | `at`, `gen`, `set_id`, `folder_id`, `item_id`, `kind`, `tracked_item_id`, `detail` | Append-only history: `added`, `vanished`, `reappeared`, `moved`, `epoch-reset`. |

`tracked_item` columns:

| Column | Meaning |
| --- | --- |
| `set_id`, `folder_id`, `item_id` | Where the occurrence is: set, source folder, connector item id (IMAP UID, POP3 UIDL, Outlook EntryID, PST node). |
| `corr_key`, `corr_strong` | Correlation key used to recognise the same message elsewhere, and whether it is strong (derived from a Message-ID) or weak. |
| `header_fp`, `content_fp`, `message_id`, `size`, `received`, `header_date`, `flags`, `subject` | Fingerprints and metadata. No bodies. |
| `body_available` | 0 for headers-only items in an Outlook IMAP cache. |
| `state` | 0 Present, 1 Vanished, 2 Departed (section 5). |
| `classified`, `decision`, `reason` | Whether correlation has decided what the occurrence is (`New`, `Copy`, `Move`, …) and why. |
| `disposition` | Why an item is deliberately not uploaded: none, `Baseline`, `OutsideDateRange`, `AfterSnapshot`, `Held`, `Declined` (an engineer cancelled or dismissed its upload). |
| `lane` | Live or historical, fixed when first seen. |
| `observed_at`, `observed_seq`, `first_gen`, `last_gen` | When and in which scan generations it was seen. |
| `vanished_at`, `departed_at` | Timestamps of the state changes. |
| `departure_cause` | How the occurrence was found to be gone: 0 not recorded, 1 absent from a complete listing on a source where absence is meaningful, 2 no longer offered by the source (POP3), 3 its folder is no longer visible, 4 found afterwards in a folder of its account outside the selection (moved, not deleted). **Only cause 1 can ever lead to a soft-delete proposal.** |
| `departed_seq` | Position in the global sequence (`meta` key `seq`) at which the occurrence was recorded as departed. A soft-delete proposal needs every folder the set covers to have completed a listing that began after it (`source_folder.start_seq`), and a folder discovery of every account of the set after it (`meta` key `discoveredSeq:<account>`). |
| `elsewhere` | What looking for the departed message in the folders outside the selection established: 0 not looked for (never proposed), 1 in none of them and all could be read, 2 not known because not all could be read (the proposal says so). |
| `move_pending` | Non-zero while a proven source move still has to be mirrored at the destination. Written in the transaction that relocates the lineage; the move operation is derived from it on every pass. The value is the lowest operation id that can belong to this move. |
| `upload_wanted` | 1 while the occurrence needs an upload operation that has not been queued: the queue of its set for its destination mailbox was at its bound, its mapping is paused, or an earlier plan fell away and it is to be planned again. |

### Destination side

| Table | Key columns | Purpose |
| --- | --- | --- |
| `target_folder` | `id`, `mailbox_id`, `path` (case-insensitive), `uidvalidity`, `indexed_through`, `indexed_at`, `created_by_us` | Destination folders MailBridge has opened; whether it created them. `UNIQUE(mailbox_id, path)`. |
| `target_index` | `folder_id`, `uid`, `header_fp`, `message_id`, `size`, `internal_date` | Local index of messages in a destination folder, used for duplicate detection and for reconciling interrupted writes. Metadata only. |
| `binding` | See below | **The ownership ledger**: which destination message corresponds to which source occurrence. |
| `evidence` | `binding_id`, `at`, `kind`, `detail` | Why a binding is believed (server-returned UID, reconciliation, verification). |

`binding` columns:

| Column | Meaning |
| --- | --- |
| `tracked_item_id` | The source occurrence. NULL when detached (the occurrence was superseded; the destination copy is kept on record). |
| `set_id`, `mapping_id` | Scope at creation. |
| `mailbox_id`, `path`, `uidvalidity`, `uid` | The destination message's IMAP identity. |
| `ownership` | 0 Created (MailBridge appended it), 1 MatchedExisting (already there; recognised), 2 Unknown, 3 UserModified. **Only `Created` copies are ever moved or soft-deleted.** |
| `state` | 0 Active, 1 Retained (source gone, copy kept), 2 SoftDeleted (moved to Deleted Items), 3 Missing (no longer found). |
| `verification` | 0 None, 1 ServerReturnedUid, 2 Reconciled, 3 Standard, 4 Deep. |
| `header_fp`, `content_fp`, `size`, `created_at`, `verified_at`, `note` | Fingerprints for later checks. |

### Work, decisions and records

| Table | Key columns | Purpose |
| --- | --- | --- |
| `operation` | `id`, `kind`, `set_id`, `tracked_item_id`, `binding_id`, `mailbox_id`, `account_id`, `lane`, `mapping_priority`, `priority`, `state`, `attempts`, `next_attempt`, `revision`, `from_path`, `to_path`, `journal`, `error_class`, `error`, `reason`, `approval_id`, `size` | The work queue and its history. Kinds: Upload, Move, SoftDelete, SyncFlags. Lanes: 0 Live, 1 Move, 2 Historical, 3 Verification. `mapping_priority` is the priority of the mapping the operation was planned under (refreshed when configuration is saved); `priority` is the negated received time, so newest mail goes first; `account_id` is the source account, used for fair turns. For a *Blocked* operation `error_class` says whether the cause is one that can be fixed outside MailBridge (`folder-missing`, `move-unsupported`, `trash-missing`): only those are released by Retry. |
| `attempt` | `operation_id`, `started`, `finished`, `outcome`, `detail` | One row per execution attempt. |
| `approval` | `id`, `kind`, `set_id`, `status`, `created`, `decided`, `decided_by`, `summary`, `items` | Engineer approvals: kinds `bulk-move`, `folder-restructure`, `soft-delete`; status `pending`, `approved`, `rejected`. |
| `conflict` | `id`, `kind`, `set_id`, `tracked_item_id`, `binding_id`, `operation_id`, `status`, `summary`, `detail`, `resolution`, `reason` | Decisions for a person. Status 0 Open, 1 Resolved, 2 Acknowledged. For approval-type conflicts `operation_id` holds the **approval** id. |
| `issue` | `id`, `at`, `last_at`, `severity`, `code`, `scope`, `message`, `remediation`, `tracked_item_id`, `operation_id`, `occurrences`, `acknowledged`, `ack_reason`, `ack_at`, `resolved` | Problems with a remediation text. Repeats increase `occurrences` instead of adding rows. |
| `activity` | `at`, `account`, `folder`, `action`, `outcome`, `duration_ms`, `size`, `subject`, `detail` | Rolling activity feed for display. |
| `audit` | `at`, `actor`, `action`, `detail` | Append-only record of human and engine decisions (pause, approvals, configuration changes, cutover check, exports). |
| `verification_run`, `verification_result` | `id`, `started`, `finished`, `level`, `summary`; `run_id`, per-folder `json` | Stored verification results. |

## 4. Invariants

Enforced by unique indexes, so they hold even after a crash or a programming error:

| Index | Rule | Why it matters |
| --- | --- | --- |
| `ux_item_location` on `tracked_item(set_id, folder_id, item_id) WHERE state IN (0,1)` | A source location holds at most one live (present or vanished) occurrence per set. | A rescan cannot double-count a message. |
| `ux_binding_item` on `binding(tracked_item_id) WHERE tracked_item_id IS NOT NULL` | A source occurrence has at most one destination copy. | No second upload of the same occurrence can be recorded. |
| `ux_binding_target` on `binding(mailbox_id, path, uidvalidity, uid) WHERE state IN (0,1,2)` | A destination message is claimed by at most one binding. | Two source items can never both "own" one destination message. |
| `ux_operation_active` on `operation(tracked_item_id, kind) WHERE state IN (0,1,2,4,5)` | At most one unfinished operation of each kind per occurrence. | No parallel or duplicate upload/move of the same item. A *Blocked* operation therefore also prevents a new one being planned. |
| `ux_issue_open` on `issue(code, scope, IFNULL(tracked_item_id,0)) WHERE resolved = 0` | One open issue per code, scope and item. | Repeating failures do not flood the list. |
| `UNIQUE(account_id, provider_id)` on `source_folder` | One row per source folder. | Renames update the row; history is kept. |
| `UNIQUE(mailbox_id, path)` on `target_folder` (path case-insensitive) | One row per destination folder. | Matches Exchange's case-insensitive folder names. |
| `UNIQUE(set_id, revision)` on `mapping_revision` | Revisions are never overwritten. | Audit of mapping changes. |

Indexes that exist for speed, not for rules: `ix_operation_turn (mailbox_id, state, lane, account_id,
mapping_priority DESC, priority)` lets the next operation be read in the order it is wanted without
sorting the queue; `ix_operation_item`; `ix_operation_set (set_id, kind, state, mailbox_id)` gives the
number of uploads waiting per set and mailbox from the index alone; `ix_item_departed (set_id, departed_at)
WHERE state = 2` finds the candidates for a deletion proposal without reading the inventory; `ix_item_move_pending`,
`ix_item_upload_wanted (set_id, lane, folder_id, received DESC)` and `ix_operation_declined` (partial)
make the per-pass derivation of pending work proportional to the work that is pending. Items that wait
for an upload are read per source folder, newest first, so mail that waits for a mailbox whose queue is
full, or for a paused mapping, is not read through to find mail that waits for another.

Rules kept by the code rather than the schema:

- A journal is written to the operation, in the same transaction that marks it *InFlight*, **before** any APPEND, MOVE or flag update is sent. That transaction first checks the ledger once more: an operation that was cancelled meanwhile, or whose source occurrence correlation has superseded, is not started.
- A binding with ownership *Created* is made only from proof: a UID returned by the server; after an acknowledged APPEND without UID, exactly one new unclaimed message with the journalled headers; after an APPEND with unknown outcome, one that also has exactly the size, internal date and content that were sent. A match on less is recorded as *Unknown* and is never moved or deleted.
- A destination UIDVALIDITY change downgrades the folder's bindings to *Unknown*; a copy found changed becomes *UserModified* or *Missing*.
- Nothing is inferred from an incomplete scan or an unreachable source. One scan of a folder runs at a time.
- A finished operation (*Verified*, *Cancelled*) is never brought back by a late state change.
- What is pending (moves owed, uploads wanted) is read from `tracked_item` on every pass, not remembered in memory.

## 5. Source item lifecycle

```mermaid
stateDiagram-v2
    [*] --> Present : seen in a scan (unclassified)
    Present --> Present : classified by correlation (New / Copy / Move) or given a disposition
    Present --> Vanished : absent from a complete listing
    Vanished --> Present : seen again at the same location (reappeared)
    Vanished --> [*] : matched to a new occurrence elsewhere = move; rows merged into the origin
    Vanished --> Departed : unmatched for the set's settlement time
    Present --> Vanished : its folder is no longer visible (cause recorded - never a deletion)
    Present --> Departed : POP3 only - no longer offered by the server
    Departed --> [*]
```

| State | Meaning | Effect on the destination |
| --- | --- | --- |
| Present, unclassified | Seen; correlation has not yet decided whether it is new, a copy or the arrival side of a move. | None yet. |
| Present, classified | Decision recorded in `decision`/`reason`. With disposition *none* an upload (or a move of the existing copy) is planned. | Upload or move. |
| Present with a disposition | Deliberately out of scope: `Baseline` (existed before a *New mail only* mapping started), `OutsideDateRange`, `AfterSnapshot` (arrived after the snapshot of a mapping that does not monitor; reported at cutover), `Held` (awaiting a decision), `Declined` (an engineer cancelled or dismissed the upload; reported as an exception at cutover). | None. |
| Vanished | Missing from a complete listing; might be the departure side of a move. Waits for `settlementSeconds`. | None. |
| Departed | Gone from every monitored folder. | Copy is **retained**. Only under Full Mirror with deletion handling, after the grace period and an approval, is it moved to Deleted Items, and only when `departure_cause` says it was absent from a complete listing on a source where absence is meaningful. |

When a move is recognised the new occurrence is merged into the original row, so the row keeps
its binding and history, and `move_pending` is set in the same transaction. A new occurrence whose
earlier location has vanished while that location's upload is still in flight, uncertain or frozen
stays unclassified until the upload has an outcome. A change of the source folder's `epoch`
re-identifies rows by correlation key (`epoch-reset` observation) instead of treating everything
as new.

An item that is present, classified and in scope always has one of: a binding, a live or failed
upload operation, `upload_wanted = 1`, or a disposition. Each pass restores that for any item
that has none (its upload is wanted again), and status never reports "Up to date" while an
in-scope item has no destination copy.

## 6. Operation state machine

States (`operation.state`): 0 Planned, 1 InFlight, 2 Uncertain, 3 Verified, 4 Retryable,
5 Blocked, 6 Failed, 7 Cancelled.

```mermaid
stateDiagram-v2
    [*] --> Planned : planned by correlation, verification or approval
    [*] --> Blocked : planned behind an approval
    Planned --> InFlight : journal written, attempt recorded
    Retryable --> InFlight : next attempt due
    InFlight --> Verified : server confirmed (UID returned), or nothing needed doing
    InFlight --> Uncertain : outcome unknown (connection lost, crash, restart)
    InFlight --> Retryable : definite temporary failure (sign-in, quota, throttling, disk, unavailable)
    InFlight --> Failed : message rejected, or retries exhausted
    InFlight --> Blocked : UID MOVE unsupported, destination folder missing
    Uncertain --> Uncertain : the inspection itself failed - inspected again later
    InFlight --> Cancelled : no longer applicable on re-validation
    Uncertain --> Verified : inspection finds exactly one new unclaimed match
    Uncertain --> Retryable : inspection proves nothing was written
    Uncertain --> Blocked : inspection is ambiguous (UncertainWrite conflict)
    Blocked --> Planned : approval granted, or released (Retry, mapping saved) when blocked by a fixable cause
    Blocked --> Cancelled : approval rejected, or cancelled by the engineer
    Failed --> Planned : retry requested
    Failed --> Cancelled : retry requested, but a newer operation for the same item has taken over
    Retryable --> Planned : retry requested
    Planned --> Cancelled : cancelled, set removed
    Verified --> [*]
    Cancelled --> [*]
```

| Rule | Detail |
| --- | --- |
| Write journal | Before APPEND or MOVE the operation stores the target path, UIDVALIDITY and next UID of the folder, the message's fingerprints, size and internal date (for moves also the origin path and UID). This is what makes the result identifiable afterwards. |
| Re-validation | Every attempt first checks that the operation still makes sense: source item still present and classified, mapping still resolves to the same mailbox, policy still allows it, binding still owned and where it should be. If not, the operation is cancelled or re-planned and nothing is written. |
| Reconcile before retry | An *Uncertain* operation is never simply retried. The executor always picks uncertain operations first and inspects the destination folder: one new unclaimed message that matches the journal in headers, size, internal date and content → record it as owned (*Reconciled*); a match on headers only → record it as *Unknown* (not owned) and raise `upload-unconfirmed`; none → safe to retry; more than one full match, or a suspicious near-match → freeze (*Blocked*) and raise an `UncertainWrite` conflict. If the mailbox cannot be inspected the operation stays *Uncertain*. |
| Crash recovery | At agent start every operation left *InFlight* becomes *Uncertain*. |
| Uploads without UIDPLUS | When the server returns no UID the same inspection is used straight after the APPEND. |
| Moves | Only `UID MOVE`; never copy-and-delete. Afterwards the old UID must be gone and the new one identified, otherwise the operation is frozen for review. |
| Retry budget | Temporary failures back off up to `maxAttempts`, then *Failed* with issue `retries-exhausted`. Waiting for a headers-only source item (`body-not-downloaded`) does not use the budget. Deferrals (paused mapping, safety stop, a source occurrence that is missing from one listing) do not either. |
| Safety stop and pause | While the safety stop is engaged nothing but uncertain operations is picked (their inspection only reads), so no upload, folder creation, move, soft deletion or flag change is sent. An operation that was already under way when the stop or the global pause was engaged looks at both again immediately before it writes (before creating a folder, and in the transaction that journals an APPEND, a MOVE or a flag update) and is put aside as *Retryable* with the reason recorded, without an attempt being counted. Waiting operations keep their state and their retry budget, and run at once when the stop is released or work is resumed. |
| Manual actions | Retry is allowed from *Retryable* and *Failed*, and releases *Blocked* operations whose `error_class` is a fixable cause; saving the set's mappings releases those too. A *Failed* operation that a newer, uncancelled operation of the same kind for the same item has taken over from is not brought back by Retry: it is closed (*Cancelled*, reason `superseded by a newer operation for the same item`), because there is at most one unfinished operation of a kind per item. Cancel is allowed from *Planned*, *Retryable*, *Blocked* and *Failed*; never from *InFlight* or *Uncertain*. A cancelled upload (reason `cancelled by the engineer`) marks its source occurrence `Declined`; Retry on that cancelled operation asks for the upload again. A cancelled or rejected move clears `move_pending`: the copy stays where it is and the stale location is reported by verification. |
| Order | Uncertain first; then live and move lanes; one historical operation is let through after every `liveBurst` live ones. Within those: higher `mapping_priority` first (every eighth turn goes to the longest-waiting operation of a lower priority), source accounts that share the mailbox in turn, newest received first. Operations of paused or disabled sets are left out of the selection. |
| Bounds | At most `maxQueuedUploadsPerSet` planned uploads are queued per set and destination mailbox, counting only uploads that can run (those of a paused mapping are left out, and no further history is queued for a paused mapping); further historical items wait with `upload_wanted = 1` and are queued as the queue drains or the mapping runs again. Live mail is not bounded. Destination writes are also limited per tenant (`perTenantConcurrency`) and source fetches per account (`perSourceConcurrency`). |

How these states appear to the engineer is described in
[troubleshooting.md](troubleshooting.md) and [cutover-checklist.md](cutover-checklist.md).
