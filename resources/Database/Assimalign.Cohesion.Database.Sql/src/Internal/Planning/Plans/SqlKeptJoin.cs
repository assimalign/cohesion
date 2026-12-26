namespace Assimalign.Cohesion.Database.Sql.Internal;

/// <summary>
/// What a join step can keep between the runs of a subquery.
/// </summary>
/// <param name="Keys">The equalities of the two inputs, or null when they give no key.</param>
/// <param name="Inner">The rows of the inner input by the key. They take the place of the hash table of each run.</param>
/// <param name="Driver">The rows of the first input by the key. A run reads those that have a partner in the inner input.</param>
internal sealed record SqlKeptJoin(SqlHashJoinPath? Keys, SqlKeyedRowsPath? Inner, SqlKeyedRowsPath? Driver);
