using System.Security.Cryptography;
using MailBridge.Connectors.Pst;
using MailBridge.Core;

namespace MailBridge.Pst.Tests;

public class InspectorTests
{
    [Fact]
    public void Missing_file_is_reported_not_thrown()
    {
        using var sb = new PstSandbox(writeHeader: false);
        var info = PstInspector.Inspect(sb.PstPath);
        Assert.False(info.Exists);
        Assert.False(info.Usable);
        Assert.Equal(PstLockState.Unknown, info.LockState);
        Assert.Contains("does not exist", info.Problem);
    }

    [Fact]
    public void Zero_length_file_is_rejected()
    {
        using var sb = new PstSandbox(writeHeader: false);
        File.WriteAllBytes(sb.PstPath, []);
        var info = PstInspector.Inspect(sb.PstPath);
        Assert.True(info.Exists);
        Assert.Contains("empty", info.Problem);
    }

    [Fact]
    public void Bad_magic_is_rejected()
    {
        using var sb = new PstSandbox(writeHeader: false);
        var bytes = PstSandbox.Header();
        bytes[0] = (byte)'P';
        File.WriteAllBytes(sb.PstPath, bytes);
        var info = PstInspector.Inspect(sb.PstPath);
        Assert.Equal(PstLockState.Free, info.LockState);
        Assert.Contains("!BDN", info.Problem);
    }

    [Fact]
    public void Unicode_header_is_recognised_with_encryption_and_size()
    {
        using var sb = new PstSandbox();
        var info = PstFactory.Inspect(sb.PstPath);
        Assert.True(info.Usable, info.Problem);
        Assert.Equal(PstFormat.Unicode, info.Format);
        Assert.Equal(23, info.FormatVersion);
        Assert.Equal(PstEncryption.Compressible, info.Encryption);
        Assert.Equal(1024, info.Length);
        Assert.Equal(PstLockState.Free, info.LockState);
        Assert.False(info.IsOst);
        Assert.Empty(info.Warnings);
    }

    [Theory]
    [InlineData(14)]
    [InlineData(15)]
    public void Ansi_header_is_recognised_and_warned_about(int version)
    {
        using var sb = new PstSandbox(writeHeader: false);
        File.WriteAllBytes(sb.PstPath, PstSandbox.Header(version, crypt: 2));
        var info = PstInspector.Inspect(sb.PstPath);
        Assert.True(info.Usable, info.Problem);
        Assert.Equal(PstFormat.Ansi, info.Format);
        Assert.Equal(PstEncryption.High, info.Encryption);
        Assert.Contains(info.Warnings, w => w.Contains("ANSI"));
        Assert.Contains(info.Warnings, w => w.Contains("high encryption"));
    }

    [Fact]
    public void Unsupported_variants_are_reported_clearly()
    {
        using var sb = new PstSandbox(writeHeader: false);

        File.WriteAllBytes(sb.PstPath, PstSandbox.Header(version: 99));
        Assert.Contains("unsupported Outlook data file version (99)", PstInspector.Inspect(sb.PstPath).Problem);

        File.WriteAllBytes(sb.PstPath, PstSandbox.Header(version: 36, client: "SO"));
        var ost = PstInspector.Inspect(sb.PstPath);
        Assert.True(ost.IsOst);
        Assert.Contains("OST", ost.Problem);

        File.WriteAllBytes(sb.PstPath, PstSandbox.Header(crypt: 9));
        Assert.Contains("unknown encryption", PstInspector.Inspect(sb.PstPath).Problem);

        File.WriteAllBytes(sb.PstPath, PstSandbox.Header()[..100]);
        Assert.Contains("truncated", PstInspector.Inspect(sb.PstPath).Problem);
    }

    [Fact]
    public void Truncation_against_declared_length_is_a_warning()
    {
        using var sb = new PstSandbox(writeHeader: false);
        File.WriteAllBytes(sb.PstPath, PstSandbox.Header(declaredLength: 5_000_000));
        var info = PstInspector.Inspect(sb.PstPath);
        Assert.True(info.Usable);
        Assert.Equal(5_000_000, info.DeclaredLength);
        Assert.Contains(info.Warnings, w => w.Contains("truncated"));
    }

