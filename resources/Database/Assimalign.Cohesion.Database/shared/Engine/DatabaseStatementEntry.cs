using System;

// Deviates from namespace-matches-assembly: this model-local helper is compiled
// from the Database root's shared source into each model assembly.
namespace Assimalign.Cohesion.Database;

/// <summary>
/// What a <see cref="DatabaseStatementCache{TEntry}"/> keeps for one statement. Several sessions read an
/// entry at the same time, so a model puts nothing in it that an execution changes.
/// </summary>
/// <param name="Text">The whole text of the statement.</param>
/// <param name="Weight">An estimate of the bytes that the entry keeps alive.</param>
internal abstract record DatabaseStatementEntry(string Text, int Weight)
{
    internal int LastUse { get; set; }

    /// <summary>
    /// Whether both entries have the same key. A model whose key is more than the text adds the rest.
    /// </summary>
    internal virtual bool IsFor(DatabaseStatementEntry other) => string.Equals(Text, other.Text, StringComparison.Ordinal);
}
