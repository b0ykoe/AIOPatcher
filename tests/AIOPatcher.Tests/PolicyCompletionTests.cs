using System.Text.Json;
using System.Text.Json.Nodes;
using AIOPatcher.Agent;

namespace AIOPatcher.Tests;

/// <summary>
/// policy.json wird beim Start (also nach jedem Update) und bei der Registrierung um fehlende Schalter ergänzt, mit
/// ihrem Standardwert. Gesetzte Werte und fremde Einträge bleiben, eine vollständige Datei wird nicht angefasst.
/// </summary>
public sealed class PolicyCompletionTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "aiopatcher-tests", Guid.NewGuid().ToString("N"));

    public PolicyCompletionTests() => Directory.CreateDirectory(_dir);

    private string PolicyPath => Path.Combine(_dir, AgentPolicy.FileName);

    /// <summary>Alle Schlüssel, die diese Version kennt (camelCase wie in der Datei).</summary>
    private static List<string> AllKeys() =>
        JsonSerializer.SerializeToNode(new AgentPolicy(), AgentPolicyJsonContext.Default.AgentPolicy)!.AsObject().Select(p => p.Key).ToList();

    private JsonObject ReadFile() => JsonNode.Parse(File.ReadAllText(PolicyPath))!.AsObject();

    public void Dispose()
    {
        if (Directory.Exists(_dir))
        {
            Directory.Delete(_dir, true);
        }
    }

    [Fact]
    public void MissingFile_IsWrittenWithAllDefaults()
    {
        var added = AgentPolicy.Complete(_dir);

        Assert.Equal(AllKeys(), added);
        Assert.Equal(AllKeys(), ReadFile().Select(p => p.Key).ToList());
        Assert.Equal(new AgentPolicy(), AgentPolicy.Load(_dir));
    }

    [Fact]
    public void OldFile_GetsMissingKeysWithDefaults_KeepsValuesAndUnknownKeys()
    {
        // policy.json einer älteren Version: kennt die neueren Schalter noch nicht, hat eigene Werte und einen fremden Eintrag
        File.WriteAllText(PolicyPath, """
            {
              // nur Security, keine Neustarts
              "allowPatch": "Security",
              "allowReboot": false,
              "allowSystemChanges": true,
              "disabledModules": ["users"],
              "note": "von Hand"
            }
            """);
        var before = AgentPolicy.Load(_dir);

        var added = AgentPolicy.Complete(_dir);

        Assert.Contains("allowContainerManagement", added);
        Assert.Contains("allowComposeEdit", added);
        Assert.Contains("composeRoot", added);
        Assert.DoesNotContain("allowPatch", added);
        Assert.DoesNotContain("allowReboot", added);

        var file = ReadFile();
        Assert.Equal([.. AllKeys(), "note"], file.Select(p => p.Key).ToList());
        Assert.Equal("Security", (string?)file["allowPatch"]);
        Assert.False((bool)file["allowReboot"]!);
        Assert.True((bool)file["allowSystemChanges"]!);
        Assert.False((bool)file["allowContainerManagement"]!);
        Assert.Equal("von Hand", (string?)file["note"]);

        // Verhalten unverändert: die ergänzten Werte sind genau die, die vorher stillschweigend galten
        var after = AgentPolicy.Load(_dir);
        Assert.Equal(before.AllowPatch, after.AllowPatch);
        Assert.Equal(before.AllowReboot, after.AllowReboot);
        Assert.Equal(before.AllowSystemChanges, after.AllowSystemChanges);
        Assert.Equal(before.DisabledModules, after.DisabledModules);
        Assert.Equal(before.ToReport() with { DisabledModules = [] }, after.ToReport() with { DisabledModules = [] });
    }

    [Fact]
    public void CompleteFile_IsNotTouched()
    {
        AgentPolicy.Complete(_dir);
        var text = "// so gewollt\n" + File.ReadAllText(PolicyPath).Replace("\"allowReboot\": true", "\"allowReboot\": false");
        File.WriteAllText(PolicyPath, text);

        Assert.Empty(AgentPolicy.Complete(_dir));
        Assert.Equal(text, File.ReadAllText(PolicyPath)); // Kommentar bleibt, weil nichts fehlte
        Assert.False(AgentPolicy.Load(_dir).AllowReboot);
    }

    [Fact]
    public void BrokenFile_IsLeftAlone()
    {
        File.WriteAllText(PolicyPath, "[1, 2]");
        Assert.Throws<InvalidDataException>(() => AgentPolicy.Complete(_dir));
        Assert.Equal("[1, 2]", File.ReadAllText(PolicyPath));

        File.WriteAllText(PolicyPath, "{ kaputt");
        Assert.ThrowsAny<JsonException>(() => AgentPolicy.Complete(_dir));
        Assert.Equal("{ kaputt", File.ReadAllText(PolicyPath));
        Assert.False(File.Exists(PolicyPath + ".tmp"));
    }
}
