using System.Text.Json.Serialization;

namespace ValueTypeConsumer;

[JsonSerializable(typeof(ProductCode))]
internal sealed partial class CatalogJsonContext : JsonSerializerContext;
