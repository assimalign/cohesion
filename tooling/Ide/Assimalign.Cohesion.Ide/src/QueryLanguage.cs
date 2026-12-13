namespace Assimalign.Cohesion.Ide;

/// <summary>
/// Describes a language that can be assigned to a bound query document.
/// </summary>
/// <param name="Id">Language identifier used for routing.</param>
/// <param name="Title">Display name.</param>
/// <param name="Model">Target resource model.</param>
public sealed record QueryLanguage(string Id, string Title, string Model);
