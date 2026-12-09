using System.Globalization;

namespace MailBridge.Reporting;

public sealed record PdfOptions
{
    /// <summary>Compress page content with Flate (zlib). Off gives readable streams for inspection.</summary>
    public bool Compress { get; init; } = true;
}

/// <summary>
/// The printable report: A4 portrait, standard Helvetica fonts, written by <see cref="PdfDocument"/> with no
/// third-party code. The bytes depend only on the model (and the .NET zlib version when compression is on).
/// </summary>
public static class PdfReportWriter
{
    private static readonly Rgb Green = Rgb.Hex(0x1B7A3D);
    private static readonly Rgb Amber = Rgb.Hex(0xA85F00);
    private static readonly Rgb Red = Rgb.Hex(0xB3261E);

    public static void Write(ReportModel model, Stream output, PdfOptions? options = null)
    {
        var bytes = ToBytes(model, options);
        output.Write(bytes, 0, bytes.Length);
    }

    public static byte[] ToBytes(ReportModel model, PdfOptions? options = null)
    {
        options ??= new PdfOptions();
        var label = model.Reference.Length > 0 ? model.Reference : model.Customer;
        var doc = new PdfDocument
        {
            Title = "MailBridge migration report" + (label.Length > 0 ? " - " + label : ""),
            Producer = $"{model.Product} {model.Version}".Trim(),
            Created = model.GeneratedAtUtc,
            Compress = options.Compress,
        };
        var page = new PdfLayout(doc, "Migration report", model.Redacted ? "REDACTED COPY" : label);

        Summary(page, model);
        Readiness(page, model);
        Accounts(page, model);
        Mappings(page, model);
        Folders(page, model);
        MovesCopiesDuplicates(page, model);
        FailuresAndConflicts(page, model);
        Accepted(page, model);
        page.Section("Method notes");
        page.Bullets(model.MethodNotes);

        page.Finish($"Generated {Utc(model.GeneratedAtUtc)}", label.Length > 0 ? $"Reference: {label}" : "");
        return doc.ToBytes();
    }

    private static Rgb BannerColour(ReadinessState s) => s switch { ReadinessState.Ready => Green, ReadinessState.ReadyWithAcknowledgedExceptions => Amber, _ => Red };

    private static void Summary(PdfLayout page, ReportModel m)
    {
        page.Section("Summary");
        var detail = m.Readiness switch
        {
            ReadinessState.Ready => "Nothing is outstanding and a complete verification is newer than the last change.",
            ReadinessState.ReadyWithAcknowledgedExceptions => "Everything outstanding was explicitly accepted by a person. Accepted exceptions are shortfalls, not successes; they are listed in this report.",
            _ => m.ReadinessReasons.Count == 1 ? m.ReadinessReasons[0] : $"{m.ReadinessReasons.Count} reason(s) prevent cutover. They are listed under Readiness and reasons.",
        };
        page.Banner(BannerColour(m.Readiness), "CUTOVER READINESS: " + m.ReadinessText.ToUpperInvariant(), detail);

        var t = m.Totals;
        page.KeyValues(
        [
            ("Customer", m.Customer), ("Engineer", m.Engineer), ("Reference", m.Reference),
            ("Report generated (UTC)", Utc(m.GeneratedAtUtc)),
            ("Report generated (local)", Local(m.GeneratedAtLocal)),
            ("Product version", $"{m.Product} {m.Version}"),
            ("Device", m.DeviceName), ("Windows user", m.WindowsUser),
            ("Engine state", m.EngineStateText.Length > 0 ? m.EngineStateText : m.EngineState),
            ("Verification", m.Verification.FinishedUtc == null ? "None" : $"{m.Verification.Level}, finished {Utc(m.Verification.FinishedUtc.Value)}"),
            ("Detail", m.Redacted ? "Redacted copy: addresses, folder names, device and user are replaced by stable tokens." : "Full detail (not redacted)."),
        ]);

        page.SubHeading("Key figures");
        page.Table(
            [new("Figure", 300), new("Count", 100, true), new("Figure", 300), new("Count", 100, true)],
            [
                new(["Source occurrences present", Int(t.SourcePresent), "Missing at destination", Int(t.Missing)]),
                new(["Migrated (created by MailBridge)", Int(t.Migrated), "Pending", Int(t.Pending)]),
                new(["Matched existing (duplicate skips)", Int(t.MatchedExisting), "Failed", Int(t.FailedItems)]),
                new(["Excluded by scope", Int(t.Excluded), "Unverified", Int(t.Unverified)]),
                new(["Verified size", Size(t.VerifiedBytes), "Destination changed by others", Int(t.DestinationChanged)]),
                new(["Folders verified (clean)", $"{Int(t.FoldersVerified)} ({Int(t.FoldersClean)})", "Awaiting decision", Int(t.AwaitingDecision)]),
                new(["Moves followed", Int(t.MovesPerformed), "Open conflicts", Int(m.Conflicts.Open)]),
                new(["Intentional copies", Int(t.IntentionalCopies), "Accepted exceptions", Int(m.AcceptedExceptions.Count)]),
                new(["Open errors", Int(t.OpenErrors), "Open warnings", Int(t.OpenWarnings)]),
            ], size: 8.5);
    }

