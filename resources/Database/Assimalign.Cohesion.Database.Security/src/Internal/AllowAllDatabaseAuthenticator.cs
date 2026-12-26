using System;
using System.Security.Claims;
using System.Security.Principal;
using System.Threading;
using System.Threading.Tasks;

namespace Assimalign.Cohesion.Database.Security.Internal;

/// <summary>
/// The trust-everything authenticator behind <see cref="DatabaseAuthenticator.AllowAll"/>:
/// accepts any principal for any database without inspecting the evidence. Only a blank name is
/// refused, because it names nobody.
/// </summary>
internal sealed class AllowAllDatabaseAuthenticator : DatabaseAuthenticator
{
    private const string authenticationType = "AllowAll";

    /// <inheritdoc />
    protected override ValueTask<ClaimsPrincipal?> AuthenticateCoreAsync(string database, string principal, ReadOnlyMemory<byte> evidence, CancellationToken cancellationToken)
        => ValueTask.FromResult(string.IsNullOrWhiteSpace(principal)
            ? null
            : new ClaimsPrincipal(new GenericIdentity(principal, authenticationType)));
}
