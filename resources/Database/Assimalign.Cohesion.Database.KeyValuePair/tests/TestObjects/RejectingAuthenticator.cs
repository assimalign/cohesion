using System;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;

using Assimalign.Cohesion.Database.Security;

namespace Assimalign.Cohesion.Database.KeyValuePair.Tests;

/// <summary>
/// An authenticator that rejects every principal, for handshake-failure tests.
/// </summary>
internal sealed class RejectingAuthenticator : DatabaseAuthenticator
{
    protected override ValueTask<ClaimsPrincipal?> AuthenticateCoreAsync(string database, string principal, ReadOnlyMemory<byte> evidence, CancellationToken cancellationToken)
        => ValueTask.FromResult<ClaimsPrincipal?>(null);
}
