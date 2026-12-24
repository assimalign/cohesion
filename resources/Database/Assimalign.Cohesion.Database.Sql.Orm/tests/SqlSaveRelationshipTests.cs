using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Orm;
using Assimalign.Cohesion.Orm.Tests.Shop;

namespace Assimalign.Cohesion.Database.Sql.Orm.Tests;

public class SqlSaveRelationshipTests : IAsyncLifetime
{
    private const string orders = """SELECT "Id", "CustomerId" FROM "Order" ORDER BY "Id" """;
    private const string pairs = """SELECT * FROM "ProductTopic" ORDER BY "ProductsSku", "TopicsId" """;

    private SqlTestDatabase _database = null!;

    public async Task InitializeAsync() => _database = await SqlTestDatabase.CreateAsync(ShopContext.Script, ShopContext.Rows, CrewContext.Script, CrewContext.Rows);

    public async Task DisposeAsync() => await _database.DisposeAsync();

    [Fact(DisplayName = "Cohesion Test [Orm.Sql] - Save: Should insert what was added to a loaded list, and set the other side")]
    public async Task SaveChangesAsync_NewEntityInList_InsertsItWithTheForeignKey()
    {
        await using ShopContext shop = new(_database.Client);
        CustomerEntity grace = await GetCustomerAsync(shop, 2);
        OrderEntity order = new() { Id = 30, Total = 1.5m };
        grace.Orders!.Add(order);

        (await shop.SaveChangesAsync()).ShouldBe(1);

        (await _database.ExecuteAsync(orders)).ShouldBe(["10, 1", "11, 1", "12, 2", "13, NULL", "30, 2"]);
        order.Customer.ShouldBeSameAs(grace);
        (await shop.Orders.FindAsync([30])).ShouldBeSameAs(order);
    }

    [Theory(DisplayName = "Cohesion Test [Orm.Sql] - Save: Should move an entity to another one from either side")]
    [InlineData("lists")]
    [InlineData("new list")]
    [InlineData("reference")]
    [InlineData("everything")]
    public async Task SaveChangesAsync_MovedEntity_ChangesTheForeignKeyAndBothSides(string way)
    {
        await using ShopContext shop = new(_database.Client);
        CustomerEntity ada = await GetCustomerAsync(shop, 1);
        CustomerEntity grace = await GetCustomerAsync(shop, 2);
        OrderEntity order = ada.Orders!.Single(o => o.Id == 10);
        if (way is "lists" or "everything")
        {
            ada.Orders!.Remove(order);
        }

        if (way != "reference")
        {
            grace.Orders!.Add(order);
        }

        if (way is "reference" or "everything")
        {
            order.Customer = grace;
        }

        _database.Statements.Clear();

        (await shop.SaveChangesAsync()).ShouldBe(1);

        _database.Statements.ShouldBe(["""UPDATE "Order" SET "CustomerId" = @p0 WHERE "Id" = @p1"""]);
        (await _database.ExecuteAsync(orders)).ShouldBe(["10, 2", "11, 1", "12, 2", "13, NULL"]);
        order.Customer.ShouldBeSameAs(grace);
        ShopFixture.Name(ada.Orders!).ShouldBe("Order 11");
        ShopFixture.Name(grace.Orders!).ShouldBe("Order 12, Order 10");
        (await shop.SaveChangesAsync()).ShouldBe(0);
    }

