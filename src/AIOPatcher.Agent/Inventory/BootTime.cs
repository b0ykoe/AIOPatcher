using System.ComponentModel;
using System.Diagnostics;

namespace AIOPatcher.Agent.Inventory;

/// <summary>
/// Start- und Laufzeit des Systems, auf dem der Agent läuft. Environment.TickCount64 zählt ab dem Kernel-Start; in
/// einem LXC-Container (z. B. Proxmox) ist das der Kernel des Wirts, den ein Neustart des Containers nicht zurücksetzt.
/// Unter Linux zählt deshalb der Start von PID 1: im Container dessen eigenes Init, auf VMs und Blech wenige Sekunden
/// nach dem Kernel-Start.
/// </summary>
public static class BootTime
{
    public static DateTime CurrentUtc() => At(DateTime.UtcNow);

    public static TimeSpan Uptime()
    {
        var now = DateTime.UtcNow;
        return now - At(now);
    }

    /// <summary>Start von PID 1, solange er plausibel ist (nicht in der Zukunft); sonst der Kernel-Start.</summary>
    public static DateTime Choose(DateTime nowUtc, TimeSpan kernelUptime, DateTime? initStartUtc) =>
        initStartUtc is { } init && init <= nowUtc ? init : nowUtc - kernelUptime;

    private static DateTime At(DateTime nowUtc) =>
        Choose(nowUtc, TimeSpan.FromMilliseconds(Environment.TickCount64), OperatingSystem.IsLinux() ? InitStartUtc() : null);

    private static DateTime? InitStartUtc()
    {
        try
        {
            // .NET rechnet die Startzeit über CLOCK_BOOTTIME aus /proc/1/stat; lxcfs ändert daran nichts
            using var init = Process.GetProcessById(1);
            return init.StartTime.ToUniversalTime();
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or IOException or UnauthorizedAccessException or Win32Exception)
        {
            return null; // /proc/1 nicht lesbar (z. B. hidepid): Kernel-Start
        }
    }
}
