using System.Text.Json;
using System.Text.Json.Serialization;
using MailBridge.Core;

namespace MailBridge.Storage;

public sealed record FolderRow(long Id, string AccountId, string ProviderId, string Path, SpecialFolder Special, bool Selectable, bool Present,
    string? Epoch, string? StatusToken, DateTimeOffset? LastScanStarted, DateTimeOffset? LastCompleteStarted, DateTimeOffset? LastCompleteFinished, string? LastError, long? ItemCount, string? Note,
    DateTimeOffset FirstSeen, bool Hint, long StartSeq, long FinishSeq, DateTimeOffset? LastListed = null, DateTimeOffset? IncompleteSince = null);

public sealed record ItemRow(long Id, string SetId, long FolderId, string ItemId, string CorrKey, bool CorrStrong, string? HeaderFp, string? ContentFp,
    string? MessageId, long Size, DateTimeOffset? Received, DateTimeOffset? HeaderDate, MailFlags Flags, bool BodyAvailable, ItemState State, bool Classified,
    Disposition Disposition, Lane Lane, string? Decision, string? Reason, DateTimeOffset ObservedAt, long FirstGen, long LastGen, DateTimeOffset? VanishedAt, string? Subject, long ObservedSeq,
    long MovePending = 0, DepartureCause DepartureCause = DepartureCause.Unknown);

public sealed record BindingRow(long Id, long? ItemId, string SetId, string? MappingId, string MailboxId, string Path, uint UidValidity, uint Uid,
    Ownership Ownership, BindingState State, VerificationLevel Verification, string? HeaderFp, string? ContentFp, long? Size, DateTimeOffset CreatedAt, string? Note);

public sealed record OperationRow(long Id, OperationKind Kind, string SetId, long ItemId, long? BindingId, string MailboxId, Lane Lane, long Priority,
    OperationState State, int Attempts, DateTimeOffset NextAttempt, DateTimeOffset Created, DateTimeOffset Updated, int Revision, string? FromPath, string? ToPath,
    string? Journal, string? ErrorClass, string? Error, string? Reason, long? ApprovalId, long? Size, string? AccountId = null, int MappingPriority = 0);

public sealed record ConflictRow(long Id, ConflictKind Kind, string? SetId, long? ItemId, long? BindingId, long? OperationId, ConflictStatus Status,
    DateTimeOffset Created, DateTimeOffset? Resolved, string Summary, string? Detail, string? Resolution, string? Reason);

public sealed record IssueRow(long Id, DateTimeOffset At, DateTimeOffset LastAt, IssueSeverity Severity, string Code, string Scope, string Message, string? Remediation,
    long? ItemId, long? OperationId, int Occurrences, bool Acknowledged, string? AckReason, bool Resolved);

public sealed record ActivityRow(long Id, DateTimeOffset At, string? Account, string? Folder, string Action, string Outcome, long? DurationMs, long? Size, string? Subject, string? Detail);

public sealed record AccountStatus(string State, DateTimeOffset? LastSuccess, string? LastError);

/// <summary>Typed access to the local state database. Holds no message content.</summary>
public sealed class Store : IDisposable
{
    public static readonly JsonSerializerOptions Json = new()
    {
        Converters = { new JsonStringEnumConverter() },
        DefaultIgnoreCondition = JsonIgnoreCondition.Never,
        WriteIndented = false,
    };

    public Database Db { get; }
    public TimeProvider Time { get; }

    public Store(string path, TimeProvider? time = null)
    {
        Time = time ?? TimeProvider.System;
        var dir = System.IO.Path.GetDirectoryName(System.IO.Path.GetFullPath(path));
        if (dir != null) Directory.CreateDirectory(dir);
        Db = new Database(path);
        Migrations.Apply(Db);
    }

    public long Now => Time.GetUtcNow().ToUnixTimeMilliseconds();

