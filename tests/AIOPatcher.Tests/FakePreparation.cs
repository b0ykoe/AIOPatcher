using AIOPatcher.Server.Data;
using AIOPatcher.Server.Services.Integrations;

namespace AIOPatcher.Tests;

/// <summary>
/// Snapshots ohne Hypervisor: Der Test sagt, was der Anbieter antwortet. Genutzt von den Abläufen (Snapshot vor dem
/// Patch) und von der Upgrade-Schlange (Snapshot vor dem Release-Upgrade).
/// </summary>
internal sealed class FakePreparation : IRunbookPreparation
{
    public DateTime? LastBackup { get; set; }

    /// <summary>Was <see cref="GetTaskAsync"/> antwortet, solange der Test es nicht umstellt.</summary>
    public ProviderTaskState NextState { get; set; } = ProviderTaskState.Running;

    /// <summary>Angelegte Snapshots in der Reihenfolge der Aufrufe.</summary>
    public List<string> Snapshots { get; } = [];

    /// <summary>Beschreibungen der angelegten Snapshots (dieselbe Reihenfolge).</summary>
    public List<string?> Descriptions { get; } = [];

    public int Prunes { get; private set; }

    /// <summary>Gesetzt = das Anlegen scheitert mit dieser Meldung (Snapshot nicht möglich).</summary>
    public string? FailToStart { get; set; }

    public Task<DateTime?> LastBackupAsync(ManagedHost host, CancellationToken ct) => Task.FromResult(LastBackup);

    public Task<string> StartSnapshotAsync(ManagedHost host, string name, string? description, CancellationToken ct)
    {
        if (FailToStart is { } error)
        {
            throw new IntegrationException(error);
        }

        Snapshots.Add(name);
        Descriptions.Add(description);
        return Task.FromResult("UPID:pve:1");
    }

    public Task<ProviderTaskStatus> GetTaskAsync(ManagedHost host, string taskRef, CancellationToken ct) =>
        Task.FromResult(new ProviderTaskStatus(NextState, NextState == ProviderTaskState.Failed ? "VM is locked" : null));

    public Task PruneSnapshotsAsync(ManagedHost host, CancellationToken ct)
    {
        Prunes++;
        return Task.CompletedTask;
    }
}
