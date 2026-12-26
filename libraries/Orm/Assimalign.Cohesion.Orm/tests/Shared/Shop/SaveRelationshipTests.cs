using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

// Deviates from the repo RootNamespace rule per design decision: database tests share the same expectations.
namespace Assimalign.Cohesion.Orm.Tests.Shop;

/// <summary>
/// Saves entities that lead to others. The class with the tests of a database derives from it.
/// </summary>
/// <typeparam name="TData">The database.</typeparam>
public abstract class SaveRelationshipTests<TData> : SaveTestBase<TData> where TData : SaveData, new()
{
    [Fact(DisplayName = "Cohesion Test [Orm] - Save: Should save a new entity with everything that it leads to")]
    public async Task SaveChangesAsync_NewGraph_StoresAllOfIt()
    {
        await using IOrmContext shop = Data.CreateShop();
        ProductEntity ink = new() { Sku = "INK", Name = "Ink", Weight = 0.2, Topics = [new TopicEntity { Id = 9, Name = "Drawing" }] };
        ProductEntity pen = (await shop.Products.FindAsync(["PEN"]))!;
        CustomerEntity donald = new()
        {
            Id = new CustomerId(8),
            Name = "Donald",
            Profile = new CustomerProfileEntity { Id = new CustomerId(8), Biography = "Writes books.", Age = 88 },
            Referrer = new CustomerEntity { Id = new CustomerId(9), Name = "Edsger" },
            Orders =
            [
                new OrderEntity { Id = 30, Total = 3.5m, Lines = [new OrderLineEntity(null, 1, 5, "INK", ink), new OrderLineEntity(null, 2, 1, "PEN", pen)] },
                new OrderEntity { Id = 31, Total = 4.25m }
            ]
        };
        shop.Customers.Add(donald);

        (await shop.SaveChangesAsync()).ShouldBe(9);

        (await SaveData.ReadAsync(Data.CreateShop(), s => s.Customers.Where(c => c.Id == donald.Id || c.Name == "Edsger").OrderBy(c => c.Id).Include(c => c.Profile)
            .Include(c => c.Referrer), c => $"{c.Name} {c.Referrer?.Name}, {c.Profile?.Biography} {c.Profile?.Age}")).ShouldBe(["Donald Edsger, Writes books. 88", "Edsger ,  "]);
        (await SaveData.ReadAsync(Data.CreateShop(), s => s.Orders.Where(o => o.Id >= 30).OrderBy(o => o.Id).Include(o => o.Customer)
            .Include(o => o.Lines!.OrderBy(l => l.Number)).ThenInclude(l => l.Product).ThenInclude(p => p.Topics), DescribeOrder))
            .ShouldBe(["30 Donald 3.5: 1 5 INK Drawing; 2 1 PEN Writing", "31 Donald 4.25: "]);
        donald.Profile.Customer.ShouldBeSameAs(donald);
        donald.Orders.ShouldAllBe(order => order.Customer == donald);
        donald.Orders[0].Lines!.ShouldAllBe(line => line.Order == donald.Orders[0]);
        (await shop.SaveChangesAsync()).ShouldBe(0);

        static string DescribeOrder(OrderEntity order) => FormattableString.Invariant($"{order.Id} {order.Customer?.Name} {order.Total:0.##}: ")
            + string.Join("; ", order.Lines!.Select(line => $"{line.Number} {line.Quantity} {line.Product!.Sku} {ShopData.Name(line.Product.Topics!)}"));
    }

    [Fact(DisplayName = "Cohesion Test [Orm] - Save: Should store what was added to a loaded list, and set the other side")]
    public async Task SaveChangesAsync_NewEntityInList_StoresItWithTheReference()
    {
        await using IOrmContext shop = Data.CreateShop();
        CustomerEntity grace = await GetCustomerAsync(shop, 2);
        OrderEntity order = new() { Id = 30, Total = 1.5m };
        grace.Orders!.Add(order);

        (await shop.SaveChangesAsync()).ShouldBe(1);

        (await Data.ReadOrdersAsync()).ShouldBe(["10 Ada", "11 Ada", "12 Grace", "13 ", "30 Grace"]);
        order.Customer.ShouldBeSameAs(grace);
        (await shop.Orders.FindAsync([30])).ShouldBeSameAs(order);
    }

