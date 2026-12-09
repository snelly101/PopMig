using System.Text;
using MailBridge.Connectors.Outlook;
using MailBridge.Core;
using MailBridge.Outlook.Protocol;
using MailBridge.OutlookHelper;

namespace MailBridge.Outlook.Tests;

public class EnvironmentTests
{
    private sealed class FakeProbe : IOutlookProbe
    {
        public Dictionary<string, string> Values { get; } = new(StringComparer.OrdinalIgnoreCase);
        public Dictionary<string, string[]> SubKeys { get; } = new(StringComparer.OrdinalIgnoreCase);
        public Dictionary<string, byte[]> Files { get; } = new(StringComparer.OrdinalIgnoreCase);
        public string? LocalAppData { get; set; } = @"C:\Users\u\AppData\Local";
        public bool Is64BitOperatingSystem { get; set; } = true;

        public void Set(ProbeHive hive, bool view32, string key, string? name, string value) => Values[$"{hive}|{view32}|{key}|{name}"] = value;
        public string? RegistryValue(ProbeHive hive, bool view32, string key, string? valueName) => Values.GetValueOrDefault($"{hive}|{view32}|{key}|{valueName}");
        public IReadOnlyList<string> RegistrySubKeys(ProbeHive hive, bool view32, string key) => SubKeys.GetValueOrDefault($"{hive}|{view32}|{key}") ?? [];
        public bool FileExists(string path) => Files.ContainsKey(path);
        public Stream? OpenRead(string path) => Files.TryGetValue(path, out var bytes) ? new MemoryStream(bytes) : null;
    }

    private const string AppPaths = @"SOFTWARE\Microsoft\Windows\CurrentVersion\App Paths\OUTLOOK.EXE";
    private const string Packages = @"Software\Classes\Local Settings\Software\Microsoft\Windows\CurrentVersion\AppModel\Repository\Packages";

    private static byte[] PeImage(ushort machine)
    {
        var image = new byte[0x200];
        image[0] = (byte)'M'; image[1] = (byte)'Z';
        BitConverter.GetBytes(0x80).CopyTo(image, 0x3C);
        image[0x80] = (byte)'P'; image[0x81] = (byte)'E';
        BitConverter.GetBytes(machine).CopyTo(image, 0x84);
        return image;
    }

    [Theory]
    [InlineData((ushort)0x014C, 32)]
    [InlineData((ushort)0x8664, 64)]
    [InlineData((ushort)0xAA64, 64)]
    public void Bitness_is_read_from_the_pe_header_of_outlook_exe(ushort machine, int expected)
    {
        var probe = new FakeProbe();
        var path = @"C:\Program Files\Microsoft Office\root\Office16\OUTLOOK.EXE";
        probe.Set(ProbeHive.LocalMachine, false, AppPaths, null, $"\"{path}\"");
        probe.Files[path] = PeImage(machine);
        // A contradicting registry value must lose against the executable itself.
        probe.Set(ProbeHive.LocalMachine, false, @"SOFTWARE\Microsoft\Office\ClickToRun\Configuration", "Platform", expected == 32 ? "x64" : "x86");

        var found = OutlookEnvironment.Detect(probe);

        Assert.True(found.ClassicInstalled);
        Assert.True(found.ComAutomationAvailable);
        Assert.Equal(path, found.ClassicPath);
        Assert.Equal(expected, found.ClassicBitness);
        Assert.StartsWith("PE header", found.BitnessSource);
        Assert.False(found.OnlyNewOutlook);
        Assert.Contains($"{expected}-bit", found.Summary);
    }

