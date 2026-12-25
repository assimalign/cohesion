using System;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;

using Assimalign.Cohesion.Database.Security;

namespace Assimalign.Cohesion.Database.KeyValuePair.Client.Tests;

internal sealed class TerminalRejectingAuthenticator : DatabaseAuthenticator
{
    protected override ValueTask<ClaimsPrincipal?> AuthenticateCoreAsync(string database, string principal, ReadOnlyMemory<byte> evidence, CancellationToken cancellationToken)
        => ValueTask.FromResult<ClaimsPrincipal?>(null);
}
