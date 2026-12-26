// Deviates from the repo RootNamespace rule per design decision: the version directory of a catalog
// is compiled into each model. No instance crosses an assembly boundary.
namespace Assimalign.Cohesion.Database.Transactions.Internal;

/// <summary>
/// The names between two limits in ordinal order. A limit that is null leaves its side open.
/// </summary>
/// <param name="Lower">The lower limit. A name with this text need not exist.</param>
/// <param name="IncludesLower">Whether the lower limit belongs to the range.</param>
/// <param name="Upper">The upper limit. A name with this text need not exist.</param>
/// <param name="IncludesUpper">Whether the upper limit belongs to the range.</param>
internal sealed record RecordNameRange(string? Lower, bool IncludesLower, string? Upper, bool IncludesUpper)
{
    /// <summary>
    /// Determines whether a name lies in the range.
    /// </summary>
    public bool Contains(string name)
        => (Lower is null || string.CompareOrdinal(name, Lower) >= (IncludesLower ? 0 : 1)) &&
            (Upper is null || string.CompareOrdinal(name, Upper) < (IncludesUpper ? 1 : 0));
}
