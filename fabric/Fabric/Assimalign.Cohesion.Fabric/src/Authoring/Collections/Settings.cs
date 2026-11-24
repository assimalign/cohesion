using System.Runtime.CompilerServices;

namespace Assimalign.Cohesion.Fabric.Providers;

/// <summary>
/// Stores the configuration values declared for a program.
/// </summary>
[CollectionBuilder(typeof(MapBrackets), nameof(MapBrackets.CreateSettings))]
// Deviates from the repo interface-first rule per design decision: an AppHost writes new() { ... }, so the declaration is a public concrete class.
public sealed class Settings : DeclarationMap<SettingValue>
{
}
