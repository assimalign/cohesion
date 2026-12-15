namespace Assimalign.Cohesion.Database.Sql.Internal;

// Direct columns occupy a contiguous part of the output. An inactive child
// leaves the entire range of its subtree null, including ordinality columns.
internal sealed record SqlJsonTableScan(SqlBoundJsonFunction Query, int Offset,
    SqlBoundJsonFunction?[] Columns, SqlJsonTableScan[] Children, int Depth);
