using System;

using Assimalign.Cohesion.Database.Sql.Catalog;
using Assimalign.Cohesion.Database.Types;

namespace Assimalign.Cohesion.Database.Sql.Internal;

// Kind 5's extension tag discriminates the two posting methods. Ordinary
// indexes carry neither descriptor.
internal abstract record SqlPostingOptions;

internal sealed record SqlCatalogAnalyzer(string Name, int Version, bool FoldAccents) : SqlPostingOptions;

internal sealed record SqlCatalogSpatial((double XMin, double YMin, double XMax, double YMax)? Extent) : SqlPostingOptions
{
    internal string Direction => Extent is { } box
        ? FormattableString.Invariant($"SPATIAL ({box.XMin:R} {box.YMin:R}, {box.XMax:R} {box.YMax:R})")
        : "SPATIAL";

    internal bool Accepts(SqlCatalogColumn? column) => column is { IsVirtual: false } && (Extent.HasValue
        ? column.Type.Type == DatabaseType.Geometry && column.Spatial?.Srid is not null
        : column.Type.Type == DatabaseType.Geography);
}
