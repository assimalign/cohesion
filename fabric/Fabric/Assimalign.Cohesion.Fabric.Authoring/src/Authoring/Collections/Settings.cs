using System.Runtime.CompilerServices;

namespace Assimalign.Cohesion.Fabric.Providers;

/// <summary>
/// Stores configuration values for a resource declaration.
/// </summary>
[CollectionBuilder(typeof(MapBrackets), nameof(MapBrackets.CreateSettings))]
// Deviates from the repo interface-first rule per design decision: an AppHost writes new() { ... }, so the declaration is a public concrete class.
public sealed class Settings : DeclarationMap<SettingValue>
{
}
