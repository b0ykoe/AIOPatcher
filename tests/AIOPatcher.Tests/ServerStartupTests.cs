using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;

namespace AIOPatcher.Tests;

/// <summary>
/// Startet den echten Server als eigenen Prozess. Die übrigen Tests rufen die Endpunkte direkt auf: Ein Parameter, den ASP.NET
/// nicht binden kann, oder ein fehlender Dienst fällt dort nicht auf, der Server startet dann aber nicht.
/// </summary>
public sealed class ServerStartupTests : IDisposable
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(90);

    private readonly string _data = Path.Combine(Path.GetTempPath(), "aiopatcher-tests", Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        try
        {
            Directory.Delete(_data, recursive: true);
        }
        catch (IOException)
        {
            // Windows gibt die Datenbank nach dem Ende des Prozesses manchmal erst verzögert frei
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    [Fact]
    public async Task Server_Starts_AndAnswers()
    {
        Directory.CreateDirectory(_data);
        var (dashboard, agent) = FreePorts();
        var start = new ProcessStartInfo("dotnet")
        {
            WorkingDirectory = AppContext.BaseDirectory,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        start.ArgumentList.Add(Path.Combine(AppContext.BaseDirectory, "AIOPatcher.Server.dll"));
        start.Environment["AIOPatcher__DataDirectory"] = _data;
        start.Environment["AIOPatcher__DashboardPort"] = dashboard.ToString(System.Globalization.CultureInfo.InvariantCulture);
        start.Environment["AIOPatcher__AgentPort"] = agent.ToString(System.Globalization.CultureInfo.InvariantCulture);
        start.Environment["AIOPatcher__AgentProxyPort"] = "0";
        // Keine Abfragen ins Internet
        start.Environment["AIOPatcher__CveLookupEnabled"] = "false";
        start.Environment["AIOPatcher__CveMirrorEnabled"] = "false";
        start.Environment["AIOPatcher__ContainerUpdateCheckEnabled"] = "false";
        start.Environment["AIOPatcher__UpdateCheckRepository"] = "";

        using var process = new Process { StartInfo = start };
        var log = new StringBuilder();
        void Collect(object _, DataReceivedEventArgs e)
        {
            lock (log)
            {
                log.AppendLine(e.Data);
            }
        }

        process.OutputDataReceived += Collect;
        process.ErrorDataReceived += Collect;
        process.Start();
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();
        try
        {
            // Selbst ausgestelltes Zertifikat der frischen CA, nur auf localhost
            using var handler = new HttpClientHandler { ServerCertificateCustomValidationCallback = (_, _, _, _) => true };
            using var http = new HttpClient(handler) { BaseAddress = new Uri($"https://localhost:{dashboard}") };
            var watch = Stopwatch.StartNew();
            HttpStatusCode? status = null;
            while (status is null && !process.HasExited && watch.Elapsed < Timeout)
            {
                try
                {
                    using var response = await http.GetAsync("/healthz");
                    status = response.StatusCode;
                }
                catch (HttpRequestException)
                {
                    await Task.Delay(200); // lauscht noch nicht
                }
            }

            Assert.True(status == HttpStatusCode.OK, $"Status {status}, beendet: {process.HasExited}\n{Tail()}");
            using var api = await http.GetAsync("/api/vulnerabilities");
            Assert.Equal(HttpStatusCode.Unauthorized, api.StatusCode);
        }
        finally
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
            }

            await process.WaitForExitAsync();
        }

        string Tail()
        {
            lock (log)
            {
                var text = log.ToString();
                var fatal = text.IndexOf("crit:", StringComparison.Ordinal);
                return fatal >= 0 ? text[fatal..Math.Min(text.Length, fatal + 3000)] : text[Math.Max(0, text.Length - 3000)..];
            }
        }
    }

    private static (int, int) FreePorts()
    {
        // Beide gleichzeitig offen halten, sonst könnte zweimal derselbe herauskommen
        using var first = new TcpListener(IPAddress.Loopback, 0);
        using var second = new TcpListener(IPAddress.Loopback, 0);
        first.Start();
        second.Start();
        return (((IPEndPoint)first.LocalEndpoint).Port, ((IPEndPoint)second.LocalEndpoint).Port);
    }
}
