using Assimalign.Cohesion.Orm;
using Assimalign.Cohesion.Orm.Tests;

[assembly: OrmEntity(typeof(Assimalign.Cohesion.Database.Graph.Orm.Tests.Visit))]

namespace Assimalign.Cohesion.Database.Graph.Orm.Tests;

// The cities do not know about their routes: only the edge class refers to its ends.
[OrmEntity]
internal sealed partial class CityEntity
{
    public string Name { get; set; } = string.Empty;

    public Location Location { get; set; } = new(0, 0);
}

internal sealed record Location(double Latitude, double Longitude);

[OrmEntity]
internal sealed partial class RailRouteEntity
{
    public CityEntity? Origin { get; set; }

    public CityEntity? Destination { get; set; }

    public int Kilometers { get; set; }
}

[OrmEntity]
internal sealed partial record TripEntity(int Id, int Distance, CityEntity? Start, CityEntity? Finish);

[OrmEntity]
internal sealed partial record DetourEntity(CityEntity? Start, CityEntity? Stop, CityEntity? Finish);

[OrmEntity]
internal sealed partial record StationEntity(int Id, TripEntity? Trip);

[OrmEntity]
internal sealed partial record JourneyEntity(int JourneyId, CityEntity? Start, CityEntity? Finish);

[OrmEntity]
internal sealed partial record TransferEntity(CategoryEntity? Category, EditorEntity? Editor);

[OrmEntity]
internal sealed partial record ConnectionEntity(TripEntity? Trip, CityEntity? City);

[OrmEntity]
internal sealed partial class FlightEntity
{
    public int Id { get; set; }

    public CityEntity? Start { get; set; }

    public CityEntity? Finish { get; set; }

    public string? Airline { get; set; }

    public decimal Price { get; set; }
}

// Each city numbers the parcels that it gets.
[OrmEntity]
internal sealed partial class ParcelEntity
{
    public CityEntity? Sender { get; set; }

    public CityEntity? Receiver { get; set; }

    public int Number { get; set; }

    public string? Content { get; set; }
}

internal sealed class Visit
{
    public int Id { get; set; }

    public int Year { get; set; }
}

internal sealed partial class VisitEntity
{
    public CityEntity? Home { get; set; }

    public CityEntity? Destination { get; set; }

    public string? Note { get; set; }
}
