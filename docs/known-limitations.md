# Known limitations and outstanding risks

Status at 2026-12-10. Read with [test-matrix.md](test-matrix.md) and [../TASKS.md](../TASKS.md).

## Not yet validated

- **Exchange Online has never been contacted.** OAuth over IMAP, `APPENDUID`, `UID MOVE`, throttling responses,
  message-size limits, shared-mailbox access with a delegate token and the write test follow Microsoft's
  documentation ([compatibility.md](compatibility.md)) but are unproven. The destination code is proven against
  Dovecot only.
- **Outlook has never been automated.** The connector is tested against a fake helper process; the real helper
  executables (x64 and x86) have been started on Windows without Outlook and answer correctly, nothing more.
- **No real PST has been read.** The PST connector is tested against a fake of the reader library.
- **No real Microsoft sign-in has been performed**, for a destination or for a Microsoft-hosted IMAP/POP3 source.
- **The MSI has only been used on the build machine.** The Windows workflow builds it and installs, upgrades and
  removes it there with the deployment scripts (elevated, in an interactive session). It has not been installed
  on an engineer's or a customer's PC, by an RMM as SYSTEM, across a reboot, or with a second Windows user.
- **Deleting user data with `Uninstall-MailBridge.ps1 -RemoveUserData`** has been exercised on the build machine
  (refused without the confirmation text, carried out with it) and by its link-safety tests, nowhere else.
- The desktop application has been rendered and smoke-tested on Windows automatically; nobody has yet used it by
  hand (keyboard-only use, drag and drop, display scaling above 100 %, the sign-in window).
- Binaries are unsigned unless the build is given signing configuration.

## Design limits

- The computer must be on with the user signed in. Asleep, switched off or signed out means no migration until
  the user returns; MailBridge then catches up and records the gap.
- Outlook must be running for an Outlook source. MailBridge never starts or closes Outlook.
- IMAP must be enabled on each destination mailbox. If the tenant blocks IMAP, MailBridge cannot upload.
- Only mail items are migrated. Calendar, contacts, tasks, notes and rules are not.
- Categories are not carried to Microsoft 365 (IMAP has no reliable equivalent on Exchange Online); the
  application says so and offers no switch for it.
- A move is mirrored only inside one replication set and one destination mailbox. A source move between folders
  mapped to different mailboxes produces a new copy; the first is kept.
- Without `UID MOVE` on the server, moves are blocked and reported, never emulated.
- Deletions are not propagated unless Full Mirror is chosen and each batch is approved; nothing is ever purged.
  A deletion is only proposed after every folder and account of the set has been read completely since the
  message disappeared and it was found nowhere, including outside the selection. A message found outside the
  selection (the source's own Deleted Items included) is recorded as moved, not deleted, and is not proposed
  later either, even after it is purged there: its Microsoft 365 copy is kept. Where a folder outside the
  selection could not be read, the proposal says that this is not known. POP3 never leads to a proposal.
- POP3 gives one folder and no moves. Without UIDL, messages are identified by their headers and size.
- Destination changes made by the user are detected at the next verification or write attempt, not instantly.
- A message whose possible twin lies in a folder that is no longer read (mapping removed or paused) is uploaded
  as its own copy after the settlement window; if it had in fact been moved from there, two copies result.
- After an interrupted upload MailBridge claims the uploaded copy as its own only when headers, size, date and
  content all match what it sent. Otherwise the copy is left alone and later source moves do not move it.
- An upload cancelled by an engineer stays cancelled and is listed as an exception at cutover until retried.
- Microsoft sign-in for sources covers Microsoft-hosted mailboxes only; other providers' OAuth (Google and
  others) is not supported. National clouds are not usable yet.

## Fidelity exceptions

- IMAP and POP3 sources: the original bytes are uploaded unchanged. A message containing `winmail.dat` (TNEF) is
  uploaded unchanged and reported, because its Outlook-specific formatting stays inside that attachment.
- Outlook and PST sources: Outlook does not keep the original MIME for most items, so the message is rebuilt from
  MAPI properties. Transport headers are kept where Outlook stored them; MIME boundaries, part order and encodings
  differ from the original; a DKIM signature will not verify afterwards. Signed and encrypted (S/MIME) items are
  carried as the stored signed or encrypted entity, unchanged. Outlook's own converter is preferred but is
  probably unreachable from a separate process, in which case the built-in builder is used. See
  [outlook-connector.md](outlook-connector.md) and [pst-connector.md](pst-connector.md).
- Items Outlook holds as headers only are held back until the body is downloaded, with a warning.
- Messages larger than the destination accepts (35 MiB unless the server or the mailbox setting says otherwise)
  are reported as permanent item failures.

## Operational risks

- Outlook's object-model security guard may prompt when antivirus status is not reported as healthy; a denied
  prompt is reported as a permission problem.
- The health snapshot folder under `%ProgramData%` is writable by users so each can write their own file; one
  user could create a file under another's name. Snapshots contain no credentials or message content.
- Exchange Online limits (concurrent IMAP connections, upload rate, message size) are set by Microsoft; the
  defaults here are conservative guesses to be tuned after live testing.
- On a slow disk the ledger's durable commits limit bookkeeping speed (see the benchmark in test-matrix.md).
- Third-party licences must be reviewed before commercial distribution; see
  [third-party-licences.md](third-party-licences.md).
