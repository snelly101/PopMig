# Standalone PST connector

Project: `src/MailBridge.Connectors.Pst` · Tests: `tests/MailBridge.Pst.Tests`

`PstSourceConnector` implements `ISourceConnector` (`Kind = SourceKind.Pst`) for **one closed PST file**
(`SourceAccount.Settings["path"]`). It reads the file in place, read-only, and rebuilds every message as MIME with
`MapiMimeBuilder`. A PST that is attached in Outlook is **not** handled here: it is refused with a message that sends
the engineer to the Outlook connector.

> **Validation status.** The connector logic is covered by unit tests against an in-memory reader.
> **The XstReader.Api adapter has NOT been exercised against a real PST file on the build host** (Linux, no PST
> available, none downloaded). What was verified about the package is listed in section 2, and what remains to be
> verified on Windows in section 7. Until section 7 has been run and recorded, treat PST reading as unvalidated.

## 1. Library choice and licence

| | |
|---|---|
| Library | **XstReader.Api 1.0.6** (NuGet, pinned in `Directory.Packages.props`) |
| Author / origin | iluvadev, fork of Dijji/XstReader – <https://github.com/iluvadev/XstReader> |
| Licence | **Microsoft Public License (MS-PL)** (`<license type="expression">MS-PL</license>` in the nuspec) |
| Published | 2022-12-13; no later release. Treat it as code MailBridge may have to fork. |

MS-PL obligations that apply to MailBridge, which ships the unmodified compiled `XstReader.Api.dll`:

* **3(C)** – keep the copyright and attribution notices. The assembly carries
  `Copyright (c) 2016, Dijji; 2021, iluvadev, and released under Ms-PL License.`; do not strip assembly metadata.
* **3(D)** – a binary may be distributed "only under a license that complies with this license". Ship the licence
  text with the product: it is in `docs/third-party/XstReader-LICENSE.txt` (fetched from the project repository;
  the NuGet package itself contains no licence file) and must be included in the installer's third-party notices.
  If MailBridge ever distributes XstReader *source* (for example a patched fork), that source stays under MS-PL.
* **3(B)** – patent retaliation clause; **3(A)** – no trademark licence. Whoever owns licensing should confirm these
  are acceptable.

MailBridge contains no XstReader source code. The package was decompiled for inspection only (section 2).

The package asks for `System.Security.Cryptography.Pkcs` 6.0.1, which has a published advisory
(GHSA-555c-2p6r-68mm). `Directory.Packages.props` therefore pins that dependency to 10.0.15 and the connector project
references it directly. `Microsoft.CSharp` 4.7.0 is also pulled in (XstReader uses `dynamic`).

## 2. Probe findings (XstReader.Api 1.0.6)

Method: package restored from nuget.org; public surface dumped by reflection from a net10.0 console program; the
implementation read with ILSpy (`ilspycmd` 11.2); behaviour on header-only and locked files observed at run time.
No real PST was opened.

### Verified

