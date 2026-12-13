using System;
using System.Net.Sockets;
using System.Threading.Tasks;

using Assimalign.Cohesion.Hosting;

namespace Assimalign.Cohesion.Database.Hosting.Tests;

internal static class TestHealthEndpoint
{
    // AddHealthEndpoint requires a positive port. Let the real host be the first to
    // bind it, using the same candidate range as the SQL acceptance fixture.
    internal static Uri Create() => Uri.CreateEndpoint("http", "127.0.0.1", Random.Shared.Next(20000, 32000));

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
