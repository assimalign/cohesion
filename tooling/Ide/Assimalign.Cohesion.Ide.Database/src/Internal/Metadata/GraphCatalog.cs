using System;
using System.Collections.Generic;

namespace Assimalign.Cohesion.Ide.Database.Internal;

internal sealed record GraphCatalog(IReadOnlyList<GraphDefinitionMetadata> Labels,
    IReadOnlyList<GraphDefinitionMetadata> RelationshipTypes, IReadOnlyList<GraphIndexMetadata> Indexes,
    IReadOnlyList<GraphConstraintMetadata> Constraints, GraphTypeMetadata? Type);

internal sealed record GraphDefinitionMetadata(string Database, Guid Id, string Name,
    IReadOnlyList<GraphPropertyMetadata> Properties);

internal sealed record GraphPropertyMetadata(string Name, string? DataType, bool Required);

internal sealed record GraphIndexMetadata(string Database, Guid LabelId, string Label, string Name, string Property, bool Unique);

internal sealed record GraphConstraintMetadata(string Database, string DefinitionType, Guid DefinitionId,
    string DefinitionName, string Name, string Property, string? DataType, bool Required);

internal sealed record GraphTypeMetadata(string Mode, string Definition);
