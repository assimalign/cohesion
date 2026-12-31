using System;
using System.Linq;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Graph.Client;
using Assimalign.Cohesion.Orm;

namespace Assimalign.Cohesion.Database.Graph.Orm.Tests;

/// <summary>
/// Saves edge classes. The database knows no key of an edge, and an edge cannot get another end.
/// </summary>
public class GraphSaveEdgeTests : IAsyncLifetime
{
    private const string flights = "MATCH (a:City)-[f:FLIGHT]->(b:City) RETURN f.id, a.name, b.name, f.airline, f.price, f.seats ORDER BY f.id";
    private const string parcels = "MATCH (a:City)-[p:PARCEL]->(b:City) RETURN b.name, p.number, a.name, p.content ORDER BY b.name, p.number";
    private const string routes = "MATCH (a:City)-[r:RAIL_ROUTE]->(b:City) RETURN a.name, b.name, r.kilometers, r.electric ORDER BY a.name, b.name";

    private GraphTestDatabase _database = null!;

    public async Task InitializeAsync() => _database = await GraphTestDatabase.CreateAsync(
        "CREATE INDEX FOR (n:City) ON (n.name)",
        """
        INSERT (oslo:City {name: 'Oslo', locationLatitude: 59.9e0, locationLongitude: 10.8e0}), (rome:City {name: 'Rome', locationLatitude: 41.9e0, locationLongitude: 12.5e0}),
            (lima:City {name: 'Lima', locationLatitude: -12.0e0, locationLongitude: -77.0e0}),
            (oslo)-[:RAIL_ROUTE {kilometers: 2500, electric: TRUE}]->(rome),
            (oslo)-[:FLIGHT {id: 1, airline: 'Nordic', price: CAST(99.5 AS DECIMAL), seats: 180}]->(rome), (rome)-[:FLIGHT {id: 2, price: CAST(700 AS DECIMAL)}]->(lima),
            (oslo)-[:PARCEL {number: 1, content: 'Skis'}]->(rome), (lima)-[:PARCEL {number: 2, content: 'Maps'}]->(rome), (rome)-[:PARCEL {number: 1}]->(oslo),
            (oslo)-[:VISIT {id: 1, year: 2024, note: 'Rain'}]->(rome)
        """);

    public async Task DisposeAsync() => await _database.DisposeAsync();

    [Fact(DisplayName = "Cohesion Test [Orm.Graph] - Save edge: Should create an edge between a stored node and a new one")]
    public async Task SaveChangesAsync_AddedEdge_ConnectsTheNodes()
    {
        await using RouteContext context = CreateContext();
        CityEntity oslo = await FindAsync(context, "Oslo");
        context.Flights.Add(new FlightEntity { Id = 3, Start = oslo, Finish = new CityEntity { Name = "Bergen" }, Price = 20 });
        _database.Statements.Clear();

        (await context.SaveChangesAsync()).ShouldBe(2);

        _database.Statements.ShouldHaveSingleItem().ShouldEndWith("""
             CALL () { FOR s IN @p1 MERGE (a:"City" {"name": s[0]}) ON CREATE SET a."name" = 4/0 MERGE (b:"City" {"name": s[1]}) ON CREATE SET b."name" = 4/0 INSERT (a)-[:"FLIGHT" {"id": s[2], "airline": s[3], "price": s[4]}]->(b) }
            """);
        (await _database.ReadAsync(flights)).ShouldBe(["1, Oslo, Rome, Nordic, 99.5, 180", "2, Rome, Lima, null, 700, null", "3, Oslo, Bergen, null, 20, null"]);
    }

    [Fact(DisplayName = "Cohesion Test [Orm.Graph] - Save edge: Should find a stored edge at its first node, and keep the properties that the model does not have")]
    public async Task SaveChangesAsync_ChangedEdge_WritesTheChangedProperties()
    {
        await using RouteContext context = CreateContext();
        FlightEntity flight = (await context.Flights.Where(f => f.Id == 1).FirstOrDefaultAsync())!;
        flight.Price = 120;
        _database.Statements.Clear();

        (await context.SaveChangesAsync()).ShouldBe(1);

        _database.Statements.ShouldBe(["""
            CALL () { FOR s IN @p1 MERGE (a:"City" {"name": s[0]}) ON CREATE SET a."name" = 2/0 OPTIONAL MATCH (a)-[e:"FLIGHT"]->(b:"City") WHERE @p0[s[1]][CAST(e."id" AS STRING)] IS NOT NULL SET e."price" = @p0[s[1]][CAST(e."id" AS STRING)][0] WITH s, COUNT(b) AS c FILTER CASE WHEN c = s[2] THEN TRUE ELSE 2/0 = 1 END }
            """]);
        (await _database.ReadAsync(flights)).ShouldBe(["1, Oslo, Rome, Nordic, 120, 180", "2, Rome, Lima, null, 700, null"]);
    }

