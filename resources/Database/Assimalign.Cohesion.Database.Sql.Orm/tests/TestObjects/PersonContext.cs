using Assimalign.Cohesion.Database.Sql.Client;
using Assimalign.Cohesion.Orm;
using Assimalign.Cohesion.Orm.Tests.Shop;

namespace Assimalign.Cohesion.Database.Sql.Orm.Tests;

internal sealed class PersonContext : SqlOrmContext
{
    public const string Script = """
        CREATE TABLE "Person" ("Id" INT PRIMARY KEY, "Name" VARCHAR(20) NOT NULL, "City" VARCHAR(20), "PasswordHash" VARCHAR(50) NOT NULL);
        INSERT INTO "Person" VALUES (1, 'Ada', 'London', 'abc'), (2, 'Grace', NULL, 'def');
        """;

    public PersonContext(SqlClient client)
        : base(client)
    {
    }

    public IOrmNavigationEntitySet<PersonEntity> People => Set<PersonEntity>();

    protected override void ConfigureModel(SqlModelBuilder model) => model.Table<PersonEntity>();
}