    /// <summary>Next value of the global, strictly increasing sequence used to order scans and observations.</summary>
    public long NextSeq() => Db.Tx(() =>
    {
        var next = (Db.Scalar<long?>("SELECT CAST(value AS INTEGER) FROM meta WHERE key='seq'") ?? 0) + 1;
        SetMeta("seq", next.ToString());
        return next;
    });

    public void Dispose() => Db.Dispose();

    // ---- meta / settings -------------------------------------------------------------------

    public string? GetMeta(string key) => Db.Scalar<string>("SELECT value FROM meta WHERE key=?", key);
    public void SetMeta(string key, string value) => Db.Exec("INSERT INTO meta(key,value) VALUES(?,?) ON CONFLICT(key) DO UPDATE SET value=excluded.value", key, value);

    public T GetMeta<T>(string key) where T : new() => GetMeta(key) is { } s ? JsonSerializer.Deserialize<T>(s, Json) ?? new T() : new T();
    public void SetMeta<T>(string key, T value) => SetMeta(key, JsonSerializer.Serialize(value, Json));

    // Settings and replication sets are read for every operation. They are immutable records, so the parsed value
    // is kept and reused for as long as the stored text is the same; a change by anyone is seen at once.
    private sealed record Parsed<T>(string Raw, T Value);
    private Parsed<EngineSettings>? _settings;
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, ReplicationSet> _sets = new();

    public EngineSettings Settings
    {
        get
        {
            var raw = GetMeta("settings");
            if (raw == null) return new EngineSettings();
            var kept = _settings;
            if (kept != null && kept.Raw == raw) return kept.Value;
            var value = JsonSerializer.Deserialize<EngineSettings>(raw, Json) ?? new EngineSettings();
            _settings = new Parsed<EngineSettings>(raw, value);
            return value;
        }
        set => SetMeta("settings", value);
    }

    private ReplicationSet ParseSet(string raw)
    {
        if (_sets.TryGetValue(raw, out var kept)) return kept;
        if (_sets.Count > 512) _sets.Clear();   // every saved revision is a new text; old ones are of no further use
        return _sets[raw] = JsonSerializer.Deserialize<ReplicationSet>(raw, Json)!;
    }
    public JobDetails Job { get => GetMeta<JobDetails>("job"); set => SetMeta("job", value); }
    public bool GlobalPause { get => GetMeta("paused") == "1"; set => SetMeta("paused", value ? "1" : "0"); }

    // ---- configuration ---------------------------------------------------------------------

    public List<SourceAccount> SourceAccounts() => Db.Query("SELECT json FROM source_account ORDER BY id", r => JsonSerializer.Deserialize<SourceAccount>(r.S(0), Json)!);
    public SourceAccount? SourceAccount(string id) => Db.QueryOne("SELECT json FROM source_account WHERE id=?", r => JsonSerializer.Deserialize<SourceAccount>(r.S(0), Json)!, id);
    public void Save(SourceAccount a) => Db.Exec("INSERT INTO source_account(id,json) VALUES(?,?) ON CONFLICT(id) DO UPDATE SET json=excluded.json", a.Id, JsonSerializer.Serialize(a, Json));

    public List<TargetMailbox> TargetMailboxes() => Db.Query("SELECT json FROM target_mailbox ORDER BY id", r => JsonSerializer.Deserialize<TargetMailbox>(r.S(0), Json)!);
    public TargetMailbox? TargetMailbox(string id) => Db.QueryOne("SELECT json FROM target_mailbox WHERE id=?", r => JsonSerializer.Deserialize<TargetMailbox>(r.S(0), Json)!, id);
    public void Save(TargetMailbox m) => Db.Exec("INSERT INTO target_mailbox(id,json) VALUES(?,?) ON CONFLICT(id) DO UPDATE SET json=excluded.json", m.Id, JsonSerializer.Serialize(m, Json));

    public List<ReplicationSet> Sets() => Db.Query("SELECT json FROM replication_set ORDER BY id", r => ParseSet(r.S(0)));
    public ReplicationSet? Set(string id) => Db.QueryOne("SELECT json FROM replication_set WHERE id=?", r => ParseSet(r.S(0)), id);
    public void Save(ReplicationSet s) => Db.Exec("INSERT INTO replication_set(id,json) VALUES(?,?) ON CONFLICT(id) DO UPDATE SET json=excluded.json", s.Id, JsonSerializer.Serialize(s, Json));

