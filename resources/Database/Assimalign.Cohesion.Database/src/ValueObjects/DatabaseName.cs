using System;

namespace Assimalign.Cohesion.Database;

/// <summary>
/// A strongly-typed name for a logical database instance.
/// </summary>
[global::System.Diagnostics.DebuggerDisplay("DatabaseName Length = {Length}")]
[global::System.Diagnostics.DebuggerTypeProxy(typeof(global::Assimalign.Cohesion.Database.DatabaseName.DebugView))]
public readonly struct DatabaseName : IEquatable<DatabaseName>
{
    private readonly string? _value;

    /// <summary>
    /// Initializes a new <see cref="DatabaseName"/> with the specified string value.
    /// </summary>
    /// <param name="value">The database name string.</param>
    /// <exception cref="ArgumentException">
    /// <paramref name="value"/> is null or empty, contains only white space, or is invalid UTF-16.
    /// </exception>
    public DatabaseName(string value)
    {
        if (string.IsNullOrWhiteSpace(value) || HasUnpairedSurrogate(value))
        {
            throw new ArgumentException(DatabaseFileNames.GetRefusalMessage(value), nameof(value));
        }

        _value = value;
    }

    /// <summary>
    /// Gets the length of the name in characters.
    /// </summary>
    public int Length => _value?.Length ?? 0;

    /// <summary>
    /// Gets a value indicating whether the name is empty or unset.
    /// </summary>
    public bool IsEmpty => string.IsNullOrEmpty(_value);

    /// <inheritdoc />
    public bool Equals(DatabaseName other) => string.Equals(_value, other._value, StringComparison.OrdinalIgnoreCase);

    /// <inheritdoc />
    public override bool Equals(object? obj) => obj is DatabaseName other && Equals(other);

    /// <inheritdoc />
    public override int GetHashCode() => _value?.GetHashCode(StringComparison.OrdinalIgnoreCase) ?? 0;

    /// <inheritdoc />
    public override string ToString() => _value ?? string.Empty;

    /// <summary>
    /// Implicitly converts a <see cref="DatabaseName"/> to a <see cref="string"/>.
    /// </summary>
    public static implicit operator string(DatabaseName name) => name._value ?? string.Empty;

    /// <summary>
    /// Implicitly converts a <see cref="string"/> to a <see cref="DatabaseName"/>.
    /// </summary>
    /// <param name="value">The database name string.</param>
    /// <returns>The database name with its original spelling.</returns>
    /// <exception cref="ArgumentException">
    /// <paramref name="value"/> is null or empty, contains only white space, or is invalid UTF-16.
    /// </exception>
    public static implicit operator DatabaseName(string value) => new(value);

    /// <summary>Equality operator.</summary>
    public static bool operator ==(DatabaseName left, DatabaseName right) => left.Equals(right);

    /// <summary>Inequality operator.</summary>
    public static bool operator !=(DatabaseName left, DatabaseName right) => !left.Equals(right);

    private static bool HasUnpairedSurrogate(ReadOnlySpan<char> value)
    {
        int index;
        while ((index = value.IndexOfAnyInRange('\uD800', '\uDFFF')) >= 0)
        {
            if (index + 1 == value.Length || !char.IsSurrogatePair(value[index], value[index + 1]))
            {
                return true;
            }

            value = value[(index + 2)..];
        }

        return false;
    }

    private sealed class DebugView
    {
        private readonly global::Assimalign.Cohesion.Database.DatabaseName _target;

        public DebugView(global::Assimalign.Cohesion.Database.DatabaseName value)
        {
            _target = value;
        }

        public int Length => _target.Length;
        public bool IsEmpty => _target.IsEmpty;
    }
}
