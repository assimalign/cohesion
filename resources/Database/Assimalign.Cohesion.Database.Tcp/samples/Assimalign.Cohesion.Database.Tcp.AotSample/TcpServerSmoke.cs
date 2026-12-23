using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography.X509Certificates;
using System.Threading;
using System.Threading.Tasks;

using Assimalign.Cohesion.Connections;
using Assimalign.Cohesion.Connections.Security;
using Assimalign.Cohesion.Connections.Tcp;
using Assimalign.Cohesion.Database.Protocol;
using Assimalign.Cohesion.Database.Sql;
using Assimalign.Cohesion.Database.Sql.Protocol;
using Assimalign.Cohesion.Database.Graph;
using Assimalign.Cohesion.Database.Graph.Protocol;
using Assimalign.Cohesion.Database.Documents;
using Assimalign.Cohesion.Database.Documents.Protocol;
using Assimalign.Cohesion.Database.Blob;
using Assimalign.Cohesion.Database.Blob.Protocol;
using Assimalign.Cohesion.Database.KeyValuePair;
using Assimalign.Cohesion.Database.KeyValuePair.Protocol;

namespace Assimalign.Cohesion.Database.Tcp.AotSample;

// Linked into the integration tests; no test framework dependency or test-project reference.
internal static class TcpServerSmoke
{
    internal static readonly string[] Models = ["SQL", "Graph", "Documents", "Blob", "KeyValuePair"];
    internal static readonly string[] Endpoints = ["sql", "graph", "documents", "blob", "kv"];

    internal static (DatabaseEngine Engine, IDuplexConnectionListener? Listener) Create(
        int model, Uri endpoint, bool configureListener = true, TlsServerOptions? tlsOptions = null, int? maxSessions = null)
    {
        IDuplexConnectionListener? listener = null;
        void Configure<TOptions>(TOptions options) where TOptions : DatabaseServerOptions
        {
            if (!configureListener) { return; }
            if (maxSessions is int limit) { options.MaxSessions = limit; }
            TOptions concrete = tlsOptions is null ? options.Listen(endpoint) : options.Listen(endpoint, tlsOptions);
            if (!ReferenceEquals(concrete, options)) { throw new InvalidOperationException("Listen changed the options instance."); }
            listener = concrete.Listener ?? throw new InvalidOperationException("The server builder did not configure its listener.");
        }
        DatabaseEngine engine = model switch
        {
            0 => SqlDatabaseEngine.CreateBuilder("tcp-" + Models[model]).AddServer(options => Configure(options)).Build(),
            1 => GraphDatabaseEngine.CreateBuilder("tcp-" + Models[model]).AddServer(options => Configure(options)).Build(),
            2 => DocumentDatabaseEngine.CreateBuilder("tcp-" + Models[model]).AddServer(options => Configure(options)).Build(),
            3 => BlobDatabaseEngine.CreateBuilder("tcp-" + Models[model]).AddServer(options => Configure(options)).Build(),
            4 => KeyValueDatabaseEngine.CreateBuilder("tcp-" + Models[model]).AddServer(options => Configure(options)).Build(),
            _ => throw new ArgumentOutOfRangeException(nameof(model)),
        };
        return (engine, listener);
    }

    internal static async Task<(IPEndPoint Endpoint, ProtocolMessageType[] Responses)> RunAsync(int model, CancellationToken token,
        bool withPlatformAssignment = false, X509Certificate2? certificate = null)
    {
        // Keep the assigned port occupied so an implicit bind would fail.
        using var other = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        other.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        int assignedPort = ((IPEndPoint)other.LocalEndPoint!).Port;
        using var environment = withPlatformAssignment ? AppEnvironment.Enter(AppEnvironmentScope.Create(new Dictionary<string, string>
        {
            [AppEnvironment.Variables.Platform] = "test",
            [AppEnvironment.Variables.ControlPlaneEndpoint] = "https://control.test:443",
            [AppEnvironment.Variables.Endpoint(Endpoints[model], "HOST")] = "127.0.0.1",
            [AppEnvironment.Variables.Endpoint(Endpoints[model], "PORT")] = assignedPort.ToString(System.Globalization.CultureInfo.InvariantCulture),
            [AppEnvironment.Variables.Endpoint(Endpoints[model], "SCHEME")] = "cohesion-db",
        }, token)) : null;
        TlsServerOptions? tls = certificate is null ? null : new() { AuthenticationOptions = { ServerCertificate = certificate } };
        var (engine, endpoint) = await StartAsync(model, token, tls);
        await using var owned = engine;
        IDuplexConnectionFactory factory = new TcpConnectionFactory();
        if (certificate is not null)
        {
            factory = factory.UseTls(TcpTestCertificate.ClientOptions(certificate));
        }

        await using var transport = await factory.ConnectAsync(endpoint, token);
        return (endpoint, await PingAsync(model, transport.AsStream(), token));
    }

    internal static async Task<(DatabaseEngine Engine, IPEndPoint Endpoint)> StartAsync(
        int model, CancellationToken token, TlsServerOptions? tlsOptions, int? maxSessions = null)
    {
        // Keep the selected positive endpoint reserved throughout engine/database setup. Resource
        // endpoint URIs require a positive port; release only immediately before the listener bind.
        using var reservation = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        reservation.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        int port = ((IPEndPoint)reservation.LocalEndPoint!).Port;
        var (engine, listener) = Create(model, new Uri($"cohesion-db://127.0.0.1:{port}"),
            tlsOptions: tlsOptions, maxSessions: maxSessions);
        try
        {
            await engine.CreateDatabaseAsync("app", token);
            var server = engine.Servers.Single();
            reservation.Dispose();
            await server.StartAsync(token);
            return (engine, (IPEndPoint)listener!.EndPoint);
        }
        catch
        {
            await engine.DisposeAsync();
            throw;
        }
    }

    internal static async Task<ProtocolMessageType[]> PingAsync(
        int model, Stream stream, CancellationToken token, bool terminate = true)
    {
        var family = model switch
        {
            0 => SqlProtocol.Family, 1 => GraphProtocol.Family, 2 => DocumentProtocol.Family,
            3 => BlobProtocol.Family, 4 => KeyValueProtocol.Family,
            _ => throw new ArgumentOutOfRangeException(nameof(model)),
        };
        await using var channel = new ProtocolChannel(stream, family, leaveOpen: true);
        await Send(ProtocolMessageType.Startup, new ProtocolStartupMessage(ProtocolVersion.Current, "app", "tcp-smoke").Encode());
        var authenticate = await Read();
        await Send(ProtocolMessageType.AuthenticateResponse, []);
        var ready = await Read();
        channel.SetAgreement(ProtocolReadyMessage.Decode(ready.Payload.Span));
        await Send(ProtocolMessageType.Ping, []);
        var pong = await Read();
        if (terminate) { await Send(ProtocolMessageType.Terminate, []); }
        return [authenticate.Type, ready.Type, pong.Type];

        async ValueTask Send(ProtocolMessageType type, byte[] payload)
        {
            await channel.Writer.WriteFrameAsync(new(type, payload), token);
            await channel.Writer.FlushAsync(token);
        }
        async ValueTask<ProtocolFrame> Read() => await channel.Reader.ReadFrameAsync(token)
            ?? throw new ProtocolException("The TCP server closed before completing the handshake and Ping.");
    }
}
