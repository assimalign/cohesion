using System.Text.Json;

namespace Assimalign.Cohesion.Fabric.ResourceManager.Internal;

internal sealed record ResourceReadDocument(long Revision, JsonElement Resource);
