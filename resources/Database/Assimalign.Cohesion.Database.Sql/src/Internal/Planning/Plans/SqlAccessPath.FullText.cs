using Assimalign.Cohesion.Database.Sql.Catalog;

namespace Assimalign.Cohesion.Database.Sql.Internal;

internal sealed record SqlFullTextPath(SqlCatalogIndex Index, int Column, SqlBoundSpecialForm Query, bool TopK, bool CoverDensity) : SqlAccessPath;
