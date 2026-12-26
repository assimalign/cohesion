using System;

using Assimalign.Cohesion.Database.Types;

namespace Assimalign.Cohesion.Database.Sql.Internal;

/// <summary>
/// Estimates what an encoded parameter needs once a statement holds it. SQL keeps the cells of an
/// array as objects, beside the array that the decoder made.
/// </summary>
internal static class SqlRequestMemory
{
    /// <summary>
    /// Measures one encoded parameter.
    /// </summary>
    /// <param name="encoded">The value in the shared component encoding.</param>
    /// <returns>The estimated bytes of the decoded value and of the statement's copy of an array.</returns>
    internal static long Value(ReadOnlySpan<byte> encoded)
    {
        long decoded = DatabaseRequestMemory.Component(encoded);
        if (!DatabaseRequestMemory.TryReadArray(encoded, out int count, out int present, out var cells)) { return decoded; }
        return decoded + 96 + 8L * count + (DatabaseType)encoded[1] switch
        {
            // Both arrays hold the same texts.
            DatabaseType.String or DatabaseType.Character or DatabaseType.Json => 0,
            DatabaseType.Binary or DatabaseType.JsonBinary => 24L * present + cells.Length - DatabaseRequestMemory.EscapedZeros(cells),
            DatabaseType.Guid or DatabaseType.Decimal or DatabaseType.DateTimeOffset => 32L * present,
            _ => 24L * present,
        };
    }
}