    [Fact]
    public void Bitness_falls_back_to_click_to_run_and_then_to_the_per_version_value()
    {
        var c2r = new FakeProbe();
        c2r.Set(ProbeHive.LocalMachine, false, @"SOFTWARE\Classes\Outlook.Application\CLSID", null, "{0006F03A-0000-0000-C000-000000000046}");
        c2r.Set(ProbeHive.LocalMachine, false, @"SOFTWARE\Microsoft\Office\ClickToRun\Configuration", "Platform", "x86");
        var a = OutlookEnvironment.Detect(c2r);
        Assert.True(a.ClassicInstalled);
        Assert.Null(a.ClassicPath);
        Assert.Equal(32, a.ClassicBitness);
        Assert.Contains("ClickToRun", a.BitnessSource);

        var msi = new FakeProbe();
        msi.Set(ProbeHive.LocalMachine, true, @"SOFTWARE\Classes\Outlook.Application\CLSID", null, "{0006F03A-0000-0000-C000-000000000046}");
        msi.Set(ProbeHive.LocalMachine, true, @"SOFTWARE\Microsoft\Office\16.0\Outlook", "Bitness", "x86");
        var b = OutlookEnvironment.Detect(msi);
        Assert.Equal(32, b.ClassicBitness);
        Assert.Contains("Wow6432Node", b.BitnessSource);

        var unknown = new FakeProbe();
        unknown.Set(ProbeHive.LocalMachine, false, @"SOFTWARE\Classes\Outlook.Application\CLSID", null, "{x}");
        var c = OutlookEnvironment.Detect(unknown);
        Assert.True(c.ClassicInstalled);
        Assert.Null(c.ClassicBitness);
        Assert.Contains("unknown bitness", c.Summary);
    }

    [Fact]
    public void Only_new_outlook_is_reported_clearly_with_the_alternatives()
    {
        var probe = new FakeProbe();
        probe.SubKeys[$"{ProbeHive.CurrentUser}|False|{Packages}"] = ["Microsoft.WindowsStore_1", "Microsoft.OutlookForWindows_1.2024.1_x64__8wekyb3d8bbwe"];

        var found = OutlookEnvironment.Detect(probe);

        Assert.False(found.ClassicInstalled);
        Assert.True(found.NewOutlookInstalled);
        Assert.True(found.OnlyNewOutlook);
        Assert.False(found.ComAutomationAvailable);
        Assert.Contains("no COM automation", found.Summary);
        Assert.Contains("IMAP or POP3", found.Summary);
        Assert.Contains("PST", found.Summary);
    }

    [Fact]
    public void New_outlook_alias_and_toggle_are_detected_next_to_classic()
    {
        var probe = new FakeProbe();
        var path = @"C:\Office\OUTLOOK.EXE";
        probe.Set(ProbeHive.LocalMachine, true, AppPaths, null, path);
        probe.Files[path] = PeImage(0x014C);
        probe.Files[Path.Combine(probe.LocalAppData!, "Microsoft", "WindowsApps", "olk.exe")] = [];
        probe.Set(ProbeHive.CurrentUser, false, @"Software\Microsoft\Office\16.0\Outlook\Preferences", "UseNewOutlook", "1");

        var found = OutlookEnvironment.Detect(probe);

        Assert.True(found.ClassicInstalled);
        Assert.True(found.NewOutlookInstalled);
        Assert.True(found.NewOutlookToggledOn);
        Assert.False(found.OnlyNewOutlook);
        Assert.Contains("switch is on", found.Summary);
    }

    [Fact]
    public void Nothing_installed_is_reported_as_such()
    {
        var found = OutlookEnvironment.Detect(new FakeProbe());
        Assert.False(found.ClassicInstalled);
        Assert.False(found.NewOutlookInstalled);
        Assert.Contains("not installed", found.Summary);
        if (!OperatingSystem.IsWindows()) Assert.False(OutlookEnvironment.Detect().ClassicInstalled); // guarded: no registry access off Windows
    }

    private const string Office16 = @"Software\Microsoft\Office\16.0\Outlook";
    private const string Office15 = @"Software\Microsoft\Office\15.0\Outlook";
    private const string LegacyProfiles = @"Software\Microsoft\Windows NT\CurrentVersion\Windows Messaging Subsystem\Profiles";

