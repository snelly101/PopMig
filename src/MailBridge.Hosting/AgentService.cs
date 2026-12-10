using System.IO.Compression;
using System.Text.Json;
using MailBridge.Auth;
using MailBridge.Core;
using MailBridge.Core.Mappings;
using MailBridge.Engine;
using MailBridge.Ipc;
using MailBridge.Reporting;
using MailBridge.Storage;

namespace MailBridge.Hosting;

/// <summary>
/// Everything the desktop application and the command line can ask the agent to do. Each change is audited
/// with the actor that asked for it. No call returns a credential, and none accepts or returns message content.
/// </summary>
public sealed class AgentService(MigrationEngine engine, ISecretStore secrets, SourceFactory sources, IDestinationFactory destinations, AppPaths paths, IEngineLog log)
{
    private static readonly JsonSerializerOptions J = IpcProtocol.Json;
    private readonly DateTimeOffset _started = DateTimeOffset.UtcNow;
    private volatile bool _removing;
    private Store Store => engine.Store;

    /// <summary>Set by the host; completes when a client asks the agent to exit.</summary>
    public TaskCompletionSource ShutdownRequested { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    /// <summary>Why history import is currently held back by a device condition, if it is.</summary>
    public string? BackfillHold { get; set; }

    /// <summary>Supplied by the host: which Entra application (client) id is in force.</summary>
    public Func<SignInConfig>? GetSignIn { get; init; }
    /// <summary>Supplied by the host: stores this user's own client id ("" = none) and applies it at once.</summary>
    public Action<string>? SetUserClientId { get; init; }
    /// <summary>Supplied by the host, which owns the files: stops everything and deletes the local state.</summary>
    public Func<Task<LocalStateRemoved>>? RemoveLocalState { get; init; }

    private static T Args<T>(JsonElement? args) where T : class =>
        args?.Deserialize<T>(J) ?? throw new ArgumentException("This request needs arguments.");
    private static T ArgsOr<T>(JsonElement? args) where T : class => (args ?? JsonDocument.Parse("{}").RootElement).Deserialize<T>(J)!;

    /// <summary>mailboxes.save takes <see cref="SaveMailboxArgs"/>; the earlier shape, the mailbox itself, carries no permission to change the bound identity.</summary>
    private static SaveMailboxArgs MailboxArgs(JsonElement? args)
    {
        if (args is not { ValueKind: JsonValueKind.Object } e) throw new ArgumentException("This request needs arguments.");
        return e.TryGetProperty("mailbox", out _)
            ? e.Deserialize<SaveMailboxArgs>(J) ?? throw new ArgumentException("This request needs arguments.")
            : new SaveMailboxArgs(e.Deserialize<TargetMailbox>(J) ?? throw new ArgumentException("This request needs arguments."));
    }

    public async Task<object?> HandleAsync(string method, JsonElement? a, CancellationToken ct)
    {
        const string actor = "user";
        if (_removing && method != Api.Hello) throw new IpcException("MailBridge is removing its local state and stopping.", IpcErrors.Unavailable);
        switch (method)
        {
            case Api.Hello:
                return new HelloResult(IpcProtocol.Version, MigrationEngine.Version, Environment.UserName, Environment.ProcessId, _started, paths.UserData);
            case Api.Status:
                return Status();
            case Api.StatusMonitoring:
                return Monitoring();

            // ---- source accounts ----
            case Api.SourcesList: return ListSources();
            case Api.SourcesSave: return await SaveSourceAsync(Args<SaveSourceArgs>(a), actor);
            case Api.SourcesDelete: DeleteSource(Args<IdArgs>(a).Id, actor); return null;
            case Api.SourcesTest: return await TestSourceAsync(Args<IdArgs>(a).Id, ct);
            case Api.SourcesFolders: return await SourceFoldersAsync(Args<FoldersArgs>(a), ct);
            case Api.SourcesSignedIn: return await SourceSignedInAsync(Args<SourceSignedInArgs>(a), actor);
            case Api.SourcesDiscover:
                {
                    var kind = Args<DiscoverArgs>(a).Kind;
                    var d = sources.Discovery(kind) ?? throw new IpcException($"Nothing can be discovered automatically for {kind} sources.", IpcErrors.Invalid);
                    return await d.DiscoverAsync(ct);
                }

            // ---- Microsoft 365 mailboxes ----
            case Api.MailboxesList: return ListMailboxes();
            case Api.MailboxesSave: return await SaveMailboxAsync(MailboxArgs(a), actor);
            case Api.MailboxesDelete: DeleteMailbox(Args<IdArgs>(a).Id, actor); return null;
            case Api.MailboxesTest: return await TestMailboxAsync(Args<IdArgs>(a).Id, ct);
            case Api.MailboxesFolders: return await MailboxFoldersAsync(Args<IdArgs>(a).Id, ct);
            case Api.MailboxesSignedIn: await engine.AccountChangedAsync(Args<IdArgs>(a).Id); Store.Audit(actor, "target.signed-in", Args<IdArgs>(a).Id); return null;
            case Api.MailboxesProbe: return await ProbeMailboxAsync(Args<ProbeArgs>(a), actor, ct);

            // ---- replication sets and mappings ----
            case Api.SetsList:
                {
                    var mappings = Store.Mappings().ToLookup(m => m.SetId);
                    return Store.Sets().Select(s => new SetView(s, mappings[s.Id].ToList())).ToList();
                }
            case Api.SetsValidate: { var v = Args<ValidateArgs>(a); return Validate(v.Set, v.Mappings); }
            case Api.SetsPreflight: { var v = Args<ValidateArgs>(a); return Preflight(v.Set, v.Mappings); }
            case Api.SetsSave: return await SaveSetAsync(Args<SaveSetArgs>(a), actor, ct);
            case Api.SetsDelete:
                Store.DeleteSet(Args<IdArgs>(a).Id, actor);
                engine.ConfigurationChanged();
                return null;

            // ---- queue, activity, issues, conflicts, approvals ----
            case Api.QueueList: return Queue(ArgsOr<QueueArgs>(a));
            case Api.QueueRetry: return new CountResult(engine.Retry(actor, a == null ? null : Args<IdsArgs>(a).Ids));
            case Api.QueueCancel: return new CountResult(Cancel(Args<IdsArgs>(a).Ids ?? [], actor));
            case Api.ActivityList: return Activities(ArgsOr<ActivityArgs>(a));
            case Api.IssuesList: { var q = ArgsOr<ListArgs>(a); return Store.Issues(q.OpenOnly, Math.Clamp(q.Limit, 1, 5000)); }
            case Api.IssuesAcknowledge:
                {
                    var q = Args<AcknowledgeArgs>(a);
                    RequireReason(q.Reason);
                    Store.AcknowledgeIssue(q.Id, q.Reason, actor);
                    return null;
                }
            case Api.ConflictsList: { var q = ArgsOr<ListArgs>(a); return Store.Conflicts(q.OpenOnly, Math.Clamp(q.Limit, 1, 5000)); }
            case Api.ConflictsResolve: ResolveConflict(Args<ResolveArgs>(a), actor); return null;
            case Api.ApprovalsList: return Approvals(ArgsOr<ListArgs>(a));
            case Api.ApprovalsDecide:
                {
                    var q = Args<DecideArgs>(a);
                    RequireReason(q.Reason);
                    var n = engine.Correlation.DecideApproval(q.Id, q.Approve, actor, q.Reason);
                    engine.Wake();
                    return new CountResult(n);
                }

            // ---- control ----
            case Api.Pause: { var s = ArgsOr<ScopeArgs>(a); engine.Pause(actor, s.SetId, s.MappingId); return null; }
            case Api.Resume: { var s = ArgsOr<ScopeArgs>(a); engine.Resume(actor, s.SetId, s.MappingId); return null; }
            case Api.Delta: { var s = ArgsOr<ScopeArgs>(a); return new CountResult(engine.RequestDelta(actor, s.SetId, s.MappingId)); }
            case Api.SafetyStop: engine.SetSafetyStop(Args<SafetyArgs>(a).On, actor); return null;
            case Api.Verify:
                {
                    var v = ArgsOr<VerifyArgs>(a);
                    var report = await engine.VerifyAsync(v.Level, ct, v.SetId, v.MappingId);
                    if (v.QueueMissing) { engine.Verifier.QueueMissing(actor); engine.Wake(); }
                    return report;
                }
            case Api.Cutover: return await engine.CutoverCheckAsync(ArgsOr<CutoverArgs>(a).Level, ct);
            case Api.ReportExport: return await ExportReportAsync(Args<ReportArgs>(a), ct);

            // ---- settings ----
            case Api.SettingsGet: return Store.Settings;
            case Api.SettingsSet:
                {
                    var before = Store.Settings;
                    // Saving settings never engages or releases the safety stop: the copy being saved may be older
                    // than the stop. Only control.safetyStop changes it.
                    var saved = engine.SaveSettings(Args<EngineSettings>(a), actor);
                    // An IMAP connector opens its download connections for the number it was created with: make new ones.
                    if (before.PerSourceConcurrency != saved.PerSourceConcurrency)
                        foreach (var account in Store.SourceAccounts().Where(s => s.Kind == SourceKind.Imap))
                            await engine.Context.DropSourceAsync(account.Id);
                    return null;
                }
            case Api.JobGet: return Store.Job;
            case Api.JobSet: Store.Job = Args<JobDetails>(a); Store.Audit(actor, "job.change", null); return null;
            case Api.SignInGet: return SignIn();
            case Api.SignInSet: return SetSignIn(Args<SignInConfigArgs>(a), actor);
            case Api.DiagnosticsExport: return new PathResult(ExportDiagnostics(Args<PathArgs>(a).Path));
            case Api.ConfigExport: return new PathResult(ExportConfiguration(Args<PathArgs>(a).Path));
            case Api.LocalStatePreview: return LocalStateRemover.Preview(paths);
            case Api.LocalStateRemove: return await RemoveLocalStateAsync(Args<RemoveLocalStateArgs>(a), actor);
            case Api.Shutdown:
                Store.Audit(actor, "agent.shutdown", null);
                ShutdownRequested.TrySetResult();
                return null;
            default:
                throw new IpcException($"Unknown request '{method}'.", IpcErrors.Invalid);
        }
    }

    private static void RequireReason(string reason)
    {
        if (string.IsNullOrWhiteSpace(reason)) throw new ArgumentException("A reason is required; it is recorded in the audit trail.");
    }

    public EngineStatus Status()
    {
        var status = engine.Status();
        return BackfillHold == null || status.State is not ("idle" or "syncing") ? status : status with { StateText = status.StateText + " " + BackfillHold };
    }

    /// <summary>What the engine knows about the last monitoring gap and about rescans it has been asked for. Uses the same folder set as <see cref="EngineStatus.PendingRescans"/>.</summary>
    private MonitoringView Monitoring()
    {
        var accounts = Store.SourceAccounts().ToDictionary(x => x.Id, x => x.Name);
        var mapped = Store.Folders().Where(f => f.Present).Select(f => (Folder: f, Targets: engine.Context.TargetsFor(f))).Where(x => x.Targets.Count > 0).ToList();
        var monitored = mapped.Where(x => x.Targets.Any(t => t.Target.Mapping.Monitor && t.Target.Mapping.History != HistoryMode.HistoricalOnly)).Select(x => x.Folder).ToList();
        var gap = Store.GetMeta("monitoringGap")?.Split('|');
        DateTimeOffset? from = gap is { Length: 2 } && long.TryParse(gap[0], out var g0) ? DateTimeOffset.FromUnixTimeMilliseconds(g0) : null;
        DateTimeOffset? to = gap is { Length: 2 } && long.TryParse(gap[1], out var g1) ? DateTimeOffset.FromUnixTimeMilliseconds(g1) : null;
        var notRescanned = to == null ? 0 : monitored.Count(f => f.LastCompleteStarted == null || f.LastCompleteStarted < to);
        var pending = mapped.Where(x => x.Folder.Hint).Select(x => x.Folder).ToList();
        DateTimeOffset? heartbeat = long.TryParse(Store.GetMeta("heartbeat"), out var hb) ? DateTimeOffset.FromUnixTimeMilliseconds(hb) : null;
        return new MonitoringView(from, to, to != null && notRescanned == 0, notRescanned, pending.Count,
            pending.OrderBy(f => f.AccountId, StringComparer.Ordinal).ThenBy(f => f.Path, StringComparer.OrdinalIgnoreCase).Take(200)
                .Select(f => new PendingRescanView(f.AccountId, accounts.GetValueOrDefault(f.AccountId, f.AccountId), f.Path, f.LastCompleteStarted, f.LastError)).ToList(),
            heartbeat);
    }

    // ---- sources ---------------------------------------------------------------------------------------------

    private List<SourceView> ListSources()
    {
        var counts = Store.Mappings().GroupBy(m => m.SourceAccountId).ToDictionary(g => g.Key, g => g.Count());
        var mappedFolders = Store.Folders().Where(f => f.Present && engine.Context.TargetsFor(f, includePaused: true).Count > 0)
            .GroupBy(f => f.AccountId).ToDictionary(g => g.Key, g => g.Count());
        var tracked = Store.Db.Query("SELECT f.account_id, COUNT(*), IFNULL(SUM(i.size),0) FROM tracked_item i JOIN source_folder f ON f.id=i.folder_id WHERE i.state=0 GROUP BY f.account_id",
            r => (Account: r.S(0), Items: r.L(1), Bytes: r.L(2))).ToDictionary(x => x.Account);
        var copied = Store.Db.Query("""
            SELECT f.account_id, IFNULL(SUM(b.size),0) FROM binding b JOIN tracked_item i ON i.id=b.tracked_item_id JOIN source_folder f ON f.id=i.folder_id
            WHERE b.ownership IN (0,3) GROUP BY f.account_id
            """, r => (Account: r.S(0), Bytes: r.L(1))).ToDictionary(x => x.Account, x => x.Bytes);
        return Store.SourceAccounts().Select(acc =>
        {
            var st = Store.SourceStatus(acc.Id);
            IReadOnlyList<string> warnings = [];
            try { if (sources.Supports(acc.Kind)) warnings = engine.Context.Source(acc).Capabilities.Warnings; }
            catch (Exception ex) when (ex is ProviderUnavailableException or AuthenticationRequiredException) { }
            var t = tracked.GetValueOrDefault(acc.Id);
            return new SourceView(acc, st.State, st.LastSuccess, st.LastError, secrets.Get(SourceFactory.SecretKey(acc.Id)) != null, warnings, counts.GetValueOrDefault(acc.Id),
                mappedFolders.GetValueOrDefault(acc.Id), t.Items, t.Bytes, copied.GetValueOrDefault(acc.Id));
        }).ToList();
    }

    private static bool SameTenant(string a, string b) =>
        Guid.TryParse(a, out var x) && Guid.TryParse(b, out var y) ? x == y : string.Equals(a.Trim(), b.Trim(), StringComparison.OrdinalIgnoreCase);

    private async Task<SourceAccount> SaveSourceAsync(SaveSourceArgs args, string actor)
    {
        var account = args.Account;
        if (string.IsNullOrWhiteSpace(account.Id)) account = account with { Id = Guid.NewGuid().ToString("N")[..12] };
        if (string.IsNullOrWhiteSpace(account.Name)) throw new ArgumentException("Give the account a name.");
        if (!sources.Supports(account.Kind)) throw new ArgumentException($"{account.Kind} sources are not available in this installation.");
        var existing = Store.SourceAccount(account.Id);
        if (account.Kind is SourceKind.Imap or SourceKind.Pop3)
        {
            if (string.IsNullOrWhiteSpace(account.Setting("host"))) throw new ArgumentException("Enter the mail server name.");
            if (account.Setting("security", "tls").ToLowerInvariant() is not ("tls" or "starttls"))
                throw new ArgumentException("Security must be TLS or STARTTLS. Unencrypted connections are not supported.");
            if (SourceFactory.SignInSettingsProblem(account) is { } problem) throw new ArgumentException(problem);
            if (SourceAuth.IsMicrosoftOAuth(account))
            {
                if (!string.IsNullOrEmpty(args.Secret)) throw new ArgumentException("An account that signs in with Microsoft has no password. Nothing was saved.");
                account = WithKeptSignIn(account, existing);
            }
        }
        var duplicate = Store.SourceAccounts().FirstOrDefault(o => o.Id != account.Id && o.StoreIdentity == account.StoreIdentity && !account.StoreIdentity.StartsWith("id:"));
        if (duplicate != null) throw new ArgumentException($"This is the same mail store as the account '{duplicate.Name}'. Adding it twice would migrate its mail twice.");
        if (!string.IsNullOrEmpty(args.Secret)) secrets.Set(SourceFactory.SecretKey(account.Id), args.Secret);
        Store.Save(account);
        Store.Audit(actor, existing == null ? "source.add" : "source.change", $"{account.Id} ({account.Kind})");
        await engine.AccountChangedAsync(account.Id);
        engine.ConfigurationChanged();
        return account;
    }

    /// <summary>
    /// The identity a Microsoft-hosted source is bound to is recorded only by a completed sign-in
    /// (<see cref="Api.SourcesSignedIn"/>). Saving the account keeps that binding whatever the request carries;
    /// the expected tenant may be entered before the first sign-in but not changed afterwards.
    /// </summary>
    private static SourceAccount WithKeptSignIn(SourceAccount account, SourceAccount? existing)
    {
        var bound = existing != null && SourceAuth.IsMicrosoftOAuth(existing) ? existing : null;
        var boundTenant = bound?.Setting(SourceAuth.TenantSetting) ?? "";
        var boundIdentity = bound?.Setting(SourceAuth.IdentitySetting) ?? "";
        var wantedTenant = account.Setting(SourceAuth.TenantSetting).Trim();
        if (boundIdentity.Length > 0 && wantedTenant.Length > 0 && !SameTenant(boundTenant, wantedTenant))
            throw new IpcException($"'{bound!.Name}' is bound to {boundIdentity} in tenant {boundTenant}. The tenant can only change by signing in again and confirming the change. Nothing was saved.", IpcErrors.Blocked);
        var settings = new Dictionary<string, string>(account.Settings, StringComparer.OrdinalIgnoreCase);
        settings.Remove(SourceAuth.IdentitySetting);
        settings.Remove(SourceAuth.HomeAccountSetting);
        if (boundIdentity.Length > 0)
        {
            settings[SourceAuth.TenantSetting] = boundTenant;
            settings[SourceAuth.IdentitySetting] = boundIdentity;
            if (bound!.Setting(SourceAuth.HomeAccountSetting) is { Length: > 0 } home) settings[SourceAuth.HomeAccountSetting] = home;
        }
        else if (wantedTenant.Length > 0) settings[SourceAuth.TenantSetting] = wantedTenant;
        else settings.Remove(SourceAuth.TenantSetting);
        return account with { Settings = settings };
    }

    private async Task<SourceAccount> SourceSignedInAsync(SourceSignedInArgs args, string actor)
    {
        var account = Store.SourceAccount(args.Id) ?? throw new KeyNotFoundException("That source account no longer exists.");
        if (!SourceAuth.IsMicrosoftOAuth(account)) throw new ArgumentException($"'{account.Name}' signs in with a password, not with Microsoft. Change its sign-in method first.");
        if (!Guid.TryParse(args.TenantId, out var tenant)) throw new ArgumentException("The sign-in did not report a tenant id (a GUID). Nothing was recorded.");
        var username = (args.Username ?? "").Trim();
        if (!username.Contains('@')) throw new ArgumentException("The sign-in did not report which identity signed in. Nothing was recorded.");
        var boundTenant = account.Setting(SourceAuth.TenantSetting);
        var boundIdentity = account.Setting(SourceAuth.IdentitySetting);
        var changes = new List<string>();
        if (boundTenant.Length > 0 && !SameTenant(boundTenant, args.TenantId)) changes.Add($"tenant {boundTenant} -> {tenant}");
        if (boundIdentity.Length > 0 && !string.Equals(boundIdentity, username, StringComparison.OrdinalIgnoreCase)) changes.Add($"identity {boundIdentity} -> {username}");
        if (changes.Count > 0 && !args.AllowIdentityChange)
            throw new IpcException(
                $"The source account '{account.Name}' is set up for {(boundIdentity.Length > 0 ? boundIdentity + " in " : "")}tenant {boundTenant}, but the sign-in was for {username} in tenant {tenant}. " +
                "Nothing was changed. Sign in with the expected account, or confirm the change explicitly.", IpcErrors.Blocked);
        var settings = new Dictionary<string, string>(account.Settings, StringComparer.OrdinalIgnoreCase)
        {
            [SourceAuth.TenantSetting] = tenant.ToString(),
            [SourceAuth.IdentitySetting] = username,
        };
        if (string.IsNullOrWhiteSpace(args.HomeAccountId)) settings.Remove(SourceAuth.HomeAccountSetting); else settings[SourceAuth.HomeAccountSetting] = args.HomeAccountId.Trim();
        var saved = account with { Settings = settings };
        Store.Db.Tx(() =>
        {
            Store.Save(saved);
            Store.Audit(actor, "source.signed-in", $"{account.Id} tenant={tenant}");
            if (changes.Count > 0) Store.Audit(actor, "source.identity-change", $"{account.Id}: {string.Join("; ", changes)}");
        });
        await engine.AccountChangedAsync(account.Id);
        engine.ConfigurationChanged();
        return saved;
    }

    private void DeleteSource(string id, string actor)
    {
        var used = Store.Mappings().Count(m => m.SourceAccountId == id);
        if (used > 0) throw new IpcException($"This account is used by {used} folder mapping(s). Remove those mappings first.", IpcErrors.Blocked);
        Store.DeleteSourceAccount(id, actor);
        secrets.Remove(SourceFactory.SecretKey(id));
        _ = engine.AccountChangedAsync(id);
        engine.ConfigurationChanged();
    }

    private async Task<ConnectionTestResult> TestSourceAsync(string id, CancellationToken ct)
    {
        var account = Store.SourceAccount(id) ?? throw new KeyNotFoundException("That source account no longer exists.");
        try
        {
            var result = await engine.Context.Source(account).TestAsync(ct);
            if (result.Ok) await engine.AccountChangedAsync(id);
            return result;
        }
        catch (Exception ex) when (ex is AuthenticationRequiredException or ProviderUnavailableException or IOException or UnauthorizedAccessException)
        {
            return new ConnectionTestResult(false, ex.Message, []);
        }
    }

    private async Task<List<FolderView>> SourceFoldersAsync(FoldersArgs args, CancellationToken ct)
    {
        var account = Store.SourceAccount(args.Id) ?? throw new KeyNotFoundException("That source account no longer exists.");
        var known = Store.Folders(account.Id).Where(f => f.Present).ToList();
        if (args.Refresh || known.Count == 0)
        {
            await engine.Scanner.DiscoverAsync(account, ct);   // read-only listing; also what the engine itself uses
            engine.Context.InvalidateMapping();
            known = Store.Folders(account.Id).Where(f => f.Present).ToList();
        }
        return known.OrderBy(f => f.Path, StringComparer.OrdinalIgnoreCase)
            .Select(f => new FolderView(f.ProviderId, f.Path, f.Special, f.Selectable, f.ItemCount, f.Note)).ToList();
    }

    // ---- mailboxes -------------------------------------------------------------------------------------------

    private static MailboxProbeView? ProbeOf(Store store, string mailboxId) =>
        WriteProbeRecord.Read(store, mailboxId) is { } record ? new MailboxProbeView(record.At, record.Result) : null;

    private List<MailboxView> ListMailboxes()
    {
        var counts = Store.Mappings().GroupBy(m => m.TargetMailboxId).ToDictionary(g => g.Key, g => g.Count());
        // Which (set, folder) pairs feed each mailbox, and into which destination folders.
        var pairs = new Dictionary<string, List<(string Set, long Folder)>>();
        var targetPaths = new Dictionary<string, HashSet<string>>();
        foreach (var folder in Store.Folders().Where(f => f.Present))
            foreach (var (set, target) in engine.Context.TargetsFor(folder, includePaused: true))
            {
                if (!pairs.TryGetValue(target.TargetMailboxId, out var list)) pairs[target.TargetMailboxId] = list = [];
                list.Add((set.Id, folder.Id));
                if (!targetPaths.TryGetValue(target.TargetMailboxId, out var set2)) targetPaths[target.TargetMailboxId] = set2 = new(StringComparer.OrdinalIgnoreCase);
                set2.Add(target.TargetPath);
            }
        var tracked = Store.Db.Query("SELECT set_id, folder_id, COUNT(*), IFNULL(SUM(size),0) FROM tracked_item WHERE state=0 GROUP BY set_id, folder_id",
            r => (Set: r.S(0), Folder: r.L(1), Items: r.L(2), Bytes: r.L(3))).ToDictionary(x => (x.Set, x.Folder), x => (x.Items, x.Bytes));
        var copied = Store.Db.Query("SELECT mailbox_id, IFNULL(SUM(size),0) FROM binding WHERE ownership IN (0,3) GROUP BY mailbox_id", r => (Mailbox: r.S(0), Bytes: r.L(1)))
            .ToDictionary(x => x.Mailbox, x => x.Bytes);
        return Store.TargetMailboxes().Select(m =>
        {
            var st = Store.TargetStatus(m.Id);
            long items = 0, bytes = 0;
            foreach (var pair in pairs.GetValueOrDefault(m.Id) ?? [])
                if (tracked.TryGetValue(pair, out var t)) { items += t.Items; bytes += t.Bytes; }
            return new MailboxView(m, st.State, st.LastSuccess, st.LastError, Store.TargetCaps(m.Id), counts.GetValueOrDefault(m.Id),
                targetPaths.GetValueOrDefault(m.Id)?.Count ?? 0, items, bytes, copied.GetValueOrDefault(m.Id), ProbeOf(Store, m.Id));
        }).ToList();
    }

    private async Task<TargetMailbox> SaveMailboxAsync(SaveMailboxArgs args, string actor)
    {
        var mailbox = args.Mailbox;
        if (string.IsNullOrWhiteSpace(mailbox.Id)) mailbox = mailbox with { Id = Guid.NewGuid().ToString("N")[..12] };
        mailbox = mailbox with { TenantId = mailbox.TenantId.Trim(), SignedInIdentity = mailbox.SignedInIdentity.Trim(), MailboxAddress = mailbox.MailboxAddress.Trim() };
        if (!mailbox.MailboxAddress.Contains('@')) throw new ArgumentException("Enter the mailbox's e-mail address. It is never guessed from the sign-in.");
        if (mailbox.AuthMode == TargetAuthMode.Delegated && !mailbox.SignedInIdentity.Contains('@')) throw new ArgumentException("Sign in first, so MailBridge knows which identity to use.");
        // What the destination itself requires of a mailbox: for Exchange Online a Microsoft 365 host and a tenant id that is a GUID.
        (destinations as IDestinationSettingsValidator)?.Validate(mailbox);
        var existing = Store.TargetMailbox(mailbox.Id);
        var same = Store.TargetMailboxes().FirstOrDefault(o => o.Id != mailbox.Id && string.Equals(o.MailboxAddress, mailbox.MailboxAddress, StringComparison.OrdinalIgnoreCase));
        if (same != null) throw new ArgumentException($"The mailbox {mailbox.MailboxAddress} is already set up as '{same.Name}'.");
        if (existing != null && !string.Equals(existing.MailboxAddress, mailbox.MailboxAddress, StringComparison.OrdinalIgnoreCase) && Store.Mappings().Any(m => m.TargetMailboxId == mailbox.Id))
            throw new IpcException("Mail has been mapped to this mailbox. Its address cannot be changed; add the other mailbox as a new entry instead.", IpcErrors.Blocked);

        // The identity a mailbox is bound to never changes as a side effect of an edit or a fresh sign-in.
        var changes = new List<string>();
        if (existing != null)
        {
            if (existing.TenantId.Length > 0 && !SameTenant(existing.TenantId, mailbox.TenantId)) changes.Add($"tenant {existing.TenantId} -> {mailbox.TenantId}");
            if (existing.SignedInIdentity.Length > 0 && !string.Equals(existing.SignedInIdentity, mailbox.SignedInIdentity, StringComparison.OrdinalIgnoreCase))
                changes.Add($"identity {existing.SignedInIdentity} -> {(mailbox.SignedInIdentity.Length > 0 ? mailbox.SignedInIdentity : "(none)")}");
            if (existing.AuthMode != mailbox.AuthMode) changes.Add($"sign-in mode {existing.AuthMode} -> {mailbox.AuthMode}");
            if (changes.Count > 0 && !args.AllowIdentityChange)
                throw new IpcException(
                    $"'{existing.Name}' is bound to {(existing.SignedInIdentity.Length > 0 ? existing.SignedInIdentity + " in " : "")}tenant {existing.TenantId} ({existing.AuthMode} sign-in). " +
                    $"This save would change it ({string.Join("; ", changes)}). Nothing was saved: a change of tenant, identity or sign-in mode has to be confirmed explicitly.", IpcErrors.Blocked);
        }
        Store.Db.Tx(() =>
        {
            Store.Save(mailbox);
            Store.Audit(actor, existing == null ? "target.add" : "target.change", $"{mailbox.Id} tenant={mailbox.TenantId} shared={mailbox.IsSharedMailbox}");
            if (changes.Count > 0) Store.Audit(actor, "target.identity-change", $"{mailbox.Id}: {string.Join("; ", changes)}");
        });
        await engine.AccountChangedAsync(mailbox.Id);
        engine.ConfigurationChanged();
        return mailbox;
    }

    private void DeleteMailbox(string id, string actor)
    {
        var used = Store.Mappings().Count(m => m.TargetMailboxId == id);
        if (used > 0) throw new IpcException($"This mailbox is the target of {used} folder mapping(s). Remove those mappings first.", IpcErrors.Blocked);
        Store.DeleteTargetMailbox(id, actor);
        WriteProbeRecord.Delete(Store, id);
        _ = engine.AccountChangedAsync(id);
        engine.ConfigurationChanged();
    }

    private async Task<ConnectionTestResult> TestMailboxAsync(string id, CancellationToken ct)
    {
        var mailbox = Store.TargetMailbox(id) ?? throw new KeyNotFoundException("That mailbox no longer exists.");
        try
        {
            await using var conn = destinations.Create(mailbox);
            var caps = await conn.ConnectAsync(ct);
            var warnings = new List<string>();
            if (!caps.Move) warnings.Add("The server did not offer UID MOVE. Mirror Moves cannot move destination copies; such moves will be reported for manual action and nothing is copied-and-deleted instead.");
            if (!caps.UidPlus) warnings.Add("The server did not offer UIDPLUS. Each upload is confirmed by looking the message up afterwards, which is slower but equally safe.");
            await engine.AccountChangedAsync(id);
            Store.SetTargetStatus(id, "connected", null, JsonSerializer.Serialize(caps, Store.Json));
            return new ConnectionTestResult(true, $"Connected to the mailbox {mailbox.MailboxAddress}" + (mailbox.IsSharedMailbox ? $" as {mailbox.SignedInIdentity}." : "."), warnings);
        }
        catch (Exception ex) when (ex is AuthenticationRequiredException or ProviderUnavailableException or IOException)
        {
            var hint = ex is AuthenticationRequiredException && mailbox.IsSharedMailbox
                ? " For a shared mailbox the signed-in user needs Full Access to it, and IMAP must be enabled for the mailbox." : "";
            return new ConnectionTestResult(false, ex.Message + hint, []);
        }
    }

    private async Task<List<DestFolderView>> MailboxFoldersAsync(string id, CancellationToken ct)
    {
        var mailbox = Store.TargetMailbox(id) ?? throw new KeyNotFoundException("That mailbox no longer exists.");
        await using var conn = destinations.Create(mailbox);
        await conn.ConnectAsync(ct);
        return (await conn.ListFoldersAsync(ct)).OrderBy(f => f.Path, StringComparer.OrdinalIgnoreCase).Select(f => new DestFolderView(f.Path, f.Special, f.Selectable)).ToList();
    }

    /// <summary>Destination folders that mappings to this mailbox write to (resolved for the folders known now, plus every mapping's own target).</summary>
    private HashSet<string> MappedTargetPaths(string mailboxId)
    {
        var result = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var m in Store.Mappings().Where(m => m.TargetMailboxId == mailboxId)) result.Add(PathUtil.Normalise(m.TargetPath));
        foreach (var folder in Store.Folders().Where(f => f.Present))
            foreach (var (_, target) in engine.Context.TargetsFor(folder, includePaused: true))
                if (target.TargetMailboxId == mailboxId) result.Add(PathUtil.Normalise(target.TargetPath));
        return result;
    }

