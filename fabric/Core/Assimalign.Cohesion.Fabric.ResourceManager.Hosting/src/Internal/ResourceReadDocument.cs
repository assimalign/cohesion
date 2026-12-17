using System.Text.Json;

namespace Assimalign.Cohesion.Fabric.ResourceManager.Hosting.Internal;

internal sealed record ResourceReadDocument(long Revision, JsonElement Resource);