    public List<Mapping> Mappings() => Db.Query("SELECT json FROM mapping ORDER BY id", r => JsonSerializer.Deserialize<Mapping>(r.S(0), Json)!);
    public Mapping? Mapping(string id) => Db.QueryOne("SELECT json FROM mapping WHERE id=?", r => JsonSerializer.Deserialize<Mapping>(r.S(0), Json)!, id);
    public DateTimeOffset? MappingBaseline(string id) => Database.Date(Db.Scalar<long?>("SELECT baseline_at FROM mapping WHERE id=?", id));
    /// <summary>When every folder of a mapping that does not monitor had been inventoried: the moment its bounded snapshot was closed.</summary>
    public DateTimeOffset? MappingSnapshot(string id) => Database.Date(Db.Scalar<long?>("SELECT snapshot_at FROM mapping WHERE id=?", id));
    /// <summary>When everything in the snapshot of a mapping that does not monitor had a destination copy or a recorded outcome.</summary>
    public DateTimeOffset? MappingCompleted(string id) => Database.Date(Db.Scalar<long?>("SELECT completed_at FROM mapping WHERE id=?", id));

    /// <summary>
    /// Replace the mappings of a set and bump its revision. A mapping edit is configuration only:
    /// it never touches tracked items, bindings or mailbox content. Queued operations planned under
    /// the old revision are re-validated (and cancelled if stale) before they write.
    /// </summary>
    public ReplicationSet SaveSetWithMappings(ReplicationSet set, IReadOnlyList<Mapping> mappings, string reason, string actor)
    {
        return Db.Tx(() =>
        {
            var existing = Set(set.Id);
            var revision = (existing?.Revision ?? 0) + 1;
            var saved = set with { Revision = revision };
            Save(saved);
            var keep = mappings.Select(m => m.Id).ToHashSet();
            foreach (var old in Mappings().Where(m => m.SetId == set.Id && !keep.Contains(m.Id)))
                Db.Exec("DELETE FROM mapping WHERE id=?", old.Id);
            foreach (var m in mappings)
                Db.Exec("INSERT INTO mapping(id,set_id,json) VALUES(?,?,?) ON CONFLICT(id) DO UPDATE SET json=excluded.json, set_id=excluded.set_id", m.Id, set.Id, JsonSerializer.Serialize(m with { SetId = set.Id }, Json));
            Db.Exec("INSERT INTO mapping_revision(set_id,revision,at,json,reason) VALUES(?,?,?,?,?)", set.Id, revision, Now,
                JsonSerializer.Serialize(new { set = saved, mappings }, Json), reason);
            // Saving the mapping is how an engineer fixes "folder missing" (new target, automatic creation on):
            // operations blocked for such a cause get another look. They block again if nothing changed.
            ReleaseFixableBlocks(set.Id, reason: "mapping saved; checking whether the cause has been fixed");
            Audit(actor, "mapping.save", $"set={set.Id} revision={revision} mappings={mappings.Count} reason={reason}");
            return saved;
        });
    }

    /// <summary>Removing configuration never deletes mailbox content; local tracking rows are kept for evidence unless purged explicitly.</summary>
    public void DeleteSet(string id, string actor) => Db.Tx(() =>
    {
        Db.Exec("UPDATE operation SET state=?, updated=?, reason='replication set removed' WHERE set_id=? AND state IN (0,2,4,5)", OperationState.Cancelled, Now, id);
        Db.Exec("DELETE FROM replication_set WHERE id=?", id);
        Audit(actor, "set.delete", id);
    });

    public void DeleteSourceAccount(string id, string actor) => Db.Tx(() => { Db.Exec("DELETE FROM source_account WHERE id=?", id); Audit(actor, "source.delete", id); });
    public void DeleteTargetMailbox(string id, string actor) => Db.Tx(() => { Db.Exec("DELETE FROM target_mailbox WHERE id=?", id); Audit(actor, "target.delete", id); });