    [Fact(DisplayName = "Cohesion Test [Orm.Graph] - Save edge: Should replace an edge that gets another end, with the values that the model has")]
    public async Task SaveChangesAsync_OtherEnd_ReplacesTheEdge()
    {
        await using RouteContext context = CreateContext();
        FlightEntity flight = (await context.Flights.Where(f => f.Id == 1).FirstOrDefaultAsync())!;
        flight.Finish = await FindAsync(context, "Lima");
        _database.Statements.Clear();

        (await context.SaveChangesAsync()).ShouldBe(1);

        string text = _database.Statements.ShouldHaveSingleItem();
        text.IndexOf("DELETE e", StringComparison.Ordinal).ShouldBeLessThan(text.IndexOf("INSERT (a)", StringComparison.Ordinal));
        (await _database.ReadAsync(flights)).ShouldBe(["1, Oslo, Lima, Nordic, 99.5, null", "2, Rome, Lima, null, 700, null"]);
        (await context.SaveChangesAsync()).ShouldBe(0);
    }

    [Fact(DisplayName = "Cohesion Test [Orm.Graph] - Save edge: Should send nothing for an edge that gets the end that it already has")]
    public async Task SaveChangesAsync_SameEnd_SendsNothing()
    {
        await using RouteContext context = CreateContext();
        FlightEntity flight = (await context.Flights.Where(f => f.Id == 1).FirstOrDefaultAsync())!;
        flight.Finish.ShouldBeNull("the query did not include it");
        flight.Finish = await FindAsync(context, "Rome");
        _database.Statements.Clear();

        (await context.SaveChangesAsync()).ShouldBe(0);

        _database.Statements.ShouldBeEmpty();
    }

    [Fact(DisplayName = "Cohesion Test [Orm.Graph] - Save edge: Should look at all edges of the type for one that was not loaded and has a key of its own")]
    public async Task SaveChangesAsync_UpdatedEdge_FindsItByItsKey()
    {
        await using RouteContext context = CreateContext();
        context.Flights.Update(new FlightEntity { Id = 2, Start = await FindAsync(context, "Lima"), Finish = await FindAsync(context, "Oslo"), Airline = "Andes", Price = 1 });
        context.Flights.Remove(new FlightEntity { Id = 1 });
        _database.Statements.Clear();

        (await context.SaveChangesAsync()).ShouldBe(2);

        _database.Statements.ShouldHaveSingleItem().ShouldStartWith("""
            CALL () { FOR s IN @p1 OPTIONAL MATCH (a:"City")-[e:"FLIGHT"]->(b:"City") WHERE @p0[s[0]][CAST(e."id" AS STRING)] IS NOT NULL DELETE e WITH s, COUNT(a) AS c FILTER CASE WHEN c = s[1] THEN TRUE ELSE 2/0 = 1 END } CALL () {
            """);
        (await _database.ReadAsync(flights)).ShouldBe(["2, Lima, Oslo, Andes, 1, null"]);
    }

    [Fact(DisplayName = "Cohesion Test [Orm.Graph] - Save edge: Should start at the end that is in the key")]
    public async Task SaveChangesAsync_KeyWithTheLastEnd_StartsThere()
    {
        await using RouteContext context = CreateContext();
        CityEntity rome = await FindAsync(context, "Rome"), oslo = await FindAsync(context, "Oslo"), lima = await FindAsync(context, "Lima");
        context.Parcels.Update(new ParcelEntity { Sender = lima, Receiver = rome, Number = 1, Content = "Boots" });
        context.Parcels.Remove(new ParcelEntity { Receiver = oslo, Number = 1 });
        context.Parcels.Add(new ParcelEntity { Sender = oslo, Receiver = rome, Number = 3 });
        _database.Statements.Clear();

        (await context.SaveChangesAsync()).ShouldBe(3);

        string text = _database.Statements.ShouldHaveSingleItem();
        text.ShouldStartWith("""
            CALL () { FOR s IN @p1 MERGE (b:"City" {"name": s[0]}) ON CREATE SET b."name" = 2/0 OPTIONAL MATCH (a:"City")-[e:"PARCEL"]->(b) WHERE @p0[s[1]][CAST(e."number" AS STRING)] IS NOT NULL DELETE e WITH s, COUNT(a) AS c FILTER
            """);
        text.ShouldEndWith("""
             WITH DISTINCT b MATCH (a:"City")-[e:"PARCEL"]->(b) WITH b, e."number" AS k0, COUNT(*) AS c FILTER CASE WHEN c = 1 THEN TRUE ELSE 1/0 = 1 END }
            """);
        (await _database.ReadAsync(parcels)).ShouldBe(["Rome, 1, Lima, Boots", "Rome, 2, Lima, Maps", "Rome, 3, Oslo, null"]);
    }

