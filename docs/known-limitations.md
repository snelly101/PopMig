# Known limitations and outstanding risks

Status at 2026-12-07. Read with [test-matrix.md](test-matrix.md).

## Not yet validated

- **Nothing has run on Windows.** The WPF application, the Outlook helper, DPAPI storage, the named-pipe
  access control, the Windows broker sign-in, metered-connection and battery detection compile but have
  never been executed.
- **Exchange Online has never been contacted.** OAuth over IMAP, `APPENDUID`, `UID MOVE`, throttling
  responses, message-size limits and shared-mailbox access with a delegate token follow Microsoft's
  documentation ([compatibility.md](compatibility.md)) but are unproven. The destination code is proven
  only against Dovecot.
- **The MSI has never been built** (WiX needs Windows) and **the PowerShell scripts have never been parsed
  or run** (no PowerShell here). Expect first-run corrections.
- **No real PST has been read.** The PST connector is tested against a fake of the reader library.
- **Outlook has never been automated.** The connector is tested against a fake helper process.
- Binaries are unsigned unless the build is given signing configuration; unsigned builds may be blocked by
  SmartScreen or application control.

## Design limits

- The computer must be on with the user signed in. Asleep, switched off or signed out means no migration
  until the user returns; MailBridge then catches up and records the gap.
- Outlook must be running for an Outlook source. MailBridge never starts or closes Outlook.
- IMAP must be enabled on each destination mailbox. If the tenant blocks IMAP, MailBridge cannot upload.
- Only mail items are migrated. Calendar, contacts, tasks, notes and rules are not.
- A move is mirrored only inside one replication set and one destination mailbox. A source move between
  folders mapped to different mailboxes produces a new copy; the first is kept.
- Without `UID MOVE` on the server, moves are blocked and reported, never emulated.
- Deletions are not propagated unless Full Mirror is chosen and each batch is approved; nothing is ever
  purged.
- POP3 gives one folder and no moves. Without UIDL, identical messages are told apart only by order;
  this path is untested.
- Destination changes made by the user are detected at the next verification or write attempt, not instantly.

## Fidelity exceptions

- IMAP and POP3 sources: the original bytes are uploaded unchanged.
- Outlook and PST sources: Outlook does not keep the original MIME for most items, so the message is
  rebuilt from MAPI properties. The original transport headers are kept where Outlook stored them; MIME
  boundaries, part order and encodings differ from the original; digital signatures (S/MIME, DKIM) will not
  verify afterwards. Outlook's own converter (`IConverterSession`) is preferred but is probably unreachable
  from a separate process, in which case the built-in builder is used. See
  [outlook-connector.md](outlook-connector.md) and [pst-connector.md](pst-connector.md) for per-property
  detail (categories, Reply-To and RTF-only bodies from PST are limited).
- Items Outlook holds as headers only are held back until the body is downloaded, with a warning.
- Categories and follow-up flags map to IMAP keywords only where the server accepts them.

## Operational risks

- Outlook's object-model security guard may prompt when antivirus status is not reported as healthy; a
  denied prompt is reported as a permission problem.
- The health snapshot folder under `%ProgramData%` is writable by users so each can write their own file;
  one user could create a file under another's name. Snapshots contain no credentials or message content.
- When `msiexec` runs as SYSTEM it cannot ask users' agents to shut down gracefully; files in use are
  handled by Restart Manager and a restart of the agent at next sign-in.
- Exchange Online limits (concurrent IMAP connections, upload rate, message size) are per mailbox and set
  by Microsoft; defaults here are conservative guesses to be tuned after live testing.
- Third-party licences must be reviewed before commercial distribution; see
  [third-party-licences.md](third-party-licences.md).
