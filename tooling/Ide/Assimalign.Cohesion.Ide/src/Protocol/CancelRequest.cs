using System.Text.Json;

namespace Assimalign.Cohesion.Ide;

/// <summary>
/// Requests cancellation of a pending JSON-RPC request.
/// </summary>
/// <param name="Id">The original JSON-RPC request identifier.</param>
public sealed record CancelRequest(JsonElement Id);
