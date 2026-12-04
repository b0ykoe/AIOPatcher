using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text.RegularExpressions;
using AIOPatcher.Agent.Modules;
using AIOPatcher.Contracts;

namespace AIOPatcher.Agent.Platforms.Windows;

/// <summary>
/// Von Hand nachhelfen, wenn Windows Update ein Update nicht installieren kann (z. B. 0x800F0991, fehlendes
/// Servicing-Stack-Update): ein einzelnes Paket aus dem Microsoft Update Catalog installieren und den
/// Komponentenspeicher reparieren. Beides läuft über DISM bzw. sfc, beides braucht policy.json "allowUpdateFixes".
/// Das Paket kommt nur vom AIOPatcher-Server und wird vor der Installation per SHA-256 geprüft.
/// </summary>
[SupportedOSPlatform("windows")]
public static partial class WindowsServicing
{
    /// <summary>Ein Kumulatives Update kann über eine Stunde brauchen (Komponentenspeicher).</summary>
    private static readonly TimeSpan InstallTimeout = TimeSpan.FromMinutes(90);

    /// <summary>DISM /RestoreHealth und sfc /scannow laufen je nach Host sehr lange.</summary>
    private static readonly TimeSpan RepairTimeout = TimeSpan.FromMinutes(90);

    /// <summary>Obergrenze für die Größenangabe im Auftrag (Plausibilität; der Server begrenzt die Datei selbst).</summary>
    public const long MaxSize = 4L * 1024 * 1024 * 1024;

    public const string PolicyHint =
        "Local policy forbids installing update packages and repairing Windows servicing (allowUpdateFixes: false). "
        + "To allow it on this host: aiopatcher-agent policy set allowUpdateFixes true";

    public static string? PolicyRejects(AgentPolicy policy) => policy.AllowUpdateFixes ? null : PolicyHint;

    /// <summary>Nur ein Dateiname (kein Pfad) mit der Endung .msu oder .cab.</summary>
    public static bool IsPackageName(string? name) =>
        name is not null && name.Length <= 150 && PackageNamePattern().IsMatch(name) && !name.Contains("..", StringComparison.Ordinal);

    /// <summary>Ein einzelnes Update-Paket installieren: vom Server laden, Prüfsumme vergleichen, dann DISM.</summary>
    public static async Task<TaskOutcome> InstallPackageAsync(UpdatePackageRequest package, AgentState state, Action<string> log, CancellationToken ct)
    {
        if (!IsPackageName(package.FileName) || !Sha256Pattern().IsMatch(package.Sha256) || package.Size is <= 0 or > MaxSize)
        {
            return TaskOutcome.Rejected("No valid update package given.");
        }

        var folder = Path.Combine(state.Directory, "update-downloads");
        Directory.CreateDirectory(folder);
        var file = Path.Combine(folder, package.FileName);
        try
        {
            log($"[agent] Downloading {package.FileName} ({package.Size / 1024 / 1024.0:0.0} MB) from the AIOPatcher server …");
            using (var client = ServerClient.FromState(state))
            {
                await client.DownloadAsync(package.Path, file, ct);
            }

            await using (var stream = File.OpenRead(file))
            {
                var hash = Convert.ToHexString(await SHA256.HashDataAsync(stream, ct));
                if (!hash.Equals(package.Sha256, StringComparison.OrdinalIgnoreCase))
                {
                    return new TaskOutcome(JobOutcome.Failed, "SHA-256 of the downloaded package does not match. Nothing was installed.");
                }
            }

            var name = package.Kb is { Length: > 0 } kb ? $"{kb} ({package.FileName})" : package.FileName;
            log($"$ dism.exe /Online /Add-Package /PackagePath:{file} /Quiet /NoRestart");
            var exit = await RunAsync(Dism, ["/Online", "/Add-Package", $"/PackagePath:{file}", "/Quiet", "/NoRestart"], InstallTimeout, log, ct);
            return exit switch
            {
                0 => new TaskOutcome(JobOutcome.Succeeded, $"{name} installed. Scan the host and patch again."),
                RebootRequired or 1641 => new TaskOutcome(JobOutcome.Succeeded,
                    $"{name} installed; the host needs a reboot before the update can be installed."),
                _ => new TaskOutcome(JobOutcome.Failed, $"Installing {name} failed: {Explain(exit)}"),
            };
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or HttpRequestException or InvalidDataException)
        {
            return new TaskOutcome(JobOutcome.Failed, $"Installing {package.FileName} failed: {e.Message}");
        }
        finally
        {
            try
            {
                File.Delete(file);
            }
            catch (IOException)
            {
                // bleibt liegen, wird beim nächsten Mal überschrieben
            }
        }
    }

