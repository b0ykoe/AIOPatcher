using System.IO.Compression;
using System.Text.Json;
using System.Text.Json.Nodes;
using AIOPatcher.Server.Data;
using Microsoft.EntityFrameworkCore;

namespace AIOPatcher.Server.Services.Security;

/// <summary>
/// Einstufung des Debian-Sicherheitsteams aus dem Security Tracker. OSV sagt nur, ob eine Lücke für diese Version
/// offen ist – nicht, ob Debian sie überhaupt für behebenswert hält. Genau das steht im Tracker als „urgency":
/// „unimportant" heißt, dass Debian nie ein Update dafür veröffentlichen wird (die Lücke trifft die Distribution
/// nicht, etwa weil Debian das betroffene Stück gar nicht so baut). Ohne diese Quelle stehen in der Liste eines
/// Debian-Images Dutzende Einträge aus den Nullerjahren neben den zwei, die zählen.
///
/// Der Tracker gibt seine Daten nur am Stück heraus (ca. 16 MB gzip): einmal die Woche geladen, im Strom gelesen,
/// gespeichert wird nur das Paar „Quellpaket + CVE", das in <em>allen</em> Releases als unwichtig gilt (rund 10 000).
/// </summary>
public sealed class DebianTracker(IHttpClientFactory httpFactory, ILogger<DebianTracker> logger)
{
    public const string Url = "https://security-tracker.debian.org/tracker/data/json";

    /// <summary>Einmal die Woche reicht: Einstufungen ändern sich selten, und der Abruf ist groß.</summary>
    public static readonly TimeSpan MaxAge = TimeSpan.FromDays(7);

    /// <summary>Schlüssel der Zeitstempel-Zeile in VulnLookups (dafür braucht es keine eigene Tabelle).</summary>
    public const string LookupKey = "debiantracker";

    /// <summary>Notbremse gegen einen entgleisten Abruf (normal sind rund 10 000 Paare).</summary>
    public const int MaxPairs = 200_000;

    /// <summary>Ist der letzte Abgleich zu lange her?</summary>
    public static async Task<bool> IsDueAsync(AppDbContext db, DateTime now, CancellationToken ct) =>
        await db.VulnLookups.FindAsync([LookupKey], ct) is not { } row || now - row.FetchedAt > MaxAge;

