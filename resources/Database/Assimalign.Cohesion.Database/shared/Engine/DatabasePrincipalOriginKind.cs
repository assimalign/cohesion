// Deviates from namespace-matches-assembly: this model-local helper is compiled
// from the Database root's shared source into each model assembly.
namespace Assimalign.Cohesion.Database;

/// <summary>
/// Says who proves that a caller is the principal. The numbers are stored.
/// </summary>
internal enum DatabasePrincipalOriginKind : byte
{
    ExternalSubject = 1,
    ExternalGroup = 2,
    Password = 3,
}
