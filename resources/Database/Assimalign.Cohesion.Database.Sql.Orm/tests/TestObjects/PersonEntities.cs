using Assimalign.Cohesion.Database.Sql.Client;
using Assimalign.Cohesion.Database.Sql.Orm.Tests;
using Assimalign.Cohesion.Orm;

[assembly: OrmEntity(typeof(Person))]

namespace Assimalign.Cohesion.Database.Sql.Orm.Tests;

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

internal sealed class PersonContext : SqlContext
{
    public const string Script = """
        CREATE TABLE "Person" ("Id" INT PRIMARY KEY, "Name" VARCHAR(20) NOT NULL, "City" VARCHAR(20), "PasswordHash" VARCHAR(50) NOT NULL);
        INSERT INTO "Person" VALUES (1, 'Ada', 'London', 'abc'), (2, 'Grace', NULL, 'def');
        """;

    public PersonContext(SqlClient client)
        : base(client)
    {
    }

    public IOrmQuerySet<PersonEntity> People => Set<PersonEntity>();

    protected override void ConfigureModel(SqlModelBuilder model) => model.Table<PersonEntity>();
}
