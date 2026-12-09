using MailBridge.Auth;
using MailBridge.Core;
using MailBridge.Ipc;
using MailBridge.Storage;

namespace MailBridge.Hosting;

/// <summary>
/// Confirmed local state removal for one Windows user: the state database, stored source passwords, cached
/// Microsoft sign-ins, the temporary spool and the logs. It works with a running agent (which stops its engine
/// first) and without one (for a database that no longer opens). Exported reports and the window's preferences
/// are left alone. Nothing here can reach mailbox content: it only deletes files below the user's own
/// MailBridge data folder, and it never follows a junction or symbolic link out of it.
/// </summary>
public static class LocalStateRemover
{
    private static IEnumerable<(string What, string Path, bool Directory)> Targets(AppPaths paths)
    {
        yield return ("Migration state database (what was copied, ownership of copies, journal, audit trail)", paths.Database, false);
        yield return ("Migration state database (write-ahead log)", paths.Database + "-wal", false);
        yield return ("Migration state database (shared memory file)", paths.Database + "-shm", false);
        yield return ("Stored source passwords", paths.Secrets, true);
        yield return ("Cached Microsoft sign-ins", paths.Identity, true);
        yield return ("Temporary message files", paths.Temp, true);
        yield return ("Logs", paths.Logs, true);
    }

    public static LocalStatePreview Preview(AppPaths paths)
    {
        var items = new List<LocalStateItem>();
        foreach (var (what, path, directory) in Targets(paths))
        {
            if (directory)
            {
                if (!Directory.Exists(path)) continue;
                var (bytes, files) = Measure(new DirectoryInfo(path));
                items.Add(new LocalStateItem(what, path, bytes, files));
            }
            else if (File.Exists(path)) items.Add(new LocalStateItem(what, path, new FileInfo(path).Length, 1));
        }
        return new LocalStatePreview(LocalState.Warning, LocalState.ConfirmationText, paths.UserData, items,
        [
            $"Exported reports in {paths.Reports}",
            "The window's own preferences (ui-state.json)",
            "Everything in Outlook, in PST files, on the source mail server and in Microsoft 365",
        ]);
    }

    private static (long Bytes, int Files) Measure(DirectoryInfo directory)
    {
        long bytes = 0; var files = 0;
        try
        {
            if (IsLink(directory)) return (0, 0);
            foreach (var entry in directory.EnumerateFileSystemInfos())
            {
                if (entry is DirectoryInfo d) { var (b, f) = Measure(d); bytes += b; files += f; }
                else if (entry is FileInfo file) { bytes += file.Length; files++; }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        return (bytes, files);
    }

    private static bool IsLink(FileSystemInfo info) => (info.Attributes & FileAttributes.ReparsePoint) != 0 || info.LinkTarget != null;

    /// <summary>Every Entra application (client) id this user's configuration refers to: needed to sign its cached accounts out.</summary>
    public static IReadOnlyList<string> ClientIds(Store? store, MachineConfig machine)
    {
        var ids = new List<string> { machine.EntraClientId };
        if (store != null)
        {
            ids.Add(store.GetMeta(AgentHost.UserClientIdKey) ?? "");
            ids.AddRange(store.TargetMailboxes().Select(m => m.Setting("clientId")));
            ids.AddRange(store.SourceAccounts().Select(a => a.Setting(SourceAuth.ClientIdSetting)));
        }
        return ids.Where(id => Guid.TryParse(id, out _)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
    }

    /// <summary>
    /// Deletes the files. The caller has stopped the engine and closed the database. Whatever cannot be
    /// deleted (still open in another program) is reported, never silently skipped.
    /// </summary>
    public static LocalStateRemoved DeleteFiles(AppPaths paths)
    {
        var removed = new List<string>();
        var remaining = new List<string>();
        foreach (var (what, path, directory) in Targets(paths))
        {
            if (directory)
            {
                if (!Directory.Exists(path)) continue;
                var before = remaining.Count;
                DeleteTree(new DirectoryInfo(path), remaining);
                if (remaining.Count == before) removed.Add($"{what}: {path}");
            }
            else if (File.Exists(path))
            {
                if (DeleteFile(new FileInfo(path), remaining)) removed.Add($"{what}: {path}");
            }
        }
        var note = remaining.Count == 0
            ? "The local migration state was removed. No mailbox content was touched."
            : "Some files could not be removed because they are in use. Close MailBridge for this user and run the removal again. No mailbox content was touched.";
        return new LocalStateRemoved(removed, remaining, note);
    }

    private static void DeleteTree(DirectoryInfo directory, List<string> remaining)
    {
        try
        {
            // A junction or symbolic link is removed as a link. Its target is never entered.
            if (IsLink(directory)) { directory.Delete(); return; }
            foreach (var entry in directory.EnumerateFileSystemInfos())
            {
                if (entry is DirectoryInfo d) DeleteTree(d, remaining);
                else if (entry is FileInfo f) DeleteFile(f, remaining);
            }
            directory.Delete();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            remaining.Add($"{directory.FullName}: {ex.Message}");
        }
    }

    private static bool DeleteFile(FileInfo file, List<string> remaining)
    {
        try
        {
            if (!IsLink(file) && (file.Attributes & FileAttributes.ReadOnly) != 0) file.Attributes &= ~FileAttributes.ReadOnly;
            file.Delete();
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            remaining.Add($"{file.FullName}: {ex.Message}");
            return false;
        }
    }

    /// <summary>
    /// Removal when no agent is running for this user (the caller has made sure of that). The database is opened
    /// only to learn which sign-ins to remove; if it cannot be opened it is deleted all the same.
    /// </summary>
    public static async Task<LocalStateRemoved> RemoveWithoutAgentAsync(AppPaths paths)
    {
        IReadOnlyList<string> clientIds = [];
        var machine = MachineConfig.Load(paths);
        if (File.Exists(paths.Database))
        {
            try
            {
                using var store = new Store(paths.Database);
                clientIds = ClientIds(store, machine);
            }
            catch (Exception ex) when (ex is IOException or InvalidOperationException or UnauthorizedAccessException or System.Data.Common.DbException)
            {
                clientIds = ClientIds(null, machine);
            }
        }
        else clientIds = ClientIds(null, machine);
        if (Directory.Exists(paths.Identity))
            await new MicrosoftIdentity(machine.ToEntra(), paths.Identity).SignOutEverythingAsync(clientIds).ConfigureAwait(false);
        return DeleteFiles(paths);
    }
}