    [Fact]
    public void Profiles_are_listed_from_the_current_users_registry_without_touching_outlook()
    {
        var probe = new FakeProbe();
        probe.SubKeys[$@"{ProbeHive.CurrentUser}|False|{Office16}\Profiles"] = ["Outlook", "archive 2019", "Böhm & Söhne"];
        probe.Set(ProbeHive.CurrentUser, false, Office16, "DefaultProfile", "Outlook");
        // Left over from an older Office: ignored once the newer key holds profiles.
        probe.SubKeys[$@"{ProbeHive.CurrentUser}|False|{Office15}\Profiles"] = ["Old 2013 profile"];

        var profiles = OutlookEnvironment.ListProfiles(probe);

        Assert.Equal(["archive 2019", "Böhm & Söhne", "Outlook"], profiles.Names);
        Assert.Equal("Outlook", profiles.DefaultProfile);
        Assert.Equal(@"HKCU\Software\Microsoft\Office\16.0\Outlook\Profiles", profiles.Source);
        Assert.Null(profiles.Problem);
    }

    [Fact]
    public void Profiles_fall_back_to_older_office_versions_and_then_to_the_messaging_subsystem()
    {
        var office2013 = new FakeProbe();
        office2013.SubKeys[$@"{ProbeHive.CurrentUser}|False|{Office15}\Profiles"] = ["Work"];
        var a = OutlookEnvironment.ListProfiles(office2013);
        Assert.Equal(["Work"], a.Names);
        Assert.Null(a.DefaultProfile);                                  // none marked: not invented
        Assert.Contains(@"Office\15.0", a.Source);

        var office2010 = new FakeProbe();
        office2010.SubKeys[$"{ProbeHive.CurrentUser}|False|{LegacyProfiles}"] = ["Outlook", "Second"];
        office2010.Set(ProbeHive.CurrentUser, false, LegacyProfiles, "DefaultProfile", "Second");
        var b = OutlookEnvironment.ListProfiles(office2010);
        Assert.Equal(["Outlook", "Second"], b.Names);
        Assert.Equal("Second", b.DefaultProfile);
        Assert.Contains("Windows Messaging Subsystem", b.Source);
    }

    [Fact]
    public void A_profile_list_that_cannot_be_read_is_empty_with_a_reason_never_an_error()
    {
        var nothing = OutlookEnvironment.ListProfiles(new FakeProbe());
        Assert.Empty(nothing.Names);
        Assert.Contains("no Outlook profile was found", nothing.Problem);

        var denied = OutlookEnvironment.ListProfiles(new ThrowingProbe());
        Assert.Empty(denied.Names);
        Assert.Contains("could not be read", denied.Problem);

        if (!OperatingSystem.IsWindows()) Assert.Empty(OutlookEnvironment.ListProfiles().Names);   // guarded: no registry access off Windows
    }

    private sealed class ThrowingProbe : IOutlookProbe
    {
        public string? RegistryValue(ProbeHive hive, bool view32, string key, string? valueName) => throw new UnauthorizedAccessException("Requested registry access is not allowed.");
        public IReadOnlyList<string> RegistrySubKeys(ProbeHive hive, bool view32, string key) => throw new UnauthorizedAccessException("Requested registry access is not allowed.");
        public bool FileExists(string path) => false;
        public Stream? OpenRead(string path) => null;
        public string? LocalAppData => null;
        public bool Is64BitOperatingSystem => true;
    }

    [Fact]
    public void The_helper_matching_outlooks_bitness_is_chosen()
    {
        var x86 = OutlookEnvironment.HelperPath("/opt/mb", 32);
        var x64 = OutlookEnvironment.HelperPath("/opt/mb", 64);
        Assert.Equal(Path.Combine("/opt/mb", "OutlookHelper", "x86", "MailBridge.OutlookHelper.exe"), x86);
        Assert.Equal(Path.Combine("/opt/mb", "OutlookHelper", "x64", "MailBridge.OutlookHelper.exe"), x64);
        Assert.Equal(x64, OutlookEnvironment.HelperPath("/opt/mb", null, is64BitOperatingSystem: true));
        Assert.Equal(x86, OutlookEnvironment.HelperPath("/opt/mb", null, is64BitOperatingSystem: false));
        Assert.Equal(x86, OutlookEnvironment.OtherHelperPath("/opt/mb", 64));
        Assert.Equal(x64, OutlookEnvironment.OtherHelperPath("/opt/mb", 32));
    }

