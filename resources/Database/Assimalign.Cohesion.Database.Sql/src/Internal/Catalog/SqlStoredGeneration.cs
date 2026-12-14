using System.Collections.Generic;

namespace Assimalign.Cohesion.Database.Sql.Internal;

/// <summary>Canonical SQL with the resolved function identities in expression preorder.</summary>
internal sealed record SqlStoredGeneration(string Text, IReadOnlyList<string> Calls);