    public void SetSourceStatus(string id, string state, string? error) =>
        Db.Exec("UPDATE source_account SET state=?, last_error=?, last_success=CASE WHEN ? IS NULL THEN ? ELSE last_success END WHERE id=?", state, error, error, Now, id);
    public void SetTargetStatus(string id, string state, string? error, string? caps = null) =>
        Db.Exec("UPDATE target_mailbox SET state=?, last_error=?, last_success=CASE WHEN ? IS NULL THEN ? ELSE last_success END, caps=IFNULL(?,caps) WHERE id=?", state, error, error, Now, caps, id);
    public AccountStatus SourceStatus(string id) => Db.QueryOne("SELECT state,last_success,last_error FROM source_account WHERE id=?", r => new AccountStatus(r.S(0), r.D(1), r.SN(2)), id) ?? new("unknown", null, null);
    public AccountStatus TargetStatus(string id) => Db.QueryOne("SELECT state,last_success,last_error FROM target_mailbox WHERE id=?", r => new AccountStatus(r.S(0), r.D(1), r.SN(2)), id) ?? new("unknown", null, null);
    public string? TargetCaps(string id) => Db.Scalar<string>("SELECT caps FROM target_mailbox WHERE id=?", id);

    // ---- folders ---------------------------------------------------------------------------

    private const string FolderCols = "id,account_id,provider_id,path,special,selectable,present,epoch,status_token,last_scan_started,last_complete_started,last_complete_finished,last_error,item_count,note,first_seen,hint,start_seq,finish_seq,last_listed,incomplete_since";
    private static FolderRow MapFolder(Row r) => new(r.L(0), r.S(1), r.S(2), r.S(3), r.E<SpecialFolder>(4), r.B(5), r.B(6), r.SN(7), r.SN(8), r.D(9), r.D(10), r.D(11), r.SN(12), r.LN(13), r.SN(14), r.D(15)!.Value, r.B(16), r.L(17), r.L(18), r.D(19), r.D(20));

    public List<FolderRow> Folders(string? accountId = null) => accountId == null
        ? Db.Query($"SELECT {FolderCols} FROM source_folder ORDER BY account_id, path COLLATE NOCASE", MapFolder)
        : Db.Query($"SELECT {FolderCols} FROM source_folder WHERE account_id=? ORDER BY path COLLATE NOCASE", MapFolder, accountId);
    public FolderRow? Folder(long id) => Db.QueryOne($"SELECT {FolderCols} FROM source_folder WHERE id=?", MapFolder, id);
    public FolderRow? Folder(string accountId, string providerId) => Db.QueryOne($"SELECT {FolderCols} FROM source_folder WHERE account_id=? AND provider_id=?", MapFolder, accountId, providerId);

    /// <summary>Merge a discovery result into the catalogue. Returns (new, renamed, missing) folders.</summary>
    public (List<FolderRow> Added, List<(FolderRow Before, string NewPath)> Renamed, List<FolderRow> Missing) UpsertFolders(string accountId, IReadOnlyList<SourceFolderInfo> discovered)
    {
        return Db.Tx(() =>
        {
            var existing = Folders(accountId).ToDictionary(f => f.ProviderId);
            var added = new List<FolderRow>();
            var renamed = new List<(FolderRow, string)>();
            var seen = new HashSet<string>();
            foreach (var d in discovered)
            {
                seen.Add(d.FolderId);
                if (existing.TryGetValue(d.FolderId, out var e))
                {
                    if (!string.Equals(e.Path, d.Path, StringComparison.Ordinal)) renamed.Add((e, d.Path));
                    Db.Exec("UPDATE source_folder SET path=?, special=?, selectable=?, present=1, note=?, item_count=IFNULL(?,item_count) WHERE id=?", d.Path, d.Special, d.Selectable, d.Note, d.ItemCountHint, e.Id);
                }
                else
                {
                    var id = Db.Insert("INSERT INTO source_folder(account_id,provider_id,path,special,selectable,note,item_count,first_seen,hint) VALUES(?,?,?,?,?,?,?,?,1)", accountId, d.FolderId, d.Path, d.Special, d.Selectable, d.Note, d.ItemCountHint, Now);
                    added.Add(Folder(id)!);
                }
            }
            var missing = existing.Values.Where(e => e.Present && !seen.Contains(e.ProviderId)).ToList();
            foreach (var m in missing) Db.Exec("UPDATE source_folder SET present=0 WHERE id=?", m.Id);
            return (added, renamed, missing);
        });
    }