    [Fact]
    public void Pe_parser_rejects_anything_that_is_not_an_executable()
    {
        Assert.Null(OutlookEnvironment.ReadPeMachine(new MemoryStream([])));
        Assert.Null(OutlookEnvironment.ReadPeMachine(new MemoryStream(Encoding.ASCII.GetBytes("MZ"))));
        Assert.Null(OutlookEnvironment.ReadPeMachine(new MemoryStream(new byte[0x200])));
        var truncated = PeImage(0x8664).AsSpan(0, 0x82).ToArray();
        Assert.Null(OutlookEnvironment.ReadPeMachine(new MemoryStream(truncated)));
        Assert.Equal((ushort)0x8664, OutlookEnvironment.ReadPeMachine(new MemoryStream(PeImage(0x8664))));
        Assert.Null(OutlookEnvironment.BitnessOfMachine(0x01C4));
    }
}

/// <summary>The helper's platform-neutral logic (compiled into this test project as source).</summary>
public class HelperLogicTests
{
    private static readonly DateTimeOffset When = new(2026, 2, 1, 10, 0, 0, TimeSpan.Zero);

    [Fact]
    public void Correlation_key_is_stable_across_folders_and_strong_only_with_a_search_key()
    {
        var a = HelperLogic.CorrelationKey("0a1b", "<m1@old.example>", When, "Alice@Old.Example", "Quote  for\tyou");
        var b = HelperLogic.CorrelationKey("0A1B", "m1@old.example", When.ToOffset(TimeSpan.FromHours(5)), " alice@old.example ", "Quote for you");
        Assert.Equal(a, b);       // case, brackets, time zone and whitespace do not matter
        Assert.True(a.Strong);
        Assert.Equal(40, a.Key.Length);

        var weak = HelperLogic.CorrelationKey(null, "m1@old.example", When, "alice@old.example", "Quote for you");
        Assert.False(weak.Strong);
        Assert.NotEqual(a.Key, weak.Key);

        Assert.NotEqual(a.Key, HelperLogic.CorrelationKey("0A1C", "m1@old.example", When, "alice@old.example", "Quote for you").Key);
        Assert.NotEqual(a.Key, HelperLogic.CorrelationKey("0A1B", "m1@old.example", When.AddSeconds(1), "alice@old.example", "Quote for you").Key);

        var longSubject = new string('x', 300);
        Assert.Equal(HelperLogic.CorrelationKey("AA", null, When, null, longSubject), HelperLogic.CorrelationKey("AA", null, When, null, longSubject[..255])); // table truncation
    }

    [Fact]
    public void Flags_are_derived_without_touching_the_item()
    {
        Assert.Equal(0, HelperLogic.Flags(0, null, null));
        Assert.Equal(WireFlags.Seen, HelperLogic.Flags(HelperLogic.MsgFlagRead, 0, 0));
        Assert.Equal(WireFlags.Draft, HelperLogic.Flags(HelperLogic.MsgFlagUnsent, null, null));
        Assert.Equal(WireFlags.Seen | WireFlags.Flagged | WireFlags.Answered, HelperLogic.Flags(0x1 | 0x10, 2, 102));
        Assert.Equal(WireFlags.Answered, HelperLogic.Flags(0, 1, 103));
        Assert.Equal(WireFlags.Forwarded, HelperLogic.Flags(0, null, 104));
        Assert.Equal(MailFlags.Seen | MailFlags.Forwarded, OutlookSourceConnector.ToFlags(HelperLogic.Flags(1, null, 104)));
    }

    [Fact]
    public void Header_fingerprint_matches_the_one_computed_for_the_uploaded_message()
    {
        var headers = "Received: from mx.old.example by mail.old.example; Sun, 1 Feb 2026 10:00:05 +0000\r\n" +
                      "Message-ID: <m1@old.example>\r\nDate: Sun, 01 Feb 2026 10:00:00 +0000\r\nFrom: Alice <alice@old.example>\r\n" +
                      "To: sales@old.example\r\nCc: Bob <bob@old.example>\r\nSubject: Quote\r\n";
        var fromHelper = HelperLogic.HeaderFingerprint(headers)!.Value;

        using var message = new MemoryStream(Encoding.ASCII.GetBytes(headers + "\r\nBody\r\n"));
        var (expected, messageId, date, _) = Fingerprints.HeaderFromStream(message);

        Assert.Equal(expected, fromHelper.Fingerprint);
        Assert.Equal("m1@old.example", fromHelper.MessageId);
        Assert.Equal(messageId, fromHelper.MessageId);
        Assert.Equal(date, fromHelper.Date);
        Assert.Null(HelperLogic.HeaderFingerprint(null));
        Assert.Null(HelperLogic.HeaderFingerprint("  \r\n"));
    }

