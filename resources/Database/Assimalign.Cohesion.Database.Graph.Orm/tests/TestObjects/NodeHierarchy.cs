using Assimalign.Cohesion.Orm;
using Assimalign.Cohesion.Orm.Tests;

namespace Assimalign.Cohesion.Database.Graph.Orm.Tests;

[OrmEntity]
internal partial record LegEntity(SimpleEntity? Start, SimpleEntity? Finish);

[OrmEntity]
internal sealed partial record TrainLegEntity(SimpleEntity? Start, SimpleEntity? Finish, int Miles) : LegEntity(Start, Finish);

[OrmEntity]
internal sealed partial record InboxViewEntity(int Id, AlertEntity? Current, MailAlertEntity? Email, TextAlertEntity? Message);

[OrmEntity]
internal partial record ViewEntity(int Id, SimpleEntity? Owner);

[OrmEntity]
internal sealed partial record SharedViewEntity(int Id, SimpleEntity? Owner, SimpleEntity? User) : ViewEntity(Id, Owner);

[OrmEntity]
internal sealed partial record ParkingEntity(int Id, VehicleEntity? Any, RaceCarEntity? Fastest);