    /// <summary>
    /// „unimportant" in jedem Release, das eine Einstufung hat. Nur dann wird ausgeblendet: Reicht ein Release die
    /// Lücke höher, bleibt sie sichtbar – lieber eine Zeile zu viel als eine zu wenig.
    /// </summary>
    public static bool IsUnimportant(JsonObject entry)
    {
        if (entry["releases"] is not JsonObject releases)
        {
            return false;
        }

        var rated = false;
        foreach (var (_, release) in releases)
        {
            if ((string?)release?["urgency"] is not { } urgency)
            {
                continue;
            }

            if (!urgency.Equals("unimportant", StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            rated = true;
        }

        return rated;
    }

    /// <summary>
    /// Welche (Quellpaket, CVE)-Paare dieser Liste Debian als unwichtig fuehrt. Fuer die Anzeige: Solche Zeilen
    /// klappt das Dashboard ein - ausser die CVE steht im KEV-Katalog, dann bleibt sie immer sichtbar.
    /// </summary>
    public static async Task<HashSet<(string Source, string Cve)>> UnimportantAsync(AppDbContext db, IReadOnlyCollection<string> cves, CancellationToken ct)
    {
        if (cves.Count == 0)
        {
            return [];
        }

        var rows = await db.DebianUrgencies.AsNoTracking().Where(u => cves.Contains(u.CveId)).Select(u => new { u.Source, u.CveId }).ToListAsync(ct);
        return rows.Select(r => (r.Source, r.CveId)).ToHashSet();
    }

    /// <summary>Tracker laden und die Einstufungen ersetzen. Rückgabe: Anzahl der gespeicherten Paare.</summary>
    public async Task<int> RefreshAsync(AppDbContext db, DateTime now, CancellationToken ct)
    {
        var client = httpFactory.CreateClient(CveService.HttpClientName);
        using var request = new HttpRequestMessage(HttpMethod.Get, Url);
        request.Headers.AcceptEncoding.ParseAdd("gzip");
        using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
        response.EnsureSuccessStatusCode();

        var pairs = new List<DebianCveUrgency>();
        await using (var raw = await response.Content.ReadAsStreamAsync(ct))
        await using (var stream = response.Content.Headers.ContentEncoding.Contains("gzip") ? new GZipStream(raw, CompressionMode.Decompress) : raw)
        {
            DebianTrackerReader.Read(stream, (source, cve, entry) =>
            {
                if (pairs.Count < MaxPairs && source.Length <= 100 && CveMapping.ExtractCves(cve).Any() && IsUnimportant(entry))
                {
                    pairs.Add(new DebianCveUrgency { Source = source, CveId = cve, Urgency = "unimportant" });
                }
            });
        }

        if (pairs.Count == 0)
        {
            // Lieber den alten Stand behalten als alles wegwerfen, wenn sich das Format ändert.
            logger.LogWarning("Debian tracker returned no ratings; keeping the previous ones.");
            return 0;
        }

        await db.DebianUrgencies.ExecuteDeleteAsync(ct);
        db.DebianUrgencies.AddRange(pairs.DistinctBy(p => (p.Source, p.CveId)));
        if (await db.VulnLookups.FindAsync([LookupKey], ct) is { } row)
        {
            row.FetchedAt = now;
        }
        else
        {
            db.VulnLookups.Add(new VulnLookup { Key = LookupKey, Cves = "", FetchedAt = now });
        }

        await db.SaveChangesAsync(ct);
        logger.LogInformation("Debian tracker: {Count} ratings \"unimportant\" stored.", pairs.Count);
        return pairs.Count;
    }
}

/// <summary>
/// Liest den Tracker ({"&lt;quellpaket&gt;": {"&lt;cve&gt;": {…}}}) Eintrag für Eintrag, ohne die entpackten
/// ca. 100 MB am Stück in den Speicher zu legen (wie <see cref="NvdFeedReader"/> für die NVD-Feeds).
/// </summary>
public static class DebianTrackerReader
{
    public static int Read(Stream stream, Action<string, string, JsonObject> onEntry, int bufferSize = 1 << 20)
    {
        var buffer = new byte[Math.Max(bufferSize, 16)];
        var length = 0;
        var endOfStream = false;
        var state = new JsonReaderState();
        string? source = null;
        var inPackage = false;
        var count = 0;

        while (true)
        {
            var consumed = ReadBlock(buffer.AsSpan(0, length), endOfStream, ref state, ref source, ref inPackage, onEntry, ref count);
            if (endOfStream)
            {
                return count;
            }

            Buffer.BlockCopy(buffer, consumed, buffer, 0, length - consumed);
            length -= consumed;
            if (length == buffer.Length)
            {
                Array.Resize(ref buffer, buffer.Length * 2);
            }

            var read = stream.Read(buffer, length, buffer.Length - length);
            if (read == 0)
            {
                endOfStream = true;
            }

            length += read;
        }
    }

    private static int ReadBlock(ReadOnlySpan<byte> data, bool final, ref JsonReaderState state, ref string? source, ref bool inPackage,
        Action<string, string, JsonObject> onEntry, ref int count)
    {
        var reader = new Utf8JsonReader(data, final, state);
        while (true)
        {
            if (inPackage)
            {
                var probe = reader; // Kopie: bei einem unvollständigen Eintrag wird ab hier neu gelesen
                if (!probe.Read())
                {
                    break;
                }

                if (probe.TokenType == JsonTokenType.EndObject)
                {
                    inPackage = false;
                    source = null;
                    reader = probe;
                    continue;
                }

                if (probe.TokenType != JsonTokenType.PropertyName)
                {
                    reader = probe;
                    continue;
                }

                var cve = probe.GetString();
                if (!probe.Read())
                {
                    break;
                }

                if (probe.TokenType == JsonTokenType.StartObject)
                {
                    var start = (int)probe.TokenStartIndex;
                    if (!probe.TrySkip())
                    {
                        break;
                    }

                    if (source is { } package && cve is { Length: > 0 } && JsonNode.Parse(data[start..(int)probe.BytesConsumed]) is JsonObject entry)
                    {
                        onEntry(package, cve, entry);
                        count++;
                    }
                }

                reader = probe;
                continue;
            }

            if (!reader.Read())
            {
                break;
            }

            if (reader.TokenType == JsonTokenType.PropertyName && reader.CurrentDepth == 1)
            {
                source = reader.GetString();
            }
            else if (source is not null && reader.TokenType == JsonTokenType.StartObject)
            {
                inPackage = true;
            }
        }

        state = reader.CurrentState;
        return (int)reader.BytesConsumed;
    }
}
