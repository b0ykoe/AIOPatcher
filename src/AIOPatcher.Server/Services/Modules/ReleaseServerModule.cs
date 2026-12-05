using System.Text.Json;
using AIOPatcher.Contracts;
using AIOPatcher.Server.Data;
using Microsoft.EntityFrameworkCore;

namespace AIOPatcher.Server.Services.Modules;

/// <summary>
/// release.check: fragt einmal täglich, ob der Host für das nächste Distro-Release bereit ist, und auf Klick sofort.
/// Seltener Takt, weil sich die Antwort selten ändert und der Check bei Ubuntu die Meta-Release-Datei im Netz
/// abfragt. release.preview (Probelauf) kommt nur auf Anforderung und geht dann vor; das Upgrade selbst läuft als
/// Auftrag (siehe <see cref="Endpoints.OsInventoryEndpoints"/>), nicht über dieses Modul.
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

        var channel = PullJsonContext.ToElement(new ReleaseCheckRequest(context.ReleaseChannel), PullJsonContext.Default.ReleaseCheckRequest);

        // Der Probelauf geht vor: er wird von Hand angefordert, direkt vor einer Entscheidung.
        if (host.ReleasePreviewRequestedAt is { } previewAt && !(context.LastRequested(Id, ModuleActions.Preview) >= previewAt))
        {
            return new PlannedTask(ModuleActions.Preview, channel);
        }

        var last = context.LastRequested(Id, ModuleActions.Check);
        var check = new PlannedTask(ModuleActions.Check, channel);

        // "Jetzt prüfen" im Dashboard (auch nach einem Wechsel des Release-Kanals)
        if (host.ReleaseCheckRequestedAt is { } at && !(last >= at))
        {
            return check;
        }

        if (last is null)
        {
            return check;
        }

        // Nach Installation oder Neustart noch einmal: die Blocker "offene Updates" und "Neustart steht aus" sind dann erledigt
        var changed = new[] { context.LastRequested(AgentModules.Updates, ModuleActions.Install), context.LastRequested(AgentModules.Updates, ModuleActions.Reboot) }.Max();
        if (changed > last && context.Now - last >= AfterPatch)
        {
            return check;
        }

        return context.Now - last >= Interval ? check : null;
    }

    public override async Task<JsonElement?> HandleAsync(ModuleContext context, ManagedHost host, AgentTaskRecord task, TaskResultRequest result, CancellationToken ct)
    {
        // Nach einem gelaufenen Release-Upgrade ist jeder gespeicherte Stand falsch: gleich neu prüfen lassen.
        if (task.Action == ModuleActions.Upgrade)
        {
            host.ReleaseCheckRequestedAt = context.Now;
            return null;
        }

        if (task.Action == ModuleActions.Preview)
        {
            if (PullJsonContext.FromElement(result.Payload, PullJsonContext.Default.ReleasePreviewReport) is { } preview)
            {
                await StorePreviewAsync(context.Db, host.Id, preview, ct);
            }

            return null;
        }

        if (PullJsonContext.FromElement(result.Payload, PullJsonContext.Default.ReleaseReadinessReport) is not { } report)
        {
            return null;
        }

        // Ältere Agents kennen den Kanal nicht und nennen auch Debian testing als nächstes Release
        await StoreAsync(context.Db, host.Id, report.ForChannel(context.ReleaseChannel), ct);
        return null;
    }

    /// <summary>
    /// Kann der Agent dieses Hosts release.check? Auf Linux der Distro-Check, auf Windows der Blick auf das nächste
    /// Feature-Update. Entscheidend ist, was der Agent als Modul meldet – ältere Windows-Agents melden es nicht.
    /// </summary>
    public static bool CanCheck(ManagedHost host) =>
        ModuleJson.Usable(host, AgentModules.Release) && ModuleJson.Supports(host, AgentModules.Release, ModuleActions.Check);

    /// <summary>Kann der Agent dieses Hosts den Probelauf (release.preview)? Ältere Agents kennen ihn noch nicht.</summary>
    public static bool CanPreview(ManagedHost host) =>
        host.OsFamily == OsFamily.Linux && ModuleJson.Usable(host, AgentModules.Release) && ModuleJson.Supports(host, AgentModules.Release, ModuleActions.Preview);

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

    /// <summary>Probelauf speichern (einer je Host, immer der letzte).</summary>
    public static async Task StorePreviewAsync(AppDbContext db, Guid hostId, ReleasePreviewReport preview, CancellationToken ct)
    {
        var row = await db.ReleaseReadiness.FirstOrDefaultAsync(r => r.HostId == hostId, ct);
        if (row is null)
        {
            // Probelauf ohne vorherigen Check: dann steht hier nur er, bis der Check kommt.
            db.ReleaseReadiness.Add(row = new HostReleaseReadiness { HostId = hostId, Json = "" });
        }

        // Entfallende Pakete und Quellen sind schon beim Agent gekürzt; hier nur noch die Spalte klein halten.
        row.PreviewJson = JsonSerializer.Serialize(preview, PullJsonContext.Default.ReleasePreviewReport);
        row.PreviewAt = preview.CheckedAtUtc;
        await db.SaveChangesAsync(ct);
    }

    /// <summary>Gespeicherten Probelauf lesen; null, wenn keiner da oder er nicht lesbar ist.</summary>
    public static ReleasePreviewReport? ParsePreview(HostReleaseReadiness? row)
    {
        if (row?.PreviewJson is not { Length: > 0 } json)
        {
            return null;
        }

        try
        {
            return JsonSerializer.Deserialize(json, PullJsonContext.Default.ReleasePreviewReport);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>
    /// Gespeicherten Bericht lesen, zugeschnitten auf den aktuellen Release-Kanal (ein vor dem Wechsel auf "stable"
    /// gespeichertes testing-Ziel verschwindet sofort); null, wenn keiner da oder er nicht lesbar ist.
    /// </summary>
    public static ReleaseReadinessReport? Parse(HostReleaseReadiness? row, string channel)
    {
        if (row is null || string.IsNullOrEmpty(row.Json))
        {
            return null;
        }

        try
        {
            return JsonSerializer.Deserialize(row.Json, PullJsonContext.Default.ReleaseReadinessReport)?.ForChannel(channel);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static string? Cut(string? value, int max) => value is null ? null : value.Length > max ? value[..max] : value;
}
