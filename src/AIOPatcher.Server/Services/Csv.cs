using System.Globalization;
using System.Text;

namespace AIOPatcher.Server.Services;

/// <summary>
/// CSV, wie Excel es erwartet: Trennzeichen je Sprache, Anführungszeichen verdoppelt, Formeln entschärft,
/// Datei mit BOM (sonst zeigt Excel Umlaute falsch).
/// </summary>
public static class Csv
{
    /// <summary>Deutsches Excel erwartet Semikolon, englisches Komma.</summary>
    public static string Separator => L.IsGerman ? ";" : ",";

    /// <summary>Eine Zeile aus Feldern.</summary>
    public static string Row(IEnumerable<string> values, string sep) => string.Join(sep, values.Select(v => Escape(v, sep)));

    public static string Num(int n) => n.ToString(CultureInfo.InvariantCulture);

    public static string YesNo(bool value) => value ? L.T("ja", "yes") : L.T("nein", "no");

    /// <summary>Zeitpunkt in UTC, wie in den Berichten.</summary>
    public static string Time(DateTime? value) => value?.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture) ?? "";

    /// <summary>Fertige Datei zum Herunterladen.</summary>
    public static IResult File(string content, string name) =>
        Results.File(Encoding.UTF8.GetPreamble().Concat(Encoding.UTF8.GetBytes(content)).ToArray(), "text/csv; charset=utf-8", name);

    /// <summary>Dateiname ohne Zeichen, die Browser oder Dateisystem stören.</summary>
    public static string FileName(string name) =>
        string.Concat(name.Select(c => char.IsLetterOrDigit(c) || c is '-' or '_' or '.' ? c : '-'));

    private static string Escape(string value, string sep) =>
        value.Contains(sep, StringComparison.Ordinal) || value.Contains('"') || value.Contains('\n') || IsFormula(value)
            ? "\"" + (IsFormula(value) ? "'" : "") + value.Replace("\"", "\"\"") + "\""
            : value;

    /// <summary>Excel wertet solche Zellen als Formel aus; ein vorangestelltes Hochkomma verhindert das.</summary>
    private static bool IsFormula(string value) =>
        value.StartsWith('=') || value.StartsWith('+') || value.StartsWith('-') || value.StartsWith('@');
}