    private static void Readiness(PdfLayout page, ReportModel m)
    {
        page.Section("Readiness and reasons");
        page.Paragraph($"Cutover readiness: {m.ReadinessText}.", 10, true);
        switch (m.Readiness)
        {
            case ReadinessState.Ready:
                page.Paragraph("No blocking reasons and no accepted exceptions.");
                break;
            case ReadinessState.ReadyWithAcknowledgedExceptions:
                page.Paragraph("Ready only because a person accepted the following exceptions. Each one is a shortfall that remains:");
                page.Bullets(m.ReadinessReasons);
                break;
            default:
                page.Paragraph("Reasons the migration is not ready for cutover:");
                page.Bullets(m.ReadinessReasons);
                break;
        }

        var v = m.Verification;
        page.SubHeading("Verification");
        var pairs = new List<(string, string)>
        {
            ("Level", v.Level), ("What this level proves", v.LevelMeaning),
            ("Started (UTC)", v.StartedUtc == null ? "-" : Utc(v.StartedUtc.Value)),
            ("Finished (UTC)", v.FinishedUtc == null ? "-" : Utc(v.FinishedUtc.Value)),
            ("Result", v.Clean == null ? "No verification" : v.Clean.Value ? "Clean: no discrepancies" : "Discrepancies found"),
        };
        if (v.LoadedFromStore) pairs.Add(("Evidence source", $"Stored verification run {v.RunId}"));
        if (v.CutoverCheckpointUtc != null) pairs.Add(("Cutover checkpoint (UTC)", Utc(v.CutoverCheckpointUtc.Value)));
        if (v.LateArrivals != null) pairs.Add(("Late arrivals during cutover check", Int(v.LateArrivals.Value)));
        pairs.Add(("Source still active", (v.SourceStillActive ? "Yes. " : "No. ") + v.SourceActivityBasis));
        pairs.Add(("Monitoring gap", v.MonitoringGapFromUtc == null || v.MonitoringGapToUtc == null ? "None recorded" : $"{Utc(v.MonitoringGapFromUtc.Value)} to {Utc(v.MonitoringGapToUtc.Value)}"));
        pairs.Add(("Unresolved gap", v.UnresolvedGap ? "Yes - see the statements below" : "No"));
        page.KeyValues(pairs);
        page.Bullets(v.Statements);
    }

    private static void Accounts(PdfLayout page, ReportModel m)
    {
        page.Section("Accounts");
        page.Table(
            [new("Role", 48), new("Name", 120), new("Type", 55), new("Address", 130), new("State", 62), new("Last success (UTC)", 80), new("Folders", 40, true), new("Items", 45, true)],
            m.Sources.Concat(m.Targets).Select(a => new PdfRow(
                [a.Role, a.Name, a.Kind, a.Address, a.Enabled ? a.State : "disabled", a.LastSuccessUtc == null ? "never" : UtcShort(a.LastSuccessUtc.Value), Int(a.Folders), Int(a.Items)],
                AccountNote(a))),
            emptyText: "No accounts are configured.");
        page.Paragraph("Source rows count the folders and items the source reports. Target rows count the destination folders MailBridge has indexed and the destination copies it tracks; unrelated mail is not counted.", 8, colour: PdfLayout.Muted);
    }

    private static string? AccountNote(AccountInfo a)
    {
        var parts = new List<string>();
        if (a.LastError != null) parts.Add("Last error: " + a.LastError);
        if (a.WriteTest != null) parts.Add("Write test: " + a.WriteTest);
        return parts.Count == 0 ? null : string.Join(" | ", parts);
    }

