using System;

using Assimalign.Cohesion.Database.Sql.Orm;
using Assimalign.Cohesion.Orm;

SqlModelBuilder model = new();
model.Table<User>();
Console.WriteLine("Cohesion SDK smoke: Orm:" + model.Build());

[OrmEntity]
internal sealed partial class User
{
    public int Id { get; set; }

    public string Name { get; set; } = string.Empty;
}