    [Theory(DisplayName = "Cohesion Test [Orm] - Save: Should move an entity to another one from either side")]
    [InlineData("lists")]
    [InlineData("new list")]
    [InlineData("reference")]
    [InlineData("everything")]
    public async Task SaveChangesAsync_MovedEntity_ChangesBothSides(string way)
    {
        await using IOrmContext shop = Data.CreateShop();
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

        Data.Statements.Clear();

        (await shop.SaveChangesAsync()).ShouldBe(1);

        Data.Statements.Count.ShouldBe(1);
        (await Data.ReadOrdersAsync()).ShouldBe(["10 Grace", "11 Ada", "12 Grace", "13 "]);
        order.Customer.ShouldBeSameAs(grace);
        ShopData.Name(ada.Orders!).ShouldBe("Order 11");
        ShopData.Name(grace.Orders!).ShouldBe("Order 12, Order 10");
        (await shop.SaveChangesAsync()).ShouldBe(0);
    }

    [Theory(DisplayName = "Cohesion Test [Orm] - Save: Should end an optional relationship from either side")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SaveChangesAsync_EndedRelationship_ClearsTheReference(bool fromList)
    {
        await using IOrmContext shop = Data.CreateShop();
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

        (await Data.ReadOrdersAsync()).ShouldBe(["10 ", "11 Ada", "12 Grace", "13 "]);
        order.Customer.ShouldBeNull();
        ShopData.Name(ada.Orders!).ShouldBe("Order 11");
    }

    [Fact(DisplayName = "Cohesion Test [Orm] - Save: Should remove what was taken away from the entity that its key names")]
    public async Task SaveChangesAsync_EntityWithRelatedKeyTakenAway_RemovesIt()
    {
        await using IOrmContext shop = Data.CreateShop();
        OrderEntity order = (await shop.Orders.Where(o => o.Id == 10).Include(o => o.Lines).FirstOrDefaultAsync())!;
        order.Lines!.Remove(order.Lines.Single(l => l.Number == 1));
        order.Lines.Add(new OrderLineEntity(null, 3, 7, "MUG", await shop.Products.FindAsync(["MUG"])));

        (await shop.SaveChangesAsync()).ShouldBe(2);

        (await ReadLinesAsync(10)).ShouldBe(["2 3 PEN", "3 7 MUG"]);
        order.Lines.ShouldAllBe(line => line.Order == order);
        (await shop.Lines.FindAsync([10, 1])).ShouldBeNull();
    }

    [Theory(DisplayName = "Cohesion Test [Orm] - Save: Should not save a new entity that only a removed one leads to")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SaveChangesAsync_NewEntityOfRemovedOne_DoesNotStoreIt(bool isTakenAway)
    {
        await using IOrmContext shop = Data.CreateShop();
        OrderEntity order = (await shop.Orders.Where(o => o.Id == 10).Include(o => o.Lines).FirstOrDefaultAsync())!;
        OrderLineEntity line = order.Lines!.Single(l => l.Number == 1);
        line.Product = new ProductEntity { Sku = "INK", Name = "Ink" };
        if (isTakenAway)
        {
            order.Lines!.Remove(line);
        }
        else
        {
            shop.Lines.Remove(line);
        }

        (await shop.SaveChangesAsync()).ShouldBe(1);

        (await ReadLinesAsync(10)).ShouldBe(["2 3 PEN"]);
        await using IOrmContext other = Data.CreateShop();
        (await other.Products.FindAsync(["INK"])).ShouldBeNull();
    }

    [Fact(DisplayName = "Cohesion Test [Orm] - Save: Should add and remove pairs of a many-to-many relationship from both sides")]
    public async Task SaveChangesAsync_ChangedPairs_StoresThem()
    {
        await using IOrmContext shop = Data.CreateShop();
        List<ProductEntity> products = await shop.Products.OrderBy(p => p.Sku).Include(p => p.Topics).ThenInclude(t => t.Products).ToListAsync();
        TopicEntity empty = (await shop.Topics.Where(t => t.Id == 3).Include(t => t.Products).FirstOrDefaultAsync())!;
        var (book, mug, pen) = (products[0], products[1], products[2]);
        TopicEntity writing = pen.Topics!.Single();
        book.Topics!.RemoveAll(t => t.Id == 1);
        mug.Topics!.Add(empty);
        empty.Products!.AddRange([pen, mug]);
        writing.Products!.Remove(pen);

        (await shop.SaveChangesAsync()).ShouldBe(4, "two products and two topics have another list");

        (await SaveData.ReadAsync(Data.CreateShop(), s => s.Products.OrderBy(p => p.Sku).Include(p => p.Topics), p => $"{p.Sku} {ShopData.Name(p.Topics!)}"))
            .ShouldBe(["BOOK Writing", "MUG Empty", "PEN Empty"]);
        products.Select(p => ShopData.Name(p.Topics!)).ShouldBe(["Writing", "Empty", "Empty"]);
        ShopData.Name(empty.Products!).ShouldBe("PEN, MUG");
        ShopData.Name(writing.Products!).ShouldBe("BOOK");
        (await shop.SaveChangesAsync()).ShouldBe(0);
    }

    [Fact(DisplayName = "Cohesion Test [Orm] - Save: Should add a whole tree with one request, and remove it in any order")]
    public async Task SaveChangesAsync_Tree_StoresAndRemovesIt()
    {
        CustomerEntity CreateCustomer(int id, params CustomerEntity[] referred) => new() { Id = new CustomerId(id), Name = $"C{id}", Referred = [.. referred] };
        CustomerEntity root = CreateCustomer(20, CreateCustomer(23, CreateCustomer(21)), CreateCustomer(22));
        await using (IOrmContext shop = Data.CreateShop())
        {
            shop.Customers.Add(root.Referred![0].Referred![0]);
            shop.Customers.Add(root);

            (await shop.SaveChangesAsync()).ShouldBe(4);

            Data.Statements.Count.ShouldBe(1);
        }

        (await SaveData.ReadAsync(Data.CreateShop(), s => s.Customers.Where(c => c.Name.StartsWith("C")).OrderBy(c => c.Id).Include(c => c.Referrer),
            c => $"{c.Name} {c.Referrer?.Name}")).ShouldBe(["C20 ", "C21 C23", "C22 C20", "C23 C20"]);
        await using (IOrmContext shop = Data.CreateShop())
        {
            foreach (int id in new[] { 20, 22, 23, 21 })
            {
                shop.Customers.Remove((await shop.Customers.FindAsync([new CustomerId(id)]))!);
            }

            (await shop.SaveChangesAsync()).ShouldBe(4);
        }

        (await SaveData.ReadAsync(Data.CreateShop(), s => s.Customers.OrderBy(c => c.Id), c => c.Name)).ShouldBe(["Ada", "Grace", "Linus"]);
    }

    [Fact(DisplayName = "Cohesion Test [Orm] - Save: Should remove a whole graph in any order of the calls")]
    public async Task SaveChangesAsync_RemovedGraph_RemovesAllOfIt()
    {
        await using IOrmContext shop = Data.CreateShop();
        CustomerEntity ada = (await shop.Customers.Where(c => c.Name == "Ada").Include(c => c.Profile).Include(c => c.Referred)
            .Include(c => c.Orders).ThenInclude(o => o.Lines).FirstOrDefaultAsync())!;
        shop.Customers.Remove(ada);
        shop.Set<CustomerProfileEntity>().Remove(ada.Profile!);
        ada.Referred!.Clear();
        foreach (OrderEntity order in ada.Orders!)
        {
            shop.Orders.Remove(order);
            order.Lines!.ForEach(shop.Lines.Remove);
        }

        int count = await shop.SaveChangesAsync();

        count.ShouldBe(9, "a customer with its profile, two orders with three lines, and two customers that lose their referrer");
        (await SaveData.ReadAsync(Data.CreateShop(), s => s.Customers.OrderBy(c => c.Id).Include(c => c.Referrer), c => $"{c.Name} {c.Referrer?.Name}"))
            .ShouldBe(["Grace ", "Linus "]);
        (await Data.ReadOrdersAsync()).ShouldBe(["12 Grace", "13 "]);
        (await SaveData.ReadAsync(Data.CreateShop(), s => s.Lines, l => l.ProductSku)).ShouldBe(["BOOK"]);
        await using IOrmContext other = Data.CreateShop();
        (await other.Set<CustomerProfileEntity>().FindAsync([ada.Id])).ShouldBeNull();
    }

    [Fact(DisplayName = "Cohesion Test [Orm] - Save: Should replace an entity by a new one with the same key")]
    public async Task SaveChangesAsync_RemovedAndAddedWithOneKey_RemovesFirst()
    {
        await using IOrmContext shop = Data.CreateShop();
        OrderEntity old = (await shop.Orders.Where(o => o.Id == 12).Include(o => o.Lines).FirstOrDefaultAsync())!;
        old.Lines!.ForEach(shop.Lines.Remove);
        shop.Orders.Remove(old);
        OrderEntity order = new() { Id = 12, Total = 7.5m, Lines = [new OrderLineEntity(null, 1, 9, "MUG", await shop.Products.FindAsync(["MUG"]))] };
        shop.Orders.Add(order);

        (await shop.SaveChangesAsync()).ShouldBe(4);

        (await Data.ReadOrdersAsync())[2].ShouldBe("12 ");
        (await ReadLinesAsync(12)).ShouldBe(["1 9 MUG"]);
        (await shop.Orders.FindAsync([12])).ShouldBeSameAs(order);
    }

    [Theory(DisplayName = "Cohesion Test [Orm] - Save: Should free a one-to-one relationship before another entity takes it")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SaveChangesAsync_OneToOneTaken_ReleasesTheOldOneFirst(bool isLoadedFirst)
    {
        await using IOrmContext crews = Data.CreateCrews();
        BadgeEntity? spare = isLoadedFirst ? await crews.Badges.FindAsync(["X0"]) : null;
        MemberEntity ann = (await crews.Members.Where(m => m.Id == 1).Include(m => m.Badge).FirstOrDefaultAsync())!;
        BadgeEntity old = ann.Badge!;
        spare ??= (await crews.Badges.FindAsync(["X0"]))!;
        ann.Badge = spare;

        (await crews.SaveChangesAsync()).ShouldBe(2);

        (await Data.ReadBadgesAsync()).ShouldBe(["A1 ", "B2 Ben", "X0 Ann"]);
        old.Member.ShouldBeNull();
        spare.Member.ShouldBeSameAs(ann);
    }

    [Theory(DisplayName = "Cohesion Test [Orm] - Save: Should pass a one-to-one relationship on when another entity gives it up in the same save")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SaveChangesAsync_OneToOnePassedOn_StoresBoth(bool isTakerLoadedFirst)
    {
        await using IOrmContext crews = Data.CreateCrews();
        BadgeEntity[] badges = [(await crews.Badges.FindAsync([isTakerLoadedFirst ? "A1" : "B2"]))!, (await crews.Badges.FindAsync([isTakerLoadedFirst ? "B2" : "A1"]))!];
        badges.Single(badge => badge.Code == "A1").Member = await crews.Members.FindAsync([2]);
        badges.Single(badge => badge.Code == "B2").Member = await crews.Members.FindAsync([3]);

        (await crews.SaveChangesAsync()).ShouldBe(2);

        (await Data.ReadBadgesAsync()).ShouldBe(["A1 Ben", "B2 Cleo", "X0 "]);
    }

    [Fact(DisplayName = "Cohesion Test [Orm] - Save: Should refuse two different objects for one relationship")]
    public async Task SaveChangesAsync_ContradictingSides_Throws()
    {
        await using IOrmContext shop = Data.CreateShop();
        CustomerEntity ada = await GetCustomerAsync(shop, 1);
        CustomerEntity grace = await GetCustomerAsync(shop, 2);
        ada.Orders!.Add(new OrderEntity { Id = 30, Customer = grace });

        (await Should.ThrowAsync<InvalidOperationException>(async () => await shop.SaveChangesAsync())).Message.ShouldBe(
            "This OrderEntity got two different objects of CustomerEntity for one relationship. Set the relationship on one side only, or the same on both.");
    }

    [Fact(DisplayName = "Cohesion Test [Orm] - Save: Should save an entity that refers to itself")]
    public async Task SaveChangesAsync_EntityRefersToItself_StoresIt()
    {
        await using IOrmContext shop = Data.CreateShop();
        CustomerEntity narcissus = new() { Id = new CustomerId(40), Name = "Narcissus" };
        narcissus.Referrer = narcissus;
        shop.Customers.Add(narcissus);

        (await shop.SaveChangesAsync()).ShouldBe(1);

        (await SaveData.ReadAsync(Data.CreateShop(), s => s.Customers.Where(c => c.Referrer!.Name == "Narcissus"), c => c.Name)).ShouldBe(["Narcissus"]);
        shop.Customers.Remove(narcissus);
        (await shop.SaveChangesAsync()).ShouldBe(1);
        (await SaveData.ReadAsync(Data.CreateShop(), s => s.Customers.Where(c => c.Name == "Narcissus"), c => c.Name)).ShouldBeEmpty();
    }

    [Fact(DisplayName = "Cohesion Test [Orm] - Note: Should send nothing when nothing changed")]
    public async Task SaveChangesAsync_NothingChanged_SendsNothing()
    {
        await using IOrmContext shop = Data.CreateShop();
        await shop.Customers.Include(c => c.Profile).Include(c => c.Referrer).Include(c => c.Orders).ThenInclude(o => o.Lines).ThenInclude(l => l.Product).ToListAsync();
        await shop.Products.Include(p => p.Topics).ToListAsync();
        Data.Statements.Clear();

        (await shop.SaveChangesAsync()).ShouldBe(0);

        Data.Statements.ShouldBeEmpty();
    }

    [Fact(DisplayName = "Cohesion Test [Orm] - Note: Should write all values of an entity that was only noted for an update")]
    public async Task Update_NewObject_StoresAllValues()
    {
        await using IOrmContext crews = Data.CreateCrews();
        CrewEntity blue = (await crews.Crews.FindAsync([2]))!;
        crews.Members.Update(new MemberEntity { Id = 1, Name = "Anna", Crew = blue });
        crews.Members.Update(new MemberEntity { Id = 2, Name = "Benny", Crew = blue, Motto = "New" });

        (await crews.SaveChangesAsync()).ShouldBe(2);

        (await Data.ReadMembersAsync()).ShouldBe(["Anna 2 ", "Benny 2 Anna", "Cleo 2 Anna"], "the mentor has no property for its key, and it was not loaded");
        (await SaveData.ReadAsync(Data.CreateCrews(), c => c.Members.OrderBy(m => m.Id), m => m.Motto ?? "none")).ShouldBe(["none", "New", "none"]);
        (await crews.SaveChangesAsync()).ShouldBe(0);
    }

    [Fact(DisplayName = "Cohesion Test [Orm] - Note: Should relate an updated entity to a loaded one")]
    public async Task Update_WithLoadedReference_StoresTheReference()
    {
        await using IOrmContext shop = Data.CreateShop();
        CustomerEntity linus = (await shop.Customers.FindAsync([new CustomerId(3)]))!;
        shop.Orders.Update(new OrderEntity { Id = 10, Total = 1.25m, PlacedAt = new DateTime(2026, 1, 1), Customer = linus });
        shop.Orders.Update(new OrderEntity { Id = 11, Total = 2.25m, PlacedAt = new DateTime(2026, 1, 1) });

        (await shop.SaveChangesAsync()).ShouldBe(2);

        (await Data.ReadOrdersAsync()).ShouldBe(["10 Linus", "11 Ada", "12 Grace", "13 "], "a relationship without a value says nothing about the stored one");
        (await SaveData.ReadAsync(Data.CreateShop(), s => s.Orders.Where(o => o.Id < 12).OrderBy(o => o.Id), o => o.Total)).ShouldBe([1.25m, 2.25m]);
    }

    [Fact(DisplayName = "Cohesion Test [Orm] - Note: Should refuse an unknown entity behind one that was not loaded, because it can be stored or new")]
    public async Task Update_UnknownRelatedEntity_Throws()
    {
        await using IOrmContext shop = Data.CreateShop();
        CustomerEntity linus = new() { Id = new CustomerId(3), Name = "Linus", Orders = [new OrderEntity { Id = 50 }] };
        shop.Customers.Update(linus);

        (await Should.ThrowAsync<InvalidOperationException>(async () => await shop.SaveChangesAsync())).Message.ShouldBe(
            "CustomerEntity.Orders leads to a OrderEntity that this context has neither loaded nor noted, so it cannot tell whether that one is new. Add it if it is new, or load it first.");
        shop.Orders.Add(linus.Orders[0]);
        (await shop.SaveChangesAsync()).ShouldBe(2);
        (await Data.ReadOrdersAsync())[^1].ShouldBe("50 Linus");
    }

    [Fact(DisplayName = "Cohesion Test [Orm] - Note: Should refuse a many-to-many list of an entity that was not loaded")]
    public async Task Update_ManyToManyList_Throws()
    {
        await using IOrmContext shop = Data.CreateShop();
        TopicEntity writing = (await shop.Topics.FindAsync([2]))!;
        shop.Products.Update(new ProductEntity { Sku = "MUG", Name = "Mug", Topics = [writing] });

        (await Should.ThrowAsync<InvalidOperationException>(async () => await shop.SaveChangesAsync())).Message.ShouldBe(
            "ProductEntity.Topics has changes, but this context has not loaded the list and cannot tell what to store. Load it with Include before changing it.");
    }

    [Fact(DisplayName = "Cohesion Test [Orm] - Failed save: Should store nothing, and save everything at the next attempt")]
    public async Task SaveChangesAsync_AfterAFailure_SavesEverything()
    {
        await using IOrmContext crews = Data.CreateCrews();
        (await crews.Members.FindAsync([1]))!.Name = "Anna";
        CrewEntity twin = new() { Id = 2, Name = "Green", Members = [new MemberEntity { Id = 4, Name = "Dan" }] };
        crews.Crews.Add(twin);
        crews.Badges.Remove((await crews.Badges.FindAsync(["X0"]))!);

        (await FailAsync(crews, OrmErrorCode.AlreadyExists)).InnerException.ShouldNotBeNull();

        (await Data.ReadMembersAsync()).ShouldBe(["Ann 1 ", "Ben 1 Ann", "Cleo 2 Ann"]);
        (await Data.ReadBadgesAsync()).ShouldBe(["A1 Ann", "B2 Ben", "X0 "]);
        twin.Members![0].Crew.ShouldBeNull("a failed save changes no entity");
        twin.Members[0].CrewId.ShouldBe(0);
        twin.Id = 3;
        (await crews.SaveChangesAsync()).ShouldBe(4);
        (await Data.ReadMembersAsync()).ShouldBe(["Anna 1 ", "Ben 1 Anna", "Cleo 2 Anna", "Dan 3 "]);
        (await Data.ReadBadgesAsync()).ShouldBe(["A1 Anna", "B2 Ben"]);
    }

    [Fact(DisplayName = "Cohesion Test [Orm] - Failed save: Should name the property without a value")]
    public async Task SaveChangesAsync_MissingValue_NamesTheProperty()
    {
        await using IOrmContext crews = Data.CreateCrews();
        crews.Crews.Add(new CrewEntity { Id = 3, Name = null! });
        (await FailAsync(crews, OrmErrorCode.ValueMissing)).Message.ShouldBe("CrewEntity.Name needs a value and has none.");
        await using IOrmContext others = Data.CreateCrews();
        others.Badges.Add(new BadgeEntity { Code = null! });
        (await FailAsync(others, OrmErrorCode.ValueMissing)).Message.ShouldBe("The key of BadgeEntity has no value.");
    }

    private static async Task<CustomerEntity> GetCustomerAsync(IOrmContext shop, int id)
        => (await shop.Customers.Where(c => c.Id == new CustomerId(id)).Include(c => c.Orders).FirstOrDefaultAsync())!;

    private Task<string[]> ReadLinesAsync(int order) => SaveData.ReadAsync(Data.CreateShop(), shop => shop.Lines.Where(l => l.Order!.Id == order).OrderBy(l => l.Number)
        .Include(l => l.Product), l => $"{l.Number} {l.Quantity} {l.Product?.Sku}");
}