    [Fact]
    public void Exclusively_held_file_is_reported_as_locked()
    {
        using var sb = new PstSandbox();
        using (new FileStream(sb.PstPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            var info = PstInspector.Inspect(sb.PstPath);
            Assert.Equal(PstLockState.Locked, info.LockState);
            Assert.False(info.Usable);
            Assert.Contains("Outlook connector", info.Problem);
        }
        Assert.Equal(PstLockState.Free, PstInspector.Inspect(sb.PstPath).LockState);
    }

    [Fact]
    public void Identity_changes_when_the_file_is_replaced()
    {
        using var sb = new PstSandbox();
        var before = PstInspector.Inspect(sb.PstPath).Identity;
        Assert.Equal(before, PstInspector.Inspect(sb.PstPath).Identity);
        File.WriteAllBytes(sb.PstPath, PstSandbox.Header(length: 2048));
        Assert.NotEqual(before, PstInspector.Inspect(sb.PstPath).Identity);
    }
}

public class PreflightTests
{
    private static PstSourceConnector Connector(PstSandbox sb, FakePstFactory f) => new(sb.PstPath, sb.TempDir, f, null);

    [Fact]
    public async Task Missing_empty_and_foreign_files_never_reach_the_reader()
    {
        using var sb = new PstSandbox(writeHeader: false);
        var f = SampleStore.Build();

        await using (var c = Connector(sb, f))
        {
            var ex = await Assert.ThrowsAsync<PstFileException>(() => c.ListFoldersAsync(default));
            Assert.IsAssignableFrom<ProviderUnavailableException>(ex);
            Assert.Equal(ErrorClass.Unavailable, ErrorClass.Classify(ex));
            Assert.Contains("does not exist", ex.Message);
            var test = await c.TestAsync(default);
            Assert.False(test.Ok);
        }

        File.WriteAllBytes(sb.PstPath, []);
        await using (var c = Connector(sb, f))
            Assert.Contains("empty", (await Assert.ThrowsAsync<PstFileException>(() => c.ListItemsAsync("8062", default))).Message);

        File.WriteAllText(sb.PstPath, "this is certainly not a personal folders file, however long it may be");
        await using (var c = Connector(sb, f))
            Assert.Contains("!BDN", (await Assert.ThrowsAsync<PstFileException>(() => c.ListFoldersAsync(default))).Message);

        Assert.Equal(0, f.OpenCount);
    }

