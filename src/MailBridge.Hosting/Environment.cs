using System.Runtime.InteropServices;
using MailBridge.Core;

namespace MailBridge.Hosting;

/// <summary>Conditions of the device that may hold back the historical backfill (never live mail or moves).</summary>
public static partial class DeviceConditions
{
    [StructLayout(LayoutKind.Sequential)]
    private struct SystemPowerStatus { public byte ACLineStatus, BatteryFlag, BatteryLifePercent, SystemStatusFlag; public int BatteryLifeTime, BatteryFullLifeTime; }

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetSystemPowerStatus(out SystemPowerStatus status);

    public static bool OnBattery()
    {
        if (!OperatingSystem.IsWindows()) return false;
        try { return GetSystemPowerStatus(out var s) && s.ACLineStatus == 0; }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException) { return false; }
    }

    [ComImport, Guid("DCB00008-570F-4A9B-8D69-199FDBA5723B"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface INetworkCostManager
    {
        void GetCost(out uint cost, IntPtr destinationAddress);
    }

    /// <summary>True when Windows reports the current connection as metered (fixed, variable, over limit or roaming).</summary>
    public static bool OnMeteredConnection()
    {
        if (!OperatingSystem.IsWindows()) return false;
        try
        {
            var type = Type.GetTypeFromCLSID(new Guid("DCB00C01-570F-4A9B-8D69-199FDBA5723B"));
            if (type == null || Activator.CreateInstance(type) is not INetworkCostManager manager) return false;
            manager.GetCost(out var cost, IntPtr.Zero);
            Marshal.ReleaseComObject(manager);
            const uint unrestricted = 0x1;
            return (cost & unrestricted) == 0 && cost != 0;
        }
        catch (Exception ex) when (ex is COMException or InvalidCastException or NotSupportedException or PlatformNotSupportedException) { return false; }
    }

    /// <summary>"HH:mm-HH:mm" in local time; a window may span midnight. Empty or malformed means always.</summary>
    public static bool InsideWindow(string window, TimeOnly now)
    {
        var parts = window.Split('-', StringSplitOptions.TrimEntries);
        if (parts.Length != 2 || !TimeOnly.TryParse(parts[0], out var from) || !TimeOnly.TryParse(parts[1], out var to)) return true;
        if (from == to) return true;
        return from < to ? now >= from && now < to : now >= from || now < to;
    }

    public static (bool Allowed, string? Reason) BackfillAllowed(EngineSettings s, TimeProvider time)
    {
        if (s.BackfillHours.Length > 0 && !InsideWindow(s.BackfillHours, TimeOnly.FromDateTime(time.GetLocalNow().DateTime)))
            return (false, $"History import waits for the configured hours ({s.BackfillHours}). New mail is still copied.");
        if (s.PauseOnBattery && OnBattery()) return (false, "History import is waiting because the device is on battery. New mail is still copied.");
        if (s.PauseOnMetered && OnMeteredConnection()) return (false, "History import is waiting because the connection is metered. New mail is still copied.");
        return (true, null);
    }
}
