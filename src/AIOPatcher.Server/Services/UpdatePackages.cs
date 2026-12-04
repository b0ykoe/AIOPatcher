using System.Security.Cryptography;
using System.Text.RegularExpressions;
using AIOPatcher.Server.Options;
using AIOPatcher.Server.Services.Integrations;

namespace AIOPatcher.Server.Services;

/// <summary>Ein vorgehaltenes Paket: Kennung (SHA-256), Dateiname und Größe.</summary>
public sealed record StoredPackage(string Sha256, string FileName, long Size);

/// <summary>
/// Einzelne Update-Pakete (.msu/.cab aus dem Microsoft Update Catalog), die ein Host von Hand installieren soll.
/// Der Server holt sie von Microsoft oder nimmt sie aus dem Dashboard entgegen und legt sie unter
/// &lt;DataDirectory&gt;/update-packages ab; Agents laden sie dann über ihren eigenen Kanal (mTLS) und prüfen die
/// Prüfsumme. Dateien heißen nach ihrem SHA-256, aus der URL wird also nie ein Pfad.
/// </summary>
public sealed partial class UpdatePackages(AIOPatcherOptions options)
{
    /// <summary>Ein kumulatives Update kann über 1 GB groß sein.</summary>
    public const long MaxSize = 2L * 1024 * 1024 * 1024;

    public string Folder => Path.Combine(options.DataDirectory, "update-packages");

    /// <summary>
    /// Adressen, von denen der Server ein Paket lädt: die Auslieferungswege von Microsoft. Alles andere wird abgelehnt,
    /// damit der Server über diese Funktion nicht zum Herunterladen beliebiger Dateien zu bringen ist.
    /// </summary>
    public static readonly string[] AllowedHosts =
    [
        "download.windowsupdate.com",
        ".download.windowsupdate.com",
        ".delivery.mp.microsoft.com",
        "download.microsoft.com",
        ".download.microsoft.com",
        ".update.microsoft.com",
    ];

    /// <summary>Warum diese Adresse nicht geht (Klartext für das Dashboard); null = geht.</summary>
    public static string? CheckUrl(string? url)
    {
        if (!Uri.TryCreate((url ?? "").Trim(), UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps || uri.UserInfo.Length > 0)
        {
            return L.T("Das muss eine https-Adresse aus dem Microsoft Update Catalog sein.",
                "This has to be an https address from the Microsoft Update Catalog.");
        }

        var host = uri.Host.ToLowerInvariant();
        if (!AllowedHosts.Any(a => a.StartsWith('.') ? host.EndsWith(a, StringComparison.Ordinal) : host == a))
        {
            return L.T($"Von {uri.Host} lädt AIOPatcher nichts. Erlaubt sind nur die Download-Adressen von Microsoft (z. B. catalog.s.download.windowsupdate.com).",
                $"AIOPatcher does not download from {uri.Host}. Only Microsoft's download addresses are allowed (e.g. catalog.s.download.windowsupdate.com).");
        }

        return FileNameOf(uri) is null
            ? L.T("Die Adresse zeigt nicht auf eine Datei mit der Endung .msu oder .cab.", "The address does not point to a file ending in .msu or .cab.")
            : null;
    }

    /// <summary>Dateiname aus der Adresse, wenn er zu einem Update-Paket passt; sonst null.</summary>
    public static string? FileNameOf(Uri uri) => IsPackageName(Uri.UnescapeDataString(uri.Segments[^1])) ? Uri.UnescapeDataString(uri.Segments[^1]) : null;

    /// <summary>Nur ein Dateiname (kein Pfad) mit der Endung .msu oder .cab – genau das, was der Agent annimmt.</summary>
    public static bool IsPackageName(string? name) =>
        name is not null && name.Length <= 150 && PackageNamePattern().IsMatch(name) && !name.Contains("..", StringComparison.Ordinal);

    /// <summary>Paketdatei zur Kennung (SHA-256, Kleinbuchstaben); andere Werte werden nie zu Pfaden.</summary>
    public FileInfo? Find(string id) =>
        Sha256Pattern().IsMatch(id) && new FileInfo(Path.Combine(Folder, id + ".pkg")) is { Exists: true } file ? file : null;

    /// <summary>Pakete löschen, die länger nicht gebraucht wurden (nach dem Job braucht sie niemand mehr).</summary>
    public int CleanUp(DateTime olderThan)
    {
        if (!Directory.Exists(Folder))
        {
            return 0;
        }

        var removed = 0;
        foreach (var file in new DirectoryInfo(Folder).GetFiles("*.pkg").Where(f => f.LastWriteTimeUtc < olderThan))
        {
            try
            {
                file.Delete();
                removed++;
            }
            catch (IOException)
            {
                // wird gerade ausgeliefert
            }
        }

        return removed;
    }

    /// <summary>Paket von Microsoft laden. Wirft <see cref="IntegrationException"/> mit verständlicher Meldung.</summary>
    public async Task<StoredPackage> DownloadAsync(string url, CancellationToken ct)
    {
        if (CheckUrl(url) is { } invalid)
        {
            throw new IntegrationException(invalid);
        }

        var uri = new Uri(url.Trim());
        var name = FileNameOf(uri)!;
        using var client = new HttpClient { Timeout = TimeSpan.FromMinutes(30) };
        client.DefaultRequestHeaders.UserAgent.ParseAdd($"AIOPatcher/{AgentDownloads.AgentVersion}");
        try
        {
            using var response = await client.GetAsync(uri, HttpCompletionOption.ResponseHeadersRead, ct);
            if (!response.IsSuccessStatusCode)
            {
                throw new IntegrationException(L.T($"Paket nicht gefunden: HTTP {(int)response.StatusCode}. Link im Update-Katalog erneut kopieren.",
                    $"Package not found: HTTP {(int)response.StatusCode}. Copy the link from the Update Catalog again."));
            }

            if (response.Content.Headers.ContentLength > MaxSize)
            {
                throw new IntegrationException(TooLarge());
            }

            await using var input = await response.Content.ReadAsStreamAsync(ct);
            return await StoreAsync(input, name, ct);
        }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException && !ct.IsCancellationRequested)
        {
            throw new IntegrationException(L.T($"Download von {uri.Host} fehlgeschlagen: {e.Message}", $"Downloading from {uri.Host} failed: {e.Message}"));
        }
    }

