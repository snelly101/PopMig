namespace MailBridge.Storage;

/// <summary>
/// Versioned, forward-only schema migrations. Each entry runs once inside a transaction; the applied
/// version is recorded in schema_version. Never edit a released migration: append a new one.
/// All timestamps are Unix milliseconds (UTC). No message bodies are ever stored.
/// </summary>
public static class Migrations
{
    public static readonly IReadOnlyList<(int Version, string Name, string Sql)> All =
    [
        (1, "initial schema", V1),
        (2, "pending moves, departure causes, listing schedule, operation ordering", V2),
        (3, "upload queue bounded per set and mailbox", V3),
        (4, "evidence for deletion proposals", V4),
        (5, "cause recorded on operations blocked by earlier versions", V5),
        (6, "deletions proposed under earlier rules withdrawn", V6),
        (7, "one warning per source, not per message, for mail rebuilt from Outlook properties", V7),
    ];

    public static int Apply(Database db)
    {
        db.Exec("CREATE TABLE IF NOT EXISTS schema_version(version INTEGER PRIMARY KEY, name TEXT NOT NULL, applied_at INTEGER NOT NULL)");
        var current = db.Scalar<long>("SELECT IFNULL(MAX(version),0) FROM schema_version");
        var newest = All[^1].Version;
        if (current > newest)
            throw new InvalidOperationException($"The migration database is at schema version {current}, but this build only understands up to {newest}. Install the newer MailBridge version that created it.");
        foreach (var (version, name, sql) in All)
        {
            if (version <= current) continue;
            db.Tx(() =>
            {
                db.Exec(sql);
                db.Exec("INSERT INTO schema_version(version,name,applied_at) VALUES(?,?,?)", version, name, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
            });
        }
        return newest;
    }

    private const string V1 = """
        -- Configuration ------------------------------------------------------------------------
        CREATE TABLE meta(key TEXT PRIMARY KEY, value TEXT NOT NULL);

        CREATE TABLE source_account(
            id TEXT PRIMARY KEY, json TEXT NOT NULL,
            last_success INTEGER, last_error TEXT, state TEXT NOT NULL DEFAULT 'unknown');

        CREATE TABLE target_mailbox(
            id TEXT PRIMARY KEY, json TEXT NOT NULL,
            last_success INTEGER, last_error TEXT, state TEXT NOT NULL DEFAULT 'unknown', caps TEXT);

        CREATE TABLE replication_set(id TEXT PRIMARY KEY, json TEXT NOT NULL);

        CREATE TABLE mapping(
            id TEXT PRIMARY KEY,
            set_id TEXT NOT NULL REFERENCES replication_set(id) ON DELETE CASCADE,
            json TEXT NOT NULL,
            baseline_at INTEGER,          -- New-mail-only: when the durable baseline was captured
            snapshot_at INTEGER,          -- Historical-only: when the bounded snapshot was closed
            completed_at INTEGER);

        -- Every mapping edit stores the whole set as it was, so reports can state what applied when.
        CREATE TABLE mapping_revision(
            id INTEGER PRIMARY KEY, set_id TEXT NOT NULL, revision INTEGER NOT NULL,
            at INTEGER NOT NULL, json TEXT NOT NULL, reason TEXT,
            UNIQUE(set_id, revision));

        -- Source side ---------------------------------------------------------------------------
        CREATE TABLE source_folder(
            id INTEGER PRIMARY KEY,
            account_id TEXT NOT NULL, provider_id TEXT NOT NULL,
            path TEXT NOT NULL, special INTEGER NOT NULL DEFAULT 0, selectable INTEGER NOT NULL DEFAULT 1,
            note TEXT, present INTEGER NOT NULL DEFAULT 1,
            first_seen INTEGER NOT NULL DEFAULT 0,
            hint INTEGER NOT NULL DEFAULT 0,          -- a change notification or correlation asked for a prompt rescan
            epoch TEXT,                               -- UIDVALIDITY or equivalent
            status_token TEXT,                        -- cheap change detector from the last poll
            last_scan_started INTEGER,
            last_complete_started INTEGER,            -- start of the newest scan that listed the whole folder
            last_complete_finished INTEGER,
            -- Positions in one global, strictly increasing sequence: ordering of scans never depends on the clock.
            start_seq INTEGER NOT NULL DEFAULT 0,     -- taken before the newest complete listing was requested
            finish_seq INTEGER NOT NULL DEFAULT 0,    -- taken after that listing was received
            last_error TEXT, item_count INTEGER,
            UNIQUE(account_id, provider_id));         -- one row per physical folder, however many sets map it

        CREATE TABLE scan(
            id INTEGER PRIMARY KEY,                   -- monotonically increasing scan generation
            folder_id INTEGER NOT NULL, kind TEXT NOT NULL,
            started INTEGER NOT NULL, finished INTEGER,
            complete INTEGER NOT NULL DEFAULT 0, items INTEGER, added INTEGER, vanished INTEGER, error TEXT);
        CREATE INDEX ix_scan_folder ON scan(folder_id, id);

        -- Initial inventory marker per (set, folder): separates history from live additions.
        CREATE TABLE set_folder(
            set_id TEXT NOT NULL, folder_id INTEGER NOT NULL, inventoried_at INTEGER NOT NULL,
            PRIMARY KEY(set_id, folder_id)) WITHOUT ROWID;

        -- One row per physical source occurrence per replication set (the "lineage" of a message in a branch).
        -- A proven move updates folder_id/item_id of the same row; a copy creates a new row.
        CREATE TABLE tracked_item(
            id INTEGER PRIMARY KEY,
            set_id TEXT NOT NULL,
            folder_id INTEGER NOT NULL REFERENCES source_folder(id),
            item_id TEXT NOT NULL,
            corr_key TEXT NOT NULL, corr_strong INTEGER NOT NULL,
            header_fp TEXT, content_fp TEXT, message_id TEXT,
            size INTEGER NOT NULL DEFAULT 0, received INTEGER, header_date INTEGER,
            flags INTEGER NOT NULL DEFAULT 0, body_available INTEGER NOT NULL DEFAULT 1,
            state INTEGER NOT NULL DEFAULT 0,         -- ItemState
            classified INTEGER NOT NULL DEFAULT 0,    -- 0 = newly observed addition awaiting correlation
            disposition INTEGER NOT NULL DEFAULT 0,
            lane INTEGER NOT NULL DEFAULT 0,
            decision TEXT, reason TEXT,
            observed_at INTEGER NOT NULL, observed_seq INTEGER NOT NULL DEFAULT 0, first_gen INTEGER NOT NULL, last_gen INTEGER NOT NULL,
            vanished_at INTEGER, departed_at INTEGER,
            subject TEXT);                            -- only populated when subject logging is opted in
        -- A physical location can hold one live lineage per set. Departed rows keep history without blocking reuse of ids.
        CREATE UNIQUE INDEX ux_item_location ON tracked_item(set_id, folder_id, item_id) WHERE state IN (0,1);
        CREATE INDEX ix_item_corr ON tracked_item(set_id, corr_key);
        CREATE INDEX ix_item_folder ON tracked_item(folder_id, state);
        CREATE INDEX ix_item_unclassified ON tracked_item(set_id, corr_key) WHERE classified = 0;
        CREATE INDEX ix_item_vanished ON tracked_item(set_id, vanished_at) WHERE state = 1;

        -- Raw additions/disappearances exactly as scans reported them, in either order, kept across restarts.
        CREATE TABLE observation(
            id INTEGER PRIMARY KEY, at INTEGER NOT NULL, gen INTEGER NOT NULL,
            set_id TEXT NOT NULL, folder_id INTEGER NOT NULL, item_id TEXT NOT NULL,
            kind TEXT NOT NULL, tracked_item_id INTEGER, detail TEXT);
        CREATE INDEX ix_observation_item ON observation(tracked_item_id);

        -- Destination side ----------------------------------------------------------------------
        CREATE TABLE target_folder(
            id INTEGER PRIMARY KEY,
            mailbox_id TEXT NOT NULL, path TEXT NOT NULL COLLATE NOCASE,
            uidvalidity INTEGER NOT NULL DEFAULT 0,
            indexed_through INTEGER NOT NULL DEFAULT 0,   -- highest UID already in target_index
            created_by_us INTEGER NOT NULL DEFAULT 0, indexed_at INTEGER,
            UNIQUE(mailbox_id, path));

        -- Header metadata of everything in mapped destination folders, ours or not. No content.
        CREATE TABLE target_index(
            folder_id INTEGER NOT NULL, uid INTEGER NOT NULL,
            header_fp TEXT NOT NULL, message_id TEXT, size INTEGER, internal_date INTEGER,
            PRIMARY KEY(folder_id, uid)) WITHOUT ROWID;
        CREATE INDEX ix_tindex_fp ON target_index(folder_id, header_fp);

        -- Link between one source lineage and one destination message, with how sure we are that it is ours.
        CREATE TABLE binding(
            id INTEGER PRIMARY KEY,
            tracked_item_id INTEGER,                  -- NULL once detached (retained copy)
            set_id TEXT NOT NULL, mapping_id TEXT,
            mailbox_id TEXT NOT NULL, path TEXT NOT NULL COLLATE NOCASE,
            uidvalidity INTEGER NOT NULL, uid INTEGER NOT NULL,
            ownership INTEGER NOT NULL, state INTEGER NOT NULL DEFAULT 0, verification INTEGER NOT NULL DEFAULT 0,
            header_fp TEXT, content_fp TEXT, size INTEGER,
            created_at INTEGER NOT NULL, verified_at INTEGER, note TEXT);
        -- One destination message per lineage per branch…
        CREATE UNIQUE INDEX ux_binding_item ON binding(tracked_item_id) WHERE tracked_item_id IS NOT NULL;
        -- …and one lineage per destination message: two identical source messages can never both claim one target (multiplicity).
        CREATE UNIQUE INDEX ux_binding_target ON binding(mailbox_id, path, uidvalidity, uid) WHERE state IN (0,1,2);

        CREATE TABLE evidence(
            id INTEGER PRIMARY KEY, binding_id INTEGER NOT NULL, at INTEGER NOT NULL, kind TEXT NOT NULL, detail TEXT);
        CREATE INDEX ix_evidence_binding ON evidence(binding_id);

        -- Durable operation ledger -------------------------------------------------------------
        CREATE TABLE operation(
            id INTEGER PRIMARY KEY,
            kind INTEGER NOT NULL, set_id TEXT NOT NULL,
            tracked_item_id INTEGER NOT NULL, binding_id INTEGER,
            mailbox_id TEXT NOT NULL,
            lane INTEGER NOT NULL, priority INTEGER NOT NULL DEFAULT 0,
            state INTEGER NOT NULL DEFAULT 0,
            attempts INTEGER NOT NULL DEFAULT 0, next_attempt INTEGER NOT NULL DEFAULT 0,
            created INTEGER NOT NULL, updated INTEGER NOT NULL,
            revision INTEGER NOT NULL DEFAULT 0,      -- mapping revision the action was planned under
            from_path TEXT, to_path TEXT,
            journal TEXT,                             -- pre-write facts needed to reconcile an uncertain outcome
            error_class TEXT, error TEXT, reason TEXT,
            approval_id INTEGER, size INTEGER);
        -- At most one live operation of a kind per lineage: a retry can never be queued next to the original.
        CREATE UNIQUE INDEX ux_operation_active ON operation(tracked_item_id, kind) WHERE state IN (0,1,2,4,5);
        CREATE INDEX ix_operation_ready ON operation(state, mailbox_id, lane, priority);

        CREATE TABLE attempt(
            id INTEGER PRIMARY KEY, operation_id INTEGER NOT NULL,
            started INTEGER NOT NULL, finished INTEGER, outcome TEXT, detail TEXT);
        CREATE INDEX ix_attempt_operation ON attempt(operation_id);

        CREATE TABLE approval(
            id INTEGER PRIMARY KEY, kind TEXT NOT NULL, set_id TEXT NOT NULL,
            created INTEGER NOT NULL, status TEXT NOT NULL DEFAULT 'pending',
            decided INTEGER, decided_by TEXT, summary TEXT, items INTEGER NOT NULL DEFAULT 0);

        -- Things only a person may decide.
        CREATE TABLE conflict(
            id INTEGER PRIMARY KEY, kind INTEGER NOT NULL, set_id TEXT,
            tracked_item_id INTEGER, binding_id INTEGER, operation_id INTEGER,
            status INTEGER NOT NULL DEFAULT 0, created INTEGER NOT NULL, resolved INTEGER,
            summary TEXT NOT NULL, detail TEXT, resolution TEXT, reason TEXT);
        CREATE INDEX ix_conflict_status ON conflict(status, kind);

        -- Errors, warnings and fidelity exceptions, grouped by cause.
        CREATE TABLE issue(
            id INTEGER PRIMARY KEY, at INTEGER NOT NULL, last_at INTEGER NOT NULL,
            severity INTEGER NOT NULL, code TEXT NOT NULL, scope TEXT NOT NULL DEFAULT '',
            message TEXT NOT NULL, remediation TEXT,
            tracked_item_id INTEGER, operation_id INTEGER,
            occurrences INTEGER NOT NULL DEFAULT 1,
            acknowledged INTEGER NOT NULL DEFAULT 0, ack_reason TEXT, ack_at INTEGER,
            resolved INTEGER NOT NULL DEFAULT 0);
        CREATE UNIQUE INDEX ux_issue_open ON issue(code, scope, IFNULL(tracked_item_id,0)) WHERE resolved = 0;

        CREATE TABLE activity(
            id INTEGER PRIMARY KEY, at INTEGER NOT NULL,
            account TEXT, folder TEXT, action TEXT NOT NULL, outcome TEXT NOT NULL,
            duration_ms INTEGER, size INTEGER, subject TEXT, detail TEXT);
        CREATE INDEX ix_activity_at ON activity(at);

        CREATE TABLE audit(id INTEGER PRIMARY KEY, at INTEGER NOT NULL, actor TEXT NOT NULL, action TEXT NOT NULL, detail TEXT);

        CREATE TABLE verification_run(
            id INTEGER PRIMARY KEY, started INTEGER NOT NULL, finished INTEGER, level TEXT NOT NULL, summary TEXT);
        CREATE TABLE verification_result(
            run_id INTEGER NOT NULL, set_id TEXT NOT NULL, mapping_id TEXT, source_account TEXT, source_path TEXT,
            mailbox_id TEXT, target_path TEXT, json TEXT NOT NULL);
        CREATE INDEX ix_vresult_run ON verification_result(run_id);
        """;

    private const string V2 = """
        -- A proven source move that still has to be mirrored at the destination. Written in the same transaction
        -- that relocates the lineage, so the move survives a crash before its operation is queued. The value is
        -- the lowest operation id that can belong to this move (0 = nothing pending).
        ALTER TABLE tracked_item ADD COLUMN move_pending INTEGER NOT NULL DEFAULT 0;
        CREATE INDEX ix_item_move_pending ON tracked_item(set_id) WHERE move_pending <> 0;

        -- DepartureCause: how the occurrence was found to be gone. Only 1 (absent from a complete listing on a
        -- source where absence is meaningful) can ever lead to a soft-delete proposal.
        ALTER TABLE tracked_item ADD COLUMN departure_cause INTEGER NOT NULL DEFAULT 0;

        -- 1 = the occurrence needs an upload operation that has not been queued yet: the set's queue was full
        -- (historical work waits for room) or an earlier plan fell away and it is to be planned again.
        ALTER TABLE tracked_item ADD COLUMN upload_wanted INTEGER NOT NULL DEFAULT 0;
        CREATE INDEX ix_item_upload_wanted ON tracked_item(set_id, lane, received DESC) WHERE upload_wanted = 1 AND state = 0;

        -- Start of the newest complete listing that was really fetched. A poll answered by an unchanged change
        -- token refreshes last_complete_started but not this, so the periodic reconciliation listing still runs.
        ALTER TABLE source_folder ADD COLUMN last_listed INTEGER;
        UPDATE source_folder SET last_listed = last_complete_started;
        -- Set while the newest listing of the folder was incomplete; such a folder is retried at the
        -- reconciliation interval instead of on every pass.
        ALTER TABLE source_folder ADD COLUMN incomplete_since INTEGER;

        -- Ordering of work: source account (fair turns between accounts that share a mailbox) and the priority
        -- of the mapping the operation was planned under.
        ALTER TABLE operation ADD COLUMN account_id TEXT;
        ALTER TABLE operation ADD COLUMN mapping_priority INTEGER NOT NULL DEFAULT 0;
        UPDATE operation SET account_id = (
            SELECT f.account_id FROM tracked_item i JOIN source_folder f ON f.id = i.folder_id WHERE i.id = operation.tracked_item_id);
        -- Uploads a person cancelled or dismissed (the reasons are Store.CancelledByEngineer and Store.KeptByEngineer):
        -- the few rows the engine looks at on every pass to record their source occurrences as declined.
        CREATE INDEX ix_operation_declined ON operation(set_id) WHERE kind = 0 AND state = 7 AND reason IN ('cancelled by the engineer', 'engineer decision: destination left as it is');
        CREATE INDEX ix_operation_item ON operation(tracked_item_id, kind, id);
        CREATE INDEX ix_operation_set ON operation(set_id, kind, state);
        -- The order in which ready work is taken, per mailbox, lane and source account: highest mapping priority,
        -- then newest mail. Reading in index order keeps picking the next operation cheap however long the queue is.
        CREATE INDEX ix_operation_turn ON operation(mailbox_id, state, lane, account_id, mapping_priority DESC, priority);
        """;

    private const string V3 = """
        -- The bound on waiting uploads is kept per replication set and destination mailbox. With the mailbox in
        -- the index, the number of uploads waiting per mailbox is read from the index alone on every pass.
        DROP INDEX ix_operation_set;
        CREATE INDEX ix_operation_set ON operation(set_id, kind, state, mailbox_id);

        -- Items that wait for an upload are read per source folder, newest first. Mail that waits for one
        -- destination mailbox, or for a paused mapping, is then never read through to find mail that waits
        -- for another: the folders of a mailbox that has room are read directly.
        DROP INDEX ix_item_upload_wanted;
        CREATE INDEX ix_item_upload_wanted ON tracked_item(set_id, lane, folder_id, received DESC) WHERE upload_wanted = 1 AND state = 0;
        """;

    private const string V4 = """
        -- Position in the global sequence at which the occurrence was recorded as having left the monitored
        -- scope. A deletion is only ever proposed once every folder its replication set covers has completed a
        -- listing that began after this position (source_folder.start_seq), so the order never depends on the clock.
        ALTER TABLE tracked_item ADD COLUMN departed_seq INTEGER NOT NULL DEFAULT 0;
        -- Occurrences that departed before this column existed count as departed now: everything has to be
        -- listed again before any of them can be proposed.
        UPDATE tracked_item SET departed_seq = IFNULL((SELECT CAST(value AS INTEGER) FROM meta WHERE key = 'seq'), 0) WHERE state = 2;

        -- SeenElsewhere: what looking for the departed message in the folders outside the selection established
        -- (0 not looked for, 1 in no other folder, 2 not known). 0 never leads to a proposal.
        ALTER TABLE tracked_item ADD COLUMN elsewhere INTEGER NOT NULL DEFAULT 0;

        -- Departed occurrences per set by time: the candidates for a proposal are read without reading the inventory.
        CREATE INDEX ix_item_departed ON tracked_item(set_id, departed_at) WHERE state = 2;
        """;

    private const string V5 = """
        -- Operations are released from 'blocked' by the cause recorded in error_class (ErrorClass.Fixable). The
        -- first version of the schema recorded the cause of a missing destination folder and of a missing
        -- Deleted Items folder only as text. Such operations get their cause now, so that Retry and saving the
        -- mapping release them like any other. The texts are the ones that version wrote.
        UPDATE operation SET error_class = 'folder-missing'
         WHERE state = 5 AND error_class IS NULL
           AND reason IN ('destination folder missing', 'destination folder missing and automatic creation is off');
        UPDATE operation SET error_class = 'trash-missing'
         WHERE state = 5 AND error_class IS NULL AND reason = 'Deleted Items folder could not be identified';
        UPDATE operation SET error_class = 'move-unsupported'
         WHERE state = 5 AND error_class IS NULL AND reason = 'server-side MOVE unavailable';
        """;

    private const string V6 = """
        -- Before version 4 a deletion could be proposed on less evidence than is required now (folders never
        -- listed completely, another account of the set unreachable, a message merely filed outside the selection).
        -- A batch proposed then, approved or not, must not be carried out on that evidence. Every deletion that has
        -- not started is withdrawn; its batch and the request for a decision are closed. The copies stay where they
        -- are and each message is assessed again under the current rules (operation kind 2 = soft delete; states
        -- 0 planned, 4 waiting to retry, 5 blocked; conflict kind 6 = soft-delete approval, status 1 = resolved).
        UPDATE conflict SET status = 1, resolved = CAST(strftime('%s','now') AS INTEGER) * 1000, resolution = 'withdrawn',
               reason = 'withdrawn: the evidence is assessed again under the current rules'
         WHERE kind = 6 AND status = 0
           AND operation_id IN (SELECT approval_id FROM operation WHERE kind = 2 AND state IN (0, 4, 5) AND approval_id IS NOT NULL);
        UPDATE approval SET status = 'withdrawn', decided = CAST(strftime('%s','now') AS INTEGER) * 1000, decided_by = 'upgrade'
         WHERE id IN (SELECT approval_id FROM operation WHERE kind = 2 AND state IN (0, 4, 5) AND approval_id IS NOT NULL);
        UPDATE operation SET state = 7, updated = CAST(strftime('%s','now') AS INTEGER) * 1000,
               reason = 'withdrawn: the evidence is assessed again under the current rules'
         WHERE kind = 2 AND state IN (0, 4, 5);
        """;

    private const string V7 = """
        -- Until version 6 every message read through Outlook raised its own warning saying that it had been rebuilt
        -- from Outlook properties: one row for each of, typically, tens of thousands of messages, all saying the same
        -- thing about the computer rather than about the message, and burying the warnings that needed attention.
        -- That is now said once for the source account. The per-message rows are closed; a warning that names
        -- something about one message (an attachment that could not be read, for example) is left open.
        UPDATE issue SET resolved = 1
         WHERE resolved = 0 AND code = 'fidelity' AND message LIKE 'Rebuilt from Outlook item properties%';
        """;
}