    [Fact]
    public void Stores_are_classified_from_accounts_and_file_not_from_IsDataFileStore()
    {
        Assert.Equal(StoreKinds.Pop3DeliveryPst, HelperLogic.ClassifyStore(@"C:\m\a.pst", 3, [HelperLogic.AccountPop3]));
        Assert.Equal(StoreKinds.Pop3DeliveryPst, HelperLogic.ClassifyStore(@"C:\m\a.pst", 3, [HelperLogic.AccountPop3, HelperLogic.AccountPop3]));
        Assert.Equal(StoreKinds.Imap, HelperLogic.ClassifyStore(@"C:\m\imap.ost", 3, [HelperLogic.AccountImap]));
        Assert.Equal(StoreKinds.ExchangeOst, HelperLogic.ClassifyStore(@"C:\m\x.ost", 0, [HelperLogic.AccountExchange]));
        Assert.Equal(StoreKinds.ExchangeOst, HelperLogic.ClassifyStore(null, 1, []));
        Assert.Equal(StoreKinds.ArchivePst, HelperLogic.ClassifyStore(@"C:\m\Archive.PST", 3, []));
        Assert.Equal(StoreKinds.Other, HelperLogic.ClassifyStore(@"C:\m\x.ost", 3, [HelperLogic.AccountEas]));
        Assert.Equal(StoreKinds.Other, HelperLogic.ClassifyStore(null, null, []));
    }

    [Fact]
    public void A_shared_delivery_file_carries_an_explicit_ownership_warning()
    {
        var shared = HelperLogic.StoreWarnings(StoreKinds.Pop3DeliveryPst, ["sales@old.example", "info@old.example"]);
        Assert.Contains(shared, w => w.Contains("2 accounts") && w.Contains("cannot be separated"));
        Assert.Empty(HelperLogic.StoreWarnings(StoreKinds.Pop3DeliveryPst, ["sales@old.example"]));
        Assert.Contains(HelperLogic.StoreWarnings(StoreKinds.Imap, ["a@old.example"]), w => w.Contains("headers"));
    }

    [Fact]
    public void Delivery_folders_are_the_inboxes_of_the_pop3_accounts_grouped_with_their_accounts()
    {
        HelperLogic.AccountDelivery[] accounts =
        [
            new(HelperLogic.AccountPop3, "sales@old.example", "00aa"),
            new(HelperLogic.AccountPop3, "info@old.example", " 00AA "),     // the same folder, however it is spelled
            new(HelperLogic.AccountPop3, "SALES@old.example", "00AA"),      // listed twice by Outlook: named once
            new(HelperLogic.AccountPop3, "", "00AA"),                        // an account without an address adds nothing to name
            new(HelperLogic.AccountImap, "imap@old.example", "00BB"),        // only POP3 accounts have a delivery folder to mark
        ];

        var folders = HelperLogic.DeliveryFolders(accounts);

        var only = Assert.Single(folders);
        Assert.Equal("00AA", only.FolderId);
        Assert.Equal(["sales@old.example", "info@old.example"], only.Accounts);
        Assert.Empty(HelperLogic.DeliveryFolders([]));
    }

    [Fact]
    public void What_the_delivery_folders_leave_open_is_said()
    {
        // One POP3 account, Inbox known: nothing to warn about.
        Assert.Empty(HelperLogic.DeliveryWarnings([new(HelperLogic.AccountPop3, "sales@old.example", "00AA")]));

        // Two accounts in one file: the marked folder is the file's Inbox, and Outlook does not report a different choice.
        var shared = HelperLogic.DeliveryWarnings([new(HelperLogic.AccountPop3, "sales@old.example", "00AA"), new(HelperLogic.AccountPop3, "info@old.example", "00AA")]);
        Assert.Contains(shared, w => w.Contains("Inbox of the data file") && w.Contains("Change Folder") && w.Contains("not marked"));

        // An account whose Inbox could not be read: said, and not marked.
        var unknown = HelperLogic.DeliveryWarnings([new(HelperLogic.AccountPop3, "sales@old.example", null)]);
        Assert.Contains(unknown, w => w.Contains("sales@old.example") && w.Contains("could not be determined"));
        Assert.Empty(HelperLogic.DeliveryFolders([new(HelperLogic.AccountPop3, "sales@old.example", null)]));
    }

