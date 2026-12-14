using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using AIOPatcher.Agent.Inventory;

namespace AIOPatcher.Agent.Platforms.Docker;

/// <summary>Antwort der Docker Engine API mit Fehlerstatus; Message ist der Text von Docker.</summary>
public sealed class DockerEngineException(string message, int status = 0) : Exception(message)
{
    public int Status => status;
}

/// <summary>
/// Kleiner Ausschnitt der Docker Engine API (für <see cref="DockerStandalone"/>). Schnittstelle, damit der Ablauf mit
/// Rückfall ohne Docker getestet werden kann.
/// </summary>
public interface IDockerEngine
{
    /// <summary>API-Version des Daemons, z. B. 1.44.</summary>
    Version ApiVersion { get; }

    /// <summary>Architektur des Daemons, z. B. "amd64"; null = unbekannt.</summary>
    string? Architecture { get; }

    /// <summary>null = gibt es nicht (404).</summary>
    Task<JsonNode?> GetAsync(string path, CancellationToken ct);

    Task<JsonNode?> PostAsync(string path, JsonObject? body, TimeSpan timeout, CancellationToken ct);

    Task DeleteAsync(string path, CancellationToken ct);
}

/// <summary>
/// Docker Engine API über den Unix-Socket. Container ohne Compose werden darüber neu angelegt statt über "docker create":
/// Die Antwort von "inspect" lässt sich fast unverändert wieder als Auftrag schicken (die Befehlszeile kennt nicht jedes Feld),
/// und Umgebungsvariablen mit Passwörtern stehen dabei nicht in der Prozessliste.
/// </summary>
public sealed class DockerEngine : IDockerEngine, IDisposable
{
    public const string DefaultSocket = "/var/run/docker.sock";
    private static readonly TimeSpan ReadTimeout = TimeSpan.FromSeconds(30);

    private readonly HttpClient _http;
    private string _prefix = "";

    public Version ApiVersion { get; private set; } = new(1, 24);
    public string? Architecture { get; private set; }

    private DockerEngine(string socket) => _http = new HttpClient(new SocketsHttpHandler
    {
        UseProxy = false,
        ConnectCallback = async (_, ct) =>
        {
            var s = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
            try
            {
                await s.ConnectAsync(new UnixDomainSocketEndPoint(socket), ct);
                return new NetworkStream(s, ownsSocket: true);
            }
            catch
            {
                s.Dispose();
                throw;
            }
        },
    })
    {
        BaseAddress = new Uri("http://docker/"),
        Timeout = Timeout.InfiniteTimeSpan, // je Aufruf, siehe SendAsync
    };

    /// <summary>Socket, den auch die docker-CLI benutzt (Kontext bzw. DOCKER_HOST); null = keiner auf diesem Host.</summary>
    public static async Task<string?> FindSocketAsync(CancellationToken ct)
    {
        try
        {
            var context = await ProcessRunner.RunAsync("docker", ["context", "inspect", "--format", "{{.Endpoints.docker.Host}}"], ReadTimeout, ct);
            if (context.Success && context.StandardOutput.Trim() is { Length: > 0 } host)
            {
                return SocketPath(host) is { } path && File.Exists(path) ? path : null;
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // ältere docker-CLI ohne "context"
        }

        return File.Exists(DefaultSocket) ? DefaultSocket : null;
    }

    /// <summary>"unix:///run/user/1000/docker.sock" → Pfad; andere Verbindungen (tcp, ssh) → null.</summary>
    public static string? SocketPath(string host) =>
        host.StartsWith("unix://", StringComparison.Ordinal) && host["unix://".Length..] is ['/', ..] path ? path : null;

    /// <summary>Verbinden und die API-Version aushandeln; null = kein Socket.</summary>
    public static async Task<DockerEngine?> ConnectAsync(CancellationToken ct)
    {
        if (await FindSocketAsync(ct) is not { } socket)
        {
            return null;
        }

        var engine = new DockerEngine(socket);
        try
        {
            var version = await engine.GetAsync("version", ct);
            if (version?["ApiVersion"]?.GetValue<string>() is { } api && Version.TryParse(api, out var parsed))
            {
                engine.ApiVersion = parsed;
                engine._prefix = string.Create(CultureInfo.InvariantCulture, $"v{parsed.Major}.{parsed.Minor}/");
            }

            engine.Architecture = version?["Arch"]?.GetValue<string>();
            return engine;
        }
        catch
        {
            engine.Dispose();
            throw;
        }
    }

    public async Task<JsonNode?> GetAsync(string path, CancellationToken ct)
    {
        try
        {
            return await SendAsync(HttpMethod.Get, path, null, ReadTimeout, ct);
        }
        catch (DockerEngineException e) when (e.Status == (int)HttpStatusCode.NotFound)
        {
            return null;
        }
    }

    public Task<JsonNode?> PostAsync(string path, JsonObject? body, TimeSpan timeout, CancellationToken ct) => SendAsync(HttpMethod.Post, path, body, timeout, ct);

    public Task DeleteAsync(string path, CancellationToken ct) => SendAsync(HttpMethod.Delete, path, null, TimeSpan.FromMinutes(2), ct);

    private async Task<JsonNode?> SendAsync(HttpMethod method, string path, JsonObject? body, TimeSpan timeout, CancellationToken ct)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(timeout);
        using var request = new HttpRequestMessage(method, _prefix + path);
        if (body is not null)
        {
            request.Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json");
        }

        try
        {
            using var response = await _http.SendAsync(request, limit.Token);
            var text = await response.Content.ReadAsStringAsync(limit.Token);

            // 304: schon gestartet bzw. schon gestoppt
            if (!response.IsSuccessStatusCode && response.StatusCode != HttpStatusCode.NotModified)
            {
                throw new DockerEngineException(ErrorText(text) ?? $"Docker answered {(int)response.StatusCode}.", (int)response.StatusCode);
            }

            return string.IsNullOrWhiteSpace(text) ? null : JsonNode.Parse(text);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new DockerEngineException($"Docker did not answer within {timeout.TotalSeconds:0} seconds.");
        }
        catch (HttpRequestException e)
        {
            throw new DockerEngineException($"Docker daemon not reachable: {e.Message}");
        }
        catch (JsonException)
        {
            throw new DockerEngineException("Docker returned an unreadable answer.");
        }
    }

    /// <summary>{"message":"…"}</summary>
    private static string? ErrorText(string body)
    {
        try
        {
            return JsonNode.Parse(body)?["message"]?.GetValue<string>();
        }
        catch (Exception e) when (e is JsonException or InvalidOperationException)
        {
            return null;
        }
    }

    public void Dispose() => _http.Dispose();
}
