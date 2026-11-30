using System.Text.Json;
using AIOPatcher.Contracts;
using AIOPatcher.Server.Data;
using Microsoft.EntityFrameworkCore;

namespace AIOPatcher.Server.Services.Modules;

/// <summary>
/// release.check: fragt einmal täglich, ob der Host für das nächste Distro-Release bereit ist, und auf Klick sofort.
/// Nur lesen – das Upgrade selbst macht AIOPatcher nicht. Seltener Takt, weil sich die Antwort selten ändert und der
/// Check bei Ubuntu die Meta-Release-Datei im Netz abfragt.
/// </summary>
public sealed class ReleaseServerModule : ServerModule
{
    public static readonly TimeSpan Interval = TimeSpan.FromHours(24);

    /// <summary>Nach einem Patch-Job gleich neu prüfen: offene Updates und ausstehender Neustart sind dann weg.</summary>
    private static readonly TimeSpan AfterPatch = TimeSpan.FromMinutes(30);

    public override string Id => AgentModules.Release;

    public override PlannedTask? Due(ManagedHost host, ModuleContext context, string? polledVersion)
    {
        if (!context.Features.IsOn(Feature.ReleaseReadiness))
        {
            return null;
        }

        var last = context.LastRequested(Id, ModuleActions.Check);

        // "Jetzt prüfen" im Dashboard
        if (host.ReleaseCheckRequestedAt is { } at && !(last >= at))
        {
            return new PlannedTask(ModuleActions.Check);
        }

        if (last is null)
        {
            return new PlannedTask(ModuleActions.Check);
        }

        // Nach Installation oder Neustart noch einmal: die Blocker "offene Updates" und "Neustart steht aus" sind dann erledigt
        var changed = new[] { context.LastRequested(AgentModules.Updates, ModuleActions.Install), context.LastRequested(AgentModules.Updates, ModuleActions.Reboot) }.Max();
        if (changed > last && context.Now - last >= AfterPatch)
        {
            return new PlannedTask(ModuleActions.Check);
        }

        return context.Now - last >= Interval ? new PlannedTask(ModuleActions.Check) : null;
    }

    public override async Task<JsonElement?> HandleAsync(ModuleContext context, ManagedHost host, AgentTaskRecord task, TaskResultRequest result, CancellationToken ct)
    {
        if (PullJsonContext.FromElement(result.Payload, PullJsonContext.Default.ReleaseReadinessReport) is not { } report)
        {
            return null;
        }

        await StoreAsync(context.Db, host.Id, report, ct);
        return null;
    }

    /// <summary>Bericht speichern (eine Zeile je Host, immer der letzte Stand).</summary>
    public static async Task StoreAsync(AppDbContext db, Guid hostId, ReleaseReadinessReport report, CancellationToken ct)
    {
        var row = await db.ReleaseReadiness.FirstOrDefaultAsync(r => r.HostId == hostId, ct);
        if (row is null)
        {
            db.ReleaseReadiness.Add(row = new HostReleaseReadiness { HostId = hostId, Json = "" });
        }

        // Nur die ersten 50 Befunde behalten; mehr liest ohnehin niemand und die Spalte bleibt klein.
        var trimmed = report.Findings.Count <= 50 ? report : report with { Findings = report.Findings.Take(50).ToList() };
        row.Json = JsonSerializer.Serialize(trimmed, PullJsonContext.Default.ReleaseReadinessReport);
        row.CheckedAt = report.CheckedAtUtc;
        row.Codename = Cut(report.Codename, 40);
        row.TargetName = Cut(report.TargetName, 60);
        row.Method = Cut(report.Method, 32) ?? ReleaseReadinessReport.Methods.None;
        row.UpgradeAvailable = report.UpgradeAvailable;
        row.Blockers = report.Blockers;
        row.Warnings = report.Warnings;
        await db.SaveChangesAsync(ct);
    }

    /// <summary>Gespeicherten Bericht lesen; null, wenn keiner da oder er nicht lesbar ist.</summary>
    public static ReleaseReadinessReport? Parse(HostReleaseReadiness? row)
    {
        if (row is null || string.IsNullOrEmpty(row.Json))
        {
            return null;
        }

        try
        {
            return JsonSerializer.Deserialize(row.Json, PullJsonContext.Default.ReleaseReadinessReport);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static string? Cut(string? value, int max) => value is null ? null : value.Length > max ? value[..max] : value;
}
