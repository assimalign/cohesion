using System.Runtime.CompilerServices;

namespace Assimalign.Cohesion.Fabric.Providers;

/// <summary>
/// Stores the configuration values declared for a program.
/// </summary>
[CollectionBuilder(typeof(MapBrackets), nameof(MapBrackets.CreateSettings))]
public sealed class Settings : DeclarationMap<SettingValue>
{
}