    [Fact(DisplayName = "Cohesion Test [Orm.Graph] - Save edge: Should use both ends as the key of an edge that has no other")]
    public async Task SaveChangesAsync_KeyOfBothEnds_FindsTheEdgeBetweenThem()
    {
        await using RouteContext context = CreateContext();
        RailRouteEntity route = (await context.Routes.FirstOrDefaultAsync())!;
        route.Kilometers = 2_600;
        context.Routes.Add(new RailRouteEntity { Origin = await FindAsync(context, "Rome"), Destination = await FindAsync(context, "Oslo"), Kilometers = 2_700 });
        _database.Statements.Clear();

        (await context.SaveChangesAsync()).ShouldBe(2);

        string text = _database.Statements.ShouldHaveSingleItem();
        text.ShouldContain("""OPTIONAL MATCH (a)-[e:"RAIL_ROUTE"]->(b:"City") WHERE @p0[s[1]][CAST(b."name" AS STRING)] IS NOT NULL SET e."kilometers" = """);
        text.ShouldEndWith("""WITH DISTINCT a MATCH (a)-[e:"RAIL_ROUTE"]->(b:"City") WITH a, b, COUNT(*) AS c FILTER CASE WHEN c = 1 THEN TRUE ELSE 1/0 = 1 END }""");
        (await _database.ReadAsync(routes)).ShouldBe(["Oslo, Rome, 2600, True", "Rome, Oslo, 2700, null"]);
        route.Destination = await FindAsync(context, "Lima");
        (await Should.ThrowAsync<InvalidOperationException>(async () => await context.SaveChangesAsync())).Message.ShouldBe(
            "The key of a stored RailRouteEntity changed, and a key cannot change. Add a new RailRouteEntity with the other key, and remove this one.");
    }

    [Fact(DisplayName = "Cohesion Test [Orm.Graph] - Save edge: Should tell that the key at a node is taken")]
    public async Task SaveChangesAsync_TakenKey_ReportsAlreadyExists()
    {
        await using RouteContext context = CreateContext();
        CityEntity oslo = await FindAsync(context, "Oslo"), rome = await FindAsync(context, "Rome"), lima = await FindAsync(context, "Lima");
        context.Parcels.Add(new ParcelEntity { Sender = lima, Receiver = rome, Number = 1 });
        await FailAsync(context, OrmErrorCode.AlreadyExists, "ParcelEntity cannot be saved, because its key, or its place in a one-to-one relationship, is taken.");
        await using RouteContext other = CreateContext();
        other.Routes.Add(new RailRouteEntity { Origin = await FindAsync(other, "Oslo"), Destination = await FindAsync(other, "Rome") });

        await FailAsync(other, OrmErrorCode.AlreadyExists, "RailRouteEntity cannot be saved, because its key, or its place in a one-to-one relationship, is taken.");

        (await _database.ReadAsync(parcels)).Length.ShouldBe(3);
        (await _database.ReadAsync(routes)).Length.ShouldBe(1);
    }

    [Theory(DisplayName = "Cohesion Test [Orm.Graph] - Save edge: Should store nothing when the edge or one of its nodes is gone")]
    [InlineData("MATCH ()-[f:FLIGHT {id: 1}]->() DELETE f", OrmErrorCode.NotFound, "because its node or edge is not in the database any more.")]
    [InlineData("MATCH (:City)-[f:FLIGHT {id: 1}]->(b:City), (lima:City {name: 'Lima'}) DELETE f INSERT (lima)-[:FLIGHT {id: 1}]->(b)", OrmErrorCode.NotFound,
        "because its node or edge is not in the database any more.")]
    [InlineData("MATCH (c:City {name: 'Lima'}) DETACH DELETE c", OrmErrorCode.ReferenceNotFound, "because it refers to a node that is not in the database.")]
    public async Task SaveChangesAsync_RemovedByAnother_StoresNothing(string statement, OrmErrorCode code, string reason)
    {
        await using RouteContext context = CreateContext();
        FlightEntity flight = (await context.Flights.Where(f => f.Id == 1).FirstOrDefaultAsync())!;
        flight.Finish = await FindAsync(context, "Lima");
        (await FindAsync(context, "Rome")).Location = new Location(0, 0);
        await _database.ExecuteAsync(statement);
        string[] before = await _database.ReadAsync(flights);

        await FailAsync(context, code, $"FlightEntity cannot be saved, {reason}");

        (await _database.ReadAsync(flights)).ShouldBe(before);
        (await _database.ReadAsync("MATCH (c:City {name: 'Rome'}) RETURN c.locationLatitude")).ShouldBe(["41.9"]);
    }

