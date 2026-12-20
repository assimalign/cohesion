using System.Text.Json.Serialization;

using Assimalign.Cohesion.Database.Sql.Catalog;

namespace Assimalign.Cohesion.Database.Sql.Schema.Migrations.Internal;

[JsonSerializable(typeof(SqlCatalogScript))]
internal sealed partial class SqlReceiptJsonContext : JsonSerializerContext;
