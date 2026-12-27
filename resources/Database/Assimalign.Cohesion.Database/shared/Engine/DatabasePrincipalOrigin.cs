// Deviates from namespace-matches-assembly: this model-local helper is compiled
// from the Database root's shared source into each model assembly.
namespace Assimalign.Cohesion.Database;

/// <summary>
/// The outside identity a principal stands for: one subject or one group of an issuer.
/// </summary>
/// <remarks>
/// The texts compare exactly, because an issuer may tell apart two that differ only in case.
/// </remarks>
internal readonly record struct DatabasePrincipalOrigin(DatabasePrincipalOriginKind Kind, string Issuer, string Value)
{
    /// <summary>
    /// Reads the outside identity that a declaration chose, or null when it chose none.
    /// </summary>
    internal static DatabasePrincipalOrigin? Find(DatabasePrincipalBuilder principal) => principal switch
    {
        { Issuer: { } issuer, Subject: { } subject } => new(DatabasePrincipalOriginKind.ExternalSubject, issuer, subject),
        { Issuer: { } issuer, Group: { } group } => new(DatabasePrincipalOriginKind.ExternalGroup, issuer, group),
        _ => null,
    };
}
