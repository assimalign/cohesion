using System;
using System.Linq;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Graph.Client;
using Assimalign.Cohesion.Orm;
using Assimalign.Cohesion.Orm.Tests.Shop;

namespace Assimalign.Cohesion.Database.Graph.Orm.Tests;

public sealed class GraphSaveVersionTests : SaveVersionTests<SaveFixture>
{
    private const string leases = "MATCH (t:Tenant)-[l:LEASE]->(f:Flat) RETURN l.number, t.name, f.id, l.rent, l.version ORDER BY l.number";

    private GraphTestDatabase Database => Data.Database;

    [Fact(DisplayName = "Cohesion Test [Orm.Graph] - Version: Should compare it in the statement that writes the node")]
    public async Task SaveChangesAsync_ChangedAndRemoved_SendsTheVersion()
    {
        await using DraftContext context = Data.CreateDrafts();
        DraftEntity draft = (await context.Drafts.FindAsync([1]))!;
        draft.Text = "Text";
        Database.Statements.Clear();

        await context.SaveChangesAsync();
        context.Drafts.Remove(draft);
        await context.SaveChangesAsync();

        Database.Statements.ShouldBe([
            """CALL () { FOR s IN @p0 MERGE (n:"Draft" {"id": s[0]}) ON CREATE SET n."id" = 2/0 ON MATCH SET n."version" = CASE WHEN n."version" = s[3] THEN s[1] ELSE 9/0 END, n."text" = s[2] }""",
            """CALL () { FOR s IN @p0 MERGE (n:"Draft" {"id": s[0]}) ON CREATE SET n."id" = 2/0 FILTER CASE WHEN n."version" = s[1] THEN TRUE ELSE 9/0 = 1 END FILTER CASE WHEN NOT EXISTS { (n)-[]-() } THEN TRUE ELSE 3/0 = 1 END DELETE n }"""
        ]);
    }

    [Fact(DisplayName = "Cohesion Test [Orm.Graph] - Version: Should not overwrite an edge that another save changed")]
    public async Task SaveChangesAsync_EdgeChangedByAnother_ReportsOutdated()
    {
        await using LeaseContext context = await CreateLeasesAsync();
        LeaseEntity[] both = [await FindAsync(context, 1), await FindAsync(context, 2)];
        await using LeaseContext other = new(Database.Client);
        (await FindAsync(other, 1)).Rent = 700;

        (await other.SaveChangesAsync()).ShouldBe(1);
        (both[0].Rent, both[1].Rent) = (800, 900);
        (await FailAsync(context, OrmErrorCode.Outdated)).Message.ShouldBe(
            "LeaseEntity cannot be saved, because its node or edge changed after this version of it was read. Read it again before saving.");
        (await Database.ReadAsync(leases)).ShouldBe(["1, Ada, 10, 700, 6", "2, Grace, 20, 600, 1"]);

        context.Leases.Remove(both[0]);
        await FailAsync(context, OrmErrorCode.Outdated);
        other.Leases.Remove(await FindAsync(other, 1));
        (await other.SaveChangesAsync()).ShouldBe(1);
        await FailAsync(context, OrmErrorCode.NotFound);
        (await Database.ReadAsync(leases)).ShouldBe(["2, Grace, 20, 600, 1"]);
    }

    [Fact(DisplayName = "Cohesion Test [Orm.Graph] - Version: Should count when another edge takes the place of the stored one")]
    public async Task SaveChangesAsync_EdgeWithAnotherEnd_CountsTheChange()
    {
        await using LeaseContext context = await CreateLeasesAsync();
        LeaseEntity lease = await FindAsync(context, 1);
        await using LeaseContext other = new(Database.Client);
        LeaseEntity same = await FindAsync(other, 1);
        lease.Tenant = same.Tenant = null;
        lease.Tenant = await context.Tenants.FindAsync(["Grace"]);
        same.Tenant = await other.Tenants.FindAsync(["Linus"]);

        (await context.SaveChangesAsync()).ShouldBe(1);

        lease.Version.ShouldBe(6);
        await FailAsync(other, OrmErrorCode.NotFound);
        (await Database.ReadAsync(leases)).ShouldBe(["1, Grace, 10, 500, 6", "2, Grace, 20, 600, 1"]);
    }

