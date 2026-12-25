using System.Collections.Generic;

namespace Assimalign.Cohesion.Database.Documents.Internal;

/// <summary>
/// Seeks an index once for each of several values of the key at one position.
/// </summary>
/// <remarks>
/// The values are distinct Booleans, decimals or strings in index key order. The equality prefix of the
/// search leaves this position out.
/// </remarks>
internal sealed record DocumentIndexList(int Position, IReadOnlyList<object> Values);