    [Theory]
    [InlineData(StoreKinds.Imap, "IPF.Imap", false)]
    [InlineData(StoreKinds.Imap, "ipf.imap", false)]
    [InlineData(StoreKinds.Imap, "IPF.Note", true)]
    [InlineData(StoreKinds.Imap, "IPF.Appointment", true)]
    [InlineData(StoreKinds.Imap, null, null)]                    // class unreadable: no claim
    [InlineData(StoreKinds.Imap, "  ", null)]
    [InlineData(StoreKinds.Pop3DeliveryPst, "IPF.Note", null)]   // the whole file is local: the question does not arise
    [InlineData(StoreKinds.ArchivePst, "IPF.Note", null)]
    [InlineData(StoreKinds.ExchangeOst, "IPF.Note", null)]
    [InlineData(StoreKinds.Other, "IPF.Imap", null)]
    public void Only_a_folder_of_an_imap_store_can_be_local_only_and_only_when_its_class_is_known(string kind, string? containerClass, bool? expected)
    {
        Assert.Equal(expected, HelperLogic.LocalOnly(kind, containerClass));
    }

    [Fact]
    public void Identifiers_dates_and_small_values_are_normalised()
    {
        Assert.Equal("0A1BFF", HelperLogic.ToHex(new byte[] { 0x0A, 0x1B, 0xFF }));
        Assert.Equal("0A1BFF", HelperLogic.ToHex(" 0a1bff "));
        Assert.Null(HelperLogic.ToHex(Array.Empty<byte>()));
        Assert.Null(HelperLogic.ToHex(null));

        Assert.Equal(When, HelperLogic.ToUtc(new DateTime(2026, 2, 1, 10, 0, 0, DateTimeKind.Unspecified)));
        Assert.Null(HelperLogic.ToUtc(new DateTime(4501, 1, 1)));  // Outlook's "no date"
        Assert.Null(HelperLogic.ToUtc("yesterday"));

        Assert.Equal(7, HelperLogic.ToInt((short)7));
        Assert.Equal(1, HelperLogic.ToInt(true));
        Assert.Null(HelperLogic.ToInt("7"));

        Assert.Equal(["Red", "Blue"], HelperLogic.SplitCategories("Red; Blue, red"));
        Assert.Empty(HelperLogic.SplitCategories(null));

        Assert.Equal(HelperLogic.Epoch("abc"), HelperLogic.Epoch(" ABC "));
        Assert.NotEqual(HelperLogic.Epoch("abc"), HelperLogic.Epoch("abd"));
    }

    [Fact]
    public void Change_token_exists_only_when_the_store_reports_a_commit_time()
    {
        Assert.Null(HelperLogic.ChangeToken(10, 2, null, 5));
        var token = HelperLogic.ChangeToken(10, 2, When, 5);
        Assert.NotNull(token);
        Assert.NotEqual(token, HelperLogic.ChangeToken(11, 2, When, 5));
        Assert.NotEqual(token, HelperLogic.ChangeToken(10, 1, When, 5));
        Assert.NotEqual(token, HelperLogic.ChangeToken(10, 2, When.AddTicks(1), 5));
        Assert.NotEqual(token, HelperLogic.ChangeToken(10, 2, When, 6));
        Assert.Equal(token, HelperLogic.ChangeToken(10, 2, When, 5));
    }
}

