using System.Collections.Generic;

namespace Assimalign.Cohesion.Database.Sql.Schema.Internal;

internal sealed record SqlSchemaDeclaration(
    string Name,
    bool AllowsDestructiveChanges,
    IReadOnlyList<string> Schemas,
    IReadOnlyList<CompiledSchemaType> Types,
    IReadOnlyList<SqlSchemaTable> Tables,
    IReadOnlyList<SqlSchemaValidationError> Errors);
