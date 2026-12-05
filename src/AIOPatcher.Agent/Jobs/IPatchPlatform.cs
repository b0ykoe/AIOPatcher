using AIOPatcher.Contracts;

namespace AIOPatcher.Agent.Jobs;

/// <param name="Failed">Updates, die der Host nicht installieren konnte, mit Fehlercode (für das Dashboard).</param>
public sealed record PatchOutcome(bool Success, string Summary, IReadOnlyList<UpdateFailure>? Failed = null);

/// <summary>Zusätzliche Schalter am Patch-Auftrag; jeder ist bereits gegen die lokale Policy geprüft.</summary>
/// <param name="FixBrokenSources">Dauerhaft kaputte Fremd-Paketquellen vorher deaktivieren (nur apt).</param>
/// <param name="RemoveOldKernels">Nach den Updates alte Kernelpakete entfernen (nur apt).</param>
public sealed record PatchOptions(bool FixBrokenSources = false, bool RemoveOldKernels = false);

/// <summary>Plattformspezifisches Installieren von Updates und Auslösen eines Neustarts.</summary>
public interface IPatchPlatform
{
    /// <param name="holds">Muster zurückgehaltener Updates; diese werden nicht installiert.</param>
    Task<PatchOutcome> PatchAsync(PatchScope scope, IReadOnlyList<string> holds, PatchOptions options, Action<string> log, CancellationToken ct);

    /// <summary>Löst einen Neustart mit kurzer Verzögerung aus. true = Neustart ist eingeplant.</summary>
    Task<bool> RequestRebootAsync(Action<string> log, CancellationToken ct);

    /// <summary>Neustart sofort erzwingen, wenn der eingeplante nicht stattfand (abgebrochen oder blockiert).</summary>
    Task<bool> ForceRebootNowAsync(Action<string> log, CancellationToken ct) => RequestRebootAsync(log, ct);

    /// <summary>
    /// Nacharbeit nach einem Release-Upgrade: übrig gebliebene Pakete entfernen (apt --purge autoremove) und alte
    /// Kernel wegräumen. Gibt es nur dort, wo apt läuft; sonst eine Ablehnung mit Begründung.
    /// </summary>
    Task<PatchOutcome> CleanupAsync(Action<string> log, CancellationToken ct) =>
        Task.FromResult(new PatchOutcome(false, "Cleaning up leftover packages only exists on hosts with apt (Debian, Ubuntu)."));
}