    /// <summary>
    /// The consented write test. It is the only call that writes to a mailbox outside migration itself, so it
    /// insists on explicit consent, on a dedicated folder, and on a destination that implements the test.
    /// </summary>
    private async Task<MailboxProbeView> ProbeMailboxAsync(ProbeArgs args, string actor, CancellationToken ct)
    {
        var mailbox = Store.TargetMailbox(args.Id) ?? throw new KeyNotFoundException("That mailbox no longer exists.");
        if (!args.Consent)
            throw new IpcException("The write test creates a folder in the mailbox and stores a small test message in it. It is only run with explicit consent; nothing was written.", IpcErrors.Blocked);
        // The safety stop and the pause hold every write to Microsoft 365, and the test is one.
        void RefuseWhileHalted()
        {
            if (engine.WritesHalted(out var why))
                throw new IpcException($"{why}: nothing is written to Microsoft 365, and the write test would write. Nothing was written. {(Store.Settings.SafetyStop ? "Release the safety stop" : "Resume MailBridge")} first, then run the test again.", IpcErrors.Blocked);
        }
        RefuseWhileHalted();
        var path = PathUtil.Normalise(string.IsNullOrWhiteSpace(args.TestFolderPath) ? ProbeArgs.DefaultTestFolder : args.TestFolderPath);
        if (PathUtil.ValidateTargetPath(path) is { } invalid) throw new ArgumentException($"The test folder '{args.TestFolderPath}' is not valid: {invalid}");
        if (PathUtil.Equal(path, "INBOX")) throw new ArgumentException("The write test never uses the Inbox. Choose a separate folder, for example 'MailBridge Test'.");
        foreach (var used in MappedTargetPaths(mailbox.Id))
            if (PathUtil.Equal(used, path) || PathUtil.IsDescendant(used, path) || PathUtil.IsDescendant(path, used))
                throw new ArgumentException($"'{path}' is, contains or lies inside '{used}', which mappings write to. Choose a separate folder for the test.");

        await using var conn = destinations.Create(mailbox);
        await conn.ConnectAsync(ct);
        if (conn is not IDestinationProbe probe) throw new IpcException("This destination does not offer a write test.", IpcErrors.Unavailable);
        var present = (await conn.ListFoldersAsync(ct)).FirstOrDefault(f => PathUtil.Equal(PathUtil.Normalise(f.Path), path));
        if (present is { Special: not SpecialFolder.None })
            throw new ArgumentException($"'{path}' is the mailbox's {present.Special} folder. Choose a separate folder for the test.");
        RefuseWhileHalted();                                     // engaged while the mailbox was being connected to and read
        var result = await probe.ProbeWritesAsync(path, ct);
        if (result.TestFolderPath.Length == 0) result = result with { TestFolderPath = path };
        var record = new WriteProbeRecord(engine.Context.Now, result);
        Store.Db.Tx(() =>
        {
            record.Save(Store, mailbox.Id);
            Store.Audit(actor, "target.write-probe", $"{mailbox.Id} consent=yes passed={record.Passed} {record.Summary()}");
        });
        log.Write("info", $"Write test for mailbox {mailbox.Id}: {(record.Passed ? "passed" : "not passed")}.");
        return new MailboxProbeView(record.At, record.Result);
    }