    [Fact]
    public async Task File_held_by_another_program_is_refused_with_guidance_and_works_once_released()
    {
        using var sb = new PstSandbox();
        var f = SampleStore.Build();
        await using var c = Connector(sb, f);

        using (new FileStream(sb.PstPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            var ex = await Assert.ThrowsAsync<PstFileException>(() => c.ListFoldersAsync(default));
            Assert.IsAssignableFrom<ProviderUnavailableException>(ex);
            Assert.Contains("attached in Outlook must be migrated through the Outlook connector", ex.Message);
            Assert.Equal(PstLockState.Locked, ex.Info!.LockState);
            var test = await c.TestAsync(default);
            Assert.False(test.Ok);
            Assert.Contains("Outlook connector", test.Message);
        }
        Assert.Equal(0, f.OpenCount);

        Assert.NotEmpty(await c.ListFoldersAsync(default));
        Assert.Equal(1, f.OpenCount);
    }

    [Fact]
    public async Task Reader_failure_on_open_is_reported_as_unavailable_and_retried_later()
    {
        using var sb = new PstSandbox();
        var f = SampleStore.Build();
        f.OpenFailure = new InvalidDataException("Node block does not exist");
        await using var c = Connector(sb, f);
        var ex = await Assert.ThrowsAsync<PstFileException>(() => c.ListFoldersAsync(default));
        Assert.Contains("could not be opened", ex.Message);
        Assert.Contains("scanpst", ex.Message);

        f.OpenFailure = null;
        Assert.NotEmpty(await c.ListFoldersAsync(default));
    }

    [Fact]
    public async Task Test_reports_format_size_counts_and_warnings()
    {
        using var sb = new PstSandbox(writeHeader: false);
        File.WriteAllBytes(sb.PstPath, PstSandbox.Header(version: 14, crypt: 1, length: 3 * 1024 * 1024));
        var f = SampleStore.Build();
        f.StoreProperties[PstTag.PstPassword] = unchecked((int)0x9A3F11C2);
        f.Folder(SampleStore.Inbox).Add(SampleStore.ReceivedMessage(0x200024)).Add(SampleStore.ReceivedMessage(0x200044));
        f.Folder(SampleStore.Sent).Add(SampleStore.SentMessage(0x200064));
        f.Folder(SampleStore.Contacts).Add(new FakeMessage(0x200084));
        f.Folder(SampleStore.Projects).SubfolderFailure = new InvalidDataException("bad hierarchy table");

        await using var c = Connector(sb, f);
        var result = await c.TestAsync(default);
        Assert.True(result.Ok);
        Assert.Contains("ANSI", result.Message);
        Assert.Contains("3 MB", result.Message);
        Assert.Contains("compressible encryption", result.Message);
        Assert.Contains("7 mail folder(s)", result.Message);
        Assert.Contains("3 item(s)", result.Message);
        Assert.Contains(result.Warnings, w => w.Contains("password-protected"));
        Assert.Contains(result.Warnings, w => w.Contains("ANSI PST"));
        Assert.Contains(result.Warnings, w => w.Contains("2 non-mail folder(s)"));
        Assert.Contains(result.Warnings, w => w.Contains("subfolders of 'Inbox/Projects' could not be read"));
    }

    [Fact]
    public async Task Unicode_format_is_reported_and_no_password_warning_without_password()
    {
        using var sb = new PstSandbox();
        var f = SampleStore.Build();
        f.StoreProperties[PstTag.PstPassword] = 0;
        await using var c = Connector(sb, f);
        var result = await c.TestAsync(default);
        Assert.True(result.Ok);
        Assert.Contains("Unicode", result.Message);
        Assert.DoesNotContain(result.Warnings, w => w.Contains("password"));
    }

    [Fact]
    public async Task Original_file_is_opened_in_place_and_never_modified()
    {
        using var sb = new PstSandbox();
        var hash = SHA256.HashData(File.ReadAllBytes(sb.PstPath));
        var written = File.GetLastWriteTimeUtc(sb.PstPath);
        var f = SampleStore.Build();
        f.Folder(SampleStore.Inbox).Add(SampleStore.ReceivedMessage(0x200024));

        await using (var c = Connector(sb, f))
        {
            await c.ListFoldersAsync(default);
            var listing = await c.ListItemsAsync("8062", default);
            await c.FetchMetadataAsync("8062", listing.Items.Keys.ToList(), default);
            using (var m = await c.FetchMimeAsync("8062", "200024", default)) Assert.NotNull(m);

            Assert.Equal([sb.PstPath], f.OpenedPaths);
            // Other readers stay welcome while the connector is open…
            using (new FileStream(sb.PstPath, FileMode.Open, FileAccess.Read, FileShare.Read)) { }
            // …but nobody can take the file exclusively (as Outlook would) while it is being migrated.
            Assert.ThrowsAny<IOException>(() => new FileStream(sb.PstPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None).Dispose());
        }

        Assert.Equal(1, f.DisposeCount);
        Assert.Equal(hash, SHA256.HashData(File.ReadAllBytes(sb.PstPath)));
        Assert.Equal(written, File.GetLastWriteTimeUtc(sb.PstPath));
        Assert.Equal([Path.GetFileName(sb.PstPath)], Directory.GetFiles(sb.Root).Select(Path.GetFileName));
        using (new FileStream(sb.PstPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None)) { } // released on dispose
    }

    [Fact]
    public async Task Reader_that_needs_write_access_gets_a_working_copy_after_a_disk_space_check()
    {
        using var sb = new PstSandbox();
        var hash = SHA256.HashData(File.ReadAllBytes(sb.PstPath));
        var f = SampleStore.Build();
        f.RequiresWriteAccess = true;

        // No working directory configured: refuse rather than hand the original to a writing reader.
        await using (var c = new PstSourceConnector(sb.PstPath, sb.TempDir, f, null))
            Assert.Contains("working-copy directory", (await Assert.ThrowsAsync<PstFileException>(() => c.ListFoldersAsync(default))).Message);

        // Less than twice the file size free: refuse.
        await using (var c = new PstSourceConnector(sb.PstPath, sb.TempDir, f, sb.WorkDir) { FreeSpaceProbe = _ => 2047 })
            Assert.Contains("Not enough free disk space", (await Assert.ThrowsAsync<PstFileException>(() => c.ListFoldersAsync(default))).Message);
        Assert.Equal(0, f.OpenCount);
        Assert.Empty(Directory.GetFiles(sb.WorkDir));

        string copy;
        await using (var c = new PstSourceConnector(sb.PstPath, sb.TempDir, f, sb.WorkDir) { FreeSpaceProbe = _ => 2048 })
        {
            Assert.NotEmpty(await c.ListFoldersAsync(default));
            copy = Assert.Single(f.OpenedPaths);
            Assert.NotEqual(sb.PstPath, copy);
            Assert.StartsWith(sb.WorkDir, copy);
            Assert.Equal(hash, SHA256.HashData(File.ReadAllBytes(copy)));
            Assert.Contains(c.Capabilities.Warnings, w => w.Contains("private copy"));
        }
        Assert.False(File.Exists(copy));
        Assert.Equal(hash, SHA256.HashData(File.ReadAllBytes(sb.PstPath)));
    }

    [Fact]
    public async Task A_reader_that_cannot_read_categories_is_announced_as_a_capability_warning()
    {
        using var sb = new PstSandbox();
        var f = SampleStore.Build();
        var categorised = SampleStore.SentMessage(0x200044).With(PstTag.Body, "x");
        categorised.Categories = ["Kunden", "Wichtig"];
        f.Folder(SampleStore.Sent).Add(categorised);

        // A reader that resolves the named property: categories travel as the Keywords header, nothing to warn about.
        await using (var able = Connector(sb, f))
        {
            Assert.DoesNotContain(able.Capabilities.Warnings, w => w.Contains("categories", StringComparison.OrdinalIgnoreCase));
            using var fetched = await able.FetchMimeAsync("8082", "200044", default);
            Assert.Equal("Kunden, Wichtig", MimeKit.MimeMessage.Load(fetched!.Mime).Headers["Keywords"]);
        }

        // A reader that cannot (the shipped XstReader adapter): the engineer is told before the migration starts,
        // because afterwards nobody can tell which messages had categories.
        f.ReadsCategories = false;
        categorised.Categories = null;
        await using (var unable = Connector(sb, f))
        {
            Assert.Contains(PstSourceConnector.CategoriesNotCarriedWarning, unable.Capabilities.Warnings);
            Assert.Contains("categories are not carried over", PstSourceConnector.CategoriesNotCarriedWarning);
            using var fetched = await unable.FetchMimeAsync("8082", "200044", default);
            Assert.False(MimeKit.MimeMessage.Load(fetched!.Mime).Headers.Contains("Keywords"));
        }

        Assert.False(new XstReaderFactory().ReadsCategories);
        await using var shipped = new PstSourceConnector(sb.PstPath, sb.TempDir);
        Assert.Contains(PstSourceConnector.CategoriesNotCarriedWarning, shipped.Capabilities.Warnings);
    }

    [Fact]
    public async Task Capabilities_describe_a_static_snapshot_and_hints_are_never_raised()
    {
        using var sb = new PstSandbox();
        var f = SampleStore.Build();
        await using var c = Connector(sb, f);
        Assert.Equal(SourceKind.Pst, c.Kind);
        var caps = c.Capabilities;
        Assert.True(caps.StableFolderIds);
        Assert.False(caps.PushHints);
        Assert.True(caps.DisappearanceIsMeaningful);
        Assert.Contains(caps.Warnings, w => w.Contains("static snapshot"));
        Assert.Equal(0, f.OpenCount); // capabilities never touch the file

        var raised = 0;
        c.ChangeHint += _ => raised++;
        await c.SubscribeAsync(["8062"], default);
        await c.ListFoldersAsync(default);
        await c.ListItemsAsync("8062", default);
        Assert.Equal(0, raised);
    }

    [Fact]
    public async Task Disposed_connector_refuses_further_work()
    {
        using var sb = new PstSandbox();
        var f = SampleStore.Build();
        var c = Connector(sb, f);
        await c.ListFoldersAsync(default);
        await c.DisposeAsync();
        await c.DisposeAsync();
        await Assert.ThrowsAsync<ObjectDisposedException>(() => c.ListFoldersAsync(default));
        Assert.Equal(1, f.DisposeCount);
    }

    [Fact]
    public void Factory_creates_connectors_for_pst_accounts_only()
    {
        using var sb = new PstSandbox();
        var factory = new PstFactory(sb.TempDir, SampleStore.Build());
        var account = new SourceAccount { Id = "a", Name = "Archive", Kind = SourceKind.Pst, Settings = { ["path"] = sb.PstPath } };
        Assert.IsType<PstSourceConnector>(factory.Create(account));
        Assert.Throws<ArgumentException>(() => factory.Create(account with { Kind = SourceKind.Imap }));
        Assert.Throws<ArgumentException>(() => factory.Create(new SourceAccount { Id = "b", Name = "No path", Kind = SourceKind.Pst }));
    }
}
