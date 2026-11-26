using System;
using System.Collections.Generic;
using System.ComponentModel;

namespace Assimalign.Cohesion.Fabric;

/// <summary>
/// Provides compiler diagnostics for bracket syntax applied to declaration maps.
/// </summary>
/// <remarks>For use by provider, fabric or platform packages.</remarks>
[EditorBrowsable(EditorBrowsableState.Never)]
// Deviates from the repo interface-first rule per design decision: the compiler diagnostic for map initialization uses a shared static constant.
public static class DeclarationMapFactory
{
    /// <summary>
    /// Provides the compiler diagnostic for writing a map as a collection expression.
    /// </summary>
    /// <typeparam name="TValue">The type of each map entry.</typeparam>
    /// <param name="items">The entries supplied by the collection expression.</param>
    /// <returns>The declaration collection.</returns>
    /// <exception cref="NotSupportedException">The method is called.</exception>
    /// <remarks>Used by the compiler when binding collection expressions.</remarks>
    [Obsolete(DeclarationObsoleteMessages.MapCollectionExpression, true)]
    public static DeclarationMap<TValue> Create<TValue>(ReadOnlySpan<KeyValuePair<string, TValue>> items)
        => throw DeclarationObsoleteMessages.Never();

    /// <summary>
    /// Provides the compiler diagnostic for writing settings as a collection expression.
    /// </summary>
    /// <param name="items">The entries supplied by the collection expression.</param>
    /// <returns>A settings map.</returns>
    /// <exception cref="NotSupportedException">The method is called.</exception>
    /// <remarks>Used by the compiler when binding collection expressions.</remarks>
    [Obsolete(DeclarationObsoleteMessages.MapCollectionExpression, true)]
    public static Settings CreateSettings(ReadOnlySpan<KeyValuePair<string, SettingValue>> items)
        => throw DeclarationObsoleteMessages.Never();
}
