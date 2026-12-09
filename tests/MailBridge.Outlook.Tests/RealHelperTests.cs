using MailBridge.Connectors.Outlook;
using MailBridge.Core;
using MailBridge.Outlook.Protocol;

namespace MailBridge.Outlook.Tests;

/// <summary>
/// Starts the real, published helper executables (x64 and x86) through the production client. Runs only on
/// Windows when MAILBRIDGE_PUBLISH_DIR points at a publish layout; otherwise it returns at once and proves
/// nothing. On a machine without Outlook it proves that both helpers start, speak the protocol and report
/// "Outlook is not running" as unavailability. It does not prove anything about reading Outlook.
/// </summary>
public class RealHelperTests
{
    [Theory]
    [InlineData("x64", 64)]
    [InlineData("x86", 32)]
    public async Task Published_helper_starts_and_answers_and_reports_outlook_honestly(string directory, int bitness)
    {
        var layout = Environment.GetEnvironmentVariable("MAILBRIDGE_PUBLISH_DIR");
        if (!OperatingSystem.IsWindows() || string.IsNullOrWhiteSpace(layout)) return;
        var path = Path.Combine(layout, "OutlookHelper", directory, "MailBridge.OutlookHelper.exe");
        Assert.True(File.Exists(path), "Missing " + path);

        await using var lease = SharedOutlookHelper.Acquire(path);
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        var hello = await lease.Client.HelloAsync(cts.Token);
        Assert.Equal(OutlookProtocol.Version, hello.ProtocolVersion);
        Assert.Equal(bitness, hello.HelperBitness);
        await lease.Client.PingAsync(cts.Token);
        if (hello.OutlookRunning) return;   // a developer's own computer: nothing more to assert here

        var ex = await Assert.ThrowsAnyAsync<Exception>(() => lease.Client.ListProfilesAndStoresAsync(cts.Token));
        Assert.IsType<ProviderUnavailableException>(ex);
        Assert.Equal(1, lease.Client.StartCount);   // the helper did not crash and restart
    }
}
