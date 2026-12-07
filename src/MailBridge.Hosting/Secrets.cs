using System.Security.Cryptography;
using System.Text;
using MailBridge.Core;

namespace MailBridge.Hosting;

/// <summary>
/// Source-account passwords, protected with Windows DPAPI for the current user. A file copied to another
/// account or computer cannot be decrypted. There is no plain-text mode: on a platform without DPAPI the
/// store refuses to persist anything.
/// </summary>
public sealed class DpapiSecretStore(string directory) : ISecretStore
{
    private static readonly byte[] Entropy = Encoding.UTF8.GetBytes("SnelsonServer.MailBridge.secret.v1");

    private string FileFor(string key) => Path.Combine(directory, Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key)))[..32] + ".bin");

    public void Set(string key, string secret)
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException("Secrets can only be stored on Windows (DPAPI).");
        Directory.CreateDirectory(directory);
        var plain = Encoding.UTF8.GetBytes(secret);
        try
        {
            var cipher = ProtectedData.Protect(plain, Entropy, DataProtectionScope.CurrentUser);
            var tmp = FileFor(key) + ".tmp";
            File.WriteAllBytes(tmp, cipher);
            File.Move(tmp, FileFor(key), true);
        }
        finally { CryptographicOperations.ZeroMemory(plain); }
    }

    public string? Get(string key)
    {
        if (!OperatingSystem.IsWindows()) return null;
        var file = FileFor(key);
        if (!File.Exists(file)) return null;
        try
        {
            var plain = ProtectedData.Unprotect(File.ReadAllBytes(file), Entropy, DataProtectionScope.CurrentUser);
            try { return Encoding.UTF8.GetString(plain); }
            finally { CryptographicOperations.ZeroMemory(plain); }
        }
        catch (CryptographicException) { return null; }   // profile reset or file from another user: ask again
    }

    public void Remove(string key)
    {
        try { File.Delete(FileFor(key)); } catch (IOException) { }
    }

    public bool Has(string key) => File.Exists(FileFor(key));
}

/// <summary>For tests and tools only. Never used by the installed product.</summary>
public sealed class MemorySecretStore : ISecretStore
{
    private readonly Dictionary<string, string> _values = new();
    public void Set(string key, string secret) { lock (_values) _values[key] = secret; }
    public string? Get(string key) { lock (_values) return _values.GetValueOrDefault(key); }
    public void Remove(string key) { lock (_values) _values.Remove(key); }
}