/// <summary>What the account wizard is told about the stores of the running profile and about the other profiles.</summary>
public class DiscoveryTests
{
    private static ListProfilesAndStoresResult Listing() => new()
    {
        ProfileName = "Outlook",
        DefaultProfileName = "Outlook",
        Stores =
        [
            new StoreDto
            {
                StoreId = "STORE-1", DisplayName = "Old mail", FilePath = @"C:\Mail\old.pst", Kind = StoreKinds.Pop3DeliveryPst,
                DeliveryAccounts = ["sales@old.example", "info@old.example"], SharedByMultipleAccounts = true,
                DeliveryFolders = [new DeliveryFolderDto { FolderId = "00AA", Accounts = ["sales@old.example", "info@old.example"] }],
                Warnings = ["2 accounts (sales@old.example, info@old.example) deliver into this one data file."],
            },
            new StoreDto { StoreId = "STORE-2", DisplayName = "Archive", FilePath = @"D:\Archive.pst", Kind = StoreKinds.ArchivePst },
        ],
    };

    private static readonly OutlookProfileList OneProfile = new() { Names = ["Outlook"], DefaultProfile = "Outlook", Source = "test" };

    [Fact]
    public void Each_store_carries_the_settings_that_find_it_again_and_its_delivery_folders()
    {
        var found = OutlookDiscovery.Describe(Listing(), OneProfile);

        Assert.Equal(2, found.Count);
        var shared = found[0];
        Assert.Equal(("Old mail", "sales@old.example"), (shared.Name, shared.Address));
        Assert.Equal("STORE-1", shared.Settings["storeId"]);
        Assert.Equal("Outlook", shared.Settings["profile"]);
        Assert.Equal(@"C:\Mail\old.pst", shared.Settings["storeFile"]);
        Assert.Equal("00AA", shared.Settings["deliveryFolderIds"]);
        Assert.Equal("00AA=sales@old.example,info@old.example", shared.Settings["deliveryFolderAccounts"]);
        Assert.Contains("pop3-delivery-pst", shared.Detail);
        Assert.Contains("delivers sales@old.example, info@old.example", shared.Detail);
        Assert.Contains("profile 'Outlook'", shared.Detail);
        Assert.Contains(shared.Warnings, w => w.Contains("cannot be told apart by account"));
        Assert.Contains(shared.Warnings, w => w.StartsWith("2 accounts"));

        var archive = found[1];
        Assert.Equal("", archive.Address);
        Assert.False(archive.Settings.ContainsKey("deliveryFolderIds"));
        Assert.Empty(archive.Warnings);                                    // one profile, default is running: nothing to say

        // What discovery saves is exactly what the connector reads back.
        var parsed = OutlookDiscovery.ParseDeliveryFolders(shared.Settings["deliveryFolderIds"], shared.Settings["deliveryFolderAccounts"]);
        Assert.Equal(["sales@old.example", "info@old.example"], parsed["00aa"]);
    }

    [Fact]
    public void Other_profiles_are_named_because_their_stores_cannot_be_listed()
    {
        var profiles = new OutlookProfileList { Names = ["Archive 2019", "Outlook", "Shared desk"], DefaultProfile = "Outlook" };

        var found = OutlookDiscovery.Describe(Listing(), profiles);

        Assert.All(found, store => Assert.Contains(store.Warnings, w =>
            w.Contains("2 other Outlook profile(s)") && w.Contains("'Archive 2019'") && w.Contains("'Shared desk'") && w.Contains("one profile at a time") && w.Contains("search again")));
        Assert.DoesNotContain(found[1].Warnings, w => w.Contains("default profile"));
    }

    [Fact]
    public void A_running_profile_that_is_not_the_default_is_pointed_out_and_never_changed()
    {
        var listing = Listing();
        listing.ProfileName = "Archive 2019";
        listing.DefaultProfileName = "Outlook";      // as Outlook itself reports it

        var warnings = OutlookDiscovery.ProfileWarnings(listing.ProfileName, listing.DefaultProfileName, new OutlookProfileList { Names = ["Archive 2019", "Outlook"] });

        Assert.Contains(warnings, w => w.Contains("running with profile 'Archive 2019'") && w.Contains("default profile is 'Outlook'") && w.Contains("never changes the default profile"));

        // When Outlook reports no default, the registry's is used; when neither does, nothing is claimed.
        Assert.Contains(OutlookDiscovery.ProfileWarnings("Archive 2019", null, new OutlookProfileList { Names = ["Archive 2019", "Outlook"], DefaultProfile = "Outlook" }), w => w.Contains("default profile is 'Outlook'"));
        Assert.DoesNotContain(OutlookDiscovery.ProfileWarnings("Archive 2019", "", new OutlookProfileList { Names = ["Archive 2019", "Outlook"] }), w => w.Contains("default profile"));
    }

