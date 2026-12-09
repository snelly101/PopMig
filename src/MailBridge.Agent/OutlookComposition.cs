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
        // Creating the factory also clears out converted messages and work directories that an earlier run of the
        // agent or of the helper left in the spool directory (a crash, a kill, a conversion nobody waited for).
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
            // Outlook only reports the profile it is running with. The other profiles of this user are read from the
            // registry (read-only) so that they can at least be named; if that fails the list says so.
            var profiles = OutlookEnvironment.ListProfiles();
            return OutlookDiscovery.Describe(listing, profiles)
                .Select(s => new DiscoveredSource(SourceKind.Outlook, s.Name, s.Address, s.Detail, s.Settings, s.Warnings))
                .ToList();
        }
    }
}
