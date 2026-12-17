using System.Text.Json;

namespace Assimalign.Cohesion.Fabric.ResourceManager.Hosting.Internal;

internal sealed record PropertyChangeDocument(string? Property = null, JsonElement Value = default);
