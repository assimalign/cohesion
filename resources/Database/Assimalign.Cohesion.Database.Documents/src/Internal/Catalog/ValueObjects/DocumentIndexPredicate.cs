using System;
using System.Diagnostics;
using System.Globalization;

namespace Assimalign.Cohesion.Database.Documents.Internal;

/// <summary>
/// The comparison byte in a persisted array-key filter.
/// </summary>
internal enum DocumentIndexComparison : byte
{
    Equal,
    NotEqual,
    LessThan,
    LessThanOrEqual,
    GreaterThan,
    GreaterThanOrEqual
}

/// <summary>
/// The node tag in a persisted array-key filter.
/// </summary>
internal enum DocumentIndexPredicateKind : byte
{
    Comparison = 1,
    IsNull,
    IsMissing,
    And,
    Or,
    Not
}

/// <summary>
/// An immutable, bounded predicate over paths relative to a single array element.
/// </summary>
/// <remarks>
/// Supports scalar comparisons, IS NULL, IS MISSING, AND, OR and NOT. Comparisons
/// propagate unknown values; only TRUE admits an element. Depth is at most 32 and size at most
/// 128 nodes. Constants are normalized to null, Boolean, Decimal or String.
/// </remarks>
internal sealed record DocumentIndexPredicate
{
    private DocumentIndexPredicate(byte kind, string? path = null, DocumentIndexComparison comparison = default,
        object? value = null, DocumentIndexPredicate? left = null, DocumentIndexPredicate? right = null)
    {
        Operation = (DocumentIndexPredicateKind)kind; Path = path; Comparison = comparison; Value = value; Left = left; Right = right;
        Depth = 1 + Math.Max(left?.Depth ?? 0, right?.Depth ?? 0);
        NodeCount = 1 + (left?.NodeCount ?? 0) + (right?.NodeCount ?? 0);
        if (Depth > 32 || NodeCount > 128)
        { throw new ArgumentException(ErrorMessages.IndexPredicateTooLarge); }
    }

    [DebuggerBrowsable(DebuggerBrowsableState.Never)]
    internal byte Kind => (byte)Operation;
    [DebuggerBrowsable(DebuggerBrowsableState.Never)]
    internal int Depth { get; }
    [DebuggerBrowsable(DebuggerBrowsableState.Never)]
    internal int NodeCount { get; }
    public DocumentIndexPredicateKind Operation { get; }
    /// <summary>
    /// Logical operations have no operand path.
    /// </summary>
    public string? Path { get; }
    public DocumentIndexComparison Comparison { get; }
    /// <summary>
    /// An integral constant is normalized to Decimal.
    /// </summary>
    public object? Value { get; }
    public DocumentIndexPredicate? Left { get; }
    public DocumentIndexPredicate? Right { get; }

    /// <summary>
    /// An empty path compares the element itself.
    /// </summary>
    /// <exception cref="ArgumentException">The path is invalid, or the constant is not null, Boolean,
    /// Byte, SByte, Int16, UInt16, Int32, UInt32, Int64, UInt64, Decimal or String. Single and Double
    /// constants are refused even when finite and exactly representable as Decimal.</exception>
    /// <exception cref="DocumentCatalogException">The comparison value is a vector, array or spatial value (CD02008).</exception>
    public static DocumentIndexPredicate Compare(string path, DocumentIndexComparison comparison, object? value)
    {
        ValidatePath(path);
        ArgumentOutOfRangeException.ThrowIfGreaterThan((byte)comparison, (byte)DocumentIndexComparison.GreaterThanOrEqual);
        if (value is byte or sbyte or short or ushort or int or uint or long or ulong)
        { value = Convert.ToDecimal(value, CultureInfo.InvariantCulture); }
        if (value is Types.DatabaseVector or Types.DatabaseGeometry or Types.DatabaseGeography or System.Array) { throw new DocumentCatalogException("CD02008", ErrorMessages.IndexPredicateConstantInvalid); }
        if (value is not (null or bool or decimal or string))
        { throw new ArgumentException(ErrorMessages.IndexPredicateConstantInvalid, nameof(value)); }
        return new DocumentIndexPredicate(1, path, comparison, value);
    }

    /// <summary>
    /// Tests an element-relative path for explicit NULL.
    /// </summary>
    public static DocumentIndexPredicate IsNull(string path)
    { ValidatePath(path); return new DocumentIndexPredicate(2, path); }

    /// <summary>
    /// Tests an element-relative path for MISSING.
    /// </summary>
    public static DocumentIndexPredicate IsMissing(string path)
    { ValidatePath(path); return new DocumentIndexPredicate(3, path); }

    /// <summary>
    /// Each occurrence of a shared subtree counts toward the combined size.
    /// </summary>
    /// <exception cref="ArgumentException">The combined predicate exceeds 32 levels or 128 nodes.</exception>
    public static DocumentIndexPredicate And(DocumentIndexPredicate left, DocumentIndexPredicate right)
    { ArgumentNullException.ThrowIfNull(left); ArgumentNullException.ThrowIfNull(right); return new DocumentIndexPredicate(4, left: left, right: right); }

    /// <summary>
    /// Each occurrence of a shared subtree counts toward the combined size.
    /// </summary>
    /// <exception cref="ArgumentException">The combined predicate exceeds 32 levels or 128 nodes.</exception>
    public static DocumentIndexPredicate Or(DocumentIndexPredicate left, DocumentIndexPredicate right)
    { ArgumentNullException.ThrowIfNull(left); ArgumentNullException.ThrowIfNull(right); return new DocumentIndexPredicate(5, left: left, right: right); }

    /// <summary>
    /// Negation adds one level and one node.
    /// </summary>
    /// <exception cref="ArgumentException">The negated predicate exceeds 32 levels or 128 nodes.</exception>
    public static DocumentIndexPredicate Not(DocumentIndexPredicate operand)
    { ArgumentNullException.ThrowIfNull(operand); return new DocumentIndexPredicate(6, left: operand); }

    private static void ValidatePath(string path)
    { ArgumentNullException.ThrowIfNull(path); if (path.Length != 0) { DocumentIndexKeys.ValidatePath(path); } }
}
