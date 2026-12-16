using System.Text.Json.Serialization;

namespace Assimalign.Cohesion.IdentityHub.Internal;

/// <summary>
/// The source-generated serialization metadata of <see cref="IdentityAppPayload"/>, so a
/// stored registration is read and written without reflection.
/// </summary>
[JsonSourceGenerationOptions(
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow)]
[JsonSerializable(typeof(IdentityAppPayload))]
internal sealed partial class IdentityAppPayloadContext : JsonSerializerContext
{
}