    /// <summary>
    /// Komponentenspeicher prüfen und wiederherstellen: erst DISM /RestoreHealth (holt fehlende Dateien), danach
    /// sfc /scannow (Systemdateien). Beides läuft immer, auch wenn das erste meldet, dass es nicht gelungen ist –
    /// sie finden unterschiedliche Schäden.
    /// </summary>
    public static async Task<TaskOutcome> RepairAsync(Action<string> log, CancellationToken ct)
    {
        log("$ dism.exe /Online /Cleanup-Image /RestoreHealth");
        var dism = await RunAsync(Dism, ["/Online", "/Cleanup-Image", "/RestoreHealth"], RepairTimeout, log, ct);

        // sfc schreibt UTF-16: ohne Säubern stehen Lücken zwischen allen Buchstaben im Log.
        log("$ sfc.exe /scannow");
        var sfc = await RunAsync(Sfc, ["/scannow"], RepairTimeout, line => log(Clean(line)), ct);

        // 3010 heißt bei DISM „erledigt, aber Neustart nötig“ – das ist kein Fehlschlag.
        var reboot = dism == RebootRequired || sfc == RebootRequired;
        var dismText = dism is 0 or RebootRequired ? "DISM /RestoreHealth reported no errors" : $"DISM /RestoreHealth failed: {Explain(dism)}";
        var sfcText = sfc is 0 or RebootRequired ? "sfc /scannow finished" : $"sfc /scannow ended with exit code {sfc} (see the log)";
        var next = reboot ? "Reboot the host, then scan and patch again." : "Scan the host and patch again.";
        return (dism is 0 or RebootRequired) && (sfc is 0 or RebootRequired)
            ? new TaskOutcome(JobOutcome.Succeeded, $"{dismText}, {sfcText}. {next}")
            : new TaskOutcome(JobOutcome.Failed, $"{dismText}. {sfcText}.");
    }

    /// <summary>ERROR_SUCCESS_REBOOT_REQUIRED: installiert, aber der Host muss neu starten.</summary>
    public const int RebootRequired = 3010;

    /// <summary>
    /// Exit-Code von DISM in Klartext. DISM gibt bei Fehlern den HRESULT zurück (z. B. 0x800F081E), bei einigen
    /// Fällen aber Win32-Codes; unbekannte Codes stehen nur als Hexwert da.
    /// </summary>
    public static string Explain(int exit)
    {
        var text = exit switch
        {
            RebootRequired or 1641 => "done, but the host needs a reboot",
            2 or 3 => "the package file was not found",
            5 => "access denied (the agent must run as SYSTEM)",
            50 => "the package does not fit this system (wrong architecture or edition)",
            87 => "DISM rejected the parameters",
            1726 => "the servicing stack did not answer; reboot the host and try again",
            _ => WindowsUpdateApi.Describe(exit),
        };
        var code = exit is > 0 and < 65536 ? exit.ToString() : $"0x{exit:X8}";
        return text is null ? $"exit code {code}, see the log" : $"{text} ({code})";
    }

    /// <summary>Nullbytes aus der UTF-16-Ausgabe von sfc entfernen (sonst steht zwischen jedem Zeichen eine Lücke).</summary>
    public static string Clean(string line) => line.Replace("\0", "", StringComparison.Ordinal).Replace("﻿", "", StringComparison.Ordinal).TrimEnd();

    private static string Dism => Path.Combine(Environment.SystemDirectory, "dism.exe");

    private static string Sfc => Path.Combine(Environment.SystemDirectory, "sfc.exe");

    private static async Task<int> RunAsync(string file, IReadOnlyList<string> args, TimeSpan timeout, Action<string> log, CancellationToken ct)
    {
        try
        {
            return await Inventory.ProcessRunner.RunStreamingAsync(file, args, timeout, log, ct);
        }
        catch (Exception e) when (e is System.ComponentModel.Win32Exception or InvalidOperationException or TimeoutException)
        {
            log($"[agent] {e.Message}");
            return -1;
        }
    }

    [GeneratedRegex(@"^[A-Za-z0-9._+~\-]+\.(msu|cab)$", RegexOptions.IgnoreCase)]
    private static partial Regex PackageNamePattern();

    [GeneratedRegex("^[0-9a-fA-F]{64}$")]
    private static partial Regex Sha256Pattern();
}