    /// <summary>Paket aus dem Dashboard übernehmen (Datei, die jemand im Update-Katalog heruntergeladen hat).</summary>
    public async Task<StoredPackage> StoreAsync(Stream input, string fileName, CancellationToken ct)
    {
        if (!IsPackageName(fileName))
        {
            throw new IntegrationException(L.T("Es gehen nur Dateien mit der Endung .msu oder .cab.", "Only files ending in .msu or .cab are accepted."));
        }

        Directory.CreateDirectory(Folder);
        var temp = Path.Combine(Folder, $"upload-{Guid.NewGuid():N}.tmp");
        try
        {
            using var sha256 = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            long size = 0;
            await using (var output = File.Create(temp))
            {
                var buffer = new byte[81920];
                int read;
                while ((read = await input.ReadAsync(buffer, ct)) > 0)
                {
                    size += read;
                    if (size > MaxSize)
                    {
                        throw new IntegrationException(TooLarge());
                    }

                    sha256.AppendData(buffer, 0, read);
                    await output.WriteAsync(buffer.AsMemory(0, read), ct);
                }
            }

            if (size == 0)
            {
                throw new IntegrationException(L.T("Die Datei ist leer.", "The file is empty."));
            }

            var hash = Convert.ToHexString(sha256.GetHashAndReset()).ToLowerInvariant();
            File.Move(temp, Path.Combine(Folder, hash + ".pkg"), overwrite: true);
            return new StoredPackage(hash, fileName, size);
        }
        finally
        {
            if (File.Exists(temp))
            {
                File.Delete(temp);
            }
        }
    }

    private static string TooLarge() =>
        L.T($"Das Paket ist größer als {MaxSize / 1024 / 1024 / 1024} GB.", $"The package is larger than {MaxSize / 1024 / 1024 / 1024} GB.");

    [GeneratedRegex(@"^[A-Za-z0-9._+~\-]+\.(msu|cab)$", RegexOptions.IgnoreCase)]
    private static partial Regex PackageNamePattern();

    [GeneratedRegex("^[0-9a-f]{64}$")]
    private static partial Regex Sha256Pattern();
}