    // ---- mappings --------------------------------------------------------------------------------------------

    private ValidateResult Validate(ReplicationSet set, IReadOnlyList<Mapping> mappings)
    {
        var sets = Store.Sets().Where(s => s.Id != set.Id).Append(set).ToList();
        var all = Store.Mappings().Where(m => m.SetId != set.Id).Concat(mappings).ToList();
        var folders = Store.Folders().Where(f => f.Present).Select(EngineContext.ToRef).ToList();
        var mapping = new MappingEngine(all, folders);
        var accounts = Store.SourceAccounts();
        var mailboxes = Store.TargetMailboxes();
        var findings = mapping.Validate(sets, accounts, mailboxes, folders);
        var preview = mapping.Preview(sets, accounts, mailboxes, folders).Where(p => p.SetName == set.Name).ToList();
        return new ValidateResult(findings, preview, !findings.Any(f => f.Blocks));
    }

    /// <summary>
    /// A mapping that includes subfolders but not ones created later records which subfolders exist now. The
    /// folder list is refreshed first when nothing is known about the account; if it cannot be listed the save is
    /// refused, because "the subfolders that exist today" would otherwise be recorded as "none".
    /// </summary>
    private async Task<List<Mapping>> WithKnownChildrenAsync(List<Mapping> mappings, CancellationToken ct)
    {
        var result = new List<Mapping>(mappings.Count);
        var listed = new Dictionary<string, List<FolderRow>>();
        foreach (var m in mappings)
        {
            if (!m.IncludeChildren || m.DiscoverNewChildren) { result.Add(m.KnownChildFolderIds.Count == 0 ? m : m with { KnownChildFolderIds = [] }); continue; }
            if (!listed.TryGetValue(m.SourceAccountId, out var folders))
            {
                var account = Store.SourceAccount(m.SourceAccountId) ?? throw new IpcException($"Mapping '{m.SourcePath}' refers to a source account that no longer exists.", IpcErrors.Invalid);
                folders = Store.Folders(account.Id).Where(f => f.Present).ToList();
                if (folders.Count == 0)
                {
                    try
                    {
                        await engine.Scanner.DiscoverAsync(account, ct);
                        engine.Context.InvalidateMapping();
                    }
                    catch (Exception ex) when (ex is AuthenticationRequiredException or ProviderUnavailableException or IOException or UnauthorizedAccessException or ThrottledException)
                    {
                        throw new IpcException(
                            $"The folders of '{account.Name}' could not be listed ({ex.Message}), so the subfolders of '{m.SourcePath}' that exist now cannot be recorded. " +
                            "Nothing was saved. Try again when the account can be reached, or let the mapping include subfolders that are created later.", IpcErrors.Unavailable);
                    }
                    folders = Store.Folders(account.Id).Where(f => f.Present).ToList();
                    if (folders.Count == 0)
                        throw new IpcException($"'{account.Name}' reported no folders, so the subfolders of '{m.SourcePath}' that exist now cannot be recorded. Nothing was saved.", IpcErrors.Unavailable);
                }
                listed[m.SourceAccountId] = folders;
            }
            var root = folders.FirstOrDefault(f => f.ProviderId == m.SourceFolderId)?.Path ?? m.SourcePath;
            root = PathUtil.Normalise(root);
            var children = folders.Where(f => PathUtil.IsDescendant(PathUtil.Normalise(f.Path), root))
                .OrderBy(f => f.Path, StringComparer.OrdinalIgnoreCase).Select(f => f.ProviderId).ToList();
            result.Add(m with { KnownChildFolderIds = children });
        }
        return result;
    }

