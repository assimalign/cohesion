// Positional negation and match widths follow PostgreSQL REL_17_11 src/backend/utils/adt/tsvector_op.c.
// The PostgreSQL licence is in docs/POSTGRESQL_LICENSE.txt.
using System;
using System.Collections.Generic;

namespace Assimalign.Cohesion.Database.Types.Text.Internal;

/// <summary>
/// Carries an operand or phrase result and its included or excluded match endpoints.
/// </summary>
internal readonly struct TextMatchPositions
{
    private readonly ReadOnlyMemory<int> _points;
    private readonly IReadOnlyList<TextPosition>? _vectorPositions;

    private TextMatchPositions(bool matches, bool unknown, bool complement, int width, ReadOnlyMemory<int> points,
        IReadOnlyList<TextPosition>? vectorPositions = null, int cursor = 0)
    {
        IsMatch = matches;
        IsUnknown = unknown;
        Complement = complement;
        Width = width;
        Cursor = cursor;
        _points = points;
        _vectorPositions = vectorPositions;
    }

    /// <summary>
    /// Gets a definite nonmatch.
    /// </summary>
    internal static TextMatchPositions No => default;

    /// <summary>
    /// Gets a definite match when the caller requires no positions.
    /// </summary>
    internal static TextMatchPositions Yes => new(true, false, false, 0, default);

    /// <summary>
    /// Gets the uncertain positional result of a present stripped lexeme.
    /// </summary>
    internal static TextMatchPositions Unknown => new(false, true, false, 0, default);

    /// <summary>
    /// Gets whether at least one match is known.
    /// </summary>
    internal bool IsMatch { get; }

    /// <summary>
    /// Gets whether exact positions are unavailable.
    /// </summary>
    internal bool IsUnknown { get; }

    /// <summary>
    /// Gets whether this result matches everywhere except the listed endpoints.
    /// </summary>
    internal bool Complement { get; }

    /// <summary>
    /// Gets the distance from the match start to its endpoint.
    /// </summary>
    internal int Width { get; }

    /// <summary>
    /// Gets the number of listed endpoints.
    /// </summary>
    internal int Count => _vectorPositions?.Count ?? _points.Length;

    // A positive handle refers to a primed, nonempty cover-join cursor.
    internal int Cursor { get; }

    /// <summary>
    /// Gets the endpoint at the specified index.
    /// </summary>
    /// <param name="index">A zero-based endpoint index.</param>
    internal int this[int index] => _vectorPositions is null ? _points.Span[index] : _vectorPositions[index].Position;

    /// <summary>
    /// Borrows a vector lexeme's immutable, sorted positions.
    /// </summary>
    /// <param name="positions">The lexeme's existing positions.</param>
    /// <returns>The included endpoints.</returns>
    internal static TextMatchPositions At(IReadOnlyList<TextPosition> positions)
        => new(positions.Count > 0, false, false, 0, default, positions);

    /// <summary>
    /// Uses the leading entries of a sorted endpoint array.
    /// </summary>
    /// <param name="positions">The array of endpoints.</param>
    /// <param name="count">The number of entries to use.</param>
    /// <returns>The included endpoints.</returns>
    internal static TextMatchPositions At(int[] positions, int count) => At(positions, 0, count);

    /// <summary>
    /// Borrows an endpoint range, including the cover scorer's backward-scan window.
    /// </summary>
    /// <param name="positions">The array of endpoints.</param>
    /// <param name="start">The first entry in ascending order.</param>
    /// <param name="count">The number of entries to use.</param>
    /// <returns>The included endpoints.</returns>
    internal static TextMatchPositions At(int[] positions, int start, int count)
        => FromPoints(positions.AsMemory(start, count), false, 0);

    /// <summary>
    /// Represents a positional join with its match width and complement flag.
    /// </summary>
    /// <param name="points">The join's endpoint positions.</param>
    /// <param name="complement">True when the points enumerate excluded positions.</param>
    /// <param name="width">The start-to-end distance of the join.</param>
    /// <returns>The positional result.</returns>
    internal static TextMatchPositions FromPoints(ReadOnlyMemory<int> points, bool complement, int width)
        => new(complement || !points.IsEmpty, false, complement, width, points);

    internal static TextMatchPositions FromCursor(int cursor, bool complement, int width)
        => new(complement || cursor != 0, false, complement, width, default, cursor: cursor);

    /// <summary>
    /// Negates Boolean truth or positional coverage while retaining uncertainty.
    /// </summary>
    /// <param name="positions">Whether to complement the position set.</param>
    /// <returns>The negated result.</returns>
    internal TextMatchPositions Invert(bool positions)
    {
        if (IsUnknown)
        {
            return Unknown;
        }

        if (!positions) { return IsMatch ? No : Yes; }
        return new TextMatchPositions(!Complement || Count != 0 || Cursor != 0, false, !Complement, Width,
            _points, _vectorPositions, Cursor);
    }
}
