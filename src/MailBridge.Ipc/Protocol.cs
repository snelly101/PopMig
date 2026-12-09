using System.IO.Pipes;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace MailBridge.Ipc;

/// <summary>
/// Local-only control channel between the per-user agent, the desktop application and the command line.
/// A named pipe restricted to the current Windows user; remote (network) clients are explicitly denied.
/// One JSON document per line in each direction. No message content ever crosses it; a source password crosses it once, when the user saves an account, and is never returned.
/// </summary>
public static class IpcProtocol
{
    public const int Version = 1;
    public const int MaxLineBytes = 16 * 1024 * 1024;

    public static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Converters = { new JsonStringEnumConverter() },
    };

    /// <summary>Pipe name unique to the signed-in user, so two users on one machine (fast user switching, RDS) never meet.</summary>
    public static string PipeName()
    {
        var user = OperatingSystem.IsWindows() ? WindowsIdentity.GetCurrent().User?.Value ?? Environment.UserName : Environment.UserName;
        return "SnelsonServer.MailBridge." + user;
    }

    public static NamedPipeServerStream CreateServer(string name)
    {
        const PipeOptions options = PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly;
        if (!OperatingSystem.IsWindows())
            return new NamedPipeServerStream(name, PipeDirection.InOut, NamedPipeServerStream.MaxAllowedServerInstances, PipeTransmissionMode.Byte, options);
        var security = new PipeSecurity();
        security.AddAccessRule(new PipeAccessRule(WindowsIdentity.GetCurrent().User!, PipeAccessRights.FullControl, AccessControlType.Allow));
        // Named pipes are reachable over SMB unless told otherwise. MailBridge accepts no network connections at all.
        security.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.NetworkSid, null), PipeAccessRights.FullControl, AccessControlType.Deny));
        return NamedPipeServerStreamAcl.Create(name, PipeDirection.InOut, NamedPipeServerStream.MaxAllowedServerInstances, PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous, 0, 0, security);
    }

    /// <summary>Options for the client end. The server is checked with <see cref="ServerIsTrusted"/> after connecting.</summary>
    public static PipeOptions ClientOptions => OperatingSystem.IsWindows() ? PipeOptions.Asynchronous : PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly;

    /// <summary>
    /// Proves that the pipe a client has just opened belongs to this user's own agent and not to another local
    /// account that created the same name first. The pipe's owner must be this user. An owner of the local
    /// Administrators group is accepted too: Windows records that group as owner when the agent runs elevated,
    /// and anyone able to create objects as that group already controls the computer.
    /// (.NET's own CurrentUserOnly client check compares token owners instead, which wrongly refuses a
    /// command line started "as administrator" talking to the user's ordinary agent.)
    /// </summary>
    public static bool ServerIsTrusted(NamedPipeClientStream pipe)
    {
        if (!OperatingSystem.IsWindows()) return true;   // CurrentUserOnly already enforced it
        try
        {
            var owner = pipe.GetAccessControl().GetOwner(typeof(SecurityIdentifier)) as SecurityIdentifier;
            using var me = WindowsIdentity.GetCurrent();
            return OwnerIsTrusted(owner, me.User);
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException or InvalidOperationException) { return false; }
    }

    public static bool OwnerIsTrusted(SecurityIdentifier? owner, SecurityIdentifier? currentUser)
    {
        if (!OperatingSystem.IsWindows() || owner == null || currentUser == null) return false;
        return owner.Equals(currentUser) || owner.IsWellKnown(WellKnownSidType.BuiltinAdministratorsSid);
    }

    public static async Task WriteLineAsync(Stream stream, object value, CancellationToken ct)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(value, Json);
        var buffer = new byte[bytes.Length + 1];
        bytes.CopyTo(buffer, 0);
        buffer[^1] = (byte)'\n';
        await stream.WriteAsync(buffer, ct).ConfigureAwait(false);
        await stream.FlushAsync(ct).ConfigureAwait(false);
    }

    /// <summary>Reads one line; null at end of stream. Lines over the limit end the connection.</summary>
    public static async Task<string?> ReadLineAsync(Stream stream, MemoryStream carry, CancellationToken ct)
    {
        var buffer = new byte[8192];
        while (true)
        {
            if (carry.Length > 0)
            {
                var data = carry.GetBuffer().AsSpan(0, (int)carry.Length);
                var nl = data.IndexOf((byte)'\n');
                if (nl >= 0)
                {
                    var line = Encoding.UTF8.GetString(data[..nl]);
                    var rest = data[(nl + 1)..].ToArray();
                    carry.SetLength(0);
                    carry.Write(rest);
                    return line;
                }
            }
            if (carry.Length > MaxLineBytes) throw new InvalidDataException("IPC message too large.");
            var n = await stream.ReadAsync(buffer, ct).ConfigureAwait(false);
            if (n == 0) return null;
            carry.Position = carry.Length;
            carry.Write(buffer, 0, n);
        }
    }
}

public sealed record IpcRequest(long Id, string Method, JsonElement? Args);

public sealed record IpcResponse(long Id, bool Ok, JsonElement? Result, string? Error, string? ErrorCode);

/// <summary>Error codes carried over the pipe so the CLI can pick the right exit code.</summary>
public static class IpcErrors
{
    public const string Invalid = "invalid";
    public const string NotFound = "not-found";
    public const string Auth = "auth";
    public const string Unavailable = "unavailable";
    public const string Blocked = "blocked";
    public const string Failed = "failed";
}

public sealed class IpcException(string message, string code) : Exception(message)
{
    public string Code { get; } = code;
}
