using Assimalign.Cohesion.Database.Sql.Client;
using Assimalign.Cohesion.Orm.Tests.Shop;

namespace Assimalign.Cohesion.Database.Sql.Orm.Tests;

internal sealed class DraftContext : SqlOrmContext
{
    public const string Script = """
        CREATE TABLE "Draft" ("Id" INT PRIMARY KEY, "Title" VARCHAR(20) NOT NULL, "Text" VARCHAR(20), "Version" INT NOT NULL);
        INSERT INTO "Draft" VALUES (1, 'First', NULL, 3), (2, 'Second', NULL, 1);
        """;

    public DraftContext(SqlClient client)
        : base(client)
    {
    }

    protected override void ConfigureModel(SqlModelBuilder model) => model.Table<DraftEntity>(draft => draft.HasVersion(d => d.Version));
}
