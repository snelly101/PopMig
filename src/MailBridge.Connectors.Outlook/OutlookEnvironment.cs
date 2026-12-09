using Microsoft.Win32;

namespace MailBridge.Connectors.Outlook;

public enum ProbeHive { LocalMachine, CurrentUser }

/// <summary>The few facts about the machine that detection needs. Abstracted so the decision logic can be tested anywhere.</summary>
public interface IOutlookProbe
{
    /// <summary>Reads a registry value as text (DWORDs as decimal). <paramref name="valueName"/> null reads the default value. Null when absent.</summary>
    string? RegistryValue(ProbeHive hive, bool view32, string key, string? valueName);
    IReadOnlyList<string> RegistrySubKeys(ProbeHive hive, bool view32, string key);
    bool FileExists(string path);
    /// <summary>Opens a file for reading, or returns null when it cannot be opened.</summary>
    Stream? OpenRead(string path);
    /// <summary>%LOCALAPPDATA% of the current user, or null.</summary>
    string? LocalAppData { get; }
    bool Is64BitOperatingSystem { get; }
}

/// <summary>What was found on this machine. Every field comes from documented-but-unverified probes: see docs/outlook-connector.md.</summary>
public sealed record OutlookInstallation
{
    /// <summary>Classic Outlook (the Win32 application with the COM object model) is installed.</summary>
    public bool ClassicInstalled { get; init; }
    public string? ClassicPath { get; init; }
    /// <summary>32 or 64; null when it could not be determined.</summary>
    public int? ClassicBitness { get; init; }
    /// <summary>Which probe produced <see cref="ClassicBitness"/>, for the diagnostics page.</summary>
    public string? BitnessSource { get; init; }
    /// <summary>The "new Outlook for Windows" app is installed for this user.</summary>
    public bool NewOutlookInstalled { get; init; }
    /// <summary>The user has switched Classic Outlook's "Try the new Outlook" toggle on.</summary>
    public bool NewOutlookToggledOn { get; init; }

    /// <summary>New Outlook is the only Outlook on the machine: there is nothing MailBridge can automate.</summary>
    public bool OnlyNewOutlook => NewOutlookInstalled && !ClassicInstalled;

    /// <summary>The Outlook source can work at all (Classic Outlook must additionally be running when it is used).</summary>
    public bool ComAutomationAvailable => ClassicInstalled;

    /// <summary>A sentence for the account wizard; British English, no jargon beyond product names.</summary>
    public string Summary
    {
        get
        {
            if (OnlyNewOutlook)
                return "Only the new Outlook for Windows is installed. It has no COM automation interface, so MailBridge cannot read mail through it. " +
                       "Use a direct IMAP or POP3 connection to the old mail server, or add the PST data file directly, instead.";
            if (!ClassicInstalled)
                return "Classic Outlook is not installed on this computer. Use a direct IMAP or POP3 connection, or add a PST data file directly.";
            var bitness = ClassicBitness is { } b ? $"{b}-bit" : "unknown bitness";
            var text = $"Classic Outlook is installed ({bitness}).";
            if (NewOutlookToggledOn)
                text += " The \"new Outlook\" switch is on: MailBridge can only read mail while Classic Outlook itself is the running application.";
            return text;
        }
    }
}

/// <summary>
/// The MAPI profiles that exist for the current Windows user, as far as the registry shows them. Outlook itself
/// only ever reports the profile it is running with, so this is the one way to tell the engineer that others exist.
/// </summary>
public sealed record OutlookProfileList
{
    public IReadOnlyList<string> Names { get; init; } = [];
    /// <summary>The profile the registry marks as default, when it marks one.</summary>
    public string? DefaultProfile { get; init; }
    /// <summary>The key the names were read from, for the diagnostics page.</summary>
    public string? Source { get; init; }
    /// <summary>Why <see cref="Names"/> is empty, when it is.</summary>
    public string? Problem { get; init; }
}

