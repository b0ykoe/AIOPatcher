namespace AIOPatcher.Agent.Platforms.Apt;

/// <summary>
/// Paketquellen für das Distributions-Upgrade auf das nächste Release umschreiben (Debian: "bookworm" → "trixie").
/// Angefasst wird ausschließlich das Suite-Feld von Einträgen, deren Adresse der Distribution selbst gehört
/// (<see cref="AptSources.IsProtected"/>) – Fremdquellen, Spiegel und Installationsmedien bleiben, wie sie sind, und
/// das Upgrade bricht vorher ab, wenn danach noch eine Quelle auf das alte Release zeigt. Nur Textarbeit, damit sie
/// sich ohne Datei prüfen lässt.
/// </summary>
public static class ReleaseSources
{
    /// <summary>Ein Token einer Zeile mit seiner Stelle im Text.</summary>
    private readonly record struct Token(string Text, int Start)
    {
        public int End => Start + Text.Length;
    }

    /// <summary>
    /// Codename in einer .list-Datei austauschen. Rückgabe: neuer Inhalt und Zahl der geänderten Einträge
    /// (0 = nichts zu ändern, dann ist der Inhalt unverändert).
    /// </summary>
    public static (string Text, int Changed) RewriteList(string text, string from, string to)
    {
        var lines = text.Split('\n');
        var changed = 0;
        for (var i = 0; i < lines.Length; i++)
        {
            if (RewriteLine(lines[i], from, to) is { } line)
            {
                lines[i] = line;
                changed++;
            }
        }

        return (changed == 0 ? text : string.Join('\n', lines), changed);
    }

    /// <summary>Eine Zeile "deb [opts] URI suite components…"; null = nichts zu ändern.</summary>
    private static string? RewriteLine(string line, string from, string to)
    {
        // Kommentare und Leerzeilen: nie anfassen (eine auskommentierte Quelle soll auskommentiert bleiben).
        var trimmed = line.TrimStart();
        if (!trimmed.StartsWith("deb ", StringComparison.Ordinal) && !trimmed.StartsWith("deb-src ", StringComparison.Ordinal))
        {
            return null;
        }

        var tokens = Tokenize(line);
        var index = 1; // 0 = deb / deb-src
        while (index < tokens.Count && tokens[index].Text.StartsWith('['))
        {
            // Optionen können Leerzeichen enthalten: "[arch=amd64 signed-by=/usr/share/keyrings/x.gpg]"
            while (index < tokens.Count && !tokens[index].Text.EndsWith(']'))
            {
                index++;
            }

            index++;
        }

        if (index + 1 >= tokens.Count || !AptSources.IsProtected(tokens[index].Text.TrimEnd('/')))
        {
            return null;
        }

        var suite = tokens[index + 1];
        return Replace(suite.Text, from, to) is { } next
            ? line[..suite.Start] + next + line[suite.End..]
            : null;
    }

    /// <summary>
    /// Codename in einer .sources-Datei (deb822) austauschen: je Absatz, und nur wenn jede Adresse des Absatzes der
    /// Distribution gehört.
    /// </summary>
    public static (string Text, int Changed) RewriteDeb822(string text, string from, string to)
    {
        var lines = text.Split('\n');
        var changed = 0;

        // Absätze sind durch Leerzeilen getrennt; erst die Adressen eines Absatzes lesen, dann sein Suites-Feld ändern.
        var start = 0;
        while (start < lines.Length)
        {
            var end = start;
            while (end < lines.Length && lines[end].Trim().Length > 0)
            {
                end++;
            }

            changed += RewriteStanza(lines, start, end, from, to);
            start = end + 1;
        }

        return (changed == 0 ? text : string.Join('\n', lines), changed);
    }

    private static int RewriteStanza(string[] lines, int start, int end, string from, string to)
    {
        var uris = new List<string>();
        var suiteLine = -1;
        for (var i = start; i < end; i++)
        {
            var line = lines[i];
            if (line.Length == 0 || char.IsWhiteSpace(line[0]) || line.StartsWith('#'))
            {
                continue; // Fortsetzungszeilen (eingebetteter Schlüssel) und Kommentare
            }

            var colon = line.IndexOf(':');
            if (colon <= 0)
            {
                continue;
            }

            var field = line[..colon].Trim();
            if (field.Equals("URIs", StringComparison.OrdinalIgnoreCase))
            {
                uris.AddRange(line[(colon + 1)..].Split(' ', StringSplitOptions.RemoveEmptyEntries));
            }
            else if (field.Equals("Suites", StringComparison.OrdinalIgnoreCase))
            {
                suiteLine = i;
            }
            else if (field.Equals("Enabled", StringComparison.OrdinalIgnoreCase)
                     && line[(colon + 1)..].Trim().Equals("no", StringComparison.OrdinalIgnoreCase))
            {
                return 0; // abgeschalteter Absatz: nicht anfassen
            }
        }

        if (suiteLine < 0 || uris.Count == 0 || !uris.TrueForAll(u => AptSources.IsProtected(u.TrimEnd('/'))))
        {
            return 0;
        }

        var changed = 0;
        var tokens = Tokenize(lines[suiteLine]);
        var result = lines[suiteLine];
        // Von hinten ersetzen, damit die vorderen Stellen gültig bleiben.
        for (var i = tokens.Count - 1; i >= 1; i--)
        {
            if (Replace(tokens[i].Text, from, to) is { } next)
            {
                result = result[..tokens[i].Start] + next + result[tokens[i].End..];
                changed++;
            }
        }

        if (changed > 0)
        {
            lines[suiteLine] = result;
        }

        return changed;
    }

    /// <summary>"bookworm" → "trixie", "bookworm-security" → "trixie-security"; null = diese Suite meint das Release nicht.</summary>
    private static string? Replace(string suite, string from, string to)
    {
        if (suite.Equals(from, StringComparison.Ordinal))
        {
            return to;
        }

        return suite.StartsWith(from + "-", StringComparison.Ordinal) ? to + suite[from.Length..] : null;
    }

    /// <summary>Zeile in Token zerlegen und deren Stelle mitnehmen (Trennzeichen bleiben so, wie sie sind).</summary>
    private static List<Token> Tokenize(string line)
    {
        var tokens = new List<Token>();
        var index = 0;
        while (index < line.Length)
        {
            while (index < line.Length && char.IsWhiteSpace(line[index]))
            {
                index++;
            }

            var begin = index;
            while (index < line.Length && !char.IsWhiteSpace(line[index]))
            {
                index++;
            }

            if (index > begin)
            {
                tokens.Add(new Token(line[begin..index], begin));
            }
        }

        return tokens;
    }
}