| Topic | Finding |
|---|---|
| Target framework | Single asset `lib/netstandard2.0/XstReader.Api.dll` (`TargetFrameworkAttribute(".NETStandard,Version=v2.0")`). It restores, loads and runs from **net10.0 on Linux**; nothing in it is Windows-only except S/MIME decryption (below). |
| Opening the file | `XstFile(string fileName)`; the stream is created lazily as `new FileStream(FileName, FileMode.Open, FileAccess.Read)`, i.e. **read-only with the default `FileShare.Read`**. There is no write path to the PST anywhere in the assembly (the only writing `FileStream` is `XstAttachment.SaveToFile`, which the adapter does not call). A working copy is therefore **not** needed. Confirmed at run time: a file held with `FileShare.None` makes it throw `IOException`; a file already open for shared reading, or marked read-only, is no obstacle. |
| Formats | `NDB.ReadHeaderAndIndexes` accepts `wVer` 14/15 (ANSI), 21/23 (Unicode) and 36 (Unicode 4K, the OST layout), otherwise `XstException("Unrecognised header type")`; wrong magic gives `XstException("File is not a .ost or .pst file: the magic cookie is missing")`. |
| Encryption | `Crypto.Decrypt` implements `NDB_CRYPT_NONE`, `NDB_CRYPT_PERMUTE` (compressible) and `NDB_CRYPT_CYCLIC` (high). A PST password is not needed and not checked. |
| Folders | `XstFile.RootFolder` (node `NID_ROOT_FOLDER`), `XstFolder.GetFolders()` (only `NORMAL_FOLDER` nodes, so search folders are excluded), `DisplayName`, `ContentCount`, `Properties`. |
| Messages | `XstFolder.GetMessages()` reads the contents table lazily. `XstMessage` has convenience members (`Subject`, `Flags`, `Recipients`, `Attachments`, `Body` …). |
| Properties by tag | `XstElement.Properties` is an `XstPropertySet` with `Get(ushort)` / `Contains(ushort)`; `XstProperty.Value` is `dynamic` and yields `string`, `int`, `short`, `long`, `bool`, `DateTime` (UTC), `byte[]`, `string[]`, `List<byte[]>`, `Guid`. The adapter uses **only** this route, never the convenience members. |
| Recipients | `XstMessage.Recipients.Items` → `XstRecipient` with the recipient-table columns as properties (plus synthetic entries built from the sender properties, flagged `IsGeneratedFromMessageProperties`, which the adapter drops). |
| Attachments | `XstMessage.Attachments` → `XstAttachment`: properties by tag, `SaveToStream(Stream)` (small values from the heap, large ones copied data block by data block via `NDB.CopyDataBlocks` – no whole-attachment buffer), `IsEmail` / `AttachedEmailMessage` for embedded messages (recursively an `XstMessage`). |
| Bodies | Plain (`0x1000`), HTML (`0x1013`, text or binary) and compressed RTF (`0x1009`) are available as properties. `XstMessage.GetBody()` exists but is not used (see quirks). |
| RTF | Only **decompression** (`XstReader.Common.RtfDecompressor`, internal). There is no RTF→HTML or RTF→text conversion. |
| Thread-safety | Not thread-safe: only the file stream is locked; B-tree and property caches are plain dictionaries. The connector serialises every call. |

### Gaps and quirks that shaped the adapter

| Finding | Consequence |
|---|---|
| **Node ids are not public.** `XstElement.Nid` is `internal` (type `XstReader.NID`, field `dwValue`). There is no public way to open one message by id. | `XstInternals` reads `Nid` and calls `XstMessage.Initialize(NID, XstFolder)`, `XstFile.Ltp`, `LTP.ReadTableRowIds(NID)` and `LTP.ReadProperty(NID, PropertyCanonicalName)` **by reflection**. If any member is missing (other package version, IL trimming) the adapter falls back to the public API, `Capabilities.StableFolderIds` becomes false and a unit test fails. Do not trim or AOT-compile this assembly's dependencies without re-checking. |
| `XstFolder.GetMessages()` post-processes every row with `ProcessSignedOrEncrypted()`: it loads the attachment table of each message and, for S/MIME items, tries to decrypt with the current user's certificate store; an exception there escapes the iterator and **aborts the rest of the folder**. It also swallows table errors and returns an empty sequence. | The adapter enumerates the contents-table row index itself and opens each message by node id. The public path is only a fallback. The connector additionally compares the number of items read with `PR_CONTENT_COUNT` and reports a shortfall as an incomplete listing. |
| `XstMessage.GetBody()` rewrites HTML (`cid:` references become `data:` URIs, characters are escaped) and returns RTF only when it can determine an encoding. | Bodies are read from the raw properties; HTML bytes are decoded with `PR_INTERNET_CPID`; compressed RTF is decompressed by MailBridge's own `CompressedRtf` ([MS-OXRTFCP]). |
| `XstMessage.GetAttachments()` swallows every exception and returns nothing. | If `PR_MESSAGE_FLAGS` says the message has attachments but none are returned, the adapter adds a placeholder so that the migrated message carries a visible "attachment could not be read" marker and a fidelity note. |
| **Named properties are not resolved.** The name-to-id map (`NID_NAME_TO_ID_MAP`) is never read; ids ≥ 0x8000 are exposed raw. | Outlook categories (`Keywords`) cannot be read: `IPstMessage.GetCategories()` returns null for this adapter and categories are **not migrated** from PST files. The adapter declares this (`IPstReaderFactory.ReadsCategories = false`) and the connector turns it into a capability warning, because afterwards nobody can tell which messages had categories. |
| `PT_STRING8` values are decoded as UTF-8 regardless of the file's code page. `PT_MV_STRING8` is unsupported. | Non-ASCII text in **ANSI PSTs** (subjects, names, plain bodies) may be garbled. Reported as a warning by `PstInspector` and `TestAsync`. |
| Unreadable values come back as strings such as `"<Could not read string value>"` or `"Unsupported property type …"`. | The adapter maps them to "absent". |
| The message store object is not exposed (`XstFile.Properties` is empty). | `PR_IPM_SUBTREE_ENTRYID`, the special-folder entry ids and `PR_PST_PASSWORD` are read by reflection (`LTP.ReadProperty` on node 0x21); if unavailable the connector falls back to folder names. |
| `XstElement.ClearContents()` starts a background thread and calls `GC.Collect()`. | Never called per item. `XstFile.Dispose()` triggers it once for the root folder. |
| A message without a sub-node tree reports a property as absent on the first request while loading it as a side effect. | The adapter asks twice on a miss. |

