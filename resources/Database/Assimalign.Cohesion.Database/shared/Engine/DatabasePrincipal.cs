using System;

using Assimalign.Cohesion.Database.Security;

// Deviates from namespace-matches-assembly: this model-local helper is compiled
// from the Database root's shared source into each model assembly.
namespace Assimalign.Cohesion.Database;

/// <summary>
/// One principal of a database: its name, its role and the outside identity it stands for.
/// </summary>
/// <remarks>
/// Two principals are equal when every part is, the spelling of the name included. The names of one
/// database are unique ignoring case, but a declaration may change how a name is written.
/// </remarks>
internal sealed record DatabasePrincipal(DatabasePrincipalName Name, DatabaseRole Role, DatabasePrincipalOrigin Origin)
{
    public bool Equals(DatabasePrincipal? other)
        => other is not null
            && Role == other.Role
            && Origin == other.Origin
            && string.Equals(Name.Value, other.Name.Value, StringComparison.Ordinal);

    public override int GetHashCode() => Name.GetHashCode();
}