    private async Task<ReplicationSet> SaveSetAsync(SaveSetArgs args, string actor, CancellationToken ct)
    {
        var set = args.Set;
        if (string.IsNullOrWhiteSpace(set.Name)) throw new ArgumentException("Give the replication set a name.");
        if (string.IsNullOrWhiteSpace(set.Id)) set = set with { Id = Guid.NewGuid().ToString("N")[..12] };
        var mappings = args.Mappings.Select(m => m with { SetId = set.Id, Id = string.IsNullOrWhiteSpace(m.Id) ? Guid.NewGuid().ToString("N")[..12] : m.Id }).ToList();
        var result = Validate(set, mappings);
        var blocking = result.Findings.Where(f => f.Blocks).ToList();
        if (blocking.Count > 0) throw new IpcException("The mappings cannot be saved: " + string.Join(" ", blocking.Select(f => f.Message)), IpcErrors.Invalid);
        var touched = mappings.Select(m => m.Id).ToHashSet();
        var warnings = result.Findings.Where(f => f.Severity == IssueSeverity.Warning && f.MappingIds.Any(touched.Contains)).ToList();
        if (warnings.Count > 0 && !args.AcknowledgeWarnings)
            throw new IpcException("Review and acknowledge the warnings before saving: " + string.Join(" ", warnings.Select(f => f.Message)), IpcErrors.Blocked);
        if (set.Policy == ReplicationPolicy.FullMirror && string.IsNullOrWhiteSpace(args.Reason))
            throw new ArgumentException("Full Mirror can remove mail from Microsoft 365 after approval. A reason is required to enable it.");
        mappings = await WithKnownChildrenAsync(mappings, ct);
        var saved = Store.SaveSetWithMappings(set, mappings, args.Reason, actor);
        engine.ConfigurationChanged();
        return saved;
    }