    // ---- tracked items -----------------------------------------------------------------------

    public const string ItemCols = "id,set_id,folder_id,item_id,corr_key,corr_strong,header_fp,content_fp,message_id,size,received,header_date,flags,body_available,state,classified,disposition,lane,decision,reason,observed_at,first_gen,last_gen,vanished_at,subject,observed_seq,move_pending,departure_cause";
    /// <summary><see cref="ItemCols"/> qualified with a table alias, for joins.</summary>
    public static string ItemColsOf(string alias) => string.Join(",", ItemCols.Split(',').Select(c => alias + "." + c));
    public static ItemRow MapItem(Row r) => new(r.L(0), r.S(1), r.L(2), r.S(3), r.S(4), r.B(5), r.SN(6), r.SN(7), r.SN(8), r.L(9), r.D(10), r.D(11), (MailFlags)r.I(12), r.B(13),
        r.E<ItemState>(14), r.B(15), r.E<Disposition>(16), r.E<Lane>(17), r.SN(18), r.SN(19), r.D(20)!.Value, r.L(21), r.L(22), r.D(23), r.SN(24), r.L(25), r.L(26), r.E<DepartureCause>(27));

    public ItemRow? Item(long id) => Db.QueryOne($"SELECT {ItemCols} FROM tracked_item WHERE id=?", MapItem, id);

    // ---- bindings ----------------------------------------------------------------------------

    public const string BindingCols = "id,tracked_item_id,set_id,mapping_id,mailbox_id,path,uidvalidity,uid,ownership,state,verification,header_fp,content_fp,size,created_at,note";
    public static BindingRow MapBinding(Row r) => new(r.L(0), r.LN(1), r.S(2), r.SN(3), r.S(4), r.S(5), (uint)r.L(6), (uint)r.L(7), r.E<Ownership>(8), r.E<BindingState>(9),
        r.E<VerificationLevel>(10), r.SN(11), r.SN(12), r.LN(13), r.D(14)!.Value, r.SN(15));

    public BindingRow? BindingForItem(long itemId) => Db.QueryOne($"SELECT {BindingCols} FROM binding WHERE tracked_item_id=?", MapBinding, itemId);
    public BindingRow? Binding(long id) => Db.QueryOne($"SELECT {BindingCols} FROM binding WHERE id=?", MapBinding, id);

    public void AddEvidence(long bindingId, string kind, string detail) =>
        Db.Exec("INSERT INTO evidence(binding_id,at,kind,detail) VALUES(?,?,?,?)", bindingId, Now, kind, detail);

    // ---- operations --------------------------------------------------------------------------

    public const string OpCols = "id,kind,set_id,tracked_item_id,binding_id,mailbox_id,lane,priority,state,attempts,next_attempt,created,updated,revision,from_path,to_path,journal,error_class,error,reason,approval_id,size,account_id,mapping_priority";
    public static OperationRow MapOp(Row r) => new(r.L(0), r.E<OperationKind>(1), r.S(2), r.L(3), r.LN(4), r.S(5), r.E<Lane>(6), r.L(7), r.E<OperationState>(8), r.I(9),
        r.D(10)!.Value, r.D(11)!.Value, r.D(12)!.Value, r.I(13), r.SN(14), r.SN(15), r.SN(16), r.SN(17), r.SN(18), r.SN(19), r.LN(20), r.LN(21), r.SN(22), r.I(23));

