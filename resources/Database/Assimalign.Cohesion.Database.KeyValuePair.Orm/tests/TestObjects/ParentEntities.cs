using System.Collections.Generic;

using Assimalign.Cohesion.Orm;
using Assimalign.Cohesion.Orm.Tests;

namespace Assimalign.Cohesion.Database.KeyValuePair.Orm.Tests;

[OrmEntity]
internal sealed partial record OrderCartEntity(int Id, List<ShopOrderEntity>? Orders);

[OrmEntity]
internal sealed partial record OrderEntity(int Id, List<LineEntity>? Lines);

[OrmEntity]
internal sealed partial record LineEntity(int OrderId, int Number, OrderEntity? Order);

[OrmEntity]
internal sealed partial record BatchEntity(int Id, List<PartNumberEntity>? Parts);

[OrmEntity]
internal sealed partial record PartNumberEntity(int BatchId, int Number);
