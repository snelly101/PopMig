# Classic Outlook source connector

This document describes how MailBridge reads mail out of **Classic Outlook for Windows**: the architecture, the
guarantees it makes, its known limits, and – most importantly – everything that has **not yet been validated
against a real Outlook** and how to validate it.

> **Status.** All code described here compiles on Linux and Windows. The agent-side proxy (protocol, helper
> client, connector, environment detection) is covered by automated tests that run against a fake in-process
> helper. **Nothing that touches Outlook, COM, MAPI, the registry or Win32 has been executed.** The helper
> process has never been run. Treat every statement about Outlook's behaviour as a design assumption until the
> checklist in [§11](#11-needs-live-validation) has been worked through on Windows with Outlook x86 and x64.

Background research and sources are in [compatibility.md §7](compatibility.md#7-classic-outlook-object-model--mapi).

## 1. Components

| Component | Project | Target | Role |
| --- | --- | --- | --- |
| Protocol | `src/MailBridge.Connectors.Outlook/OutlookProtocol.cs` | shared source | JSON-lines requests, responses and events. Compiled into both sides. |
| Helper client | `…/OutlookHelperClient.cs` | `net10.0` | Starts and supervises the helper, multiplexes requests, timeouts, restart with backoff, error mapping. |
| Connector | `…/OutlookSourceConnector.cs` | `net10.0` | `ISourceConnector` + `IChangeTokenProvider` for **one** Outlook store. |
| Detection | `…/OutlookEnvironment.cs` | `net10.0` | Is Classic Outlook installed, its bitness, is only new Outlook present, which helper to start. |
| Helper | `src/MailBridge.OutlookHelper` | `net10.0-windows`, exe | The only process that talks to Outlook. Published twice: `win-x86` and `win-x64`. |

```
 MailBridge agent (any bitness)                       MailBridge.OutlookHelper.exe (x86 or x64 = Outlook's)
┌───────────────────────────────┐   stdin: requests   ┌──────────────────────────────────────────────┐
│ OutlookSourceConnector (store A)│ ─────────────────▶ │ stdin reader ─▶ request tasks                 │
│ OutlookSourceConnector (store B)│                    │                      │ queue                  │      COM
│        └── shared ──┐          │   stdout: responses │                      ▼                        │ ◀──────────▶ OUTLOOK.EXE
│     OutlookHelperClient        │ ◀───────────────── │ STA thread + message pump (all Outlook calls) │   (already running;
└───────────────────────────────┘      and events     │ event sinks ─▶ hint queue ─▶ stdout           │    never started)
                                                       └──────────────────────────────────────────────┘
```

### Why a separate helper process

* **Bitness.** MAPI requires the caller to have the bitness of the installed Outlook. The agent has one bitness;
  Outlook may have the other. Two small helper builds solve this without constraining the agent.
* **Isolation.** A crash, hang or memory leak inside COM/MAPI code takes down the helper, not the agent. The
  client restarts the helper (with backoff) and the engine's ledger makes the retry safe.
* **Threading.** Outlook automation needs a single-threaded apartment with a message pump. Keeping that
  apartment in its own process keeps it away from the agent's thread pool, UI and IMAP connections.
* **Session.** The helper must run in the signed-in user's interactive session, next to Outlook. Microsoft does
  not support Office automation from services; the agent starts the helper as an ordinary child process.

One helper process is shared by all Outlook accounts of the user (`SharedOutlookHelper`, keyed by helper path,
reference counted). Outlook has a single MAPI session; several helpers would only compete for it.

### STA and message pump

All Outlook calls run on one dedicated STA thread (`StaDispatcher`). The thread runs a small Win32 loop
(`MsgWaitForMultipleObjectsEx` + `PeekMessage`/`DispatchMessage`), so COM can deliver Outlook's events into it.
Work is queued and executed strictly one item at a time. Long operations are cut into steps (a folder table is
read 1,000 rows per step; metadata is completed 25 items per step) so that other requests and events are served
in between. No WinForms dependency is used.

### Attach only

The helper obtains `Outlook.Application` with `CLSIDFromProgID` + `GetActiveObject`, i.e. from the Running Object
Table. Unlike `CoCreateInstance`, this **cannot start Outlook**. If Outlook is not running, requests fail with
`outlook-not-running`. The helper polls every 3 seconds: when Outlook appears it attaches, re-applies all
subscriptions and emits `outlookAvailable`; when Outlook goes away it releases every reference and emits
`outlookClosed`. The helper never calls `Logon`, `Quit`, never terminates a process, never changes the default
profile and never touches account settings.

## 2. Protocol

UTF-8 JSON lines over the helper's stdin/stdout; stderr is free-text diagnostics (never message content).

```
request   {"v":1,"id":7,"op":"listFolders","args":{"storeId":"…"}}
response  {"v":1,"id":7,"ok":true,"result":{…}}
partial   {"v":1,"id":7,"ok":true,"more":true,"result":{…}}       further lines with id 7 follow
error     {"v":1,"id":7,"ok":false,"error":{"code":"store-unavailable","message":"…"}}
event     {"v":1,"event":"changeHint","data":{"storeId":"…","folderId":null}}
```

| Request | Purpose |
| --- | --- |
| `hello` | Helper version and bitness, Outlook running/version/bitness, profile name, whether the native converter is available. Sent automatically after every helper start; a protocol version mismatch is refused. |
| `listProfilesAndStores` | For the account wizard: name of the running profile and of Outlook's default profile; per store: id, display name, file path, kind (`pop3-delivery-pst`, `imap`, `exchange-ost`, `archive-pst`, `other`), delivering account addresses, shared-PST flag, the delivery folders of its POP3 accounts (`deliveryFolders`: folder id + accounts), warnings. A top-level `warnings` list says what could not be read (see §4). |
| `listFolders(storeId)` | Folder tree: id, parent id, raw name, default-folder role, mail/non-mail, item count, and for the store of an IMAP account `localOnly` (true, false, or absent when not determined). `warnings` says when that could not be determined; the tree itself is always complete or the request fails. |
| `listItems(storeId, folderId)` | Item ids + flags, in parts; the last part says whether the listing is complete. |
| `fetchMetadata(storeId, folderId, itemIds)` | Correlation key, header fingerprint, Message-ID, size, dates, flags, body availability. |
| `fetchMime(storeId, folderId, itemId, outFile)` | Helper writes MIME into the file chosen by the agent; returns fidelity notes and which conversion path was used. |
| `subscribe(storeId, folderIds)` | Replaces the store's event subscription. |
| `getChangeToken(storeId, folderId)` | Cheap change indicator (addition to the minimum set). |
| `ping` | Liveness; answered without calling Outlook. |

Store-scoped requests may also carry `storeFile` (to find a store again when Outlook has given it a new StoreID)
and `profile` (a different running profile yields `profile-changed`).

Error codes and how the agent maps them:

| Code | Agent-side result |
| --- | --- |
| `outlook-not-running`, `store-unavailable`, `folder-not-found`, `profile-changed`, `new-outlook-unsupported`, `outlook-busy`* | `ProviderUnavailableException` (class *unavailable*) |
| `item-not-found` | `FetchMimeAsync` returns `null`; `FetchMetadataAsync` simply omits the item |
| `security-prompt-denied` | `UnauthorizedAccessException` (class *permission*) |
| `body-not-available`* | `ItemNotReadyException` (wrapping `OutlookBodyNotAvailableException`): the item waits, is retried every five minutes without using its retry budget, and a `body-not-downloaded` warning is shown |
| `internal`, `bad-request`*, unknown codes | `OutlookHelperException` (class *transient*) |

\* additions to the minimum set of codes.

Client behaviour (all covered by tests): requests are matched by id and may be answered in any order; every
request has a timeout (for multi-part answers: the longest allowed silence between parts); a helper that exits
fails all waiting requests at once with `ProviderUnavailableException`; the next request starts a new helper,
but not before an exponential backoff has passed (requests inside the window fail immediately – no caller is
ever parked); three consecutive unanswered requests make the client kill and replace the helper; after a
replacement the connectors subscribe again and raise `ChangeHint(null)`.

## 3. The read-only guarantee

The helper is written so that it *cannot* change source mail:

* It calls no `Save`, `Move`, `Copy`, `Delete`, `Send`, `Display`, `Close(olSave)`, `MarkAsTask`, and assigns no
  property on any Outlook object (`UnRead` included). Items are obtained with `GetItemFromID`, which does not
  display them and does not mark them as read.
* Listing and metadata use the folder's **`Table`** (`Folder.GetTable`, read in blocks with `GetArray`), so items
  are not opened one by one. The exception is the Internet header block and the download state, which tables
  cannot deliver (see §5); for these each item is opened, read and released immediately.
* The converter interface is declared with `MIMEToMAPI` (the method that writes into MAPI) as an opaque
  placeholder that cannot be called.
* The only writes are files in MailBridge's own temporary directory: the MIME output file named by the agent and,
  in the fallback path, a private `mbh-*` work directory for attachments, deleted after each conversion. What
  happens to those files when a conversion is abandoned or a process dies is described in §7.3.
* The account list (`Namespace.Accounts`), `Account.DeliveryStore`, `Store.GetDefaultFolder`,
  `Application.DefaultProfileName` and the folder property `PR_CONTAINER_CLASS` are read; none of them is set.
  The list of profiles is read from the registry by the agent, not through Outlook, and nothing is written there.
* Attachments are never opened or executed; no remote content (linked images, linked files) is fetched.
* Every COM object is released deterministically (`ComScope`/`finally`), so Outlook does not keep items open.

What the helper does that *is* visible to Outlook: it holds references to subscribed folders' `Items` and
`Folders` collections for as long as the subscription lasts (required, or events stop), and in the fallback path
it asks Outlook to save attachments to disk (`Attachment.SaveAsFile`) and to parse saved attached messages
(`Namespace.OpenSharedItem` on the temporary `.msg` copy – not on the source store).

## 4. Stores, accounts, delivery folders, profiles and local-only folders

`listProfilesAndStores` enumerates `Namespace.Stores` once, de-duplicated by StoreID, and attaches to each store
the SMTP addresses of every account whose `DeliveryStore` it is. Classification combines `Account.AccountType`,
`Account.DeliveryStore`, `Store.ExchangeStoreType` and `Store.FilePath`; `Store.IsDataFileStore` is deliberately
not used (it is False for IMAP stores).

**Several POP3 accounts delivering into one PST** appear as **one** store with all their addresses and
`sharedByMultipleAccounts = true`. Outlook does not record reliably which account a stored message arrived
through, so MailBridge does not pretend to separate them: the store is one source, and the engineer decides
which destination mailbox it maps to. `SourceAccount.StoreIdentity` (file path) prevents the same PST from
being configured twice, also when it is additionally added as a closed PST file.

### 4.1 Delivery folders

The Outlook object model exposes the *store* an account delivers into (`Account.DeliveryStore`) and has **no
member for the folder** (the complete member list is in [compatibility.md §7.5.1](compatibility.md#751-accounts-delivery-folders-profiles-and-local-only-folders-checked-2026-12-09)).
For every POP3 account the helper therefore reports the Inbox of its delivery store
(`Store.GetDefaultFolder(olFolderInbox)`), grouped per folder with the addresses of the accounts that use it
(`HelperLogic.DeliveryFolders`). Discovery writes this into the account's settings, and the folder list shows

* `POP3 delivery folder for sales@old.example` – one account, or
* `POP3 delivery folder for sales@old.example, info@old.example (their mail arrives together and cannot be told apart)`.

What this does **not** know: a POP3 account that was pointed at a different folder with *Account Settings →
Change Folder*. Outlook does not report that choice through the object model, so that folder is not marked.
When two or more POP3 accounts share the store, the store carries a warning that says exactly this; when the
Inbox of a delivery store cannot be read, a warning names the account and no folder is marked for it. A
connection test (`TestAsync`) reads the delivery folders again and replaces what was saved.

### 4.2 Profiles

Outlook runs one MAPI profile per session and reports only that one (`Namespace.CurrentProfileName`), plus the
name of its default profile (`Application.DefaultProfileName`). So that the engineer is not left believing that
the listed stores are all there is, the **agent** (not the helper) reads the names of the user's profiles from
the registry, read-only (`OutlookEnvironment.ListProfiles`):

| Key (HKEY_CURRENT_USER) | Read | Outlook versions |
| --- | --- | --- |
| `Software\Microsoft\Office\16.0\Outlook\Profiles` | subkey names = profiles | 2016, 2019, 2021, Microsoft 365 |
| `Software\Microsoft\Office\15.0\Outlook\Profiles` | subkey names = profiles | 2013 |
| `Software\Microsoft\Office\{16.0,15.0}\Outlook` | value `DefaultProfile` | as above |
| `Software\Microsoft\Windows NT\CurrentVersion\Windows Messaging Subsystem\Profiles` | subkey names, value `DefaultProfile` | 2010 and earlier |

The first location that holds a profile is used. Each discovered store then carries, as warnings:

* the other profiles by name, with the instruction to restart Outlook with that profile and search again;
* a note when the running profile is not the default one (after a restart Outlook opens the default again; MailBridge never changes it);
* when the registry yields nothing: that the profile list could not be read and only the running profile is shown – which is what was shown before this probe existed.

These keys are not documented on a Microsoft reference page ([compatibility.md §7.5.1](compatibility.md#751-accounts-delivery-folders-profiles-and-local-only-folders-checked-2026-12-09)); see §11, rows 31–32.

### 4.3 Folders that exist only on this computer

In the store of an IMAP account Outlook keeps some folders in the data file only ("This computer only": a
local Sent Items, Calendar, Contacts). The direct IMAP connector cannot see them, so the engineer has to know
which they are. For stores classified `imap` the helper reads `PR_CONTAINER_CLASS` of every folder: `IPF.Imap`
means "synchronised with the server" (`localOnly = false`), any other class means "only here" (`localOnly =
true`), an unreadable class means "not determined" (absent, and counted in a warning). The folder list shows
`Only on this computer, not on the IMAP server: it can be migrated through Outlook only`. For every other kind
of store the question does not arise and nothing is marked. **This is an inference from the folder class and
has not been confirmed on a real IMAP account** (§11, row 33).

### 4.4 When a probe fails

Each of the three additions degrades to the earlier behaviour and says so:

| What fails | Result | Where the engineer sees it |
| --- | --- | --- |
| `Namespace.Accounts` cannot be read | stores are listed without accounts, classified from file path and store type only; no delivery folders; local-only folders not marked | warning on every discovered store and in the connection test |
| one account cannot be read | that account is missing from its store | warning naming the account's position (and address when known) |
| one store cannot be read | it is not listed | warning |
| the Inbox of a delivery store cannot be read | no folder is marked for that account | store warning naming the account |
| the registry holds no profile list | only the running profile is shown | warning on every discovered store |
| a folder's class cannot be read | that folder is not marked | `listFolders` warning with the number of folders, shown by the connection test |

Errors that mean "Outlook has gone", "Outlook is busy" or "access was refused" are never turned into warnings:
they end the request as before.

Connector settings: `storeId`, `storeFile`, `profile`, optional `deliveryFolderIds` (`;`-separated folder ids),
optional `deliveryFolderAccounts` (`folderId=a@x,b@x;folderId=c@x`), optional `changeToken=off`.

## 5. Identity, correlation and metadata

| Field | Source |
| --- | --- |
| `ItemId` | EntryID (upper-case hex), from the table's built-in `EntryID` column. |
| `CorrelationKey` | Hash of `PR_SEARCH_KEY` + normalised Internet Message-ID + delivery (or submit) time in seconds + sender address + normalised subject (first 200 characters). |
| `CorrelationStrong` | True when `PR_SEARCH_KEY` is present. |
| `HeaderFingerprint` | `Fingerprints.HeaderFromStream` over `PR_TRANSPORT_MESSAGE_HEADERS`; null for sent items, drafts and anything without stored Internet headers. |
| `Flags` | `PR_MESSAGE_FLAGS` (read, unsent), `PR_FLAG_STATUS` (flagged), `PR_LAST_VERB_EXECUTED` (answered/forwarded). |
| `BodyAvailable` | False when `MailItem.DownloadState` is `olHeaderOnly`. |
| Folder epoch | Hash of the StoreID: EntryIDs mean nothing outside the store that issued them. |

A **copy** made inside Outlook keeps the search key of its original, so two occurrences can share one
correlation key. That is expected; the engine distinguishes a copy from a move by checking whether the original
occurrence is still present.

A listing is reported **incomplete** (`Complete = false` with a reason) when Outlook raises an error mid-way,
when the number of rows read differs from the table's row count afterwards, or when the same id appears twice.
An incomplete listing proves nothing about absent items. A folder tree that cannot be read completely fails
with `store-unavailable` rather than returning a partial tree.

**Change token.** `count : unread : PR_LOCAL_COMMIT_TIME_MAX : PR_DELETED_COUNT_TOTAL` of the folder. If the store
does not report `PR_LOCAL_COMMIT_TIME_MAX`, there is no token (the engine then always lists). Because the
reliability of that property is unverified, the connector appends a 30-minute time window to the token: whatever
the store claims, a complete listing is forced at least every 30 minutes. `changeToken=off` disables tokens.

## 6. Change notifications

`subscribe` connects `ItemAdd`/`ItemChange`/`ItemRemove` on each folder's `Items` and
`FolderAdd`/`FolderChange`/`FolderRemove` on each folder's `Folders` collection and on the store root, through
COM connection points with hand-declared dispinterfaces (no interop assembly). The helper keeps the event source
objects alive for the life of the subscription. A callback does no Outlook work: it releases the object Outlook
passed in and adds `(store, folder)` to a set; a writer thread emits de-duplicated `changeHint` lines 300 ms
later. Hints only prioritise a scan. Outlook documents that `ItemAdd` does not fire for large batches, so
correctness always comes from periodic complete listings.

## 7. MAPI → MIME

### 7.1 Native path (preferred)

`IConverterSession::MAPIToMIMEStm` (CLSID `{4e3a7680-b77a-11d0-9da5-00c04fd65685}`, IID
`{4b401570-b77b-11d0-9da5-00c04fd65685}`) with flags `CCSF_SMTP | CCSF_INCLUDE_BCC`, encoding quoted-printable,
save format MIME, writing to an `IStream` over the output file. The converter is created with `CoCreateInstance`;
if that fails (Click-to-Run Office hides its COM registration from other processes) the helper loads
`OUTLMIME.DLL` from the directory of the running `OUTLOOK.EXE` and uses its class factory directly. The message
passed in is the item's `MAPIOBJECT`, queried for `IMessage`.

Requirements: helper bitness = Outlook bitness; converter creatable; **and Outlook's `IMessage` usable from the
helper process**. The last point is the biggest open question of this connector: MAPI interfaces have no standard
cross-process marshalling, and `MAPIOBJECT` is widely reported to be unusable out of process. The helper handles
that case cleanly – the `QueryInterface` for `IMessage` fails, the item is converted by the fallback, and after
three such failures the native path is switched off for the Outlook session and `hello` reports why. If live
testing confirms it, the remedy is to open the message inside the helper through Extended MAPI
(`MAPILogonEx` on the shared session without `MAPI_NEW_SESSION`/`MAPI_LOGON_UI`, then `OpenEntry`) and hand
*that* `IMessage` to the converter. That is not implemented.

Limits of the native path: output is Outlook's rendering of the message, not the original bytes
(`OriginalBytes = false` always); documented as supported "only for standard Outlook message types"; whether
original `Received` headers and Message-ID survive is unverified.

### 7.2 Fallback path

Used when the native path is unavailable or fails for an item. The helper reads the item through the object
model and `PropertyAccessor` into `MapiMessageData` and `MapiMimeBuilder.Build` reconstructs a message:

* transport headers (kept verbatim and in order when present), sender and "on behalf of" (SMTP form preferred),
  To/Cc/Bcc (BCC is known for sent items and drafts), Reply-To, Message-ID, In-Reply-To, References, sent and
  received times, importance, categories (`Keywords`), message class;
* plain-text and HTML bodies; a rich-text body is taken as Outlook's HTML rendering and flagged;
* attachments saved by Outlook into the private work directory and streamed into the MIME; inline images keep
  their Content-ID; attached messages are expanded recursively (up to 8 levels) into `message/rfc822`.

Every deviation of a message is returned as a fidelity note on that message. That the message was rebuilt at all is
not such a note when the cause is the environment (the converter cannot be used for any message of this Outlook
session): the cause is then returned as `conversionDetail`, and the engine tells the engineer once for the source
account (`fidelity-conversion`) instead of raising a warning on every message. Only a converter failure of one
particular message is a note on that message.
Known limits: not the original bytes; S/MIME signatures and encryption wrappers cannot be preserved; OLE objects
and linked files are replaced by a visible "not migrated" marker and reported; Exchange addresses without an
SMTP form keep the display name only; **attachment types that Outlook blocks (Level 1) are invisible to the
object model and may be missing without a note**; non-mail items lose item-specific fields; body and recipient
reads are guarded by Outlook's Object Model Guard (§9). If the body cannot be read the conversion **fails**
(and is retried) rather than producing a message without text.

### 7.3 Temporary files

Every conversion writes one file, `mb-<guid>.eml`, into the agent's spool directory; the fallback path also uses
a work directory `mbh-<guid>` for attachments. Normally the connector opens the `.eml` with delete-on-close and
the helper removes its work directory, so nothing remains. The other cases:

| Situation | Who removes what |
| --- | --- |
| The agent stops waiting (time limit or cancellation) and the helper finishes the conversion later | The client remembers the abandoned request; when the late answer arrives it deletes the output file. Until then nothing is deleted from under a helper that is still writing. |
| The helper is replaced because it stopped answering, or it crashes | Everything abandoned on that helper is deleted when it is stopped; a file that is still held open is retried for about half a minute. |
| The helper gives up on Outlook (`outlook-busy`) while the conversion is still running on the Outlook thread | The helper queues the deletion of the output behind that conversion, so it runs as soon as the thread is free. A native conversion that fails half-way deletes its partial output itself. |
| The agent or the computer dies | At the next start `OutlookSourceConnectorFactory` removes every `mb-*.eml` and `mbh-*` in the spool directory (`OutlookSourceConnector.SweepTempDirectory`). Other files there (the engine's `*.tmp`) are not touched. |

## 8. Partially cached IMAP

Outlook's IMAP cache may hold only the headers of a message. Such items are reported with
`BodyAvailable = false`, and `fetchMime` refuses them with `body-not-available` ("Fidelity error: Outlook has
only downloaded the headers…"). The helper never asks Outlook to download the body: that would change the
source's state and depend on the old server. On the agent side the error is transient, so the item is copied
once Outlook has the full item. Recommended: for IMAP accounts use MailBridge's direct IMAP connector instead of
Outlook's cache whenever the old server is still reachable.

## 9. Busy Outlook and the security prompt

* An `IMessageFilter` on the STA retries calls that Outlook rejects as "busy, retry later" for up to 20 seconds;
  errors that still surface are retried three more times per request. All requests are pure reads, so retrying
  is safe.
* Each step on the STA has a progress limit (60 s; 240 s for one conversion). If Outlook does not answer –
  typically because it shows a modal dialogue such as the Object Model Guard prompt – the request ends with
  `outlook-busy`, the helper asks COM to cancel the pending call (`CoCancelCall`), and further requests are
  refused immediately until the thread is free. Nothing hangs: the agent's own timeouts are longer than the
  helper's and are the last line of defence (after three unanswered requests the helper is replaced).
* If the user answers the prompt with **Deny** (or policy forbids programmatic access) the call fails and is
  reported as `security-prompt-denied` → `UnauthorizedAccessException`. By default Outlook suppresses the prompt
  when Windows Security Center reports healthy antivirus; Group Policy can change that.

## 10. Profiles, sessions and new Outlook

* **One profile per session.** Outlook runs one MAPI profile at a time, and the helper sees only that profile's
  stores. Stores of another profile are unavailable until the user restarts Outlook with it. The connector
  records the profile and refuses to read when another profile is running (`profile-changed`), so that a store
  with the same name in a different profile is never mistaken for the configured one. The account wizard names
  the user's other profiles and says when the running profile is not the default one (§4.2); MailBridge never
  switches profiles and never changes the default.
* **Same user, same integrity level.** The helper must run as the user who runs Outlook and with the same
  elevation. If one of them runs "as administrator", the Running Object Table lookup fails and the helper
  reports that Outlook cannot be reached.
* **Interactive session only.** No Windows service, no scheduled task without the user's desktop.
* **New Outlook for Windows** has no COM object model. `OutlookEnvironment.Detect()` reports when it is the only
  Outlook present (COM automation unavailable; use the direct IMAP/POP3/PST connectors), and when the user has
  toggled Classic Outlook to "new Outlook". The helper returns `new-outlook-unsupported` when only `olk.exe` is
  running.
* **Outlook closed.** MailBridge never starts it. Requests fail with `outlook-not-running` (engine: provider
  unavailable, per-account circuit breaker); the copy resumes on `outlookAvailable`.

Publishing notes: publish the helper framework-dependent or self-contained for `win-x86` and `win-x64`
(`dotnet publish src/MailBridge.OutlookHelper -c Release -r win-x86` / `-r win-x64`), into
`OutlookHelper\x86\` and `OutlookHelper\x64\` below the agent (`OutlookEnvironment.HelperPath`). Do **not**
enable trimming or Native AOT: the helper depends on built-in COM interop and the dynamic binder.

## 11. Needs live validation

Nothing below has been run. Work through it on Windows 11 with **(a) Outlook 32-bit and (b) Outlook 64-bit**,
ideally both Click-to-Run (Microsoft 365) and one MSI/volume-licence build, each with a profile containing a
POP3 account (PST), an IMAP account, a second POP3 account delivering into the same PST, and an attached
archive PST.

A helper can be driven by hand from PowerShell – it is just JSON lines:

```powershell
dotnet publish src/MailBridge.OutlookHelper -c Release -r win-x64 -o out\x64    # and -r win-x86 -o out\x86
'{"v":1,"id":1,"op":"hello"}','{"v":1,"id":2,"op":"listProfilesAndStores"}' | .\out\x64\MailBridge.OutlookHelper.exe
```

For multi-step sessions start it interactively (`.\out\x64\MailBridge.OutlookHelper.exe`), paste one request per
line, and end with Ctrl+Z, Enter.

| # | What to validate | How | Expected |
| --- | --- | --- | --- |
| 1 | Attach via ROT | Outlook running; `hello` | `outlookRunning:true`, correct version and profile. Repeat with Outlook started elevated and helper not: clear "cannot be reached" error. |
| 2 | Never starts Outlook | Outlook closed; `hello`, `listProfilesAndStores`; watch Task Manager | `outlookRunning:false` / `outlook-not-running`; no `OUTLOOK.EXE` appears. |
| 3 | Appear/disappear events | Start, close, restart Outlook with the helper running | `outlookAvailable`, `outlookClosed`, `outlookAvailable` within ~3 s each; Outlook exits fully although the helper holds references. |
| 4 | Bitness reporting | `hello` from the x86 and x64 helper against each Outlook | `helperBitness`/`outlookBitness` correct; mismatched pair still lists and uses the fallback converter. |
| 5 | `OutlookEnvironment.Detect()` | Call it on each machine (small console or the agent's diagnostics) | Path, bitness and `BitnessSource` correct for C2R and MSI; verify each registry value named in the class comment actually exists; machine with only new Outlook → `OnlyNewOutlook`; toggle on → `NewOutlookToggledOn`. |
| 6 | Store classification | `listProfilesAndStores` | POP3 PST → `pop3-delivery-pst`; IMAP → `imap`; Exchange → `exchange-ost`; extra PST → `archive-pst`; shared PST listed once with both addresses and the flag. Record the actual `AccountType`/`ExchangeStoreType`/`FilePath` matrix. |
| 7 | Folder tree and default folders | `{"v":1,"id":3,"op":"listFolders","args":{"storeId":"<id>"}}` | All folders, correct parents, `defaultFolder` set for Inbox/Sent/Drafts/Deleted/Junk/Outbox – check specifically for IMAP stores and secondary PSTs. |
| 8 | Table listing | `listItems` on folders with 0, 10 and >50,000 items | Counts match Outlook; `complete:true`; ids are long-term EntryIDs accepted by `fetchMime`; memory of the helper stays bounded. Confirm the unread count in Outlook does **not** change. |
| 9 | Table column values | `fetchMetadata` for known messages | `PR_SEARCH_KEY` present (binary → hex), times are UTC, size plausible, flags (read, flagged, replied, forwarded, draft) correct, sender column populated. |
| 10 | Header fingerprint | `fetchMetadata` for a received message; compare with the fingerprint of the same message fetched over IMAP | Equal fingerprints. Check `PropertyAccessor.GetProperty` on very large header blocks and on Exchange online-mode stores. |
| 11 | Search key behaviour | Move a message between folders / to another PST; copy a message | Search key unchanged by move and by copy; note whether EntryID changes. |
| 12 | Opening does not mark read | Unread messages: run `fetchMetadata` and `fetchMime` | Still unread in Outlook and on the IMAP server; modification time unchanged. |
| 13 | **MAPIOBJECT out of process** | `fetchMime` with matching bitness; look at `nativeConversion` and the first fidelity note | Either `nativeConversion:true`, or a note "IMessage unavailable (0x80004002)". If the latter, the Extended MAPI route in §7.1 must be implemented. |
| 14 | Converter creation | `hello` → `converterAvailable`/`converterDetail` on C2R and MSI, x86 and x64 | Available with matching bitness; verify the `OUTLMIME.DLL` direct-load route on C2R. |
| 15 | Native output fidelity | Compare native output with the IMAP original for plain, HTML, attachments, inline images, non-ASCII headers, S/MIME, meeting request, sent item with BCC | Message-ID/Date/Received preserved; BCC present for sent items; no TNEF. Check vtable order by confirming `SetEncoding`/`SetSaveFormat` return `S_OK`. |
| 16 | Fallback output fidelity | Run the x86 helper against 64-bit Outlook (forces fallback); same corpus as 15 | Bodies, attachments, inline images, embedded messages, addresses correct; every loss has a note; work directory `mbh-*` is gone afterwards; blocked attachment types (.exe) – record whether they are silently missing. |
| 17 | Header-only IMAP | IMAP account set to download headers only | `bodyAvailable:false`; `fetchMime` → `body-not-available`; Outlook does not start downloading because of the helper. Confirm `DownloadState` is the right indicator, also in the table-less metadata path. |
| 18 | Events | `subscribe`, then receive mail, move, delete, flag, rename/create/delete folders; then a rule moving 100+ items | `changeHint` lines for the right folder; store-level hint (`folderId:null`) for folder changes; verify DIIDs `00063077`/`00063076` and DISPIDs `0xF001–0xF003`; record when bulk changes produce no events. |
| 19 | Events survive | Leave the helper subscribed for hours; force a GC-heavy workload (large listings) | Hints keep arriving. |
| 20 | Change token | `getChangeToken` before/after add, delete, move in/out, mark read, in PST, OST and IMAP stores | Token changes on every one of these and is stable otherwise. If `PR_LOCAL_COMMIT_TIME_MAX` is absent or unreliable for a store type, tokens must be disabled for it. |
| 21 | Security prompt | Machine without healthy antivirus status (or policy "always prompt"); `fetchMime` via fallback | Prompt appears; unanswered → `outlook-busy` after the limit, helper still responsive to `ping`; **Deny** → `security-prompt-denied`; **Allow** → success. Confirm `CoCancelCall` actually releases the blocked thread. |
| 22 | Busy Outlook | Run `listItems` while Outlook is sending/receiving or showing a modal dialogue | Retries, then `outlook-busy`; no hang, no crash. |
| 23 | Profile switch | Restart Outlook with another profile while the agent runs | `outlookAvailable` with the new profile; store requests → `profile-changed`. |
| 24 | PST re-attached | Close and re-open the PST in Outlook | Store found again by `storeFile` if its StoreID changed. |
| 25 | Agent end-to-end | Run the agent with an Outlook account against a test mailbox; kill the helper in Task Manager mid-copy; close Outlook mid-copy | Helper restarts with backoff, no duplicates, no lost items; copy pauses and resumes with Outlook; temp directory empty afterwards. |
| 26 | Resource behaviour | 100,000-item PST, full inventory and copy | Outlook stays usable; no growth of open-item handles in Outlook (Exchange has a limit of open items); helper x86 memory stays well below 1 GB. |
| 27 | New Outlook only | Machine with only new Outlook; and Classic toggled to new | Wizard shows the "no COM automation" explanation; helper returns `new-outlook-unsupported`. |
| 28 | ARM64 Windows | If in scope | Which helper bitness works with Office on ARM. |
| 29 | **Delivery folder = Inbox of the delivery store** | Profile with two POP3 accounts delivering into one PST; `listProfilesAndStores` from the x86 and the x64 helper | One store; `deliveryFolders` has one entry whose `folderId` equals the Inbox id from `listFolders` and whose `accounts` are both addresses; store warning about *Change Folder* present. Confirm `Store.GetDefaultFolder(6)` works on `Account.DeliveryStore` for POP3 and returns the long-term EntryID in the same form as `Folder.EntryID` in `listFolders`. |
| 30 | Delivery folder changed by the user | Point one POP3 account at another folder (Account Settings → Change Folder), same and different PST | Record what `Account.DeliveryStore` returns and that the chosen folder is *not* marked (known limit). If the Inbox is then wrongly marked for that account, the note must be reworded or the account excluded. Also: a PST without an Inbox → warning "could not be determined", nothing marked. |
| 31 | Default profile | Two profiles, Outlook started with the non-default one; `listProfilesAndStores` | `profileName` = running profile, `defaultProfileName` = the default; discovery shows the "running with … default is …" warning. `Application.DefaultProfileName` triggers no prompt. |
| 32 | **Profile list from the registry** | On each machine (C2R and MSI, Outlook x86 and x64, and one Outlook 2013 or 2010 if in scope) compare `OutlookEnvironment.ListProfiles()` with *Control Panel → Mail → Show Profiles* | Same names, also with non-ASCII profile names; `DefaultProfile` matches; the keys in §4.2 exist as described for both bitnesses (HKCU is not redirected); a user who never started Outlook yields "could not be read" and discovery still lists the running profile. |
| 33 | **Local-only folders of an IMAP account** | IMAP account with Sent Items saved locally and with Calendar/Contacts; `listFolders` | Server folders `localOnly:false`, "This computer only" folders `localOnly:true`; record the actual `PR_CONTAINER_CLASS` of every folder (expected `IPF.Imap` for server folders). If any server folder is not `IPF.Imap`, the inference in `HelperLogic.LocalOnly` is wrong and the mark must be removed. Confirm `Folder.PropertyAccessor.GetProperty` for `0x3613001F` raises no prompt and what it does for a folder without the property. |
| 34 | Account list unavailable | Policy or a store provider that makes `Namespace.Accounts` fail (if reproducible) | Stores still listed; warning "list of accounts could not be read"; no crash. |
| 35 | Abandoned conversion | Make Outlook show a modal dialogue during `fetchMime` so the helper answers `outlook-busy`; dismiss it | The output `mb-*.eml` is gone once the Outlook thread is free; no `mbh-*` directory remains; agent log shows no failure to delete. Kill the helper mid-conversion: files gone within about half a minute or at the next agent start. |
| 36 | S/MIME through the object model | Clear-signed, opaque-signed and encrypted messages; force the fallback (x86 helper against 64-bit Outlook) | Record what `Attachments` returns (the stored `smime.p7m`, or the decoded attachments) and whether `Body` can be read. Only if the single stored attachment is returned does the fallback keep the signature wrapper ([compatibility.md §7.7](compatibility.md#77-how-signed-and-encrypted-mail-is-stored-smime)); otherwise the fidelity note "could not be preserved" must appear. |

Automated tests that exist today (`dotnet test tests/MailBridge.Outlook.Tests`) cover the protocol, the helper
client (multiplexing, partial responses, timeouts, crash and restart, backoff, error mapping, cancellation,
sharing, removal of abandoned output), the connector (paths, special folders, flags, completeness, metadata,
fetch and temp-file handling, start-up sweep, delivery-folder and local-only notes, hints, re-subscription,
change token, connection test), discovery (settings, profile warnings, degraded profile list), environment
detection and the profile list with a fake registry, and the helper's platform-neutral logic (correlation key,
flags, store classification, delivery folders, local-only rule, header fingerprint). They do not and cannot
cover anything in the table above: in particular, nothing in §4.1–§4.3 has been run against Outlook.
