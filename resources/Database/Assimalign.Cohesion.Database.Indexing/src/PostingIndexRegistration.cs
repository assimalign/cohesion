namespace Assimalign.Cohesion.Database.Indexing;

/// <summary>
/// The catalog identity of a posting structure and its fixed metadata page.
/// </summary>
/// <param name="OwnerId">The unique storage page owner reserved for the structure.</param>
/// <param name="Name">The catalog name.</param>
/// <param name="RootPageId">The fixed metadata page.</param>
public sealed record PostingIndexRegistration(ulong OwnerId, string Name, long RootPageId);