## 3. Design

```
PstSourceConnector ──► IPstReaderFactory / IPstReader / IPstFolder / IPstMessage / IPstRecipient / IPstAttachment
        │                         ▲                                   ▲
        │                         │                                   │
        ▼                 XstReaderFactory (XstReader.Api)     in-memory fake (tests)
 PstMessageMapper ──► MapiMessageData ──► MapiMimeBuilder ──► temp FileStream (DeleteOnClose)
```

The abstraction (`PstReaderAbstractions.cs`) is property-by-id access plus folder/recipient/attachment navigation.
Another reader (a commercial library, a maintained fork) only has to implement these six small interfaces and be
passed to `PstSourceConnector` / `PstFactory`.

* **Pre-flight** (`PstInspector.Inspect(path)`, also exposed as `PstFactory.Inspect` for the account wizard): the file
  must exist, be non-empty, start with `!BDN`, be openable with `FileAccess.Read`/`FileShare.Read`, and have a
  supported header. It reports format (ANSI / Unicode / Unicode 4K) and `wVer`, size, encryption method, lock state,
  and the header's declared length (shorter file ⇒ truncation warning). OST files, unknown versions and unknown
  encryption methods are refused with a specific message. Failures surface from the connector as `PstFileException`,
  a `ProviderUnavailableException`. A sharing violation produces: *"…A PST that is attached in Outlook must be migrated
  through the Outlook connector: MailBridge never parses a live PST behind Outlook's back…"*.
* **Folders.** Ids are node ids in hexadecimal (stable across renames); paths are canonical `/` paths relative to the
  IPM subtree, each segment through `PathUtil.SafeSegment`, duplicate sibling names suffixed ` (2)`. The IPM subtree is
  found from `PR_IPM_SUBTREE_ENTRYID`, else by excluding the known system folders. Special folders: Deleted, Sent and
  Outbox from the store's entry ids, Drafts from `PR_IPM_DRAFTS_ENTRYID`, Junk from `PR_ADDITIONAL_REN_ENTRYIDS[4]`;
  whatever is still unidentified (always the Inbox, which a PST does not mark) by **English** top-level display name.
  Folders whose `PR_CONTAINER_CLASS` is not `IPF.Note` (contacts, calendar, tasks, notes, journal) are listed as
  not selectable with an explanatory note and are never read.
* **Items.** Item ids are message node ids. `Epoch` is derived from the file's length and last-write time, so a
  replaced or rewritten file invalidates every id. Flags: `PR_MESSAGE_FLAGS` read ⇒ Seen, unsent ⇒ Draft;
  `PR_FLAG_STATUS` = 2 ⇒ Flagged; `PR_LAST_VERB_EXECUTED` ⇒ Answered / Forwarded. A listing is `Complete = false` with
  a reason when enumeration stops part-way or yields fewer rows than `PR_CONTENT_COUNT`.
* **Metadata.** `HeaderFingerprint` comes from `PR_TRANSPORT_MESSAGE_HEADERS` when usable, otherwise from the same
  properties and rules `MapiMimeBuilder` uses, so it equals the fingerprint of the MIME that will be uploaded (asserted
  by tests). `CorrelationKey = Fingerprints.Correlation(hex(PR_SEARCH_KEY), messageId, headerFingerprint, PR_MESSAGE_SIZE)`.
  Two deliberate details: `MessageId` and `HeaderDate` are taken from the transport headers when those exist (they are
  what the uploaded message will contain) and from `PR_INTERNET_MESSAGE_ID` / `PR_CLIENT_SUBMIT_TIME` otherwise; for a
  message with no submit time `HeaderDate` falls back to the delivery time, as the builder does.
