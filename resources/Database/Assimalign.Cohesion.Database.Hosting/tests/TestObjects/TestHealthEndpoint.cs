using System;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;

using Assimalign.Cohesion.Hosting;

namespace Assimalign.Cohesion.Database.Hosting.Tests;

internal static class TestHealthEndpoint
{
    // AddHealthEndpoint requires a positive port. Let the real host be the first to
    // bind it, using the same candidate range as the SQL acceptance fixture.
    internal static Uri Create() => Uri.CreateEndpoint("http", "127.0.0.1", Random.Shared.Next(20000, 32000));

    internal static async Task<JsonElement> ReadEntriesAsync(
        HttpClient client, string path, string expectedStatus, CancellationToken cancellationToken)
    {
        using var response = await client.GetAsync(path, cancellationToken);
        var report = JsonElement.Parse(await response.Content.ReadAsStringAsync(cancellationToken));
        report.GetProperty("status").GetString().ShouldBe(expectedStatus, path);
        response.StatusCode.ShouldBe(expectedStatus == "Unhealthy" ? HttpStatusCode.ServiceUnavailable : HttpStatusCode.OK, path);
        return report.GetProperty("entries");
    }

    internal static async Task AssertLivenessAsync(HttpClient client, string expectedStatus, CancellationToken cancellationToken)
    {
        var entries = await ReadEntriesAsync(client, "/livez", expectedStatus, cancellationToken);
        var check = entries.EnumerateObject().ShouldHaveSingleItem();
        check.Name.ShouldBe("database.process");
        check.Value.GetProperty("status").GetString().ShouldBe(expectedStatus);
        check.Value.GetProperty("tags").EnumerateArray().ShouldHaveSingleItem().GetString().ShouldBe("live");
        // An allowlist also excludes database data, paths and exception text on failure.
        check.Value.EnumerateObject().Select(property => property.Name)
            .ShouldBe(["status", "durationMs", "tags"], ignoreOrder: true);
    }

    internal static async Task<bool> TryBindAsync(Task startup, Uri? endpoint, int attempt)
    {
        const int maxAttempts = 5;
        try
        {
            await startup;
            return true;
        }
        catch (DatabaseException failure) when (endpoint is not null &&
            failure.Diagnostics is [{ Code: "CK07102" }] &&
            failure.InnerException is SocketException { SocketErrorCode: SocketError.AddressAlreadyInUse or SocketError.AccessDenied }
                or HostStartupException { InnerException: SocketException { SocketErrorCode: SocketError.AddressAlreadyInUse or SocketError.AccessDenied } })
        {
            if (attempt >= maxAttempts)
            {
                throw new InvalidOperationException(
                    $"All {maxAttempts} health listener ports were in use. Last endpoint was {endpoint}.", failure);
            }

            return false;
        }
    }
}