    [Fact(DisplayName = "Cohesion Test [Orm.Graph] - Version: Should count a changed relationship of the node that has it")]
    public async Task SaveChangesAsync_ChangedRelationship_CountsTheChange()
    {
        await using LeaseContext context = await CreateLeasesAsync();
        FlatEntity flat = (await context.Flats.Where(f => f.Id == 10).Include(f => f.Owner).FirstOrDefaultAsync())!;
        await using LeaseContext other = new(Database.Client);
        FlatEntity same = (await other.Flats.Where(f => f.Id == 10).Include(f => f.Owner).FirstOrDefaultAsync())!;
        flat.Owner = await context.Tenants.FindAsync(["Grace"]);
        same.Owner = null;

        (await context.SaveChangesAsync()).ShouldBe(1);

        flat.Version.ShouldBe(3);
        await FailAsync(other, OrmErrorCode.Outdated);
        (await Database.ReadAsync("MATCH (f:Flat)-[:OWNER]->(t:Tenant) RETURN f.id, t.name, f.version")).ShouldBe(["10, Grace, 3"]);
    }

    private static async Task<LeaseEntity> FindAsync(LeaseContext context, int number)
        => (await context.Leases.Where(l => l.Number == number).Include(l => l.Tenant).Include(l => l.Flat).FirstOrDefaultAsync())!;

    private async Task<LeaseContext> CreateLeasesAsync()
    {
        await Database.ExecuteAsync("""
            INSERT (ada:Tenant {name: 'Ada'}), (grace:Tenant {name: 'Grace'}), (:Tenant {name: 'Linus'}), (ten:Flat {id: 10, version: 2}), (twenty:Flat {id: 20, version: 1}),
                (ada)-[:LEASE {number: 1, rent: 500, version: 5}]->(ten), (grace)-[:LEASE {number: 2, rent: 600, version: 1}]->(twenty), (ten)-[:OWNER]->(ada)
            """);
        return new LeaseContext(Database.Client);
    }

    private sealed class LeaseContext : GraphOrmContext
    {
        public LeaseContext(GraphClient client)
            : base(client)
        {
        }

        public IOrmNavigationEntitySet<TenantEntity> Tenants => Set<TenantEntity>();

        public IOrmNavigationEntitySet<FlatEntity> Flats => Set<FlatEntity>();

        public IOrmNavigationEntitySet<LeaseEntity> Leases => Set<LeaseEntity>();

        protected override void ConfigureModel(GraphModelBuilder model)
        {
            model.Node<TenantEntity>(tenant => tenant.HasKey(t => t.Name));
            model.Node<FlatEntity>(flat =>
            {
                flat.HasVersion(f => f.Version);
                flat.HasOne(f => f.Owner).WithMany();
            });
            model.Edge<LeaseEntity>(lease =>
            {
                lease.HasKey(l => l.Number);
                lease.HasVersion(l => l.Version);
                lease.From(l => l.Tenant);
                lease.To(l => l.Flat);
            });
        }
    }
}

[OrmEntity]
internal sealed partial class TenantEntity
{
    public string Name { get; set; } = string.Empty;
}

[OrmEntity]
internal sealed partial class FlatEntity
{
    public int Id { get; set; }

    public TenantEntity? Owner { get; set; }

    public int Version { get; set; }
}

[OrmEntity]
internal sealed partial class LeaseEntity
{
    public int Number { get; set; }

    public TenantEntity? Tenant { get; set; }

    public FlatEntity? Flat { get; set; }

    public int Rent { get; set; }

    public long Version { get; set; }
}
