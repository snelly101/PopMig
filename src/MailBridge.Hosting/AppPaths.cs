using System.Text.Json;
using MailBridge.Auth;

namespace MailBridge.Hosting;

/// <summary>Where MailBridge keeps things. Everything is on this computer; nothing is stored anywhere else.</summary>
public sealed class AppPaths
{
    public const string Vendor = "SnelsonServer", Product = "MailBridge";

    /// <summary>Per-user state: database, protected secrets, token cache, logs, temporary spool.</summary>
    public string UserData { get; }
    /// <summary>Machine-wide, non-secret: installation defaults and health snapshots for the RMM.</summary>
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
    public string MachineConfig => Path.Combine(MachineData, "config.json");
    public string HealthDirectory => Path.Combine(MachineData, "Health");

    public static string UserKey()
    {
        var domain = Environment.UserDomainName;
        var name = string.IsNullOrEmpty(domain) ? Environment.UserName : domain + "_" + Environment.UserName;
        return string.Concat(name.Select(c => char.IsLetterOrDigit(c) || c is '_' or '-' or '.' ? c : '_'));
    }

    public string HealthFile => Path.Combine(HealthDirectory, UserKey() + ".json");

    public void EnsureUserDirectories()
    {
        foreach (var d in new[] { UserData, Secrets, Identity, Logs, Temp, Reports }) Directory.CreateDirectory(d);
    }
}

/// <summary>Installation-wide defaults written by the installer. Contains no secrets.</summary>
public sealed record MachineConfig
{
    public string EntraClientId { get; init; } = "";
    public bool UseBroker { get; init; } = true;
    public bool HealthSnapshots { get; init; } = true;

    public const string RegistryKey = @"SOFTWARE\SnelsonServer\MailBridge";

    /// <summary>
    /// Installation defaults: the registry values written by the deployment script (HKLM, 64-bit view) win;
    /// a config.json in the machine data folder is the alternative for hand-built set-ups.
    /// </summary>
    public static MachineConfig Load(AppPaths paths)
    {
        var config = LoadFile(paths);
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

    private static MachineConfig LoadFile(AppPaths paths)
    {
        try
        {
            if (File.Exists(paths.MachineConfig))
                return JsonSerializer.Deserialize<MachineConfig>(File.ReadAllText(paths.MachineConfig), new JsonSerializerOptions(JsonSerializerDefaults.Web)) ?? new();
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException) { }
        return new();
    }

    public EntraOptions ToEntra(string userOverrideClientId = "") =>
        new() { ClientId = userOverrideClientId.Length > 0 ? userOverrideClientId : EntraClientId, UseBroker = UseBroker };
}
