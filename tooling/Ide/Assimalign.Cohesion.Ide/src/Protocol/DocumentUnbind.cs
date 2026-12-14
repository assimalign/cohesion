namespace Assimalign.Cohesion.Ide;

/// <summary>Removes the query target association for an editor document.</summary>
/// <param name="Uri">Document URI used by the editor.</param>
public sealed record DocumentUnbind(string Uri);
