using System.Security.Cryptography;
using MailBridge.Connectors.Pst;
using MailBridge.Core;
using MimeKit;
using Xunit.Abstractions;

namespace MailBridge.Pst.Tests;

/// <summary>
/// What can be checked about the XstReader.Api adapter without a real PST: that the package loads on this
/// runtime, that the internals the adapter relies on still exist in the pinned version, and how it fails.
/// Reading real data is covered by <see cref="RealPstIntegrationTests"/> (opt-in).
/// </summary>
public class XstReaderAdapterTests
{
    [Fact]
    public void Pinned_package_exposes_the_members_the_adapter_reflects_on()
    {
        var factory = new XstReaderFactory();
        Assert.True(XstInternals.NodeIdsAvailable);
        Assert.True(XstInternals.DirectAccessAvailable);
        Assert.True(XstInternals.StorePropertiesAvailable);
        Assert.True(factory.ExposesNodeIds);
        Assert.False(factory.RequiresWriteAccess);
        Assert.Equal("XstReader.Api 1.0.6", factory.Description);
    }

    [Fact]
    public async Task Header_only_file_fails_cleanly_through_the_real_reader()
    {
        // Passes the pre-flight (valid header) but has no node tree behind it: XstReader must be reached, must fail,
        // and the failure must surface as "unavailable" with the file left untouched and unlocked.
        using var sb = new PstSandbox();
        var hash = SHA256.HashData(File.ReadAllBytes(sb.PstPath));
        await using (var c = new PstSourceConnector(sb.PstPath, sb.TempDir))
        {
            var ex = await Assert.ThrowsAsync<PstFileException>(() => c.ListFoldersAsync(default));
            Assert.Contains("could not be opened", ex.Message);
            Assert.NotNull(ex.InnerException);
            var test = await c.TestAsync(default);
            Assert.False(test.Ok);
        }
        Assert.Equal(hash, SHA256.HashData(File.ReadAllBytes(sb.PstPath)));
        using (new FileStream(sb.PstPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None)) { }
    }

    [Fact]
    public void Real_reader_opens_the_file_read_only_and_shared_for_reading()
    {
        using var sb = new PstSandbox();
        // A second reader may hold the file while XstReader opens it…
        using (new FileStream(sb.PstPath, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            var ex = Record.Exception(() => new XstReaderFactory().Open(sb.PstPath).Dispose());
            Assert.NotNull(ex);                 // no content behind the header
            Assert.IsNotType<IOException>(ex);  // …so the failure is about content, not about sharing
        }
        // …and a read-only file is no obstacle either.
        File.SetAttributes(sb.PstPath, FileAttributes.ReadOnly);
        try
        {
            var ex = Record.Exception(() => new XstReaderFactory().Open(sb.PstPath).Dispose());
            Assert.IsNotType<UnauthorizedAccessException>(ex);
        }
        finally { File.SetAttributes(sb.PstPath, FileAttributes.Normal); }
    }
}

/// <summary>Runs only when MAILBRIDGE_TEST_PST points at a real, closed PST file.</summary>
public sealed class RealPstFactAttribute : FactAttribute
{
    public const string Variable = "MAILBRIDGE_TEST_PST";

    public RealPstFactAttribute()
    {
        var path = Environment.GetEnvironmentVariable(Variable);
        if (string.IsNullOrWhiteSpace(path)) Skip = $"Set {Variable} to the full path of a closed PST file to run the live XstReader validation.";
        else if (!File.Exists(path)) Skip = $"{Variable} points at '{path}', which does not exist.";
    }
}

/// <summary>
/// Live validation of the XstReader adapter against a real PST. Read-only: the file's hash-independent identity
/// (length and last-write time) is checked before and after. Limit the work with MAILBRIDGE_TEST_PST_MAX
/// (messages converted per folder, default 200; 0 = all).
/// </summary>
public class RealPstIntegrationTests(ITestOutputHelper output)
{
    private static string PstPath => Environment.GetEnvironmentVariable(RealPstFactAttribute.Variable)!;

    private static int MaxPerFolder => int.TryParse(Environment.GetEnvironmentVariable("MAILBRIDGE_TEST_PST_MAX"), out var n) ? n : 200;

