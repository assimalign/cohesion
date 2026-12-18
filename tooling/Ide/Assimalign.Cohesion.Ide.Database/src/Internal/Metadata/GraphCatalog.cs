using System;
using System.Collections.Generic;

namespace Assimalign.Cohesion.Ide.Database.Internal;

internal sealed record GraphCatalog(IReadOnlyList<GraphDefinitionMetadata> Labels,
    IReadOnlyList<GraphDefinitionMetadata> RelationshipTypes, IReadOnlyList<GraphIndexMetadata> Indexes,
    IReadOnlyList<GraphConstraintMetadata> Constraints, GraphTypeMetadata? Type);

internal sealed record GraphDefinitionMetadata(string Database, Guid Id, string Name,
    IReadOnlyList<GraphPropertyMetadata> Properties);

internal sealed record GraphPropertyMetadata(string Name, string? DataType, bool Required);

internal sealed record GraphIndexMetadata(string Database, string Name, string Kind, string ElementKind,
    IReadOnlyList<(Guid Id, string Name)> Owners, IReadOnlyList<string> PropertyKeys, bool Unique,
    string? Analyzer, int? Dimension, string? Similarity);

internal sealed record GraphConstraintMetadata(string Database, string DefinitionType, Guid DefinitionId,
    string DefinitionName, string Name, string Property, string? DataType, bool Required);

internal sealed record GraphTypeMetadata(string Mode, string Definition);