/// <summary>
/// Detection of the Outlook installation. All probes are read-only. Nothing here starts Outlook.
///
/// Registry values read (ALL NEED LIVE VALIDATION on real Outlook x86 and x64 installations, MSI and Click-to-Run;
/// see docs/compatibility.md §7.1 and §7.5):
///   HKLM\SOFTWARE\Microsoft\Windows\CurrentVersion\App Paths\OUTLOOK.EXE   (default)   path of Classic Outlook; both registry views
///   HKLM\SOFTWARE\Classes\Outlook.Application\CLSID                        (default)   the automation ProgID is registered
///   HKLM\SOFTWARE\Microsoft\Office\ClickToRun\Configuration                Platform    "x86" | "x64" for Click-to-Run Office
///   HKLM\SOFTWARE\Microsoft\Office\{16.0,15.0,14.0}\Outlook                Bitness     "x86" | "x64" (documented for 14.0 only); both views
///   HKCU\Software\Microsoft\Office\16.0\Outlook\Preferences                UseNewOutlook  1 when the user toggled to new Outlook
///   HKCU\Software\Classes\Local Settings\Software\Microsoft\Windows\CurrentVersion\AppModel\Repository\Packages\Microsoft.OutlookForWindows_*
///                                                                                      the new Outlook app package is registered for the user
/// Files probed: the OUTLOOK.EXE named by App Paths (its PE header gives the bitness and is preferred over any
/// registry value) and %LOCALAPPDATA%\Microsoft\WindowsApps\olk.exe (app execution alias of new Outlook).
/// </summary>
public static class OutlookEnvironment
{
    public const string HelperFileName = "MailBridge.OutlookHelper.exe";

    private const string AppPathsKey = @"SOFTWARE\Microsoft\Windows\CurrentVersion\App Paths\OUTLOOK.EXE";
    private const string ProgIdKey = @"SOFTWARE\Classes\Outlook.Application\CLSID";
    private const string ClickToRunKey = @"SOFTWARE\Microsoft\Office\ClickToRun\Configuration";
    private const string PreferencesKey = @"Software\Microsoft\Office\16.0\Outlook\Preferences";
    private const string PackagesKey = @"Software\Classes\Local Settings\Software\Microsoft\Windows\CurrentVersion\AppModel\Repository\Packages";
    private static readonly string[] OfficeVersions = ["16.0", "15.0", "14.0"];

    /// <summary>Detects the installation on this computer. On anything but Windows the answer is "nothing installed".</summary>
    public static OutlookInstallation Detect() => OperatingSystem.IsWindows() ? Detect(new WindowsProbe()) : new OutlookInstallation();

    private const string LegacyProfilesKey = @"Software\Microsoft\Windows NT\CurrentVersion\Windows Messaging Subsystem\Profiles";
    private static readonly string[] ProfileOfficeVersions = ["16.0", "15.0"];

    /// <summary>The Outlook profiles of the current user. On anything but Windows there are none.</summary>
    public static OutlookProfileList ListProfiles() =>
        OperatingSystem.IsWindows() ? ListProfiles(new WindowsProbe()) : new OutlookProfileList { Problem = "this is not a Windows computer" };

    /// <summary>
    /// Reads the profile names from the registry; nothing is written and nothing is opened in Outlook. Keys read
    /// (NEED LIVE VALIDATION on Outlook x86 and x64, Click-to-Run and MSI; see docs/compatibility.md §7.5):
    ///   HKCU\Software\Microsoft\Office\{16.0,15.0}\Outlook\Profiles            one subkey per profile (Outlook 2013 and later)
    ///   HKCU\Software\Microsoft\Office\{16.0,15.0}\Outlook      DefaultProfile     name of the default profile
    ///   HKCU\Software\Microsoft\Windows NT\CurrentVersion\Windows Messaging Subsystem\Profiles   the same, Outlook 2010 and earlier
    /// The first location that holds any profile is used. HKCU\Software is not redirected between the 32-bit and the
    /// 64-bit registry view, so one read serves both Outlook bitnesses. If nothing can be read the result is empty
    /// with a reason, and the caller shows the running profile only.
    /// </summary>
    public static OutlookProfileList ListProfiles(IOutlookProbe probe)
    {
        try
        {
            foreach (var version in ProfileOfficeVersions)
            {
                var outlook = $@"Software\Microsoft\Office\{version}\Outlook";
                var names = probe.RegistrySubKeys(ProbeHive.CurrentUser, false, outlook + @"\Profiles");
                if (names.Count == 0) continue;
                return new OutlookProfileList
                {
                    Names = [.. names.Where(n => !string.IsNullOrWhiteSpace(n)).OrderBy(n => n, StringComparer.OrdinalIgnoreCase)],
                    DefaultProfile = Unquote(probe.RegistryValue(ProbeHive.CurrentUser, false, outlook, "DefaultProfile")),
                    Source = @"HKCU\" + outlook + @"\Profiles",
                };
            }
            var legacy = probe.RegistrySubKeys(ProbeHive.CurrentUser, false, LegacyProfilesKey);
            if (legacy.Count > 0)
                return new OutlookProfileList
                {
                    Names = [.. legacy.Where(n => !string.IsNullOrWhiteSpace(n)).OrderBy(n => n, StringComparer.OrdinalIgnoreCase)],
                    DefaultProfile = Unquote(probe.RegistryValue(ProbeHive.CurrentUser, false, LegacyProfilesKey, "DefaultProfile")),
                    Source = @"HKCU\" + LegacyProfilesKey,
                };
            return new OutlookProfileList { Problem = "no Outlook profile was found in the registry of this user" };
        }
        catch (Exception ex) when (ex is System.Security.SecurityException or UnauthorizedAccessException or IOException or InvalidOperationException)
        {
            return new OutlookProfileList { Problem = $"the registry could not be read: {ex.Message}" };
        }
    }