    private DestinationCapabilities? CapabilitiesOf(string mailboxId)
    {
        try { return Store.TargetCaps(mailboxId) is { Length: > 0 } json ? JsonSerializer.Deserialize<DestinationCapabilities>(json, Store.Json) : null; }
        catch (JsonException) { return null; }
    }

    /// <summary>
    /// Estimates for a set that need not be saved yet. Only what is already recorded is used: the source's own
    /// message counts from folder discovery and, for folders listed completely before, the sizes in the ledger.
    /// Nothing is fetched and no mailbox is connected to; what is not known is null.
    /// </summary>
    private PreflightResult Preflight(ReplicationSet set, IReadOnlyList<Mapping> proposed)
    {
        var mappings = proposed.Select(m => m with { SetId = set.Id }).ToList();
        var all = Store.Mappings().Where(m => m.SetId != set.Id).Concat(mappings).ToList();
        var folders = Store.Folders().Where(f => f.Present).ToList();
        var resolver = new MappingEngine(all, folders.Select(EngineContext.ToRef));
        var covered = mappings.ToDictionary(m => m.Id, _ => new List<FolderRow>());
        foreach (var f in folders.Where(f => f.Selectable))
            if (resolver.Resolve(set.Id, EngineContext.ToRef(f)) is { } target && covered.TryGetValue(target.Mapping.Id, out var list)) list.Add(f);
        var mailboxes = Store.TargetMailboxes().ToDictionary(m => m.Id);

        var estimates = new List<MappingEstimate>();
        foreach (var m in mappings)
        {
            var notes = new List<string>();
            var list = covered[m.Id];
            mailboxes.TryGetValue(m.TargetMailboxId, out var mailbox);
            long? limit = mailbox == null ? null
                : CapabilitiesOf(mailbox.Id)?.AppendLimitBytes ?? (long.TryParse(mailbox.Setting("maxMessageBytes"), out var configured) && configured > 0 ? configured : null);
            long? items = null, bytes = null, headersOnly = null, oversized = null;
            if (list.Count == 0) notes.Add("The source folder is not in the folder list of its account; refresh the folders.");
            else
            {
                if (list.All(f => f.ItemCount != null)) items = list.Sum(f => f.ItemCount!.Value);
                else notes.Add("The source does not report how many messages some of these folders hold.");

                // Sizes are known for a folder once it has been listed completely for some replication set.
                long sum = 0, noBody = 0, tooBig = 0;
                var known = true;
                foreach (var f in list)
                {
                    var ledgerSet = f.LastCompleteStarted == null ? null
                        : Store.Db.Scalar<string>("SELECT set_id FROM set_folder WHERE folder_id=? ORDER BY CASE WHEN set_id=? THEN 0 ELSE 1 END, set_id LIMIT 1", f.Id, set.Id);
                    if (ledgerSet == null) { known = false; break; }
                    var row = Store.Db.Query("""
                        SELECT IFNULL(SUM(size),0), IFNULL(SUM(CASE WHEN body_available=0 THEN 1 ELSE 0 END),0), IFNULL(SUM(CASE WHEN size>? THEN 1 ELSE 0 END),0)
                        FROM tracked_item WHERE set_id=? AND folder_id=? AND state=0
                        """, r => (Bytes: r.L(0), NoBody: r.L(1), TooBig: r.L(2)), limit ?? long.MaxValue, ledgerSet, f.Id)[0];
                    sum += row.Bytes; noBody += row.NoBody; tooBig += row.TooBig;
                }
                if (known)
                {
                    bytes = sum; headersOnly = noBody;
                    if (limit != null) oversized = tooBig;
                    else notes.Add("The mailbox's message size limit is not known yet (test the connection, or set maxMessageBytes), so oversized messages cannot be counted.");
                }
                else notes.Add("Sizes are known only after MailBridge has listed these folders once; they are not read for an estimate.");
                if (m.History != HistoryMode.FullHistory)
                    notes.Add($"The figures describe everything in the folders; this mapping copies only part of it ({MappingEngine.DescribeScope(m)}).");
            }
            estimates.Add(new MappingEstimate(m.Id, m.SourceAccountId, m.SourcePath, m.TargetMailboxId, list.Count, items, bytes, headersOnly, oversized, limit,
                notes.Count == 0 ? null : string.Join(" ", notes)));
        }

        var facts = mappings.Select(m => m.TargetMailboxId).Distinct().Where(mailboxes.ContainsKey).Select(id =>
        {
            var mailbox = mailboxes[id];
            var st = Store.TargetStatus(id);
            return new MailboxFacts(id, mailbox.MailboxAddress, st.State, st.LastSuccess, st.LastError, CapabilitiesOf(id), ProbeOf(Store, id));
        }).ToList();
        return new PreflightResult(estimates, facts);
    }

