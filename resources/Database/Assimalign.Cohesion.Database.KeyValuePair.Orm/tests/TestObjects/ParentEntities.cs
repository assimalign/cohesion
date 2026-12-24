using System.Collections.Generic;

using Assimalign.Cohesion.Orm;
using Assimalign.Cohesion.Orm.Tests;

namespace Assimalign.Cohesion.Database.KeyValuePair.Orm.Tests;

[OrmEntity]
internal sealed partial record OrderCartEntity(int Id, List<ShopOrderEntity>? Orders);

[OrmEntity]
internal sealed partial record CustomerCartEntity(int Code, List<ShopCustomerEntity>? Customers);

[OrmEntity]
internal partial class CrateEntity
{
    public int Id { get; set; }

    public PalletEntity? Pallet { get; set; }
}

[OrmEntity]
internal sealed partial class LargeCrateEntity : CrateEntity;

[OrmEntity]
internal sealed partial record PalletEntity(int Id, LargeCrateEntity? Crate);

[OrmEntity]
internal partial record WorkEntity(int Id, SimpleEntity? Author);

[OrmEntity]
internal sealed partial record VideoEntity(int Id, SimpleEntity? Author, SimpleEntity? Editor) : WorkEntity(Id, Author);

[OrmEntity]
internal sealed partial record OrderEntity(int Id, List<LineEntity>? Lines);

[OrmEntity]
internal sealed partial record LineEntity(int OrderId, int Number, OrderEntity? Order);

[OrmEntity]
internal sealed partial record BatchEntity(int Id, List<PartNumberEntity>? Parts);

[OrmEntity]
internal sealed partial record PartNumberEntity(int BatchId, int Number);
