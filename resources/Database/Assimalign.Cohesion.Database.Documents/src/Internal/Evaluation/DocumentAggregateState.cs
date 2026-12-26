using System.Collections.Generic;

namespace Assimalign.Cohesion.Database.Documents.Internal;

/// <summary>
/// The state of one aggregate in one group. A group keeps all of its states in one array, so a state is a
/// value: a select can have very many groups.
/// </summary>
internal struct DocumentAggregateState
{
    /// <summary>
    /// Gets or sets how many values a built-in aggregate has taken.
    /// </summary>
    public long Count { get; set; }

    /// <summary>
    /// Gets or sets the sum of these values, or how many of them were true.
    /// </summary>
    public decimal Sum { get; set; }

    /// <summary>
    /// Gets or sets what a built-in aggregate keeps beside the two numbers: the least or the greatest value,
    /// the values of an array, or the moments of a deviation. For a registered function it is the
    /// accumulator, and the result after that.
    /// </summary>
    public object? Value { get; set; }

    /// <summary>
    /// Gets or sets the values that a DISTINCT aggregate has seen.
    /// </summary>
    public SortedSet<object?>? Seen { get; set; }

    /// <summary>
    /// Gets or sets the error that ended the aggregate. It is thrown where the value is read, because
    /// HAVING, CASE and COALESCE can leave the value out.
    /// </summary>
    public DocumentPlanningException? Failure { get; set; }

    /// <summary>
    /// Gets or sets whether a registered function has given its result, which it does only once.
    /// </summary>
    public bool IsFinished { get; set; }
}
