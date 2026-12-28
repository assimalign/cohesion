using System.Collections.Generic;

namespace Assimalign.Cohesion.Database.Sql.Schema.Internal;

internal sealed record SqlSchemaTable(
    SqlTableId Id,
    IReadOnlyList<SqlSchemaColumn> Columns,
    CompiledSchemaKey? PrimaryKey,
    IReadOnlyList<CompiledSchemaIndex> Indexes,
    IReadOnlyList<CompiledSchemaConstraint> Constraints);