    [RealPstFact]
    public void Inspector_accepts_the_file()
    {
        var info = PstInspector.Inspect(PstPath);
        output.WriteLine($"{info.Path}: {info.FormatDescription} (wVer {info.FormatVersion}), {info.Length:N0} bytes, encryption {info.EncryptionDescription}, lock state {info.LockState}");
        foreach (var w in info.Warnings) output.WriteLine("  warning: " + w);
        Assert.True(info.Usable, info.Problem);
    }

    [RealPstFact]
    public async Task Every_folder_lists_and_messages_convert_to_parseable_mime()
    {
        var before = PstInspector.Inspect(PstPath);
        var temp = Path.Combine(Path.GetTempPath(), "mb-pst-live-" + Guid.NewGuid().ToString("N"));
        var failures = new List<string>();
        int folderCount = 0, listed = 0, converted = 0, withNotes = 0, attachments = 0, incomplete = 0;
        try
        {
            await using (var connector = new PstSourceConnector(PstPath, temp))
            {
                Assert.True(connector.Capabilities.StableFolderIds);
                var test = await connector.TestAsync(default);
                output.WriteLine(test.Message);
                foreach (var w in test.Warnings) output.WriteLine("  warning: " + w);
                Assert.True(test.Ok, test.Message);

                var folders = await connector.ListFoldersAsync(default);
                Assert.NotEmpty(folders);
                Assert.Equal(folders.Count, folders.Select(f => f.FolderId).Distinct().Count());
                Assert.Equal(folders.Count, folders.Select(f => f.Path).Distinct(StringComparer.OrdinalIgnoreCase).Count());

                foreach (var folder in folders)
                {
                    output.WriteLine($"{(folder.Selectable ? " " : "x")} {folder.Path}  [{folder.FolderId}] special={folder.Special} items~{folder.ItemCountHint} {folder.Note}");
                    if (!folder.Selectable) continue;
                    folderCount++;

                    var listing = await connector.ListItemsAsync(folder.FolderId, default);
                    Assert.Equal(before.Identity, listing.Epoch);
                    listed += listing.Items.Count;
                    if (!listing.Complete) { incomplete++; output.WriteLine("    INCOMPLETE: " + listing.IncompleteReason); }
                    var again = await connector.ListItemsAsync(folder.FolderId, default);
                    Assert.Equal(listing.Items.Keys.Order(), again.Items.Keys.Order());

                    var ids = (MaxPerFolder > 0 ? listing.Items.Keys.Take(MaxPerFolder) : listing.Items.Keys).ToList();
                    var metas = await connector.FetchMetadataAsync(folder.FolderId, ids, default);
                    Assert.Equal(ids.Count, metas.Count);

                    foreach (var meta in metas)
                    {
                        try
                        {
                            using var fetched = await connector.FetchMimeAsync(folder.FolderId, meta.ItemId, default);
                            Assert.NotNull(fetched);
                            Assert.False(fetched.OriginalBytes);
                            var mime = await MimeMessage.LoadAsync(fetched.Mime);
                            Assert.Equal(meta.HeaderFingerprint, Fingerprints.Header(mime));
                            attachments += mime.Attachments.Count();
                            if (fetched.FidelityNotes.Count > 0)
                            {
                                withNotes++;
                                if (withNotes <= 25) output.WriteLine($"    note [{meta.ItemId}]: {string.Join(" | ", fetched.FidelityNotes)}");
                            }
                            converted++;
                        }
                        catch (PermanentItemException ex)
                        {
                            failures.Add($"{folder.Path} [{meta.ItemId}]: {ex.Message}");
                        }
                    }
                }
            }
        }
        finally
        {
            if (Directory.Exists(temp))
            {
                var leftovers = Directory.GetFiles(temp);
                Directory.Delete(temp, recursive: true);
                Assert.Empty(leftovers);
            }
        }

        output.WriteLine($"{folderCount} mail folder(s), {listed:N0} item(s) listed, {converted:N0} converted, {attachments:N0} attachment(s), {withNotes:N0} with fidelity notes, {incomplete} incomplete listing(s), {failures.Count} permanent failure(s).");
        foreach (var f in failures.Take(50)) output.WriteLine("  FAILED: " + f);

        var after = PstInspector.Inspect(PstPath);
        Assert.Equal(before.Identity, after.Identity); // never modified
        Assert.Equal(PstLockState.Free, after.LockState);
        Assert.True(listed > 0, "The PST contains no mail items; use a file with real content for validation.");
        Assert.True(failures.Count == 0, $"{failures.Count} message(s) could not be converted; see the test output.");
    }
}