    // ---- queue and activity -----------------------------------------------------------------------------------

    private QueuePage Queue(QueueArgs q)
    {
        OperationState? state = q.State != null && Enum.TryParse<OperationState>(q.State, true, out var s) ? s : null;
        OperationKind? kind = q.Kind != null && Enum.TryParse<OperationKind>(q.Kind, true, out var k) ? k : null;
        // "active" = everything not finished; the default view of the queue.
        Lane? lane = q.Lane != null && Enum.TryParse<Lane>(q.Lane, true, out var l) ? l : null;
        var where = "(? IS NULL OR o.state=?) AND (? IS NULL OR o.kind=?) AND (? IS NULL OR o.set_id=?) AND (? IS NULL OR o.lane=?)" + (q.State == "active" ? " AND o.state NOT IN (3,7)" : "");
        object?[] args = [state, state, kind, kind, q.SetId, q.SetId, lane, lane];
        var total = Store.Db.Scalar<long>($"SELECT COUNT(*) FROM operation o WHERE {where}", args);
        var showSubjects = Store.Settings.LogSubjects;
        var rows = Store.Db.Query($"""
            SELECT o.id,o.kind,o.state,o.lane,o.set_id,IFNULL(a.id,''),IFNULL(f.path,''),o.mailbox_id,o.from_path,o.to_path,o.size,o.attempts,o.created,o.updated,o.next_attempt,
                   o.reason,o.error_class,o.error,i.subject,o.approval_id
            FROM operation o
            LEFT JOIN tracked_item i ON i.id=o.tracked_item_id
            LEFT JOIN source_folder f ON f.id=i.folder_id
            LEFT JOIN source_account a ON a.id=f.account_id
            WHERE {where}
            ORDER BY CASE WHEN o.state IN (3,7) THEN 1 ELSE 0 END, o.updated DESC LIMIT ? OFFSET ?
            """, r => new OperationView(r.L(0), r.E<OperationKind>(1).ToString(), r.E<OperationState>(2).ToString(), r.E<Lane>(3).ToString(), r.S(4), r.S(5), r.S(6), r.S(7), r.SN(8), r.SN(9),
                r.LN(10), r.I(11), r.D(12)!.Value, r.D(13)!.Value, r.L(14) > 0 ? r.D(14) : null, r.SN(15), r.SN(16), r.SN(17), showSubjects ? r.SN(18) : null, r.LN(19)),
            [.. args, Math.Clamp(q.Limit, 1, 2000), Math.Max(0, q.Offset)]);
        return new QueuePage(rows, total);
    }

