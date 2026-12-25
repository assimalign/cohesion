using System;
using System.Globalization;

// Deviates from the repo RootNamespace rule per design decision: the ORM of each database compiles this file into its own
// assembly, and the type keeps the namespace of the library that owns it.
namespace Assimalign.Cohesion.Orm.Internal;

internal sealed partial class EntityChange
{
    /// <summary>
    /// Gets a value as the client sends it.
    /// </summary>
    /// <param name="slot">The index of the value.</param>
    /// <returns>The value.</returns>
    /// <exception cref="InvalidOperationException">The database cannot store the value.</exception>
    public object? GetSent(int slot)
    {
        try
        {
            return Map.Slots[slot].Mapping.Stored.ToSent(Row[slot]);
        }
        catch (OverflowException error)
        {
            throw new InvalidOperationException(string.Format(CultureInfo.CurrentCulture, ErrorMessages.ValueNotStored, Map.Slots[slot], error.Message), error);
        }
    }
}