    [Fact(DisplayName = "Cohesion Test [Orm.Graph] - Save edge: Should not give an edge another end without knowing all of its values")]
    public async Task SaveChangesAsync_UpdatedEdgeWithUnknownValue_NamesIt()
    {
        await using RouteContext context = CreateContext();
        VisitEntity visit = new Visit { Id = 1, Year = 2025 };
        (visit.Home, visit.Destination) = (await FindAsync(context, "Oslo"), await FindAsync(context, "Lima"));
        context.Visits.Update(visit);
        _database.Statements.Clear();

        (await Should.ThrowAsync<InvalidOperationException>(async () => await context.SaveChangesAsync())).Message.ShouldBe(
            "VisitEntity got another end and needs a new edge, but this context does not know what the stored one has for Note. Load the VisitEntity first.");

        _database.Statements.ShouldBeEmpty();
        visit.Note = "Sun";
        (await context.SaveChangesAsync()).ShouldBe(1);
        (await _database.ReadAsync("MATCH (a)-[v:VISIT]->(b) RETURN a.name, b.name, v.year, v.note")).ShouldBe(["Oslo, Lima, 2025, Sun"]);
    }

    [Fact(DisplayName = "Cohesion Test [Orm.Graph] - Save edge: Should change many edges of one node at once")]
    public async Task SaveChangesAsync_ManyEdgesAtOneNode_ChangesThem()
    {
        await using RouteContext context = CreateContext();
        CityEntity oslo = await FindAsync(context, "Oslo"), rome = await FindAsync(context, "Rome");
        FlightEntity[] many = [.. Enumerable.Range(1_000, 1_500).Select(id => new FlightEntity { Id = id, Start = oslo, Finish = rome })];
        Array.ForEach(many, context.Flights.Add);
        await context.SaveChangesAsync();
        foreach (FlightEntity flight in many)
        {
            (flight.Price, flight.Airline) = (flight.Id, flight.Id % 3 == 0 ? "Third" : null);
            if (flight.Id % 5 == 0)
            {
                context.Flights.Remove(flight);
            }
        }

        (await context.SaveChangesAsync()).ShouldBe(1_500);

        _database.Statements.Count.ShouldBe(1 + 2 + 1, "each save is one statement");
        (await _database.ReadAsync("MATCH (:City)-[f:FLIGHT]->(:City) WHERE f.id >= 1000 RETURN COUNT(*), COUNT(f.airline), SUM(f.price - f.id)")).ShouldBe(["1200, 400, 0"]);
    }

    private static async Task FailAsync(RouteContext context, OrmErrorCode code, string message)
    {
        OrmException error = await Should.ThrowAsync<OrmException>(async () => await context.SaveChangesAsync());
        error.Code.ShouldBe(code, error.ToString());
        error.Message.ShouldBe(message);
    }

    private static async Task<CityEntity> FindAsync(RouteContext context, string name) => (await context.Cities.FindAsync([name])).ShouldNotBeNull();

    private RouteContext CreateContext() => new(_database.Client);

    private sealed class RouteContext : GraphOrmContext
    {
        public RouteContext(GraphClient client)
            : base(client)
        {
        }

        public IOrmNavigationEntitySet<CityEntity> Cities => Set<CityEntity>();

        public IOrmNavigationEntitySet<RailRouteEntity> Routes => Set<RailRouteEntity>();

        public IOrmNavigationEntitySet<FlightEntity> Flights => Set<FlightEntity>();

        public IOrmNavigationEntitySet<ParcelEntity> Parcels => Set<ParcelEntity>();

        public IOrmNavigationEntitySet<VisitEntity> Visits => Set<VisitEntity>();

        protected override void ConfigureModel(GraphModelBuilder model)
        {
            model.Node<CityEntity>(city => city.HasKey(c => c.Name));
            model.Edge<RailRouteEntity>(route =>
            {
                route.From(r => r.Origin);
                route.To(r => r.Destination);
            });
            model.Edge<FlightEntity>(flight =>
            {
                flight.From(f => f.Start);
                flight.To(f => f.Finish);
            });
            model.Edge<ParcelEntity>(parcel =>
            {
                parcel.From(p => p.Sender);
                parcel.To(p => p.Receiver);
                parcel.HasKey(p => p.Receiver, p => p.Number);
            });
            model.Edge<VisitEntity>(visit =>
            {
                visit.From(v => v.Home);
                visit.To(v => v.Destination);
            });
        }
    }
}