    [Theory(DisplayName = "Cohesion Test [Orm.Sql] - Save: Should end an optional relationship from either side")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SaveChangesAsync_EndedRelationship_ClearsTheForeignKey(bool fromList)
    {
        await using ShopContext shop = new(_database.Client);
        CustomerEntity ada = await GetCustomerAsync(shop, 1);
        OrderEntity order = ada.Orders!.Single(o => o.Id == 10);
        if (fromList)
        {
            ada.Orders!.Remove(order);
        }
        else
        {
            order.Customer = null;
        }

        (await shop.SaveChangesAsync()).ShouldBe(1);

        (await _database.ExecuteAsync(orders)).ShouldBe(["10, NULL", "11, 1", "12, 2", "13, NULL"]);
        order.Customer.ShouldBeNull();
        ShopFixture.Name(ada.Orders!).ShouldBe("Order 11");
    }

    [Fact(DisplayName = "Cohesion Test [Orm.Sql] - Save: Should delete what was taken away from the entity that its key names")]
    public async Task SaveChangesAsync_EntityWithRelatedKeyTakenAway_DeletesIt()
    {
        await using ShopContext shop = new(_database.Client);
        OrderEntity order = (await shop.Orders.Where(o => o.Id == 10).Include(o => o.Lines).FirstOrDefaultAsync())!;
        OrderLineEntity line = order.Lines!.Single(l => l.Number == 1);
        order.Lines!.Remove(line);
        order.Lines.Add(new OrderLineEntity(null, 3, 7, "MUG", null));

        (await shop.SaveChangesAsync()).ShouldBe(2);

        (await _database.ExecuteAsync("""SELECT * FROM "OrderLine" WHERE "OrderId" = 10 ORDER BY "Number" """)).ShouldBe(["10, 2, 3, PEN", "10, 3, 7, MUG"]);
        order.Lines.Select(l => l.Order).ShouldAllBe(o => o == order);
        (await shop.Set<OrderLineEntity>().FindAsync([10, 1])).ShouldBeNull();
    }

    [Fact(DisplayName = "Cohesion Test [Orm.Sql] - Save: Should follow the property for the foreign key when only it changed")]
    public async Task SaveChangesAsync_ChangedForeignKeyProperty_MovesTheEntity()
    {
        await using CrewContext crews = new(_database.Client);
        List<CrewEntity> all = await crews.Crews.OrderBy(c => c.Id).Include(c => c.Members).ToListAsync();
        MemberEntity ben = all[0].Members!.Single(m => m.Id == 2);
        ben.CrewId = 2;
        ben.Mentor = await crews.Members.FindAsync([3]);
        MemberEntity dan = new() { Id = 4, Name = "Dan", CrewId = 2 };
        crews.Members.Add(dan);

        (await crews.SaveChangesAsync()).ShouldBe(2);

        (await _database.ExecuteAsync("""SELECT "Id", "CrewId", "MentorId" FROM "Member" ORDER BY "Id" """)).ShouldBe(["1, 1, NULL", "2, 2, 3", "3, 2, 1", "4, 2, NULL"]);
        ben.Crew.ShouldBeSameAs(all[1]);
        dan.Crew.ShouldBeSameAs(all[1]);
        all.Select(c => string.Join(", ", c.Members!.Select(m => m.Name))).ShouldBe(["Ann", "Cleo, Ben, Dan"]);
        (await crews.SaveChangesAsync()).ShouldBe(0);
    }

    [Fact(DisplayName = "Cohesion Test [Orm.Sql] - Save: Should let the relationship win over the property for its foreign key")]
    public async Task SaveChangesAsync_ReferenceAndPropertyDiffer_FollowsTheReference()
    {
        await using CrewContext crews = new(_database.Client);
        CrewEntity green = new() { Id = 3, Name = "Green" };
        MemberEntity ann = (await crews.Members.FindAsync([1]))!;
        ann.CrewId = 2;
        ann.Crew = green;

        (await crews.SaveChangesAsync()).ShouldBe(2);

        (await _database.ExecuteAsync("""SELECT "CrewId" FROM "Member" WHERE "Id" = 1""")).ShouldBe(["3"]);
        ann.CrewId.ShouldBe(3);
        green.Members.ShouldBeNull("the list was not loaded");
    }

    [Fact(DisplayName = "Cohesion Test [Orm.Sql] - Save: Should keep the foreign key when the entity is taken away and gets another one by its property")]
    public async Task SaveChangesAsync_TakenAwayWithNewForeignKey_MovesTheEntity()
    {
        await using CrewContext crews = new(_database.Client);
        CrewEntity red = (await crews.Crews.Where(c => c.Id == 1).Include(c => c.Members).FirstOrDefaultAsync())!;
        MemberEntity ben = red.Members!.Single(m => m.Id == 2);
        red.Members!.Remove(ben);
        ben.CrewId = 2;

        (await crews.SaveChangesAsync()).ShouldBe(1);

        (await _database.ExecuteAsync("""SELECT "CrewId" FROM "Member" WHERE "Id" = 2""")).ShouldBe(["2"]);
        ben.Crew.ShouldBeNull("the other crew was not loaded");
    }

    [Fact(DisplayName = "Cohesion Test [Orm.Sql] - Save: Should refuse to leave an entity without one that it needs")]
    public async Task SaveChangesAsync_TakenAwayWithoutAnother_Throws()
    {
        await using CrewContext crews = new(_database.Client);
        CrewEntity red = (await crews.Crews.Where(c => c.Id == 1).Include(c => c.Members).FirstOrDefaultAsync())!;
        MemberEntity ben = red.Members!.Single(m => m.Id == 2);
        red.Members!.Remove(ben);
        _database.Statements.Clear();

        (await Should.ThrowAsync<InvalidOperationException>(async () => await crews.SaveChangesAsync())).Message.ShouldBe(
            "MemberEntity.CrewId needs a value, and this MemberEntity was taken away from its CrewEntity without getting another one. Remove it, or give it another one.");

        _database.Statements.ShouldBeEmpty();
        BadgeEntity badge = (await crews.Badges.FindAsync(["B2"]))!;
        badge.Member.ShouldBeNull();
        crews.Badges.Remove(badge);
        crews.Members.Remove(ben);
        (await crews.SaveChangesAsync()).ShouldBe(2);
        (await _database.ExecuteAsync("""SELECT "Id" FROM "Member" ORDER BY "Id" """)).ShouldBe(["1", "3"]);
    }

    [Fact(DisplayName = "Cohesion Test [Orm.Sql] - Save: Should add and remove pairs of a many-to-many relationship from both sides")]
    public async Task SaveChangesAsync_ChangedPairs_WritesTheJoinTable()
    {
        await using ShopContext shop = new(_database.Client);
        List<ProductEntity> products = await shop.Products.OrderBy(p => p.Sku).Include(p => p.Topics, t => t.Include(t => t.Products)).ToListAsync();
        TopicEntity empty = (await shop.Set<TopicEntity>().Where(t => t.Id == 3).Include(t => t.Products).FirstOrDefaultAsync())!;
        var (book, mug, pen) = (products[0], products[1], products[2]);
        TopicEntity writing = pen.Topics!.Single();
        book.Topics!.RemoveAll(t => t.Id == 1);
        mug.Topics!.Add(empty);
        empty.Products!.AddRange([pen, mug]);
        writing.Products!.Remove(pen);
        _database.Statements.Clear();

        int count = await shop.SaveChangesAsync();

        count.ShouldBe(4, "two products and two topics have another list");
        _database.Statements.Count.ShouldBe(5, "two rows to delete, and one request for both new rows");
        (await _database.ExecuteAsync(pairs)).ShouldBe(["BOOK, 2", "MUG, 3", "PEN, 3"]);
        products.Select(p => ShopFixture.Name(p.Topics!)).ShouldBe(["Writing", "Empty", "Empty"]);
        ShopFixture.Name(empty.Products!).ShouldBe("PEN, MUG");
        ShopFixture.Name(writing.Products!).ShouldBe("BOOK");
        (await shop.SaveChangesAsync()).ShouldBe(0);
    }

    [Fact(DisplayName = "Cohesion Test [Orm.Sql] - Save: Should delete the pairs of a removed entity that were never loaded")]
    public async Task SaveChangesAsync_RemovedEntityWithPairs_DeletesThemFirst()
    {
        await using ShopContext shop = new(_database.Client);
        TopicEntity reading = (await shop.Set<TopicEntity>().FindAsync([1]))!;
        ProductEntity pen = (await shop.Products.Where(p => p.Sku == "PEN").Include(p => p.Topics).FirstOrDefaultAsync())!;
        shop.Set<TopicEntity>().Remove(reading);
        shop.Set<TopicEntity>().Remove(pen.Topics!.Single());

        (await shop.SaveChangesAsync()).ShouldBe(2);

        (await _database.ExecuteAsync(pairs)).ShouldBeEmpty();
        pen.Topics!.ShouldBeEmpty("a removed entity leaves the lists");
    }

    [Fact(DisplayName = "Cohesion Test [Orm.Sql] - Save: Should insert and delete a tree in the right order")]
    public async Task SaveChangesAsync_Tree_InsertsParentsFirstAndDeletesThemLast()
    {
        CustomerEntity CreateCustomer(int id, params CustomerEntity[] referred) => new() { Id = new CustomerId(id), Name = $"C{id}", Referred = [.. referred] };
        CustomerEntity root = CreateCustomer(20, CreateCustomer(23, CreateCustomer(21)), CreateCustomer(22));
        await using (ShopContext shop = new(_database.Client))
        {
            shop.Customers.Add(root.Referred![0].Referred![0]);
            shop.Customers.Add(root);

            (await shop.SaveChangesAsync()).ShouldBe(4);

            _database.Statements.Count.ShouldBe(1, "a single statement inserts all rows of the tree");
            (await _database.ExecuteAsync("""SELECT "Id", "ReferrerId" FROM "Customer" WHERE "Id" >= 20 ORDER BY "Id" """)).ShouldBe(["20, NULL", "21, 23", "22, 20", "23, 20"]);
        }

        await using (ShopContext shop = new(_database.Client))
        {
            foreach (int id in new[] { 20, 22, 23, 21 })
            {
                shop.Customers.Remove((await shop.Customers.FindAsync([new CustomerId(id)]))!);
            }

            (await shop.SaveChangesAsync()).ShouldBe(4);

            (await _database.ExecuteAsync("""SELECT COUNT(*) FROM "Customer" WHERE "Id" >= 20""")).ShouldBe(["0"]);
        }
    }

    [Fact(DisplayName = "Cohesion Test [Orm.Sql] - Save: Should delete a whole graph in any order of the calls")]
    public async Task SaveChangesAsync_RemovedGraph_DeletesDependentsFirst()
    {
        await using ShopContext shop = new(_database.Client);
        CustomerEntity ada = (await shop.Customers.Where(c => c.Name == "Ada").Include(c => c.Profile).Include(c => c.Referred)
            .Include(c => c.Orders, o => o.Include(o => o.Lines)).FirstOrDefaultAsync())!;
        shop.Customers.Remove(ada);
        ada.Referred!.Clear();
        foreach (OrderEntity order in ada.Orders!)
        {
            shop.Orders.Remove(order);
            order.Lines!.ForEach(shop.Set<OrderLineEntity>().Remove);
        }

        int count = await shop.SaveChangesAsync();

        count.ShouldBe(9, "a customer with its profile, two orders with three lines, and two customers that lose their referrer");
        (await _database.ExecuteAsync("""SELECT "Id", "ReferrerId" FROM "Customer" """)).ShouldBe(["2, NULL", "3, NULL"], ignoreOrder: true);
        (await _database.ExecuteAsync(orders)).ShouldBe(["12, 2", "13, NULL"]);
    }

    [Fact(DisplayName = "Cohesion Test [Orm.Sql] - Save: Should replace an entity by a new one with the same key")]
    public async Task SaveChangesAsync_RemovedAndAddedWithOneKey_DeletesFirst()
    {
        await using ShopContext shop = new(_database.Client);
        OrderEntity old = (await shop.Orders.Where(o => o.Id == 12).Include(o => o.Lines).FirstOrDefaultAsync())!;
        old.Lines!.ForEach(shop.Set<OrderLineEntity>().Remove);
        shop.Orders.Remove(old);
        OrderEntity order = new() { Id = 12, Total = 7.5m, Lines = [new OrderLineEntity(null, 1, 9, "MUG", null)] };
        shop.Orders.Add(order);

        (await shop.SaveChangesAsync()).ShouldBe(4);

        (await _database.ExecuteAsync("""SELECT "Total", "CustomerId" FROM "Order" WHERE "Id" = 12""")).ShouldBe(["7.5, NULL"]);
        (await _database.ExecuteAsync("""SELECT * FROM "OrderLine" WHERE "OrderId" = 12""")).ShouldBe(["12, 1, 9, MUG"]);
        (await shop.Orders.FindAsync([12])).ShouldBeSameAs(order);
    }

    [Fact(DisplayName = "Cohesion Test [Orm.Sql] - Save: Should free a one-to-one relationship before another entity takes it")]
    public async Task SaveChangesAsync_OneToOneTaken_ReleasesTheOldOneFirst()
    {
        await using CrewContext crews = new(_database.Client);
        MemberEntity ann = (await crews.Members.Where(m => m.Id == 1).Include(m => m.Badge).FirstOrDefaultAsync())!;
        BadgeEntity old = ann.Badge!;
        BadgeEntity spare = (await crews.Badges.FindAsync(["X0"]))!;
        ann.Badge = spare;

        (await crews.SaveChangesAsync()).ShouldBe(2);

        (await _database.ExecuteAsync("""SELECT * FROM "Badge" ORDER BY "Code" """)).ShouldBe(["A1, NULL", "B2, 2", "X0, 1"]);
        old.Member.ShouldBeNull();
        old.MemberId.ShouldBeNull();
        spare.Member.ShouldBeSameAs(ann);
        spare.MemberId.ShouldBe(1);
    }

    [Fact(DisplayName = "Cohesion Test [Orm.Sql] - Save: Should refuse new rows that wait for each other")]
    public async Task SaveChangesAsync_CircleOfNewRows_Throws()
    {
        await using ShopContext shop = new(_database.Client);
        CustomerEntity first = new() { Id = new CustomerId(30), Name = "First" };
        CustomerEntity second = new() { Id = new CustomerId(31), Name = "Second", Referrer = first };
        first.Referrer = second;
        shop.Customers.Add(first);

        (await Should.ThrowAsync<InvalidOperationException>(async () => await shop.SaveChangesAsync())).Message.ShouldBe(
            "These new or changed rows wait for each other, so none of them can go first: CustomerEntity. Set one of the relationships in a second save.");

        _database.Statements.ShouldBeEmpty();
        first.Referrer = null;
        shop.Customers.Add(second);
        (await shop.SaveChangesAsync()).ShouldBe(2);
        first.Referrer = second;
        (await shop.SaveChangesAsync()).ShouldBe(1);
        (await _database.ExecuteAsync("""SELECT "Id", "ReferrerId" FROM "Customer" WHERE "Id" >= 30 ORDER BY "Id" """)).ShouldBe(["30, 31", "31, 30"]);
    }

    [Fact(DisplayName = "Cohesion Test [Orm.Sql] - Save: Should refuse two different objects for one relationship")]
    public async Task SaveChangesAsync_ContradictingSides_Throws()
    {
        await using ShopContext shop = new(_database.Client);
        CustomerEntity ada = await GetCustomerAsync(shop, 1);
        CustomerEntity grace = await GetCustomerAsync(shop, 2);
        ada.Orders!.Add(new OrderEntity { Id = 30, Customer = grace });

        (await Should.ThrowAsync<InvalidOperationException>(async () => await shop.SaveChangesAsync())).Message.ShouldBe(
            "This OrderEntity got two different objects of CustomerEntity for one relationship. Set the relationship on one side only, or the same on both.");
    }

    [Fact(DisplayName = "Cohesion Test [Orm.Sql] - Save: Should save an entity that refers to itself")]
    public async Task SaveChangesAsync_EntityRefersToItself_InsertsIt()
    {
        await using ShopContext shop = new(_database.Client);
        CustomerEntity narcissus = new() { Id = new CustomerId(40), Name = "Narcissus" };
        narcissus.Referrer = narcissus;
        shop.Customers.Add(narcissus);

        (await shop.SaveChangesAsync()).ShouldBe(1);
        shop.Customers.Remove(narcissus);
        (await shop.SaveChangesAsync()).ShouldBe(1);

        (await _database.ExecuteAsync("""SELECT COUNT(*) FROM "Customer" WHERE "Id" = 40""")).ShouldBe(["0"]);
    }

    private static async Task<CustomerEntity> GetCustomerAsync(ShopContext shop, int id)
        => (await shop.Customers.Where(c => c.Id == new CustomerId(id)).Include(c => c.Orders).FirstOrDefaultAsync())!;
}
