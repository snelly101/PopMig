using MailBridge.Auth;

namespace MailBridge.Hosting;

/// <summary>Where MailBridge keeps things. Everything is on this computer; nothing is stored anywhere else.</summary>
public sealed class AppPaths
{
    public const string Vendor = "SnelsonServer", Product = "MailBridge";

    /// <summary>Per-user state: database, protected secrets, token cache, logs, temporary spool.</summary>
    public string UserData { get; }
    /// <summary>Machine-wide, non-secret: health snapshots for the RMM.</summary>
    public string MachineData { get; }

    public AppPaths(string? userData = null, string? machineData = null)
    {
        UserData = userData ?? Environment.GetEnvironmentVariable("MAILBRIDGE_DATA")
            ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), Vendor, Product);
        MachineData = machineData ?? Environment.GetEnvironmentVariable("MAILBRIDGE_MACHINE_DATA")
            ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), Vendor, Product);
    }

    public string Database => Path.Combine(UserData, "state.db");
    public string Secrets => Path.Combine(UserData, "secrets");
    public string Identity => Path.Combine(UserData, "identity");
    public string Logs => Path.Combine(UserData, "logs");
    public string Temp => Path.Combine(UserData, "spool");
    public string Reports => Path.Combine(UserData, "reports");
    public string HealthDirectory => Path.Combine(MachineData, "Health");

    /// <summary>
    /// The current Windows user as a file-name-safe key: <c>DOMAIN_user</c>, or just the user name when there is
    /// no domain.
    /// THE RULE (stated here and in deploy/Get-MailBridgeHealth.ps1, function ConvertTo-UserKey; keep the two
    /// the same): the name is DOMAIN, '_' and the user name; then every UTF-16 character for which
    /// System.Char.IsLetterOrDigit is false and which is not '_', '-' or '.' is replaced by '_'. Nothing is
    /// removed, trimmed or case-folded.
    /// </summary>
    public static string UserKey() => UserKey(Environment.UserDomainName, Environment.UserName);

    public static string UserKey(string? domain, string user)
    {
        var name = string.IsNullOrEmpty(domain) ? user : domain + "_" + user;
        return string.Concat(name.Select(c => char.IsLetterOrDigit(c) || c is '_' or '-' or '.' ? c : '_'));
    }

    public string HealthFile => Path.Combine(HealthDirectory, UserKey() + ".json");

    public void EnsureUserDirectories()
    {
        foreach (var d in new[] { UserData, Secrets, Identity, Logs, Temp, Reports }) Directory.CreateDirectory(d);
    }
}

/// <summary>
/// Installation-wide defaults. They live in the registry only (HKLM, 64-bit view), which standard users can
/// read and only administrators can write; the deployment script writes them. Contains no secrets.
/// </summary>
public sealed record MachineConfig
{
    public string EntraClientId { get; init; } = "";
    public bool UseBroker { get; init; } = true;
    public bool HealthSnapshots { get; init; } = true;

    public const string RegistryKey = @"SOFTWARE\SnelsonServer\MailBridge";

    public static MachineConfig Load(AppPaths paths)
    {
        var config = new MachineConfig();
        if (!OperatingSystem.IsWindows()) return config;
        try
        {
            using var hklm = Microsoft.Win32.RegistryKey.OpenBaseKey(Microsoft.Win32.RegistryHive.LocalMachine, Microsoft.Win32.RegistryView.Registry64);
            using var key = hklm.OpenSubKey(RegistryKey);
            if (key?.GetValue("EntraClientId") is string id && Guid.TryParse(id, out _)) config = config with { EntraClientId = id };
            if (key?.GetValue("UseBroker") is int broker) config = config with { UseBroker = broker != 0 };
            if (key?.GetValue("HealthSnapshots") is int health) config = config with { HealthSnapshots = health != 0 };
        }
        catch (Exception ex) when (ex is System.Security.SecurityException or UnauthorizedAccessException or IOException) { }
        return config;
    }

    public EntraOptions ToEntra(string userOverrideClientId = "") =>
        new() { ClientId = userOverrideClientId.Length > 0 ? userOverrideClientId : EntraClientId, UseBroker = UseBroker };
}
