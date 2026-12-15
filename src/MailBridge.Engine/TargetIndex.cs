using MailBridge.Core;
using MailBridge.Storage;

namespace MailBridge.Engine;

public sealed record IndexedFolder(long RowId, string Path, uint UidValidity, uint NextUid);

/// <summary>
/// Local index of header metadata for every mapped destination folder (ours and pre-existing mail alike).
/// It is what lets the engine recognise existing matches, identify its own writes when the server returns
/// no UID, and notice when someone reorganised the destination.
/// </summary>
public sealed class TargetIndex(EngineContext ctx)
{
    private Store Store => ctx.Store;
    private Database Db => ctx.Store.Db;

    /// <summary>Bring the index of one folder up to date. Returns null when the folder does not exist and may not be created.</summary>
    /// <param name="inspect">
    /// Read the end of the folder whatever the server's counters say. For working out what a write did: that
    /// answer must come from what is in the folder, never from a counter that might not have caught up yet.
    /// </param>
    public async Task<IndexedFolder?> SyncAsync(IDestinationMailbox conn, string mailboxId, string path, bool create, CancellationToken ct, bool inspect = false)
    {
        var state = create ? await conn.EnsureFolderAsync(path, ct) : await conn.GetFolderAsync(path, ct);
        if (state == null) return null;
        var row = Db.QueryOne("SELECT id,uidvalidity,indexed_through FROM target_folder WHERE mailbox_id=? AND path=?", r => new long[] { r.L(0), r.L(1), r.L(2) }, mailboxId, path);
        long rowId, through;
        var reset = false;
        if (row == null)
        {
            rowId = Db.Insert("INSERT INTO target_folder(mailbox_id,path,uidvalidity,created_by_us) VALUES(?,?,?,?)", mailboxId, path, (long)state.UidValidity, state.CreatedNow);
            through = 0;
            if (state.CreatedNow) Store.Activity(null, path, "folder-created", "done", detail: $"mailbox {mailboxId}");
        }
        else
        {
            rowId = row[0]; through = row[2];
            if (row[1] != state.UidValidity)
            {
                // Every destination identifier in this folder is void.
                Db.Tx(() =>
                {
                    Db.Exec("DELETE FROM target_index WHERE folder_id=?", rowId);
                    Db.Exec("UPDATE target_folder SET uidvalidity=?, indexed_through=0 WHERE id=?", (long)state.UidValidity, rowId);
                });
                through = 0;
                reset = row[1] != 0;
            }
        }

        // The folder is looked at before every write, and a bulk upload writes into the same folder thousands of
        // times in a row. When the next identifier the server will give out is the one the index expects, nothing
        // has arrived since the index was brought up to date and there is nothing to read: the look costs the one
        // STATUS made above. Only when the server is ahead of the index (someone else put mail there, or this is
        // the first look) is the folder opened and its tail read. An inspection after a write of unknown outcome
        // always reads it.
        IReadOnlyList<DestItemMeta> fresh = !inspect && state.UidNext > 0 && state.UidNext - 1 <= through
            ? []
            : await conn.FetchIndexAsync(path, (uint)(through + 1), ct);
        var max = through;
        if (fresh.Count > 0)
        {
            Db.Tx(() =>
            {
                foreach (var m in fresh)
                {
                    Db.Exec("INSERT OR REPLACE INTO target_index(folder_id,uid,header_fp,message_id,size,internal_date) VALUES(?,?,?,?,?,?)", rowId, (long)m.Uid, m.HeaderFingerprint, m.MessageId, m.Size, m.InternalDate);
                    if (m.Uid > max) max = m.Uid;
                }
            });
        }
        if (state.UidNext > 0 && state.UidNext - 1 > max) max = state.UidNext - 1;
        // Written only when the index moved on: a folder that is merely looked at again costs no disk write.
        if (max != through || row == null) Db.Exec("UPDATE target_folder SET indexed_through=?, indexed_at=? WHERE id=?", max, Store.Now, rowId);
        if (reset) RebindAfterReset(mailboxId, path, rowId, state.UidValidity);
        return new IndexedFolder(rowId, path, state.UidValidity, (uint)(max + 1));
    }

