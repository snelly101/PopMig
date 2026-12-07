using MailBridge.Connectors.Outlook;
using MailBridge.Core;
using MailBridge.Hosting;
using MailBridge.Ipc;

namespace MailBridge.Agent;

/// <summary>
/// Wires the Classic Outlook connector. Outlook is reached through a small helper process whose bitness
/// matches the installed Outlook; the helper only attaches to the user's running Outlook and only reads.
/// </summary>
public static class OutlookComposition
{
    public static void Register(SourceFactory sources, AppPaths paths)
    {
        var installation = OutlookEnvironment.Detect();
        var helper = OutlookEnvironment.HelperPath(AppContext.BaseDirectory, installation.ClassicBitness, Environment.Is64BitOperatingSystem);
        var factory = new OutlookSourceConnectorFactory(helper, paths.Temp);
        sources.Register(SourceKind.Outlook, account =>
        {
            if (!installation.ComAutomationAvailable)
                throw new ProviderUnavailableException(installation.Summary);
            if (!File.Exists(helper))
                throw new ProviderUnavailableException("The Outlook helper is missing from the installation. Repair MailBridge from Apps & features.");
            return factory.Create(account);
        }, new Discovery(installation, helper));
    }

    private sealed class Discovery(OutlookInstallation installation, string helper) : ISourceDiscovery
    {
        public SourceKind Kind => SourceKind.Outlook;

        public async Task<IReadOnlyList<DiscoveredSource>> DiscoverAsync(CancellationToken ct)
        {
            if (!installation.ComAutomationAvailable) throw new ProviderUnavailableException(installation.Summary);
            if (!File.Exists(helper)) throw new ProviderUnavailableException("The Outlook helper is missing from the installation. Repair MailBridge from Apps & features.");
            await using var lease = SharedOutlookHelper.Acquire(helper);
            var listing = await lease.Client.ListProfilesAndStoresAsync(ct);
            return listing.Stores.Select(s =>
            {
                var settings = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["storeId"] = s.StoreId, ["profile"] = listing.ProfileName };
                if (!string.IsNullOrEmpty(s.FilePath)) settings["storeFile"] = s.FilePath;
                var warnings = s.Warnings.ToList();
                if (s.SharedByMultipleAccounts)
                    warnings.Add("Several accounts deliver into this one data file. Their mail cannot be told apart by account; map by folder.");
                var detail = $"{s.Kind}" + (string.IsNullOrEmpty(s.FilePath) ? "" : $" · {s.FilePath}") + (s.DeliveryAccounts.Count > 0 ? $" · delivers {string.Join(", ", s.DeliveryAccounts)}" : "");
                return new DiscoveredSource(SourceKind.Outlook, s.DisplayName, s.DeliveryAccounts.FirstOrDefault() ?? "", detail, settings, warnings);
            }).ToList();
        }
    }
}
