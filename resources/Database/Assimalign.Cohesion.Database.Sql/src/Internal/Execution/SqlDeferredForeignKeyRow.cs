using Assimalign.Cohesion.Database.Indexing;

namespace Assimalign.Cohesion.Database.Sql.Internal;

// The key a deferred check asks for: that of a child row, or the one a parent row lost.
internal readonly record struct SqlDeferredForeignKeyRow(SqlDeferredParentKeys Parents, bool IsParentRemoval, IndexKey Key, object?[] KeyValues);
