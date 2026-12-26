using System;
using System.Globalization;
using System.Text.Json;

// Deviates from the repo RootNamespace rule per design decision: this completes a type of the shared Context module, which
// keeps the namespace of the library that owns it.
namespace Assimalign.Cohesion.Orm.Internal;

internal sealed partial record EntitySlot
{
    /// <summary>
    /// Gets the key of the entry, such as <c>carts/{id}</c>.
    /// </summary>
    public required string Entry { get; init; }

    /// <summary>
    /// Gets the name of the value in the entry, or <see langword="null"/> for the key of the parent when no property repeats it.
    /// </summary>
    public string? Property { get; init; }

    public partial string Place => $"{Property} in {Entry}";

    /// <summary>
    /// Reads the value from an entry.
    /// </summary>
    /// <param name="stored">The value of the entry.</param>
    /// <returns>The stored value, or <see langword="null"/> when the entry has none.</returns>
    /// <exception cref="InvalidOperationException">The stored type cannot hold what the entry has.</exception>
    public object? Read(JsonElement stored) => Property is null || !stored.TryGetProperty(Property, out JsonElement cell) ? null
        : Mapping.Stored.TryRead(cell, out object? value) ? value : throw CreateInvalid(cell.ValueKind);

    public InvalidOperationException CreateInvalid(object found) => new(string.Format(CultureInfo.CurrentCulture, ErrorMessages.StoredValueInvalid,
        this, Mapping.Stored.Type.Name, found));
}
