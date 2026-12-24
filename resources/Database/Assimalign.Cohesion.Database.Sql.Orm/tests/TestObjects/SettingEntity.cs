using Assimalign.Cohesion.Orm;

namespace Assimalign.Cohesion.Database.Sql.Orm.Tests;

[OrmEntity]
internal sealed partial class SettingEntity
{
    public int Id { get; set; }

    public string? Value { get; set; }
}
