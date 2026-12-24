using System.Collections.Generic;

using Assimalign.Cohesion.Orm;
using Assimalign.Cohesion.Orm.Tests;

[assembly: OrmEntity(typeof(Inbox))]
[assembly: OrmEntity(typeof(Alert))]
[assembly: OrmEntity(typeof(MailAlert))]
[assembly: OrmEntity(typeof(TextAlert))]

// Deviates from the repo RootNamespace rule per design decision: database tests share the same entity declarations.
namespace Assimalign.Cohesion.Orm.Tests;

internal sealed record Inbox(int Id, List<Alert>? Alerts);

internal abstract class Alert
{
    public int Id { get; set; }

    public string? Kind { get; set; }
}

internal sealed class MailAlert : Alert
{
    public string? Address { get; set; }
}

internal sealed class TextAlert : Alert
{
    public string? Phone { get; set; }
}

[OrmEntity]
internal sealed partial record ShopOrderEntity(int Id, string? Kind);

[OrmEntity]
internal sealed partial record ShopCustomerEntity(int Id, string? Name);

internal sealed record Dimensions(int Width, int Height);

[OrmEntity]
internal partial class VehicleEntity
{
    public int VehicleId { get; set; }

    public string? Name { get; set; }

    public Dimensions Size { get; set; } = new(0, 0);
}

[OrmEntity]
internal partial class MotorCarEntity : VehicleEntity
{
    public int Doors { get; set; }
}

internal abstract class RacingCar : MotorCarEntity
{
    public int Power { get; set; }
}

[OrmEntity]
internal sealed partial class RaceCarEntity : RacingCar
{
    public string? Team { get; set; }
}

[OrmEntity]
internal sealed partial record FleetEntity(int Id, List<VehicleEntity>? Vehicles, List<MotorCarEntity>? Cars);

[OrmEntity]
internal sealed partial record GarageEntity(int Id, List<MotorCarEntity>? Cars);

internal enum PetKind
{
    Dog,
    Cat
}

internal readonly struct PetCode
{
    private readonly string _value;

    private PetCode(string value)
    {
        _value = value;
    }

    public static implicit operator string(PetCode code) => code._value;

    public static implicit operator PetCode(string value) => new(value);
}

[OrmEntity]
internal partial class PetEntity
{
    public int Id { get; set; }

    public PetKind Kind { get; set; }

    public PetCode Code { get; set; }
}

[OrmEntity]
internal sealed partial class CatEntity : PetEntity
{
    public int Lives { get; set; }
}

[OrmEntity]
internal sealed partial record HubEntity(int Id, List<PartEntity>? Parts);

[OrmEntity]
internal partial class PartEntity
{
    public int Id { get; set; }

    public HubEntity? Hub { get; set; }
}

[OrmEntity]
internal sealed partial class BoltEntity : PartEntity
{
    public int Length { get; set; }
}

[OrmEntity]
internal abstract partial class ShapeEntity
{
    public int Id { get; set; }
}

[OrmEntity]
internal abstract partial class RoundShapeEntity : ShapeEntity
{
    public int Radius { get; set; }
}

[OrmEntity]
internal sealed partial class SquareEntity : ShapeEntity;

[OrmEntity]
internal sealed partial record PlateEntity(int Id, int CarVehicleId, MotorCarEntity? Car);
