using MailBridge.Outlook.Protocol;

namespace MailBridge.Connectors.Outlook;

/// <summary>One store of the running Outlook profile as the account wizard offers it.</summary>
/// <param name="Name">The store's display name in Outlook.</param>
/// <param name="Address">The first account that delivers into it, or empty.</param>
/// <param name="Detail">One line for the list: kind, data file, delivering accounts, profile.</param>
/// <param name="Settings">The connector settings to save with the account (see <see cref="OutlookSourceConnector"/>).</param>
/// <param name="Warnings">Everything the engineer should know before mapping this store.</param>
public sealed record DiscoveredOutlookStore(string Name, string Address, string Detail, Dictionary<string, string> Settings, IReadOnlyList<string> Warnings);

/// <summary>
/// Turns what the helper reports about the running profile, and what the registry says about the profiles that
/// exist, into the list the account wizard shows. Pure data shaping: nothing here talks to Outlook.
/// </summary>
public static class OutlookDiscovery
{
    public static IReadOnlyList<DiscoveredOutlookStore> Describe(ListProfilesAndStoresResult listing, OutlookProfileList profiles)
    {
        var general = new List<string>(listing.Warnings);
        general.AddRange(ProfileWarnings(listing.ProfileName, listing.DefaultProfileName, profiles));

        var stores = new List<DiscoveredOutlookStore>(listing.Stores.Count);
        foreach (var s in listing.Stores)
        {
            var settings = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["storeId"] = s.StoreId, ["profile"] = listing.ProfileName };
            if (!string.IsNullOrEmpty(s.FilePath)) settings["storeFile"] = s.FilePath;
            if (s.DeliveryFolders.Count > 0)
            {
                settings["deliveryFolderIds"] = string.Join(';', s.DeliveryFolders.Select(f => f.FolderId));
                settings["deliveryFolderAccounts"] = string.Join(';', s.DeliveryFolders.Select(f => $"{f.FolderId}={string.Join(',', f.Accounts.Select(CleanAddress))}"));
            }

            var warnings = s.Warnings.ToList();
            if (s.SharedByMultipleAccounts)
                warnings.Add("Several accounts deliver into this one data file. Their mail cannot be told apart by account; map by folder.");
            warnings.AddRange(general);

            var detail = s.Kind
                         + (string.IsNullOrEmpty(s.FilePath) ? "" : $" · {s.FilePath}")
                         + (s.DeliveryAccounts.Count > 0 ? $" · delivers {string.Join(", ", s.DeliveryAccounts)}" : "")
                         + (listing.ProfileName.Length > 0 ? $" · profile '{listing.ProfileName}'" : "");
            stores.Add(new DiscoveredOutlookStore(s.DisplayName, s.DeliveryAccounts.FirstOrDefault() ?? "", detail, settings, warnings.Distinct().ToList()));
        }
        return stores;
    }

    /// <summary>
    /// What the engineer needs to know about profiles. Outlook runs one profile per session and only that profile's
    /// stores can be listed; the others are named so that nobody concludes their mail does not exist.
    /// </summary>
    public static IReadOnlyList<string> ProfileWarnings(string runningProfile, string? defaultProfile, OutlookProfileList profiles)
    {
        var warnings = new List<string>();
        var running = runningProfile ?? "";
        if (profiles.Names.Count == 0)
        {
            // The probe found nothing although Outlook is running with a profile: fall back to what Outlook itself reports.
            warnings.Add($"The list of Outlook profiles on this computer could not be read{(profiles.Problem is { Length: > 0 } why ? $" ({why})" : "")}. Only the profile Outlook is running with{(running.Length > 0 ? $" ('{running}')" : "")} is shown; if this user has other profiles, their data files are not listed here.");
        }
        else
        {
            var others = profiles.Names.Where(n => !string.Equals(n, running, StringComparison.OrdinalIgnoreCase)).ToList();
            if (others.Count > 0)
                warnings.Add($"This user has {others.Count} other Outlook profile(s): {string.Join(", ", others.Select(n => $"'{n}'"))}. Outlook uses one profile at a time, so only the data files of '{running}' are listed. To migrate from another profile, close Outlook, start it with that profile and search again.");
        }
        var preferred = !string.IsNullOrEmpty(defaultProfile) ? defaultProfile : profiles.DefaultProfile;
        if (!string.IsNullOrEmpty(preferred) && running.Length > 0 && !string.Equals(preferred, running, StringComparison.OrdinalIgnoreCase))
            warnings.Add($"Outlook is running with profile '{running}', but its default profile is '{preferred}'. After a restart Outlook opens '{preferred}' unless the user chooses otherwise, and these data files can only be read while '{running}' is running. MailBridge never changes the default profile.");
        return warnings;
    }

    /// <summary>The settings form of the delivery folders ("deliveryFolderIds" and "deliveryFolderAccounts"), parsed.</summary>
    public static IReadOnlyDictionary<string, IReadOnlyList<string>> ParseDeliveryFolders(string? folderIds, string? folderAccounts)
    {
        var map = new Dictionary<string, IReadOnlyList<string>>(StringComparer.OrdinalIgnoreCase);
        foreach (var id in (folderIds ?? "").Split([';', ','], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            map[id] = [];
        foreach (var entry in (folderAccounts ?? "").Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var equals = entry.IndexOf('=');
            if (equals <= 0) continue;
            var id = entry[..equals].Trim();
            var accounts = entry[(equals + 1)..].Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            if (id.Length > 0) map[id] = accounts;
        }
        return map;
    }

    public static IReadOnlyDictionary<string, IReadOnlyList<string>> DeliveryFolderMap(IEnumerable<DeliveryFolderDto> folders)
    {
        var map = new Dictionary<string, IReadOnlyList<string>>(StringComparer.OrdinalIgnoreCase);
        foreach (var f in folders)
            if (f.FolderId.Length > 0) map[f.FolderId] = f.Accounts.Select(CleanAddress).Where(a => a.Length > 0).ToList();
        return map;
    }

    /// <summary>An address as it can be stored in the settings string: the separators used there cannot occur in it.</summary>
    private static string CleanAddress(string address) => address.Replace(";", "").Replace(",", "").Replace("=", "").Trim();
}
