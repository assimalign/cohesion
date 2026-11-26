using System.Runtime.CompilerServices;

namespace Assimalign.Cohesion.Fabric;

/// <summary>
/// Stores configuration values for a resource declaration.
/// </summary>
[CollectionBuilder(typeof(DeclarationMapFactory), nameof(DeclarationMapFactory.CreateSettings))]
// Deviates from the repo interface-first rule per design decision: an AppHost writes new() { ... }, so the declaration is a public concrete class.
public sealed class Settings : DeclarationMap<SettingValue>
{
}