    public OperationRow? Operation(long id) => Db.QueryOne($"SELECT {OpCols} FROM operation WHERE id=?", MapOp, id);

    /// <summary>Reason recorded when a person cancels a queued operation. An upload cancelled this way is never planned again by itself.</summary>
    public const string CancelledByEngineer = "cancelled by the engineer";
    /// <summary>Reason recorded when a person dismisses a held operation and keeps the destination as it is.</summary>
    public const string KeptByEngineer = "engineer decision: destination left as it is";
    /// <summary>Reason recorded when a person rejects an approval batch.</summary>
    public const string RejectedByEngineer = "rejected by engineer";

    /// <summary>
    /// Reason recorded when a proposed deletion is withdrawn because the evidence it rested on is no longer enough
    /// (an upgrade to stricter rules, or the look outside the selection was never made). The item may be proposed
    /// again once the current rules are met. The same text is written by schema migration 6.
    /// </summary>
    public const string WithdrawnForReassessment = "withdrawn: the evidence is assessed again under the current rules";

    /// <summary>True when the reason of a cancelled operation records a person's decision rather than an engine re-plan.</summary>
    public static bool IsEngineerDecision(string? reason) => reason is CancelledByEngineer or KeptByEngineer or RejectedByEngineer;

    /// <summary>
    /// Queue an operation unless a live one of the same kind already exists for the lineage. Returns its id or null.
    /// <paramref name="mappingPriority"/> is the priority of the mapping it was planned under (higher goes first).
    /// </summary>
    public long? Enqueue(OperationKind kind, ItemRow item, string mailboxId, Lane lane, int revision, string? fromPath, string? toPath, string reason, long? bindingId = null,
        OperationState state = OperationState.Planned, long? approvalId = null, int mappingPriority = 0)
    {
        var active = Db.Scalar<long?>("SELECT id FROM operation WHERE tracked_item_id=? AND kind=? AND state IN (0,1,2,4,5)", item.Id, kind);
        if (active != null) return null;
        // Newest mail first inside a lane: priority is the negated received time.
        var priority = -(item.Received ?? item.ObservedAt).ToUnixTimeSeconds();
        var accountId = Db.Scalar<string>("SELECT account_id FROM source_folder WHERE id=?", item.FolderId);
        return Db.Insert("INSERT INTO operation(kind,set_id,tracked_item_id,binding_id,mailbox_id,lane,priority,state,created,updated,revision,from_path,to_path,reason,approval_id,size,account_id,mapping_priority) VALUES(?,?,?,?,?,?,?,?,?,?,?,?,?,?,?,?,?,?)",
            kind, item.SetId, item.Id, bindingId, mailboxId, lane, priority, state, Now, Now, revision, fromPath, toPath, reason, approvalId, item.Size, accountId, mappingPriority);
    }

    /// <summary>
    /// Change the state of an operation. A finished operation (verified or cancelled) is never brought back by
    /// this: a failure handler that runs after someone cancelled the operation must not revive it.
    /// </summary>
    public bool SetOpState(long id, OperationState state, string? reason = null, string? errorClass = null, string? error = null, DateTimeOffset? nextAttempt = null)
    {
        return Db.Exec("UPDATE operation SET state=?, updated=?, reason=IFNULL(?,reason), error_class=?, error=?, next_attempt=IFNULL(?,next_attempt) WHERE id=? AND state NOT IN (3,7)",
            state, Now, reason, errorClass, error, nextAttempt, id) > 0;
    }

    /// <summary>
    /// Put an operation aside until <paramref name="until"/> without using its retry budget. An uncertain
    /// operation stays uncertain; a finished one is left alone.
    /// </summary>
    public bool DeferOp(long id, string reason, DateTimeOffset until) =>
        Db.Exec("UPDATE operation SET state=CASE WHEN state=2 THEN 2 ELSE 4 END, updated=?, reason=?, error_class=NULL, error=NULL, next_attempt=? WHERE id=? AND state IN (0,2,4)",
            Now, reason, until, id) > 0;

