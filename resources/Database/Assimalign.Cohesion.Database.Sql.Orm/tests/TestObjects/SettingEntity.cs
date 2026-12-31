using Assimalign.Cohesion.Database.Sql.Client;
using Assimalign.Cohesion.Orm;

namespace Assimalign.Cohesion.Database.Sql.Orm.Tests;

[OrmEntity]
internal partial class SettingEntity
{
    public int Id { get; set; }

    public string? Value { get; set; }
}

internal sealed class SettingContext : SqlOrmContext
{
    public SettingContext(SqlClient client)
        : base(client)
    {
    }

    public IOrmNavigationEntitySet<SettingEntity> Settings => Set<SettingEntity>();

    protected override void ConfigureModel(SqlModelBuilder model) => model.Table<SettingEntity>();
}