    private List<ActivityRow> Activities(ActivityArgs q)
    {
        var limit = Math.Clamp(q.Limit, 1, 5000);
        if (string.IsNullOrWhiteSpace(q.Folder)) return Store.Activities(limit, q.Since, q.Account, q.Action, q.Outcome);
        // The folder test is done here, not in SQL: SQLite folds the case of unaccented letters only.
        var folder = PathUtil.Normalise(q.Folder);
        var result = new List<ActivityRow>();
        var before = long.MaxValue;
        while (result.Count < limit)
        {
            var page = Store.Db.Query("""
                SELECT id,at,account,folder,action,outcome,duration_ms,size,subject,detail FROM activity
                WHERE id<? AND at>=? AND (? IS NULL OR account=?) AND (? IS NULL OR action=?) AND (? IS NULL OR outcome=?)
                ORDER BY id DESC LIMIT 2000
                """, r => new ActivityRow(r.L(0), r.D(1)!.Value, r.SN(2), r.SN(3), r.S(4), r.S(5), r.LN(6), r.LN(7), r.SN(8), r.SN(9)),
                before, q.Since?.ToUnixTimeMilliseconds() ?? 0, q.Account, q.Account, q.Action, q.Action, q.Outcome, q.Outcome);
            if (page.Count == 0) break;
            before = page[^1].Id;
            result.AddRange(page.Where(r => ConcernsFolder(r, folder)).Take(limit - result.Count));
            if (page.Count < 2000) break;
        }
        return result;
    }

    /// <summary>The row's own folder is the given one or beneath it, or its detail (which names the destination) mentions the path as a whole folder path.</summary>
    public static bool ConcernsFolder(ActivityRow row, string folder)
    {
        if (row.Folder is { Length: > 0 } own)
        {
            var path = PathUtil.Normalise(own);
            if (PathUtil.Equal(path, folder) || PathUtil.IsDescendant(path, folder)) return true;
        }
        if (row.Detail is not { Length: > 0 } detail) return false;
        for (var i = detail.IndexOf(folder, StringComparison.OrdinalIgnoreCase); i >= 0; i = detail.IndexOf(folder, i + 1, StringComparison.OrdinalIgnoreCase))
        {
            var before = i == 0 ? '\0' : detail[i - 1];
            var end = i + folder.Length;
            var after = end >= detail.Length ? '\0' : detail[end];
            if (before is '/' or '\'' && after is '\0' or '/' or '\'') return true;
        }
        return false;
    }

    private int Cancel(IReadOnlyList<long> ids, string actor)
    {
        var n = 0;
        foreach (var id in ids)
            n += Store.Db.Exec("UPDATE operation SET state=?, updated=?, reason=? WHERE id=? AND state IN (0,4,5,6)", OperationState.Cancelled, Store.Now, Store.CancelledByEngineer, id);
        // In-flight and uncertain writes are never cancelled: their outcome must first be reconciled against the mailbox.
        Store.Audit(actor, "queue.cancel", $"requested={ids.Count} cancelled={n}");
        if (n > 0)
        {
            // The engine records the engineer's decision (the item is declined, not re-planned) at its next pass: make that now.
            engine.Context.RequestReplan();
            engine.Wake();
        }
        return n;
    }

    private void ResolveConflict(ResolveArgs q, string actor)
    {
        RequireReason(q.Reason);
        var conflict = Store.Conflict(q.Id) ?? throw new KeyNotFoundException("That conflict no longer exists.");
        if (conflict.Status != ConflictStatus.Open) return;
        if (conflict.Kind is ConflictKind.BulkChangeApproval or ConflictKind.SoftDeleteApproval or ConflictKind.FolderRestructure)
            throw new IpcException("This item is an approval request. Approve or reject it instead.", IpcErrors.Invalid);
        switch (q.Resolution.ToLowerInvariant())
        {
            case "copy":
                if (engine.Correlation.ResolveHeldOperation(q.Id, true, actor, q.Reason)) break;
                engine.Correlation.ResolveAmbiguousAsCopy(q.Id, actor, q.Reason);
                if (Store.Conflict(q.Id)?.Status == ConflictStatus.Open) Store.CloseConflict(q.Id, ConflictStatus.Acknowledged, "kept", q.Reason, actor);
                break;
            case "dismiss":
                if (engine.Correlation.ResolveHeldOperation(q.Id, false, actor, q.Reason)) break;
                // Nothing in the destination is changed: both copies stay where they are and the exception is recorded.
                Store.CloseConflict(q.Id, ConflictStatus.Acknowledged, "kept", q.Reason, actor);
                break;
            default:
                throw new ArgumentException("Resolution must be 'copy' or 'dismiss'.");
        }
        engine.Wake();
    }

