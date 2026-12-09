# Reports

MailBridge produces a migration report in three formats from one model. The module is
`src/MailBridge.Reporting`; it has no third-party dependencies, makes no network calls and only reads the
state database.

```csharp
var status = engine.Status();
var verification = await engine.VerifyAsync(VerifyLevel.Standard, ct);
var model = ReportBuilder.Build(store, status, verification, cutover: null, new ReportOptions { Redact = false });
var paths = ReportExporter.Export(model, @"C:\Reports", ReportFormats.All);
```

`ReportBuilder.Build` returns an immutable `ReportModel`. The writers (`PdfReportWriter`, `CsvReportWriter`,
`JsonReportWriter`) only format that model, so the three files always agree. If no verification is passed,
the evidence of the most recent stored verification run is read back from the database and the report says so.
If a `CutoverReport` is passed, its readiness, checkpoint time and late-arrival count are used.

## What a report never contains

Subjects, Message-IDs and message content are never included, whatever the options. The builder does not read
them into the model. Free text that originates outside MailBridge (provider error messages, conflict
summaries, an engineer's reason) is passed through a scrubber that always removes anything shaped like a
Message-ID (`<…@…>`) and the subject and Message-ID stored for the item the text refers to.

## Contents

Every format carries the same facts:

| Area | Content |
|---|---|
| Identification | Product name and version; generated-at in UTC and in local time with its explicit UTC offset; customer, engineer and reference from the job details; device name and Windows user. |
| Readiness | Ready / Ready with acknowledged exceptions / Not ready, with the reasons. |
| Verification | Level and what that level proves, start and finish times, clean or not; cutover checkpoint and late arrivals when a cutover check was run; whether the source is still active; any monitoring gap (`MonitoringGapFrom`/`To`) and whether it is unresolved. |
| Accounts | Each source and target: type, address, state, last success, last error, folder and item counts. For a target mailbox on which the consented write test was run: "Write test: …" with its date, what passed and what did not, and the test folder (redacted like any other folder path). |
| Replication sets | Policy and its meaning, the six change switches, revision, and for each mapping: source account + path ⇒ target mailbox + path, scope text, history mode, monitoring, paused, folders covered, never-scanned folders, oldest and newest complete scan, in scope / done / pending / failed / excluded. |
| Per-folder evidence | One row per source folder and set, exactly as verification reported it: source present, migrated, matched existing, missing, pending, failed, excluded, unverified, stale location, destination changed, extra owned retained, awaiting decision, deep checked / mismatch, bytes, last complete scan and whether it is current, discrepancies. |
| Totals | Sums of the per-folder evidence; ledger totals: occurrences tracked, copies created and their bytes, moves performed, intentional copies, duplicate skips, failed operations (and how many were accepted), queued, uncertain and blocked operations. |
| Conflicts | Open / resolved / acknowledged, by kind; the open and acknowledged conflicts individually. |
| Failures | Failed operations grouped by operation kind and error class. |
| Accepted exceptions | Every acknowledged, unresolved issue and every acknowledged conflict, with the engineer's reason, the time, and who accepted it. |
| Open issues | Unresolved, unacknowledged errors and warnings grouped by cause code, with counts, first and last seen, the most recent message and the remediation. |
| Method notes | What Quick, Standard and Deep verification each prove; that counts are per tracked occurrence; that unrelated destination mail is excluded; that MailBridge never deletes. |

An accepted exception is never presented as success. The item stays counted as failed (or the conflict as
acknowledged), the exception carries the outcome text "Accepted exception (not a success)", and the PDF marks
a failed item "Item NOT migrated".

### PDF

A4 portrait, written by MailBridge's own PDF 1.4 generator (`PdfDocument`) using only the standard Helvetica
and Helvetica-Bold fonts with WinAnsiEncoding. Each page has the navy title band, an electric-blue rule and a
footer with "Page n of m", the generated time and the reference. The readiness banner is green, amber or red,
and always states the state in words. Sections, in order: Summary, Readiness and reasons, Accounts, Mappings
and coverage, Per-folder evidence, Moves, copies and duplicates, Failures and conflicts, Accepted exceptions,
Method notes.

Tables repeat their column headers on every page. Text is wrapped using the Adobe glyph widths; a token with
no break opportunity that is wider than its column is cut with an ellipsis. Figures are never cut: a number
too wide for its column is set in smaller type instead. Characters WinAnsi cannot show are transliterated
where that is safe (for example `Ł` → `L`, `→` → `->`) and otherwise shown as `?`; the JSON and CSV keep the
original characters. The file is byte-for-byte reproducible for the same model.

### CSV

A single file. The first column, `recordType`, says what a row is:

| recordType | One row per |
|---|---|
| `report` | the report: the first data row. It identifies the job (`customer`, `engineer`, `reference`, `device`, `windowsUser`), when and by which version it was produced (`generatedAtUtc`, `generatedAtLocal` with its UTC offset, `productVersion`), whether it is redacted (`redacted`), the readiness in `status`, and the ledger totals `itemsTracked`, `copiesCreated`, `bytesCopied`, `movesPerformed`, `intentionalCopies`, `duplicatesSkipped` |
| `folder` | source folder and replication set (the per-folder evidence) |
| `total` | the report (sums of the folder rows, readiness in `status`) |
| `conflict` | open or acknowledged conflict |
| `acceptedException` | acknowledged issue or conflict, with `reason`, `acknowledgedAtUtc`, `acknowledgedBy` |
| `openIssue` | cause code of open errors/warnings |
| `failure` | operation kind and error class of failed operations |

The CSV therefore stands on its own: a file found later says which customer, job, device and moment it
belongs to, and carries the same moves, intentional copies and duplicate skips as the PDF and the JSON. In a
redacted report the customer, engineer and reference stay readable and the device and Windows user are
tokens, as everywhere else. The job fields are text supplied by an engineer and go through the formula
protection below like any other text.

New columns are only ever added at the end of the header, so the position of an existing column never
changes; the columns of the `report` row are the last fifteen.

All record types share one header row; columns that do not apply to a record type are empty. The format is
RFC 4180: comma separated, CRLF line ends, a field is quoted when it contains a comma, a quote, CR or LF (or
has leading or trailing spaces), quotes are doubled. The encoding is UTF-8 with a byte order mark so that
Excel recognises it. Timestamps are UTC in ISO 8601; sizes are bytes.

### JSON

UTF-8 without BOM, indented. Property names are camelCase and stable. `schemaVersion` (currently `1`) is
raised when a property is removed or changes meaning; adding a property does not raise it. Enumerations are
written as names, timestamps as ISO 8601 with offset. `JsonReportWriter.Read` reads a report back and rejects
an unknown schema version.

## CSV formula injection protection

A spreadsheet treats a cell that begins with `=`, `+`, `-` or `@` as a formula. Folder names, account labels
and error messages are outside MailBridge's control, so every **text** cell is checked: if its first character
is a tab or carriage return, or its first non-white-space character is `=`, `+`, `-` or `@` (including the
full-width forms), a single quote `'` is put in front of it. The spreadsheet then shows the text and
evaluates nothing. The quote is added before RFC 4180 quoting, so it is part of the value.

**Numeric** cells are written by the report itself from integers. They are never prefixed and stay numeric,
including negative values. The same characters arriving as text (for example a folder named `-42`) are
prefixed.

## Redaction

`ReportOptions.Redact = true` produces a copy that can be shared outside the engagement. The rules:

| Value | Redacted form |
|---|---|
| Mail address | The domain is kept; the local part becomes a stable token: `user-3f2a9c01@example.org`. |
| Account label that is not an address | `Account-3F2A9C01` |
| Folder path | The first segment is kept; every deeper segment becomes `Folder-3F2A9C01` (`Customers/Folder-0C446300`). |
| Mapping identifier | `Mapping-3F2A9C01` |
| Device name, Windows user, the person who acknowledged | `Device-…`, `User-…` |
| Customer, engineer, reference, replication set names | Kept |
| Counts, sizes, times, states | Kept |

Free text (readiness reasons, discrepancies, conflict summaries, issue messages, reasons, last errors) has
every known account label, address, deep folder path and deep folder name replaced by its token, and anything
else that looks like a mail address masked the same way.

Tokens are the first eight hexadecimal digits of an HMAC-SHA-256 keyed from the state database. They are
stable: two redacted reports from the same migration database use the same token for the same value, so they
can be compared, and the same mailbox has the same token everywhere in a report. Tokens from different
databases are unrelated. Redaction is pseudonymisation, not encryption: someone who has the database can
recompute a token, and the kept values (domains, top-level folder names, customer, engineer, set names) are
readable by design. The file name of a redacted report ends in `-redacted`.

`ReportOptions.IncludeFolderDetail = false` leaves out the per-folder rows; the totals still cover every
folder.

## How readiness is derived

Readiness is decided by the engine (`StatusBuilder.CutoverReadiness`), not by the report; the report prints
the engine's verdict and reasons. Any value the report does not recognise is shown as Not ready.

**Not ready** if any of these holds:

- no folders are mapped;
- an enabled account needs sign-in, is unavailable or is over quota;
- a mapped folder has never been scanned completely, or source scans are not current;
- source changes are still being correlated, operations are still queued, a write has an uncertain outcome,
  or an operation is waiting for an engineer decision;
- a conflict is open;
- a failed operation has been neither retried nor acknowledged;
- an error is neither resolved nor acknowledged;
- no verification of all mappings has been run, mail was copied or moved after the last verification, or only
  a Quick (ledger-only) verification was run;
- the last verification reported discrepancies and nothing was acknowledged.

**Ready with acknowledged exceptions** if none of the above holds but a person has explicitly accepted
something: acknowledged conflicts, failed items acknowledged as exceptions, or acknowledged warnings/errors.
These are listed as the reasons, and again under Accepted exceptions.

**Ready** if nothing is unresolved and nothing was accepted.

Separately from readiness, the report states what the verification covers. If a mapping still monitors its
source (or a cutover check saw late arrivals), the source is reported as still active and the report says that
changes after the verification time are not covered. A recorded monitoring gap is printed with its start and
end, and is called unresolved while any monitored folder has not been scanned completely since the gap ended.
Operations recorded after the verification finished are also reported as an unresolved gap.

## File naming

`ReportExporter.Export(model, directory, formats)` writes

```
MailBridge-Report-<reference-or-customer>-<yyyyMMdd-HHmmss>.pdf
MailBridge-Report-<reference-or-customer>-<yyyyMMdd-HHmmss>.csv
MailBridge-Report-<reference-or-customer>-<yyyyMMdd-HHmmss>.json
```

and returns the paths. The job reference is used, or the customer name when there is no reference. The time
is the report's local generated-at time. A redacted report has `-redacted` before the extension so that it
cannot overwrite, or be mistaken for, the full report.

The reference or customer is sanitised: letters, digits and `_` are kept (accents are dropped), every other
run of characters becomes a single `-`, the result is at most 48 characters, `Unnamed` if nothing is left, and
a reserved Windows device name (`CON`, `COM1`, …) is prefixed with `Ref-`. Path separators can therefore never
reach the file name.

Each file is written under a temporary name (`….partial`), flushed to disk and then renamed over the final
name, so a partially written report is never visible under its real name. Files are written to the local
directory only.