* **MIME.** Attachments are copied to spool streams before the message is built (≤ 1 MiB declared size in memory,
  otherwise a temp file), so one unreadable attachment becomes a visible marker plus fidelity note instead of failing
  the message. The result is written with CRLF line endings to a `FileStream` opened with `FileOptions.DeleteOnClose`
  in the temp directory given to the constructor. `FetchedMessage.OriginalBytes` is always false.
* **Errors.** Damaged item ⇒ `PermanentItemException` naming item, folder and file. I/O errors of the device (share
  gone, drive unplugged) ⇒ `ProviderUnavailableException`, never a per-item failure. Unusable temp directory ⇒
  `ProviderUnavailableException`; disk full ⇒ the original `IOException` (classified as `disk`).
* **Concurrency.** One `SemaphoreSlim` serialises every operation; the synchronous reader work runs on the thread pool.
* `ChangeHint` is never raised; `SubscribeAsync` does nothing. `Capabilities`: `StableFolderIds` = reader exposes node
  ids, `PushHints = false`, `DisappearanceIsMeaningful = true`, warnings explaining the static snapshot and, when
  the reader cannot read them, that **categories are not carried over** (`PstSourceConnector.CategoriesNotCarriedWarning`).
  The warning is shown with the account before a migration starts; a reader that sets `ReadsCategories` and returns
  categories has them written as a `Keywords` header and gets no warning.

## 4. Read-only guarantee

* The original file is opened only with `FileAccess.Read` + `FileShare.Read`: by `PstInspector`, by the connector's
  own handle, and by XstReader (verified in its code and at run time, section 2).
* The connector keeps its shared read handle for its whole lifetime. Other readers remain welcome; on Windows no
  process – Outlook included – can open the file for writing while a migration is reading it, and the identifier epoch
  cannot change underneath a run.
* **Working copy: not used with XstReader**, because the reader does not need write access. The mechanism exists for
  readers that do (`IPstReaderFactory.RequiresWriteAccess`): the connector then requires an explicit working-copy
  directory, checks for free space of twice the file size, copies the PST there, hands only the copy to the reader and
  deletes it on dispose. Without a configured directory it refuses to open.
* Unit tests assert that content hash and last-write time of the file are unchanged after listing and fetching.

## 5. Limitations

* **No original MIME.** A PST stores MAPI properties. Messages are reconstructions: not byte-identical, DKIM/ARC
  signatures will not verify, MIME structure and boundaries are new. Received mail keeps its original header block
  (`Received`, threading, etc.) when `PR_TRANSPORT_MESSAGE_HEADERS` exists; sent items and drafts get headers built
  from properties.
* **RTF bodies.** HTML that Outlook wrapped in RTF (`\fromhtml1`) is recovered by a small built-in de-encapsulator;
  genuine RTF is reduced to plain text (fonts, colours, tables, embedded OLE images are lost). Both cases set
  `BodyDerivedFromRtf`, which produces a fidelity note. This is best-effort and has not been compared with Outlook's
  own conversion.
