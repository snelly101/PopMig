namespace MailBridge.Core.Correlation;

/// <summary>One tracked occurrence as the correlator sees it. All members of a group share a correlation key and a replication set.</summary>
public sealed record CorrItem
{
    public required long Id { get; init; }
    public required long FolderId { get; init; }
    /// <summary>Destination folder the occurrence's folder currently resolves to (mailbox|path), or null if unmapped.</summary>
    public string? TargetKey { get; init; }
    public required ItemState State { get; init; }
    /// <summary>False while the occurrence is a newly observed addition awaiting classification.</summary>
    public required bool Classified { get; init; }
    /// <summary>The occurrence has an active destination message that MailBridge created.</summary>
    public bool OwnedBinding { get; init; }
    public string? ContentFingerprint { get; init; }
    /// <summary>
    /// For a Present, classified peer: true when a complete scan of its folder that began after every
    /// candidate of the group was observed still saw it (or the same listing contained both).
    /// </summary>
    public bool FreshlyConfirmed { get; init; }
    /// <summary>
    /// For a Present, classified peer whose folder cannot be read again (its mapping was removed or is paused,
    /// its account is disabled) once the settlement window has passed: whether it is still there is unknown and
    /// will stay unknown. Such a peer never holds a candidate back and is never the origin of a move.
    /// </summary>
    public bool LocationUnknown { get; init; }
    /// <summary>
    /// An upload of this occurrence has been sent, or may have been sent, and its outcome is not settled
    /// (in flight, uncertain, or frozen for review). Whether a destination copy exists is therefore unknown.
    /// </summary>
    public bool UploadUnsettled { get; init; }
}

public sealed record CorrOutcome(long CandidateId, Decision Decision, long? MovedFromId, string Reason);

public sealed record CorrResult
{
    public List<CorrOutcome> Outcomes { get; } = [];
    /// <summary>Folders whose current state must be re-read before the group can be decided.</summary>
    public HashSet<long> FoldersNeedingScan { get; } = [];
    /// <summary>Candidates whose decoded content fingerprint is needed because the key alone is weak.</summary>
    public HashSet<long> NeedContentFingerprint { get; } = [];
    /// <summary>Vanished occurrences that never reached the destination and are superseded by a candidate.</summary>
    public List<long> Superseded { get; } = [];
}

/// <summary>
/// Decides, for the newly observed occurrences of one correlation group, whether each is a new message,
/// a copy of something still present, or the new location of something that vanished elsewhere (a move).
/// Pure logic: no I/O, no clock. The caller guarantees the group is complete for the replication set.
/// </summary>
public static class Correlator
{
    /// <summary>Reason recorded when a candidate is migrated on its own because its only known twin is in a folder that is not read any more.</summary>
    public const string UnknownPeer = "An earlier occurrence of this message is in a folder that is not read any more (its mapping was removed or is paused, or its account is disabled). Whether it is still there is unknown, so no move is inferred and this occurrence is migrated on its own.";

