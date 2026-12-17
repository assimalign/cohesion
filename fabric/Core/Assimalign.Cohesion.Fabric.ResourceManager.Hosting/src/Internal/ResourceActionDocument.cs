using System.Text.Json;

namespace Assimalign.Cohesion.Fabric.ResourceManager.Hosting.Internal;

internal sealed record ResourceActionDocument(long Revision, JsonElement Input);