    private static void Mappings(PdfLayout page, ReportModel m)
    {
        page.Section("Mappings and coverage");
        if (m.Sets.Count == 0) page.Paragraph("No replication sets are configured.");
        foreach (var set in m.Sets)
        {
            page.SubHeading($"Replication set: {set.Name}" + (set.Enabled ? "" : " (disabled)") + (set.Paused ? " (paused)" : ""));
            var s = set.Switches;
            page.KeyValues(
            [
                ("Policy", set.PolicyMeaning),
                ("Change switches", $"Item moves {OnOff(s.ItemMoves)}; folder renames {OnOff(s.FolderRenames)}; read state {OnOff(s.ReadState)}; flags {OnOff(s.Flags)}; categories {OnOff(s.Categories)}; deletion handling {OnOff(s.DeletionHandling)}"),
                ("Mapping revision", Int(set.Revision)),
            ], 110, 8.5);
            page.Table(
                [new("Source", 118), new("Destination", 118), new("History and monitoring", 90), new("Coverage", 85), new("In scope", 34, true), new("Done", 32, true), new("Pend.", 32, true), new("Failed", 36, true), new("Excl.", 32, true)],
                set.Mappings.Select(x => new PdfRow(
                [
                    $"{x.SourceAccount}\n{x.SourcePath}" + (x.IncludeChildren ? "\n(with subfolders)" : ""),
                    $"{x.TargetMailbox}\n{x.TargetPath}" + (x.Flatten ? "\n(flattened)" : ""),
                    x.Scope + $"\nMonitoring: {(x.Monitoring ? "yes" : "no")}" + (x.Paused ? "\nPAUSED" : "")
                        + (x.BaselineAtUtc != null && x.History == "NewMailOnly" ? $"\nBaseline {UtcShort(x.BaselineAtUtc.Value)}" : "")
                        + (x.SnapshotAtUtc != null && x.History == "HistoricalOnly" ? $"\nSnapshot closed {UtcShort(x.SnapshotAtUtc.Value)}" : ""),
                    $"{x.FoldersCovered} folder(s)" + (x.FoldersNeverScanned > 0 ? $"\n{x.FoldersNeverScanned} never scanned" : "")
                        + (x.OldestCompleteScanUtc != null ? $"\nComplete scans {UtcShort(x.OldestCompleteScanUtc.Value)} to {UtcShort(x.NewestCompleteScanUtc!.Value)}" : "\nNo complete scan"),
                    Int(x.InScope), Int(x.Done), Int(x.Pending), Int(x.Failed), Int(x.Excluded),
                ])),
                size: 7.5, emptyText: "This set has no mappings.");
        }
    }

    private static void Folders(PdfLayout page, ReportModel m)
    {
        page.Section("Per-folder evidence");
        if (!m.FolderDetailIncluded)
        {
            page.Paragraph($"Per-folder detail was left out of this report on request. The totals cover all {m.Totals.FoldersVerified} verified folder(s).");
            return;
        }
        if (m.Folders.Count == 0)
        {
            page.Paragraph("No verification evidence is available. Run a standard or deep verification.");
            return;
        }
        page.Paragraph("One row per source folder and replication set. Present: source occurrences now in the folder. Migr.: created by MailBridge and confirmed. Match: already at the destination, not uploaded. "
            + "Miss.: no destination copy and nothing queued. Pend.: queued or in progress. Excl.: outside the mapping's scope on purpose. Unver.: could not be checked in this run. "
            + "Stale: copy is in a folder other than the one now mapped. Chgd: destination copy moved or removed by someone else. Extra: owned copies kept after the source item left. "
            + "Await: waiting for a decision. Deep: deep-checked / mismatched.", 7.5, colour: PdfLayout.Muted);

        PdfColumn[] columns =
        [
            new("Source folder -> destination", 140), new("Present", 31, true), new("Migr.", 25, true), new("Match", 26, true), new("Miss.", 23, true), new("Pend.", 25, true),
            new("Failed", 26, true), new("Excl.", 23, true), new("Unver.", 27, true), new("Stale", 23, true), new("Chgd", 24, true), new("Extra", 23, true), new("Await", 25, true),
            new("Deep", 30, true), new("Size", 40, true),
        ];
        foreach (var group in m.Folders.GroupBy(f => (f.SetId, f.SetName)))
        {
            page.SubHeading($"Replication set: {group.Key.SetName}");
            var rows = group.Select(f =>
            {
                var notes = new List<string>
                {
                    f.LastCompleteScanUtc == null ? "Never scanned completely" : $"Last complete scan {Utc(f.LastCompleteScanUtc.Value)}" + (f.ScanCurrent ? "" : " (NOT CURRENT)"),
                };
                if (f.Scope.Length > 0) notes.Add(f.Scope);
                notes.Add(f.Clean ? "Clean" : "NOT CLEAN");
                var note = string.Join("; ", notes) + (f.Discrepancies.Count > 0 ? "\nDiscrepancies: " + string.Join(" ", f.Discrepancies) : "");
                return new PdfRow(
                [
                    $"{f.SourceAccount}: {f.SourcePath}\n-> {(f.TargetMailbox.Length > 0 ? f.TargetMailbox + ": " : "")}{f.TargetPath}",
                    Plain(f.SourcePresent), Plain(f.Migrated), Plain(f.MatchedExisting), Plain(f.Missing), Plain(f.Pending), Plain(f.Failed), Plain(f.Excluded), Plain(f.Unverified),
                    Plain(f.StaleLocation), Plain(f.DestinationChanged), Plain(f.ExtraOwnedRetained), Plain(f.AwaitingDecision), $"{f.DeepChecked}/{f.DeepMismatch}", Size(f.Bytes),
                ], note);
            }).ToList();
            var g = group.ToList();
            rows.Add(new PdfRow(
            [
                $"Total for {g.Count} folder(s)",
                Plain(g.Sum(f => (long)f.SourcePresent)), Plain(g.Sum(f => (long)f.Migrated)), Plain(g.Sum(f => (long)f.MatchedExisting)), Plain(g.Sum(f => (long)f.Missing)),
                Plain(g.Sum(f => (long)f.Pending)), Plain(g.Sum(f => (long)f.Failed)), Plain(g.Sum(f => (long)f.Excluded)), Plain(g.Sum(f => (long)f.Unverified)),
                Plain(g.Sum(f => (long)f.StaleLocation)), Plain(g.Sum(f => (long)f.DestinationChanged)), Plain(g.Sum(f => (long)f.ExtraOwnedRetained)), Plain(g.Sum(f => (long)f.AwaitingDecision)),
                $"{g.Sum(f => f.DeepChecked)}/{g.Sum(f => f.DeepMismatch)}", Size(g.Sum(f => f.Bytes)),
            ], Bold: true));
            page.Table(columns, rows, size: 7, maxCellLines: 6, pad: 2);
        }
    }