    [Fact]
    public void A_profile_list_that_could_not_be_read_degrades_to_the_running_profile_with_a_visible_warning()
    {
        var listing = Listing();
        listing.Warnings.Add("Outlook's list of accounts could not be read (0x80004005).");

        var found = OutlookDiscovery.Describe(listing, new OutlookProfileList { Problem = "the registry could not be read: access denied" });

        Assert.Equal(2, found.Count);                                      // the stores are still offered, as before
        Assert.All(found, store =>
        {
            Assert.Contains(store.Warnings, w => w.Contains("list of Outlook profiles on this computer could not be read") && w.Contains("access denied") && w.Contains("'Outlook'"));
            Assert.Contains(store.Warnings, w => w.Contains("list of accounts could not be read"));
        });
    }

    [Fact]
    public void Delivery_folder_settings_are_read_leniently()
    {
        Assert.Empty(OutlookDiscovery.ParseDeliveryFolders(null, null));
        Assert.Empty(OutlookDiscovery.ParseDeliveryFolders("", " "));

        var legacy = OutlookDiscovery.ParseDeliveryFolders("AA; bb,CC", null);          // ids only, as older configurations have them
        Assert.Equal(3, legacy.Count);
        Assert.Empty(legacy["BB"]);

        var mixed = OutlookDiscovery.ParseDeliveryFolders("AA", "aa = a@x , b@x ; =orphan@x ; CC=c@x ; junk");
        Assert.Equal(["a@x", "b@x"], mixed["AA"]);
        Assert.Equal(["c@x"], mixed["cc"]);
        Assert.Equal(2, mixed.Count);

        var fromDto = OutlookDiscovery.DeliveryFolderMap([new DeliveryFolderDto { FolderId = "AA", Accounts = ["a@x", "odd;=,name@x"] }, new DeliveryFolderDto { FolderId = "" }]);
        Assert.Equal(["a@x", "oddname@x"], fromDto["aa"]);
        Assert.Single(fromDto);
    }

    [Fact]
    public void The_new_protocol_fields_travel_and_unknown_values_are_left_out()
    {
        var folders = new ListFoldersResult
        {
            Folders = [new FolderDto { FolderId = "AA", Name = "Sent Items", LocalOnly = true }, new FolderDto { FolderId = "BB", Name = "Inbox" }],
            Warnings = ["not determined"],
        };
        var text = OutlookProtocol.Serialise(OutlookProtocol.Success(1, folders));
        Assert.Contains("\"localOnly\":true", text);
        Assert.Equal(1, text.Split("localOnly").Length - 1);                // "not known" is absent, not false
        var back = OutlookProtocol.FromElement<ListFoldersResult>(OutlookProtocol.TryParse(text)!.Result)!;
        Assert.True(back.Folders[0].LocalOnly);
        Assert.Null(back.Folders[1].LocalOnly);
        Assert.Equal(["not determined"], back.Warnings);

        var stores = OutlookProtocol.FromElement<ListProfilesAndStoresResult>(OutlookProtocol.TryParse(OutlookProtocol.Serialise(OutlookProtocol.Success(2, Listing())))!.Result)!;
        Assert.Equal("Outlook", stores.DefaultProfileName);
        Assert.Equal(["sales@old.example", "info@old.example"], stores.Stores[0].DeliveryFolders.Single().Accounts);

        // An answer from a helper that knows none of this still parses: everything new has a harmless default.
        var old = OutlookProtocol.FromElement<ListProfilesAndStoresResult>(OutlookProtocol.TryParse("{\"v\":1,\"id\":3,\"ok\":true,\"result\":{\"profileName\":\"Outlook\",\"stores\":[{\"storeId\":\"S\"}]}}")!.Result)!;
        Assert.Null(old.DefaultProfileName);
        Assert.Empty(old.Warnings);
        Assert.Empty(old.Stores[0].DeliveryFolders);
    }
}
