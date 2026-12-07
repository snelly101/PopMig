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
| `listProfilesAndStores` | For the account wizard: profile name; per store: id, display name, file path, kind (`pop3-delivery-pst`, `imap`, `exchange-ost`, `archive-pst`, `other`), delivering account addresses, shared-PST flag, warnings. |
| `listFolders(storeId)` | Folder tree: id, parent id, raw name, default-folder role, mail/non-mail, item count. |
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
  in the fallback path, a private `mbh-*` work directory for attachments, deleted after each conversion.
* Attachments are never opened or executed; no remote content (linked images, linked files) is fetched.
* Every COM object is released deterministically (`ComScope`/`finally`), so Outlook does not keep items open.

What the helper does that *is* visible to Outlook: it holds references to subscribed folders' `Items` and
`Folders` collections for as long as the subscription lasts (required, or events stop), and in the fallback path
it asks Outlook to save attachments to disk (`Attachment.SaveAsFile`) and to parse saved attached messages
(`Namespace.OpenSharedItem` on the temporary `.msg` copy – not on the source store).

## 4. Stores, accounts and shared PST files

`listProfilesAndStores` enumerates `Namespace.Stores` once, de-duplicated by StoreID, and attaches to each store
the SMTP addresses of every account whose `DeliveryStore` it is. Classification combines `Account.AccountType`,
`Account.DeliveryStore`, `Store.ExchangeStoreType` and `Store.FilePath`; `Store.IsDataFileStore` is deliberately
not used (it is False for IMAP stores).

**Several POP3 accounts delivering into one PST** appear as **one** store with all their addresses and
`sharedByMultipleAccounts = true`. Outlook does not record reliably which account a stored message arrived
through, so MailBridge does not pretend to separate them: the store is one source, and the engineer decides
which destination mailbox it maps to. `SourceAccount.StoreIdentity` (file path) prevents the same PST from
being configured twice, also when it is additionally added as a closed PST file.

Connector settings: `storeId`, `storeFile`, `profile`, optional `deliveryFolderIds` (`;`-separated; those folders
are annotated "POP3 delivery folder for …"), optional `changeToken=off`.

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

Every deviation is returned as a fidelity note, starting with one that says the message was rebuilt and why.
Known limits: not the original bytes; S/MIME signatures and encryption wrappers cannot be preserved; OLE objects
and linked files are replaced by a visible "not migrated" marker and reported; Exchange addresses without an
SMTP form keep the display name only; **attachment types that Outlook blocks (Level 1) are invisible to the
object model and may be missing without a note**; non-mail items lose item-specific fields; body and recipient
reads are guarded by Outlook's Object Model Guard (§9). If the body cannot be read the conversion **fails**
(and is retried) rather than producing a message without text.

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
  with the same name in a different profile is never mistaken for the configured one.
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

Automated tests that exist today (`dotnet test tests/MailBridge.Outlook.Tests`) cover the protocol, the helper
client (multiplexing, partial responses, timeouts, crash and restart, backoff, error mapping, cancellation,
sharing), the connector (paths, special folders, flags, completeness, metadata, fetch and temp-file handling,
hints, re-subscription, change token, connection test), environment detection with a fake registry, and the
helper's platform-neutral logic (correlation key, flags, store classification, header fingerprint). They do not
and cannot cover anything in the table above.
