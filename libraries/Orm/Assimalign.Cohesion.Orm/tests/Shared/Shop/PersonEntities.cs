using Assimalign.Cohesion.Orm;
using Assimalign.Cohesion.Orm.Tests.Shop;

[assembly: OrmEntity(typeof(Person))]

// Deviates from the repo RootNamespace rule per design decision: database tests share the same entity declarations.
namespace Assimalign.Cohesion.Orm.Tests.Shop;

// An application model. Its entity has a value that the application does not see.
internal sealed class Person
{
    public int Id { get; set; }

    public string Name { get; set; } = string.Empty;

    public string? City { get; set; }
}

internal sealed partial class PersonEntity
{
    public string? PasswordHash { get; set; }
}
