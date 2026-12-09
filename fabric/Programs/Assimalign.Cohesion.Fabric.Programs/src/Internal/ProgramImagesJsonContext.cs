using System.Collections.Generic;
using System.Text.Json.Serialization;

namespace Assimalign.Cohesion.Fabric.Internal;

[JsonSerializable(typeof(Dictionary<string, string>), TypeInfoPropertyName = "ImageReferences")]
internal sealed partial class ProgramImagesJsonContext : JsonSerializerContext
{
}
