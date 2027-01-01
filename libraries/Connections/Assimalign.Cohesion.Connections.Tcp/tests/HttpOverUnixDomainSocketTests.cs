using System;
using System.IO;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

using Assimalign.Cohesion.Http;
using Assimalign.Cohesion.Http.Connections;

using Shouldly;

using Xunit;

namespace Assimalign.Cohesion.Connections.Tcp.Tests;

/// <summary>
/// End-to-end integration: HTTP/1.1 served over a Unix domain socket listener via
/// <see cref="HttpConnectionListenerOptions.UseHttp1(IDuplexConnectionListener)"/>, with a client dialing the
/// same socket through the driver factory. Proves the hardened UDS path composes with the HTTP stack with
/// no Http-layer changes — the capability-selected listener seam accepts any reliable, ordered stream.
/// </summary>
public class HttpOverUnixDomainSocketTests
{
    private static readonly TimeSpan _testTimeout = TimeSpan.FromSeconds(15);

    [Theory(DisplayName = "Cohesion Test [Connections.Tcp] - Http1: Should serve an HTTP/1.1 request over a Unix domain socket")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Http1_OverUnixDomainSocket_ShouldServeRequestAndResponse(bool useConnectionThreads)
    {
        // Arrange
        using CancellationTokenSource cancellation = new(_testTimeout);
        CancellationToken cancellationToken = cancellation.Token;

        string path = UnixSocketPath.Create();

        try
        {
            TcpConnectionListener driverListener = TcpTestTransport.CreateListener(new UnixDomainSocketEndPoint(path), useConnectionThreads);

            await using HttpConnectionListener httpListener = HttpConnectionListener.Create(
                options => options.UseHttp1(driverListener));

            await httpListener.BindAsync(cancellationToken);
            Task serverTask = RunServerAsync(httpListener, cancellationToken);

            TcpConnectionFactory factory = TcpTestTransport.CreateFactory(useConnectionThreads);

            // Act — dial the bound socket and send a raw request.
            await using IDuplexConnection client = await factory.ConnectAsync(driverListener.EndPoint, cancellationToken);

            byte[] request = Encoding.ASCII.GetBytes(
                "GET /hello?name=uds HTTP/1.1\r\nHost: local\r\nConnection: close\r\n\r\n");

            await client.Output.WriteAsync(request, cancellationToken);
            await client.Output.FlushAsync(cancellationToken);

            byte[] responseBytes = await client.Input.ReadToEndAsync(cancellationToken);
            await serverTask;

            // Assert
            string response = Encoding.ASCII.GetString(responseBytes);
            response.ShouldContain("HTTP/1.1 200 OK");
            response.ShouldContain("hello uds");
        }
        finally
        {
            SafeDelete(path);
        }
    }

    private static async Task RunServerAsync(HttpConnectionListener httpListener, CancellationToken cancellationToken)
    {
        await using IHttpConnection connection = await httpListener.AcceptAsync(cancellationToken);
        IHttpConnectionContext connectionContext = await connection.OpenAsync(cancellationToken);

        await foreach (IHttpContext context in connectionContext.ReceiveAsync(cancellationToken))
        {
            string name = context.Request.Query["name"].Value ?? string.Empty;
            byte[] body = Encoding.UTF8.GetBytes($"hello {name}");

            context.Response.StatusCode = HttpStatusCode.Ok;
            context.Response.Headers[HttpHeaderKey.ContentType] = "text/plain; charset=utf-8";
            await context.Response.Body.WriteAsync(body, 0, body.Length, cancellationToken);
            await connectionContext.SendAsync(context, cancellationToken);
            await context.DisposeAsync();

            break;
        }
    }

    private static void SafeDelete(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }
}