    /// <summary>
    /// Release operations that were blocked by something outside MailBridge (<see cref="ErrorClass.Fixable"/>):
    /// they are planned again and re-check their cause when they run. Operations waiting for an approval or a
    /// review decision are not touched. Returns the number released.
    /// </summary>
    public int ReleaseFixableBlocks(string? setId = null, IReadOnlyCollection<long>? operationIds = null, string reason = "released to check whether the cause has been fixed")
    {
        var classes = string.Join(",", ErrorClass.Fixable.Select(c => "'" + c + "'"));
        // An operation of an approved batch can be blocked by a fixable cause too; one whose batch is still pending never is released here.
        var sql = $"UPDATE operation SET state=?, attempts=0, next_attempt=0, updated=?, reason=? WHERE state=5 AND error_class IN ({classes}) AND (approval_id IS NULL OR approval_id NOT IN (SELECT id FROM approval WHERE status='pending'))";
        if (operationIds == null)
            return setId == null ? Db.Exec(sql, OperationState.Planned, Now, reason) : Db.Exec(sql + " AND set_id=?", OperationState.Planned, Now, reason, setId);
        var n = 0;
        foreach (var id in operationIds) n += Db.Exec(sql + " AND id=?", OperationState.Planned, Now, reason, id);
        return n;
    }

    public long BeginAttempt(long opId, string journal)
    {
        return Db.Tx(() =>
        {
            Db.Exec("UPDATE operation SET state=?, attempts=attempts+1, updated=?, journal=? WHERE id=?", OperationState.InFlight, Now, journal, opId);
            return Db.Insert("INSERT INTO attempt(operation_id,started) VALUES(?,?)", opId, Now);
        });
    }

    public void EndAttempt(long attemptId, string outcome, string? detail) =>
        Db.Exec("UPDATE attempt SET finished=?, outcome=?, detail=? WHERE id=?", Now, outcome, detail, attemptId);

    // ---- conflicts, issues, activity, audit -------------------------------------------------------

    private const string ConflictCols = "id,kind,set_id,tracked_item_id,binding_id,operation_id,status,created,resolved,summary,detail,resolution,reason";
    private static ConflictRow MapConflict(Row r) => new(r.L(0), r.E<ConflictKind>(1), r.SN(2), r.LN(3), r.LN(4), r.LN(5), r.E<ConflictStatus>(6), r.D(7)!.Value, r.D(8), r.S(9), r.SN(10), r.SN(11), r.SN(12));

    public long AddConflict(ConflictKind kind, string? setId, long? itemId, long? bindingId, long? opId, string summary, object? detail = null)
    {
        var open = Db.Scalar<long?>("SELECT id FROM conflict WHERE kind=? AND status=0 AND IFNULL(tracked_item_id,0)=? AND IFNULL(binding_id,0)=? AND IFNULL(operation_id,0)=?", kind, itemId ?? 0, bindingId ?? 0, opId ?? 0);
        if (open != null) return open.Value;
        return Db.Insert("INSERT INTO conflict(kind,set_id,tracked_item_id,binding_id,operation_id,created,summary,detail) VALUES(?,?,?,?,?,?,?,?)",
            kind, setId, itemId, bindingId, opId, Now, summary, detail == null ? null : JsonSerializer.Serialize(detail, Json));
    }

    public List<ConflictRow> Conflicts(bool openOnly = true, int limit = 1000) =>
        Db.Query($"SELECT {ConflictCols} FROM conflict {(openOnly ? "WHERE status=0" : "")} ORDER BY id DESC LIMIT ?", MapConflict, limit);
    public ConflictRow? Conflict(long id) => Db.QueryOne($"SELECT {ConflictCols} FROM conflict WHERE id=?", MapConflict, id);
    public void CloseConflict(long id, ConflictStatus status, string resolution, string reason, string actor) => Db.Tx(() =>
    {
        Db.Exec("UPDATE conflict SET status=?, resolved=?, resolution=?, reason=? WHERE id=?", status, Now, resolution, reason, id);
        Audit(actor, "conflict." + status.ToString().ToLowerInvariant(), $"id={id} resolution={resolution} reason={reason}");
    });