    public static CorrResult Decide(IReadOnlyList<CorrItem> group, bool keyIsStrong)
    {
        var result = new CorrResult();
        var candidates = group.Where(i => !i.Classified && i.State == ItemState.Present).OrderBy(i => i.Id).ToList();
        if (candidates.Count == 0) return result;
        var peers = group.Where(i => i.Classified).ToList();

        if (peers.Count == 0)
        {
            foreach (var c in candidates) result.Outcomes.Add(new(c.Id, Decision.New, null, "No other occurrence of this message is known."));
            return result;
        }

        // A peer believed to be present proves nothing until its folder has been read again after the
        // candidate appeared: the candidate may be that very message, moved since the last scan.
        // A peer whose folder cannot be read again is the exception: waiting for a scan that will never come
        // would hold the candidate for ever. What became of that peer is unknown, so nothing is inferred from it.
        var stale = peers.Where(p => p.State == ItemState.Present && !p.FreshlyConfirmed && !p.LocationUnknown).ToList();
        if (stale.Count > 0)
        {
            foreach (var p in stale) result.FoldersNeedingScan.Add(p.FolderId);
            foreach (var c in candidates) result.Outcomes.Add(new(c.Id, Decision.Deferred, null, "Waiting for a fresh scan of the folder(s) that held the same message."));
            return result;
        }

        // An earlier occurrence that is gone while its upload is still unsettled may or may not have a destination
        // copy. Deciding now would either upload a second copy or miss the move: wait for the upload's outcome.
        if (peers.Any(p => p.State != ItemState.Present && p.UploadUnsettled))
        {
            foreach (var c in candidates) result.Outcomes.Add(new(c.Id, Decision.Deferred, null, "An upload of the earlier occurrence of this message has not settled yet; waiting for its outcome."));
            return result;
        }

        var present = peers.Where(p => p.State == ItemState.Present).ToList();
        var vanished = peers.Where(p => p.State == ItemState.Vanished).ToList();
        var departed = peers.Where(p => p.State == ItemState.Departed).ToList();

        // Only occurrences with a destination message we own can be "moved". Recently vanished ones take
        // precedence; long-departed ones are only considered when nothing vanished recently (re-entry into scope).
        var pool = vanished.Where(v => v.OwnedBinding).ToList();
        if (pool.Count == 0 && vanished.Count == 0) pool = departed.Where(d => d.OwnedBinding).ToList();

        // Vanished occurrences that never produced a destination copy are simply superseded:
        // the candidate is uploaded straight to its current (latest) location.
        var unbound = vanished.Where(v => !v.OwnedBinding).ToList();

        if (pool.Count == 0)
        {
            foreach (var u in unbound.Take(candidates.Count)) result.Superseded.Add(u.Id);
            foreach (var c in candidates)
                result.Outcomes.Add(present.Count > 0
                    ? new(c.Id, Decision.Copy, null, present.All(p => p.LocationUnknown) ? UnknownPeer : "The same message is still present elsewhere; this is an additional occurrence.")
                    : new(c.Id, Decision.New, null, unbound.Count > 0 ? "Earlier location vanished before upload; using the latest location." : "No destination copy exists for earlier occurrences."));
            return result;
        }

        if (!keyIsStrong)
        {
            // Weak key (no Message-ID, no provider identity): insist on identical decoded content.
            var missing = candidates.Where(c => c.ContentFingerprint == null).ToList();
            if (missing.Count > 0)
            {
                foreach (var c in missing) result.NeedContentFingerprint.Add(c.Id);
                foreach (var c in candidates) result.Outcomes.Add(new(c.Id, Decision.Deferred, null, "Weak identifiers; comparing decoded content before deciding."));
                return result;
            }
            foreach (var byContent in candidates.GroupBy(c => c.ContentFingerprint))
            {
                var subPool = pool.Where(p => p.ContentFingerprint == byContent.Key).ToList();
                Pair(byContent.ToList(), subPool, present.Count, result, "identical decoded content");
            }
            return result;
        }

        Pair(candidates, pool, present.Count, result, "strong identifiers");
        return result;
    }

    private static void Pair(List<CorrItem> candidates, List<CorrItem> pool, int presentPeers, CorrResult result, string basis)
    {
        if (pool.Count == 0)
        {
            foreach (var c in candidates)
                result.Outcomes.Add(new(c.Id, presentPeers > 0 ? Decision.Copy : Decision.New, null, "No vanished occurrence with matching content."));
            return;
        }

        // When fewer additions than disappearances exist, which origin "moved" matters only if the
        // origins map to different destination folders. Then nothing is certain: hold for review.
        if (candidates.Count < pool.Count && pool.Select(p => p.TargetKey ?? $"folder:{p.FolderId}").Distinct().Count() > 1)
        {
            foreach (var c in candidates)
                result.Outcomes.Add(new(c.Id, Decision.Ambiguous, null,
                    $"{pool.Count} identical messages disappeared from different folders but only {candidates.Count} appeared; cannot tell which one moved."));
            return;
        }

        // Otherwise the messages are indistinguishable and every pairing yields the same final layout.
        var ordered = pool.OrderBy(p => p.Id).ToList();
        for (var i = 0; i < candidates.Count; i++)
        {
            if (i < ordered.Count)
                result.Outcomes.Add(new(candidates[i].Id, Decision.Move, ordered[i].Id, $"Disappeared from its previous folder and appeared here ({basis})."));
            else
                result.Outcomes.Add(new(candidates[i].Id, Decision.Copy, null, "More occurrences appeared than disappeared; this one is an additional copy."));
        }
    }
}