* **S/MIME.** A PST stores a signed or encrypted message as one attachment that holds the protected content
  ([MS-OXOSMIME] 2.1.3; quoted in [compatibility.md §7.7](compatibility.md#77-how-signed-and-encrypted-mail-is-stored-smime)).
  When an `IPM.Note.SMIME*` item has exactly that shape, that content becomes the message body unchanged: the
  stored `multipart/signed` entity with its signed part byte for byte, or the CMS object as a single
  `application/pkcs7-mime` part. Nothing is decrypted or verified, and the top-level headers are still rebuilt
  like those of every PST message. An S/MIME item of any other shape (several attachments, content that is not
  such an entity) is rebuilt as ordinary mail and reported with a fidelity note. Whether Outlook then verifies
  the signature of a migrated clear-signed message has **not** been validated with a real PST and a real
  certificate (section 7).
* **Attachments labelled with a structural media type.** A file attachment whose stored media type is
  `multipart/*` or `message/*` is written as `application/octet-stream` with identical bytes and its file name,
  and reported: labelling a file's bytes as a multipart or a message produces a broken container that mail
  clients show as empty. (An attached *message*, `ATTACH_EMBEDDED_MSG`, is unaffected: it is rebuilt as
  `message/rfc822`.)
* **Password-protected PSTs.** The PST password is a CRC stored in the file, not encryption; the content is readable
  without it. `TestAsync` warns when one is set (requires the reflection path). Authorisation is the engineer's
  responsibility.
* **Encryption.** Compressible and high encoding are handled by XstReader – **not validated live**. Anything else is
  refused. PSTs inside BitLocker/EFS are a file-system matter.
* **ANSI PSTs** are accepted with a warning: 8-bit strings are decoded as UTF-8 by XstReader, so non-ASCII text may
  be wrong. HTML bodies are unaffected when stored as binary with `PR_INTERNET_CPID`. Not validated live.
* **Named properties** are not reachable with XstReader: categories are not migrated (announced as a capability
  warning, see section 3); other named properties are ignored. If categories matter, attach the PST in Classic
  Outlook and migrate it through the Outlook connector.
* **Special folders** other than Sent/Deleted/Outbox/Drafts/Junk (identified from properties) rely on English names;
  a localised Inbox is listed as an ordinary folder and must be mapped by the engineer.
* **Reply-To** recipients (`PR_REPLY_RECIPIENT_ENTRIES`) are not decoded; they survive only inside transport headers.
* **Attachments by reference, OLE objects and cloud links** contain no file data and are replaced by a marker.
* **Non-mail items** in mail folders (e.g. a meeting request) are migrated as messages with a fidelity note;
  non-mail folders are skipped.
* **OST files** are refused although XstReader could read them.
* **Size and damage.** Behaviour on multi-gigabyte files, memory use, and files that need `scanpst.exe` is untested.
  Damage is contained per item/folder where possible (incomplete listing, permanent item failure, warning on folders).
* **Readers without node ids** (not XstReader as pinned) get path-based folder ids and composite item ids; messages
  of the current folder then stay cached in memory.

## 6. Tests

`dotnet test tests/MailBridge.Pst.Tests` – all connector logic against an in-memory `IPstReader`: header validation
(missing, empty, bad magic, ANSI/Unicode/OST/unknown, truncated, locked via `FileShare.None`), working-copy mode,
folder mapping, id/epoch stability, flags, incomplete listings, metadata and correlation keys, MIME reconstruction
(HTML with code page + inline image + streamed 3 MiB attachment + attached message + BCC + Unicode subject),
unreadable attachments, clear-signed and opaque S/MIME items (the signed part compared byte for byte), S/MIME items
of an unexpected shape, attachments labelled `multipart/*` or `message/*`, the categories warning, RTF handling,
corrupt items, device errors, concurrency, disposal. Three tests touch the real
XstReader assembly without a PST: the reflected members exist, a header-only file fails cleanly, and the file is
opened read-only/shared.

## 7. Live validation on Windows (required before release)

1. Take a **copy** of a real PST (ideally several: Unicode, ANSI, compressible and high encryption, password-set,
   one with S/MIME mail, one above 4 GB). Make sure it is not attached in Outlook.
2. In PowerShell, from the repository root:

   ```powershell
   $env:MAILBRIDGE_TEST_PST = 'C:\Temp\sample.pst'
   $env:MAILBRIDGE_TEST_PST_MAX = '0'    # optional: messages converted per folder, default 200, 0 = all
   dotnet test tests\MailBridge.Pst.Tests --filter "FullyQualifiedName~RealPstIntegrationTests" --logger "console;verbosity=detailed"
   ```

   Without `MAILBRIDGE_TEST_PST` the class `RealPstIntegrationTests` is skipped. With it, the tests inspect the header,
   run `TestAsync`, list every folder, list items twice (stable ids, epoch = file identity), fetch metadata, convert
   up to the configured number of messages per folder, parse each result with MimeKit, check that the metadata
   fingerprint equals the fingerprint of the produced MIME, check that no spool files remain and that the file's
   length and last-write time are unchanged. Folder tree, warnings, fidelity notes and failures are printed.
3. Check by hand, against the same PST opened in Outlook: folder tree and special folders; item counts per folder;
   a sample of messages (subject, sender, recipients incl. BCC on sent items, dates, HTML rendering with inline
   images, attachments open, attached messages open); an RTF-only message; an ANSI PST with non-ASCII subjects;
   a clear-signed and an encrypted message (upload the result to a test mailbox and check in Outlook that the
   signature verifies and the encrypted message opens with the right certificate – record the outcome either way).
4. Attach the PST in Outlook, start Outlook, and confirm `PstInspector.Inspect` reports `Locked` and the connector
   refuses with the Outlook-connector message (the exact sharing mode Outlook uses is the point to confirm).
5. Record the outcome in `docs/compatibility.md` (the XstReader.Api row is currently "NOT YET VALIDATED LIVE").
