using System.Collections.Generic;

using Assimalign.Cohesion.Fabric;
using Assimalign.Cohesion.Fabric.Actions;
using Assimalign.Cohesion.Fabric.Web;

namespace Playground.AppHost;

/// <summary>
/// The playground's Web action definitions, published beside the desired-state manifest.
/// </summary>
internal static class PlaygroundWebActions
{
    /// <summary>
    /// Replaces the allowed origins of a Web resource.
    /// </summary>
    internal static ResourceActionDefinition SetCors { get; } = new(
        WebResourceActions.SetCorsName, typeof(SetCorsRequest), [WebResourceActions.CorsAllowedOriginsPath]);

    /// <summary>
    /// Builds the action map for one Web resource.
    /// </summary>
    internal static IReadOnlyDictionary<ResourceId, IReadOnlyList<ResourceActionDefinition>> For(ResourceId resource)
        => new Dictionary<ResourceId, IReadOnlyList<ResourceActionDefinition>> { [resource] = [SetCors] };
}
