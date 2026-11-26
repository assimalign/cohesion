namespace Assimalign.Cohesion.Fabric;

/// <summary>
/// Configures the platform blocks of a composite tier.
/// </summary>
// Deviates from the repo interface-first rule per design decision: an AppHost writes new() { ... }, so the declaration is a public concrete class.
public sealed class TierHatch : PlatformOptionsCollection
{
}
