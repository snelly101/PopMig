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

Freshness is decided by a global sequence number, not by clocks, so tied or frozen timestamps cannot
produce a wrong answer. Keys are strong when the provider gives an identity that survives moves (MAPI
search key, IMAP EMAILID) or a Message-ID; a weak key (header fingerprint and size) additionally needs a
matching content fingerprint before a move is accepted. A vanished occurrence that stays unmatched for the
settlement window (default 120 s) has left the monitored scope; its destination copy is retained.

### ADR-5 Default policy is Mirror Moves with deletion propagation off

| Policy | New mail | Source move within the set | Source deletion |
|---|---|---|---|
| Copy Only | copied | a second copy is created in the new location; the first stays | ignored |
| Mirror Moves (default) | copied | the migrated copy is moved server-side | ignored; destination copy retained |
| Full Mirror | copied | moved | after a grace period (default 72 h) a soft-delete batch is *proposed*; only an approved batch moves owned copies to Deleted Items. Nothing is purged. |

### ADR-6 Ownership: only what MailBridge created is ever moved or soft-deleted

Every destination copy has a `binding` with an ownership: `Created` (uploaded by MailBridge),
`MatchedExisting` (already there, matched by the duplicate policy), `Unknown` (identity lost, for example
after a UIDVALIDITY change) or `UserModified` (the user moved or changed it in Microsoft 365). Only
`Created` and active bindings are eligible for a move or a soft delete, and the message at that UID is
re-read and compared with the stored fingerprint immediately before the write. Pre-existing and
user-touched mail is never moved, changed or deleted.

### ADR-7 The ledger is journalled; an uncertain write is inspected before any retry

Operations go through `Planned → InFlight → Verified`, with `Retryable`, `Blocked`, `Uncertain`, `Failed`
and `Cancelled`. Before each APPEND or MOVE a journal row records the destination folder, UIDVALIDITY,
UIDNEXT and the message fingerprint. If the process dies or the connection drops mid-write, the operation
becomes `Uncertain` and the destination folder is searched (UID ≥ journalled UIDNEXT, same fingerprint,
not already claimed) before anything is sent again. The same path handles servers that do not return
`APPENDUID`. There is one active operation per item and kind (unique index), and one destination-folder
lock per write. A move is never emulated with copy-and-delete: without `UID MOVE` the operation is
blocked and reported.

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
heartbeat gap, records it, forces a full reconciliation and catches up. RMM tools read a health snapshot
file; they are never given credentials or message content.

### ADR-10 Local state only

One SQLite database per Windows user (WAL, `synchronous=FULL`) holds identifiers, fingerprints, sizes,
dates, folder paths and the ledger. Message bodies are never stored in it; messages in transit are
spooled to delete-on-close temporary files that are also cleared at start-up. Subjects are stored only if
subject logging is switched on. See [privacy.md](privacy.md).

### ADR-11 Work lanes and fairness

Operations are queued in lanes: Live, Move, Historical, Verification. Live mail and moves go first, but
after a burst (default four) one historical operation is taken so a backfill is never starved. Each
account has its own circuit breaker; authentication, quota, throttling and outage on one account do not
stop the others. Backfill (never live mail) can be held by a working-hours window, battery or a metered
connection.

### ADR-12 Technology

C# on .NET 10 LTS, WPF with MVVM (CommunityToolkit.Mvvm), SQLite (Microsoft.Data.Sqlite), MailKit/MimeKit,
MSAL.NET, WiX 7 for the MSI, self-contained win-x64 publish with x86 and x64 Outlook helpers. Package
versions are pinned centrally (`Directory.Packages.props`) with lock files. Versions, licences and the
sources checked are in [compatibility.md](compatibility.md) and
[third-party-licences.md](third-party-licences.md).
