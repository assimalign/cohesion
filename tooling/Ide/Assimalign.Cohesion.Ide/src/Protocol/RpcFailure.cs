using System.Text.Json;
using System.Text.Json.Serialization;

namespace Assimalign.Cohesion.Ide;

/// <summary>
/// Carries a JSON-RPC error response.
/// </summary>
/// <param name="Id">Original request identifier, or null if unavailable.</param>
/// <param name="Error">Failure details.</param>
/// <param name="Jsonrpc">JSON-RPC version.</param>
public sealed record RpcFailure(
    [property: JsonIgnore(Condition = JsonIgnoreCondition.Never)] JsonElement? Id,
    RpcError Error,
    string Jsonrpc = "2.0");