    private static void MovesCopiesDuplicates(PdfLayout page, ReportModel m)
    {
        var t = m.Totals;
        page.Section("Moves, copies and duplicates");
        page.KeyValues(
        [
            ("Source occurrences tracked", Int(t.ItemsTracked)),
            ("Copies created by MailBridge", $"{Int(t.CopiesCreated)} ({Size(t.BytesCopied)})"),
            ("Moves performed", $"{Int(t.MovesPerformed)} - a proven move at the source was followed by a server-side move of the existing destination copy; nothing was uploaded twice."),
            ("Intentional copies", $"{Int(t.IntentionalCopies)} - the source holds the message in more than one folder, so each location has its own destination copy."),
            ("Duplicate skips", $"{Int(t.DuplicatesSkipped)} - an identical message was already at the destination; it was matched, not uploaded, and is never moved or changed by MailBridge."),
            ("Copies in a stale location", Int(t.StaleLocation)),
            ("Owned copies retained", $"{Int(t.ExtraOwnedRetained)} - the source item has left the scope; the destination copy is kept."),
        ], 170);
    }

    private static void FailuresAndConflicts(PdfLayout page, ReportModel m)
    {
        var t = m.Totals;
        page.Section("Failures and conflicts");
        page.KeyValues(
        [
            ("Failed operations", $"{Int(t.FailedOperations)}, of which {Int(t.FailedOperationsAcknowledged)} accepted as exceptions (still not migrated)"),
            ("Queued operations", Int(t.QueuedOperations)),
            ("Writes with uncertain outcome", Int(t.UncertainWrites)),
            ("Operations waiting for a decision", Int(t.BlockedOperations)),
            ("Source changes awaiting correlation", Int(t.AwaitingCorrelation)),
            ("Conflicts", $"{Int(m.Conflicts.Open)} open, {Int(m.Conflicts.Resolved)} resolved, {Int(m.Conflicts.Acknowledged)} acknowledged"),
            ("Open errors / warnings", $"{Int(t.OpenErrors)} / {Int(t.OpenWarnings)}"),
        ], 190);

        page.SubHeading("Failed operations by cause");
        page.Table([new("Operation", 120), new("Error class", 200), new("Failed", 80, true), new("Accepted as exception", 115, true)],
            m.Failures.Select(f => new PdfRow([f.Operation, f.ErrorClass, Int(f.Count), Int(f.Acknowledged)])), emptyText: "No failed operations.");

        page.SubHeading("Conflicts by kind");
        page.Table([new("Kind", 215), new("Open", 100, true), new("Resolved", 100, true), new("Acknowledged", 100, true)],
            m.Conflicts.ByKind.Select(k => new PdfRow([Words(k.Kind), Int(k.Open), Int(k.Resolved), Int(k.Acknowledged)])), emptyText: "No conflicts have been raised.");

        var open = m.Conflicts.Items.Where(c => c.Status == "Open").ToList();
        page.SubHeading("Open conflicts");
        page.Table([new("Id", 30, true), new("Kind", 80), new("Raised (UTC)", 68), new("Set / source folder", 110), new("What needs deciding", 227)],
            open.Select(c => new PdfRow([Int(c.Id), Words(c.Kind), UtcShort(c.CreatedUtc), c.Set + (c.SourceFolder == null ? "" : "\n" + c.SourceFolder), c.Summary])),
            size: 7.5, emptyText: "No open conflicts.");
        if (m.Conflicts.ItemsTruncated) page.Paragraph("The conflict list is longer than this report shows; the counts above are complete.", 8, colour: PdfLayout.Muted);

        page.SubHeading("Open errors and warnings by cause");
        page.Table([new("Severity", 50), new("Cause code", 100), new("Issues", 40, true), new("Occurrences", 55, true), new("First seen (UTC)", 70), new("Last seen (UTC)", 70), new("Most recent message", 130)],
            m.OpenIssues.Select(g => new PdfRow([g.Severity, g.Code, Int(g.Count), Int(g.Occurrences), UtcShort(g.FirstSeenUtc), UtcShort(g.LastSeenUtc), g.ExampleMessage],
                g.Remediation == null ? null : "What to do: " + g.Remediation)),
            size: 7.5, emptyText: "No open errors or warnings.");
    }