    private List<ApprovalView> Approvals(ListArgs q)
    {
        var names = Store.Sets().ToDictionary(s => s.Id, s => s.Name);
        return Store.Db.Query($"SELECT id,kind,set_id,created,status,summary,items,decided,decided_by FROM approval {(q.OpenOnly ? "WHERE status='pending'" : "")} ORDER BY id DESC LIMIT ?",
            r => new ApprovalView(r.L(0), r.S(1), r.S(2), names.GetValueOrDefault(r.S(2), r.S(2)), r.D(3)!.Value, r.S(4), r.SN(5), r.I(6), r.D(7), r.SN(8)), Math.Clamp(q.Limit, 1, 5000));
    }

    // ---- sign-in configuration and local state ----------------------------------------------------------------

    private SignInConfig SignIn() => GetSignIn?.Invoke() ?? throw new IpcException("The sign-in configuration is not available in this host.", IpcErrors.Unavailable);

    private SignInConfig SetSignIn(SignInConfigArgs args, string actor)
    {
        var id = (args.EntraClientId ?? "").Trim();
        if (id.Length > 0 && !Guid.TryParse(id, out _)) throw new ArgumentException("The Entra application (client) id must be a GUID, or empty to use the one installed for this computer.");
        if (SetUserClientId == null) throw new IpcException("The sign-in configuration cannot be changed in this host.", IpcErrors.Unavailable);
        SetUserClientId(id);
        Store.Audit(actor, "signin.change", id.Length > 0 ? $"client id {id}" : "client id cleared (installation default)");
        engine.Wake();
        return SignIn();
    }

    private async Task<LocalStateRemoved> RemoveLocalStateAsync(RemoveLocalStateArgs args, string actor)
    {
        // Exact text, case-sensitive: this is the only way in, from the application and from the command line alike.
        if (!string.Equals(args.Confirmation, LocalState.ConfirmationText, StringComparison.Ordinal))
            throw new IpcException($"Removing the local migration state needs the exact confirmation text '{LocalState.ConfirmationText}'. Nothing was removed.", IpcErrors.Invalid);
        if (RemoveLocalState == null) throw new IpcException("Local state removal is not available in this host.", IpcErrors.Unavailable);
        Store.Audit(actor, "local-state.remove", "confirmed");
        _removing = true;
        try { return await RemoveLocalState(); }
        catch { _removing = false; throw; }
    }

    // ---- exports ---------------------------------------------------------------------------------------------

    private async Task<PathResult> ExportReportAsync(ReportArgs args, CancellationToken ct)
    {
        var formats = args.Format.ToLowerInvariant() switch
        {
            "pdf" => ReportFormats.Pdf, "csv" => ReportFormats.Csv, "json" => ReportFormats.Json, "all" or "" => ReportFormats.All,
            _ => throw new ArgumentException("Format must be pdf, csv, json or all."),
        };
        if (args.Kind.ToLowerInvariant() is not ("" or "summary" or "verification" or "cutover")) throw new ArgumentException("Kind must be summary, verification or cutover.");
        var directory = string.IsNullOrWhiteSpace(args.Path) ? paths.Reports : Path.GetFullPath(args.Path);
        if (File.Exists(directory)) throw new ArgumentException($"'{directory}' is a file. Give the folder the report is to be written into; the file name is chosen by MailBridge.");
        Directory.CreateDirectory(directory);
        // "cutover" runs a fresh check; otherwise the report uses the most recent stored verification and says so.
        CutoverReport? cutover = args.Kind.Equals("cutover", StringComparison.OrdinalIgnoreCase) ? await engine.CutoverCheckAsync(VerifyLevel.Standard, ct) : null;
        var verification = cutover?.Verification ?? (args.Kind.Equals("verification", StringComparison.OrdinalIgnoreCase) ? await engine.VerifyAsync(VerifyLevel.Standard, ct) : null);
        var model = ReportBuilder.Build(Store, engine.Status(), verification, cutover, new ReportOptions { Redact = args.Redact });
        var files = ReportExporter.Export(model, directory, formats);
        Store.Audit("user", "report.export", $"{args.Format} redacted={args.Redact} files={files.Count}");
        return new PathResult(files.Count == 1 ? files[0] : directory);
    }

    private static Dictionary<string, string> WithoutAccountIdentifier(Dictionary<string, string> settings) =>
        settings.Where(kv => !kv.Key.Equals("homeAccountId", StringComparison.OrdinalIgnoreCase)).ToDictionary(kv => kv.Key, kv => kv.Value, StringComparer.OrdinalIgnoreCase);

    /// <summary>Configuration without anything secret: passwords and tokens live outside the database and are not included.</summary>
    public object RedactedConfiguration() => new
    {
        product = "SnelsonServer MailBridge",
        version = MigrationEngine.Version,
        exported = DateTimeOffset.UtcNow,
        note = "Contains no passwords, tokens or message content. Passwords must be entered again, and Microsoft sign-ins repeated, on any other computer or Windows user.",
        job = Store.Job,
        settings = Store.Settings,
        sources = Store.SourceAccounts().Select(a => a with { Settings = WithoutAccountIdentifier(a.Settings) }),
        mailboxes = Store.TargetMailboxes().Select(m => m with { Settings = WithoutAccountIdentifier(m.Settings) }),
        sets = Store.Sets(),
        mappings = Store.Mappings(),
    };

    private string ExportConfiguration(string path)
    {
        path = Path.GetFullPath(path);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, JsonSerializer.Serialize(RedactedConfiguration(), new JsonSerializerOptions(J) { WriteIndented = true }));
        Store.Audit("user", "config.export", null);
        return path;
    }

    /// <summary>A support bundle: status, issues, recent activity without subjects, configuration without secrets, and the scrubbed logs.</summary>
    private string ExportDiagnostics(string path)
    {
        path = Path.GetFullPath(path);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        if (File.Exists(path)) File.Delete(path);
        var indented = new JsonSerializerOptions(J) { WriteIndented = true };
        using (var zip = ZipFile.Open(path, ZipArchiveMode.Create))
        {
            void Add(string name, object value)
            {
                using var w = new StreamWriter(zip.CreateEntry(name).Open());
                w.Write(JsonSerializer.Serialize(value, indented));
            }
            Add("status.json", engine.Status());
            Add("configuration.json", RedactedConfiguration());
            Add("issues.json", Store.Issues(false, 5000));
            Add("conflicts.json", Store.Conflicts(false, 5000));
            Add("activity.json", Store.Activities(5000).Select(x => x with { Subject = null }));
            Add("environment.json", new
            {
                os = System.Runtime.InteropServices.RuntimeInformation.OSDescription,
                runtime = System.Runtime.InteropServices.RuntimeInformation.FrameworkDescription,
                architecture = System.Runtime.InteropServices.RuntimeInformation.ProcessArchitecture.ToString(),
                freeDiskBytes = engine.Context.FreeDiskBytes(),
            });
            if (Directory.Exists(paths.Logs))
                foreach (var f in Directory.GetFiles(paths.Logs, "*.log").OrderByDescending(f => f).Take(7))
                {
                    using var w = new StreamWriter(zip.CreateEntry("logs/" + Path.GetFileName(f)).Open());
                    using var r = new StreamReader(new FileStream(f, FileMode.Open, FileAccess.Read, FileShare.ReadWrite));
                    while (r.ReadLine() is { } line) w.WriteLine(FileLog.Scrub(line));   // scrubbed a second time on the way out
                }
        }
        Store.Audit("user", "diagnostics.export", null);
        log.Write("info", "Diagnostics bundle exported.");
        return path;
    }
}
