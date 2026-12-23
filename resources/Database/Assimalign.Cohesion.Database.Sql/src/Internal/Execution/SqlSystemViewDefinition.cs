using System.Collections.Generic;

namespace Assimalign.Cohesion.Database.Sql.Internal;

internal sealed record SqlSystemViewDefinition(string Schema, string Name, IReadOnlyList<SqlCatalogColumn> Columns);