    /// <summary>
    /// UIDVALIDITY changed: re-locate our bindings by fingerprint where exactly one unclaimed candidate exists,
    /// but downgrade them to Unknown ownership. Content alone never proves that a message is ours.
    /// </summary>
    private void RebindAfterReset(string mailboxId, string path, long folderRowId, uint newValidity)
    {
        var bindings = Db.Query($"SELECT {Store.BindingCols} FROM binding WHERE mailbox_id=? AND path=? AND uidvalidity<>? AND state IN (0,1)", Store.MapBinding, mailboxId, path, (long)newValidity);
        if (bindings.Count == 0) return;
        int relocated = 0, lost = 0;
        Db.Tx(() =>
        {
            foreach (var b in bindings)
            {
                var candidates = b.HeaderFp == null ? [] : Unclaimed(mailboxId, path, folderRowId, newValidity, b.HeaderFp, 0);
                if (candidates.Count == 1)
                {
                    Db.Exec("UPDATE binding SET uidvalidity=?, uid=?, ownership=?, verification=? WHERE id=?", (long)newValidity, (long)candidates[0], Ownership.Unknown, VerificationLevel.None, b.Id);
                    Store.AddEvidence(b.Id, "uidvalidity-reset", $"destination identifiers were reset; re-located by header fingerprint at UID {candidates[0]}; ownership downgraded to unknown");
                    relocated++;
                }
                else
                {
                    Db.Exec("UPDATE binding SET state=?, ownership=? WHERE id=?", BindingState.Missing, Ownership.Unknown, b.Id);
                    Store.AddEvidence(b.Id, "uidvalidity-reset", $"destination identifiers were reset; {candidates.Count} candidate(s) found, not re-located");
                    lost++;
                }
            }
        });
        Store.RaiseIssue(IssueSeverity.Warning, "target-uidvalidity", $"{mailboxId}:{path}",
            $"Microsoft 365 reset the identifiers of folder '{path}'. {relocated} migrated item(s) were re-located and {lost} could not be. They are now treated as not owned: MailBridge will no longer move them.",
            "No action is needed for the mail itself. Run a verification to confirm coverage.");
    }

    /// <summary>UIDs in the folder with this header fingerprint that no binding claims, at or above a minimum UID.</summary>
    public List<uint> Unclaimed(string mailboxId, string path, long folderRowId, uint uidValidity, string headerFp, uint minUid) =>
        Db.Query("""
            SELECT t.uid FROM target_index t WHERE t.folder_id=? AND t.header_fp=? AND t.uid>=?
              AND NOT EXISTS (SELECT 1 FROM binding b WHERE b.mailbox_id=? AND b.path=? AND b.uidvalidity=? AND b.uid=t.uid AND b.state IN (0,1,2))
            ORDER BY t.uid
            """, r => (uint)r.L(0), folderRowId, headerFp, (long)minUid, mailboxId, path, (long)uidValidity);

    /// <summary>As <see cref="Unclaimed"/>, with the size and internal date the server reported for each message.</summary>
    public List<(uint Uid, long Size, DateTimeOffset? InternalDate)> UnclaimedDetails(string mailboxId, string path, long folderRowId, uint uidValidity, string headerFp, uint minUid) =>
        Db.Query("""
            SELECT t.uid, IFNULL(t.size,-1), t.internal_date FROM target_index t WHERE t.folder_id=? AND t.header_fp=? AND t.uid>=?
              AND NOT EXISTS (SELECT 1 FROM binding b WHERE b.mailbox_id=? AND b.path=? AND b.uidvalidity=? AND b.uid=t.uid AND b.state IN (0,1,2))
            ORDER BY t.uid
            """, r => ((uint)r.L(0), r.L(1), r.D(2)), folderRowId, headerFp, (long)minUid, mailboxId, path, (long)uidValidity);

    public void Put(long folderRowId, uint uid, string headerFp, string? messageId, long size, DateTimeOffset? internalDate) =>
        Db.Exec("INSERT OR REPLACE INTO target_index(folder_id,uid,header_fp,message_id,size,internal_date) VALUES(?,?,?,?,?,?)", folderRowId, (long)uid, headerFp, messageId, size, internalDate);

    /// <summary>
    /// Record that the folder is indexed through <paramref name="uid"/>, the message MailBridge just appended
    /// and put in the index itself. Only when nothing lies in between: the folder must have been indexed through
    /// the UID before it, otherwise mail delivered by someone else in the gap would never be read into the index.
    /// </summary>
    public void Advance(long folderRowId, uint uid) =>
        Db.Exec("UPDATE target_folder SET indexed_through=?, indexed_at=? WHERE id=? AND indexed_through=?", (long)uid, Store.Now, folderRowId, (long)uid - 1);

    public void Remove(long folderRowId, uint uid) => Db.Exec("DELETE FROM target_index WHERE folder_id=? AND uid=?", folderRowId, (long)uid);
}
