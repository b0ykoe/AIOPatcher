namespace AIOPatcher.Agent.Platforms.Apt;

/// <summary>
/// Was ein Release-Upgrade hinterlassen hat (erhoben von <see cref="PostUpgradeCheck"/>). Hier steht nur die
/// Bewertung – der Text, der in der Zusammenfassung des Auftrags landet und damit auch in der Benachrichtigung.
/// Getrennt von der Erhebung, damit sich die Formulierungen ohne Linux prüfen lassen.
/// </summary>
/// <param name="Broken">Halb installierte oder halb konfigurierte Pakete (dpkg --audit).</param>
/// <param name="FailedServices">Dienste im Zustand "failed", die von selbst starten sollten.</param>
/// <param name="ConfigLeftovers">Neue Konfigurationsdateien, die neben der eigenen liegen (.dpkg-dist und Co.).</param>
/// <param name="Removable">Pakete, die "apt --purge autoremove" entfernen würde.</param>
/// <param name="RemovableBytes">Was dabei frei würde; 0 = unbekannt.</param>
/// <param name="RebootRequired">Der Host wartet auf einen Neustart.</param>
/// <param name="Errors">Was nicht geprüft werden konnte (Befehl fehlt, keine Rechte).</param>
public sealed record PostUpgradeReport(
    IReadOnlyList<string> Broken,
    IReadOnlyList<string> FailedServices,
    IReadOnlyList<string> ConfigLeftovers,
    IReadOnlyList<string> Removable,
    long RemovableBytes,
    bool RebootRequired,
    IReadOnlyList<string> Errors)
{
    /// <summary>So viele Namen kommen je Befund in die Zusammenfassung; alles steht im Log.</summary>
    private const int Names = 5;

    /// <summary>Nichts, was jemand nacharbeiten müsste (übrig gebliebene Pakete zählen nicht als Problem).</summary>
    public bool Clean => Broken.Count == 0 && FailedServices.Count == 0 && ConfigLeftovers.Count == 0;

    /// <summary>
    /// Anhang für die Zusammenfassung des Auftrags: zuerst, was jemand wissen muss (kaputte Pakete, tote Dienste),
    /// dann die Nacharbeit. Leer, wenn nichts liegen geblieben ist – dann sagt der Auftrag nur, dass er durch ist.
    /// </summary>
    public string Summarize()
    {
        var parts = new List<string>();
        if (Broken.Count > 0)
        {
            parts.Add($"{Broken.Count} package(s) half-configured ({Join(Broken)}); run \"dpkg --configure -a\"");
        }

        if (FailedServices.Count > 0)
        {
            parts.Add($"{FailedServices.Count} service(s) failed ({Join(FailedServices)})");
        }

        if (ConfigLeftovers.Count > 0)
        {
            parts.Add($"{ConfigLeftovers.Count} new config file(s) next to yours ({Join(ConfigLeftovers)})");
        }

        if (Removable.Count > 0)
        {
            var size = RemovableBytes > 0 ? $", {Size(RemovableBytes)}" : "";
            parts.Add($"{Removable.Count} package(s) left over from the old release{size} - \"Clean up\" on the job removes them");
        }

        return parts.Count == 0 ? "" : " " + string.Join(". ", parts) + ".";
    }

    /// <summary>Dateinamen statt ganzer Pfade: Die Pfade stehen im Log, die Zusammenfassung soll lesbar bleiben.</summary>
    private static string Join(IReadOnlyList<string> values) =>
        string.Join(", ", values.Take(Names).Select(v => Path.GetFileName(v) is { Length: > 0 } name ? name : v))
        + (values.Count > Names ? $" and {values.Count - Names} more" : "");

    /// <summary>
    /// Größe für einen englischen Text: immer mit Punkt als Dezimaltrenner, egal welche Sprache auf dem Host steht.
    /// </summary>
    internal static string Size(long bytes) => bytes >= 1024L * 1024 * 1024
        ? string.Create(System.Globalization.CultureInfo.InvariantCulture, $"{bytes / 1024.0 / 1024 / 1024:0.#} GB")
        : string.Create(System.Globalization.CultureInfo.InvariantCulture, $"{bytes / 1024.0 / 1024:0} MB");
}
