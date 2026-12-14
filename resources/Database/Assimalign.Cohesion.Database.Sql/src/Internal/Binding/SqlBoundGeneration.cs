namespace Assimalign.Cohesion.Database.Sql.Internal;

/// <summary>One stored assignment bound to the live ordinals of a table version.</summary>
internal sealed record SqlBoundGeneration(int Ordinal, SqlBoundExpression Value, int[] Inputs);
