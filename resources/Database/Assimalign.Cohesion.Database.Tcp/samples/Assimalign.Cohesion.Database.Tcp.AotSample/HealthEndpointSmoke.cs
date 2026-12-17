using System;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

using Assimalign.Cohesion.Database.Hosting;
using Assimalign.Cohesion.Hosting;

namespace Assimalign.Cohesion.Database.Tcp.AotSample;

internal static class HealthEndpointSmoke
{
    internal static async Task RunAsync(CancellationToken cancellationToken)
    {
        using var reservation = new TcpListener(IPAddress.Loopback, 0);
        reservation.Start();
        int port = ((IPEndPoint)reservation.LocalEndpoint).Port;
        var endpoint = new Uri($"http://127.0.0.1:{port}");
        await using DatabaseApplication application = DatabaseApplication.CreateBuilder()
            .AddHealthEndpoint(endpoint)
            .Build(cancellationToken);
        reservation.Stop();
        await ((IHost)application).StartAsync(cancellationToken);
        using var client = new HttpClient { BaseAddress = endpoint };
        foreach (string path in new[] { "/healthz", "/readyz", "/livez" })
        {
            using HttpResponseMessage response = await client.GetAsync(path, cancellationToken);
            response.EnsureSuccessStatusCode();
            var report = JsonElement.Parse(await response.Content.ReadAsStringAsync(cancellationToken));
            var entries = report.GetProperty("entries");
            if (report.GetProperty("status").GetString() != "Healthy" ||
                entries.TryGetProperty("database", out _) != (path != "/livez") ||
                entries.TryGetProperty("database.accepting", out _) != (path != "/livez") ||
                entries.TryGetProperty("database.process", out _) != (path != "/readyz"))
            {
                throw new InvalidOperationException($"Unexpected health report from {path}.");
            }
        }
        await ((IHost)application).StopAsync(cancellationToken);
        using var peer = new TcpClient();
        try
        {
            await peer.ConnectAsync(IPAddress.Loopback, port, cancellationToken);
            throw new InvalidOperationException("The health listener still accepts after stop.");
        }
        catch (SocketException exception) when (exception.SocketErrorCode == SocketError.ConnectionRefused)
        {
        }
    }
}