    public static OutlookInstallation Detect(IOutlookProbe probe)
    {
        // --- Classic Outlook: where is OUTLOOK.EXE? ---
        string? path = null;
        foreach (var view32 in new[] { false, true })
        {
            var candidate = Unquote(probe.RegistryValue(ProbeHive.LocalMachine, view32, AppPathsKey, null));
            if (candidate != null && probe.FileExists(candidate)) { path = candidate; break; }
        }
        var progId = probe.RegistryValue(ProbeHive.LocalMachine, false, ProgIdKey, null) ?? probe.RegistryValue(ProbeHive.LocalMachine, true, ProgIdKey, null);
        var classic = path != null || !string.IsNullOrWhiteSpace(progId);

        // --- Bitness: PE header first, then Click-to-Run, then the per-version Bitness value. ---
        int? bitness = null;
        string? source = null;
        if (path != null)
        {
            try
            {
                using var stream = probe.OpenRead(path);
                if (stream != null && BitnessOfMachine(ReadPeMachine(stream)) is { } pe) { bitness = pe; source = "PE header of " + path; }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
        if (bitness == null && classic && ParseBitness(probe.RegistryValue(ProbeHive.LocalMachine, false, ClickToRunKey, "Platform")) is { } c2r)
        {
            bitness = c2r;
            source = @"HKLM\" + ClickToRunKey + @"\Platform";
        }
        if (bitness == null && classic)
        {
            foreach (var version in OfficeVersions)
            {
                var key = $@"SOFTWARE\Microsoft\Office\{version}\Outlook";
                foreach (var view32 in new[] { false, true })
                {
                    if (ParseBitness(probe.RegistryValue(ProbeHive.LocalMachine, view32, key, "Bitness")) is not { } value) continue;
                    bitness = value;
                    source = $@"HKLM\{(view32 ? @"SOFTWARE\Wow6432Node" : "SOFTWARE")}\Microsoft\Office\{version}\Outlook\Bitness";
                    break;
                }
                if (bitness != null) break;
            }
        }
        if (bitness == null && classic && !probe.Is64BitOperatingSystem) { bitness = 32; source = "32-bit Windows"; }

        // --- New Outlook ---
        var alias = probe.LocalAppData is { Length: > 0 } local && probe.FileExists(Path.Combine(local, "Microsoft", "WindowsApps", "olk.exe"));
        var package = probe.RegistrySubKeys(ProbeHive.CurrentUser, false, PackagesKey).Any(k => k.StartsWith("Microsoft.OutlookForWindows_", StringComparison.OrdinalIgnoreCase));
        var toggled = probe.RegistryValue(ProbeHive.CurrentUser, false, PreferencesKey, "UseNewOutlook") == "1";

        return new OutlookInstallation
        {
            ClassicInstalled = classic,
            ClassicPath = path,
            ClassicBitness = bitness,
            BitnessSource = source,
            NewOutlookInstalled = alias || package,
            NewOutlookToggledOn = toggled,
        };
    }

    /// <summary>
    /// Path of the helper whose bitness equals Outlook's. Layout: {installDirectory}\OutlookHelper\x86|x64\MailBridge.OutlookHelper.exe.
    /// With unknown bitness the choice follows the operating system; the helper's hello answer (helper and Outlook
    /// bitness) then shows whether the other one must be used.
    /// </summary>
    public static string HelperPath(string installDirectory, int? outlookBitness, bool is64BitOperatingSystem = true)
    {
        var use32 = outlookBitness == 32 || (outlookBitness == null && !is64BitOperatingSystem);
        return Path.Combine(installDirectory, "OutlookHelper", use32 ? "x86" : "x64", HelperFileName);
    }

    /// <summary>The helper of the other bitness, for the retry after a hello that reports a mismatch.</summary>
    public static string OtherHelperPath(string installDirectory, int helperBitness) => HelperPath(installDirectory, helperBitness == 32 ? 64 : 32);

    /// <summary>Reads the Machine field of a PE image (IMAGE_FILE_HEADER). Null when the stream is not a PE file.</summary>
    public static ushort? ReadPeMachine(Stream stream)
    {
        Span<byte> dos = stackalloc byte[0x40];
        if (stream.ReadAtLeast(dos, dos.Length, throwOnEndOfStream: false) < dos.Length || dos[0] != (byte)'M' || dos[1] != (byte)'Z') return null;
        var offset = BitConverter.ToInt32(dos[0x3C..]);
        if (offset < 0x40 || offset > 0x100000) return null;
        var skip = offset - dos.Length;
        Span<byte> buffer = stackalloc byte[256];
        while (skip > 0)
        {
            var n = stream.Read(buffer[..Math.Min(skip, buffer.Length)]);
            if (n <= 0) return null;
            skip -= n;
        }
        Span<byte> pe = stackalloc byte[6];
        if (stream.ReadAtLeast(pe, pe.Length, throwOnEndOfStream: false) < pe.Length || pe[0] != (byte)'P' || pe[1] != (byte)'E' || pe[2] != 0 || pe[3] != 0) return null;
        return BitConverter.ToUInt16(pe[4..]);
    }

    /// <summary>IMAGE_FILE_MACHINE_I386 → 32; AMD64 and ARM64 → 64 (Office on ARM hosts x64 add-ins; needs live validation).</summary>
    public static int? BitnessOfMachine(ushort? machine) => machine switch
    {
        0x014C => 32,
        0x8664 or 0xAA64 => 64,
        _ => null,
    };

    private static int? ParseBitness(string? value) => value?.Trim().ToLowerInvariant() switch
    {
        "x86" => 32,
        "x64" => 64,
        _ => null,
    };

    private static string? Unquote(string? value)
    {
        var trimmed = value?.Trim().Trim('"');
        return string.IsNullOrEmpty(trimmed) ? null : trimmed;
    }

    /// <summary>The real probe. Only ever constructed on Windows.</summary>
    private sealed class WindowsProbe : IOutlookProbe
    {
        public string? RegistryValue(ProbeHive hive, bool view32, string key, string? valueName)
        {
            if (!OperatingSystem.IsWindows()) return null;
            try
            {
                using var root = RegistryKey.OpenBaseKey(hive == ProbeHive.LocalMachine ? RegistryHive.LocalMachine : RegistryHive.CurrentUser, view32 ? RegistryView.Registry32 : RegistryView.Registry64);
                using var sub = root.OpenSubKey(key, writable: false);
                return sub?.GetValue(valueName)?.ToString();
            }
            catch (Exception ex) when (ex is System.Security.SecurityException or UnauthorizedAccessException or IOException) { return null; }
        }

        public IReadOnlyList<string> RegistrySubKeys(ProbeHive hive, bool view32, string key)
        {
            if (!OperatingSystem.IsWindows()) return [];
            try
            {
                using var root = RegistryKey.OpenBaseKey(hive == ProbeHive.LocalMachine ? RegistryHive.LocalMachine : RegistryHive.CurrentUser, view32 ? RegistryView.Registry32 : RegistryView.Registry64);
                using var sub = root.OpenSubKey(key, writable: false);
                return sub?.GetSubKeyNames() ?? [];
            }
            catch (Exception ex) when (ex is System.Security.SecurityException or UnauthorizedAccessException or IOException) { return []; }
        }

        public bool FileExists(string path) => File.Exists(path);

        public Stream? OpenRead(string path)
        {
            try { return new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
        }

        public string? LocalAppData => Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        public bool Is64BitOperatingSystem => Environment.Is64BitOperatingSystem;
    }
}