    private const string IssueCols = "id,at,last_at,severity,code,scope,message,remediation,tracked_item_id,operation_id,occurrences,acknowledged,ack_reason,resolved";
    private static IssueRow MapIssue(Row r) => new(r.L(0), r.D(1)!.Value, r.D(2)!.Value, r.E<IssueSeverity>(3), r.S(4), r.S(5), r.S(6), r.SN(7), r.LN(8), r.LN(9), r.I(10), r.B(11), r.SN(12), r.B(13));

    /// <summary>Record an issue; repeated occurrences of the same open cause increment a counter instead of adding rows.</summary>
    public void RaiseIssue(IssueSeverity severity, string code, string scope, string message, string? remediation = null, long? itemId = null, long? opId = null)
    {
        Db.Exec("""
            INSERT INTO issue(at,last_at,severity,code,scope,message,remediation,tracked_item_id,operation_id) VALUES(?,?,?,?,?,?,?,?,?)
            ON CONFLICT(code, scope, IFNULL(tracked_item_id,0)) WHERE resolved = 0
            DO UPDATE SET last_at=excluded.last_at, occurrences=occurrences+1, message=excluded.message, severity=excluded.severity
            """, Now, Now, severity, code, scope, message, remediation, itemId, opId);
    }

    /// <summary>Mark open issues of a cause as resolved because the condition cleared by itself (e.g. auth restored).</summary>
    public void ResolveIssues(string code, string scope) => Db.Exec("UPDATE issue SET resolved=1 WHERE code=? AND scope=? AND resolved=0", code, scope);

    public List<IssueRow> Issues(bool openOnly = true, int limit = 1000) =>
        Db.Query($"SELECT {IssueCols} FROM issue {(openOnly ? "WHERE resolved=0" : "")} ORDER BY last_at DESC LIMIT ?", MapIssue, limit);

    /// <summary>Acknowledging records that a person accepted the exception. It never counts as success.</summary>
    public void AcknowledgeIssue(long id, string reason, string actor) => Db.Tx(() =>
    {
        Db.Exec("UPDATE issue SET acknowledged=1, ack_reason=?, ack_at=? WHERE id=?", reason, Now, id);
        Audit(actor, "issue.acknowledge", $"id={id} reason={reason}");
    });

    public void Activity(string? account, string? folder, string action, string outcome, long? durationMs = null, long? size = null, string? subject = null, string? detail = null) =>
        Db.Exec("INSERT INTO activity(at,account,folder,action,outcome,duration_ms,size,subject,detail) VALUES(?,?,?,?,?,?,?,?,?)", Now, account, folder, action, outcome, durationMs, size, subject, detail);

    public List<ActivityRow> Activities(int limit = 500, DateTimeOffset? since = null, string? account = null, string? action = null, string? outcome = null) =>
        Db.Query("""
            SELECT id,at,account,folder,action,outcome,duration_ms,size,subject,detail FROM activity
            WHERE at>=? AND (? IS NULL OR account=?) AND (? IS NULL OR action=?) AND (? IS NULL OR outcome=?)
            ORDER BY id DESC LIMIT ?
            """, r => new ActivityRow(r.L(0), r.D(1)!.Value, r.SN(2), r.SN(3), r.S(4), r.S(5), r.LN(6), r.LN(7), r.SN(8), r.SN(9)),
            since?.ToUnixTimeMilliseconds() ?? 0, account, account, action, action, outcome, outcome, limit);

    public void Audit(string actor, string action, string? detail) =>
        Db.Exec("INSERT INTO audit(at,actor,action,detail) VALUES(?,?,?,?)", Now, actor, action, detail);

    public void PruneActivity(int retentionDays) =>
        Db.Exec("DELETE FROM activity WHERE at<?", Time.GetUtcNow().AddDays(-Math.Max(1, retentionDays)).ToUnixTimeMilliseconds());
}
