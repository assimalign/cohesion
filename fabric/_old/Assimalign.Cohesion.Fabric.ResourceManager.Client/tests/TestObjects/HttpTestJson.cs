using System;
using System.Text.Json.Serialization;

namespace Assimalign.Cohesion.Fabric.ResourceManager.Client.Tests.TestObjects;

using Assimalign.Cohesion.Fabric.Serialization.Json;
using Assimalign.Cohesion.Fabric.Web;

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    PreferredObjectCreationHandling = JsonObjectCreationHandling.Populate, UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
    Converters = [typeof(ResourceValueJsonConverter<Uri>)])]
[JsonSerializable(typeof(ProgramInfo))]
[JsonSerializable(typeof(WebCorsProperties))]
[JsonSerializable(typeof(ResourceValue<Uri>))]
[JsonSerializable(typeof(Uri))]
internal sealed partial class HttpTestJson : JsonSerializerContext;