    private static void Accepted(PdfLayout page, ReportModel m)
    {
        page.Section("Accepted exceptions");
        page.Paragraph("An accepted exception is a shortfall that a named person chose to accept, with their reason. It is not a success: the item or condition it covers remains as described.", 9);
        page.Table([new("Type / cause", 80), new("Source folder", 85), new("Accepted (UTC) / by", 85), new("Engineer's reason", 130), new("What was accepted", 135)],
            m.AcceptedExceptions.Select(e => new PdfRow(
            [
                $"{e.Type}: {e.Code}\n{e.Severity}" + (e.FailedItem ? "\nItem NOT migrated" : ""),
                e.SourceFolder ?? "-",
                (e.AcknowledgedAtUtc == null ? "time not recorded" : UtcShort(e.AcknowledgedAtUtc.Value)) + (e.AcknowledgedBy == null ? "" : "\n" + e.AcknowledgedBy),
                e.Reason.Length > 0 ? e.Reason : "(no reason recorded)",
                e.Message,
            ], $"{AcceptedException.AcceptedOutcome}. First seen {UtcShort(e.FirstSeenUtc)}, last seen {UtcShort(e.LastSeenUtc)}, {e.Occurrences} occurrence(s).")),
            size: 7.5, maxCellLines: 10, emptyText: "No exceptions have been accepted.");
    }

    // ---- formatting ------------------------------------------------------------------------------------

    private static string Int(long v) => v.ToString("N0", CultureInfo.InvariantCulture);
    private static string Plain(long v) => v.ToString(CultureInfo.InvariantCulture);
    private static string OnOff(bool b) => b ? "on" : "off";
    private static string Utc(DateTimeOffset d) => d.ToUniversalTime().ToString("yyyy-MM-dd HH:mm:ss 'UTC'", CultureInfo.InvariantCulture);
    private static string UtcShort(DateTimeOffset d) => d.ToUniversalTime().ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture);
    private static string Local(DateTimeOffset d) => d.ToString("yyyy-MM-dd HH:mm:ss zzz", CultureInfo.InvariantCulture) + " (UTC offset shown)";

    internal static string Size(long bytes)
    {
        if (bytes < 1024) return bytes.ToString(CultureInfo.InvariantCulture) + " B";
        string[] units = ["KB", "MB", "GB", "TB"];
        double v = bytes;
        var i = -1;
        do { v /= 1024; i++; } while (v >= 1024 && i < units.Length - 1);
        return v.ToString(v >= 100 ? "0" : "0.0", CultureInfo.InvariantCulture) + " " + units[i];
    }

    /// <summary>"DestinationChanged" -> "Destination changed".</summary>
    private static string Words(string pascal)
    {
        var sb = new System.Text.StringBuilder();
        for (var i = 0; i < pascal.Length; i++)
        {
            if (i > 0 && char.IsUpper(pascal[i])) sb.Append(' ').Append(char.ToLowerInvariant(pascal[i]));
            else sb.Append(pascal[i]);
        }
        return sb.ToString();
    }
}
