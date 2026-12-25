using System;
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
    /// <inheritdoc />
    protected override ValueTask<DatabaseIdentity?> AuthenticateCoreAsync(string database, string principal, ReadOnlyMemory<byte> evidence, CancellationToken cancellationToken)
        => ValueTask.FromResult(string.IsNullOrWhiteSpace(principal) ? null : new DatabaseIdentity(principal));
}
