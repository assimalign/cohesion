using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

// Deviates from the repo RootNamespace rule per design decision: database tests share the same expectations.
namespace Assimalign.Cohesion.Orm.Tests.Shop;

/// <summary>
/// Saves entities that have a property for the key of a related one, such as <c>CrewId</c> beside <c>Crew</c>. The class with the
/// tests of a database derives from it when such a property is the relationship there.
/// </summary>
/// <typeparam name="TData">The database.</typeparam>
public abstract class SaveForeignKeyTests<TData> : SaveTestBase<TData> where TData : SaveData, new()
{
    [Fact(DisplayName = "Cohesion Test [Orm] - Save: Should fill the properties for related keys, and find what they name")]
    public async Task SaveChangesAsync_NewEntities_FillsTheirProperties()
    {
        await using IOrmContext shop = Data.CreateShop();
        ProductEntity ink = new() { Sku = "INK", Name = "Ink" };
        CustomerEntity donald = new()
        {
            Id = new CustomerId(8),
            Name = "Donald",
            Profile = new CustomerProfileEntity { Age = 88 },
            Orders = [new OrderEntity { Id = 30, Lines = [new OrderLineEntity(null, 1, 5, "", ink), new OrderLineEntity(null, 2, 1, "PEN", null)] }]
        };
        shop.Customers.Add(donald);

        (await shop.SaveChangesAsync()).ShouldBe(6);

        donald.Profile.Id.ShouldBe(donald.Id);
        donald.Orders[0].Lines!.Select(line => line.ProductSku).ShouldBe(["INK", "PEN"]);
        (await SaveData.ReadAsync(Data.CreateShop(), s => s.Lines.Where(l => l.Order!.Id == 30).OrderBy(l => l.Number).Include(l => l.Product),
            l => $"{l.ProductSku} {l.Product!.Name}")).ShouldBe(["INK Ink", "PEN Fountain pen"]);
        (await SaveData.ReadAsync(Data.CreateShop(), s => s.Customers.Where(c => c.Id == donald.Id).Include(c => c.Profile), c => c.Profile?.Age)).ShouldBe([88]);
    }

    [Fact(DisplayName = "Cohesion Test [Orm] - Save: Should follow the property for the related key when only it changed")]
    public async Task SaveChangesAsync_ChangedForeignKeyProperty_MovesTheEntity()
    {
        await using IOrmContext crews = Data.CreateCrews();
        List<CrewEntity> all = await crews.Crews.OrderBy(c => c.Id).Include(c => c.Members).ToListAsync();
        MemberEntity ben = all[0].Members!.Single(m => m.Id == 2);
        ben.CrewId = 2;
        ben.Mentor = await crews.Members.FindAsync([3]);
        MemberEntity dan = new() { Id = 4, Name = "Dan", CrewId = 2 };
        crews.Members.Add(dan);

        (await crews.SaveChangesAsync()).ShouldBe(2);

        (await Data.ReadMembersAsync()).ShouldBe(["Ann 1 ", "Ben 2 Cleo", "Cleo 2 Ann", "Dan 2 "]);
        ben.Crew.ShouldBeSameAs(all[1]);
        dan.Crew.ShouldBeSameAs(all[1]);
        all.Select(c => string.Join(", ", c.Members!.Select(m => m.Name))).ShouldBe(["Ann", "Cleo, Ben, Dan"]);
        (await crews.SaveChangesAsync()).ShouldBe(0);
    }

    [Fact(DisplayName = "Cohesion Test [Orm] - Save: Should follow the property of an entity that was only noted for an update")]
    public async Task Update_ForeignKeyProperty_MovesTheEntity()
    {
        await using IOrmContext crews = Data.CreateCrews();
        crews.Members.Update(new MemberEntity { Id = 1, Name = "Anna", CrewId = 2 });

        (await crews.SaveChangesAsync()).ShouldBe(1);

        (await Data.ReadMembersAsync()).ShouldBe(["Anna 2 ", "Ben 1 Anna", "Cleo 2 Anna"]);
    }

    [Fact(DisplayName = "Cohesion Test [Orm] - Save: Should let the relationship win over the property for its key")]
    public async Task SaveChangesAsync_ReferenceAndPropertyDiffer_FollowsTheReference()
    {
        await using IOrmContext crews = Data.CreateCrews();
        CrewEntity green = new() { Id = 3, Name = "Green" };
        MemberEntity ann = (await crews.Members.FindAsync([1]))!;
        ann.CrewId = 2;
        ann.Crew = green;

        (await crews.SaveChangesAsync()).ShouldBe(2);

        (await Data.ReadMembersAsync())[0].ShouldBe("Ann 3 ");
        ann.CrewId.ShouldBe(3);
        green.Members.ShouldBeNull("the list was not loaded");
    }

    [Fact(DisplayName = "Cohesion Test [Orm] - Save: Should change the properties with a one-to-one relationship")]
    public async Task SaveChangesAsync_OneToOneTaken_ChangesTheProperties()
    {
        await using IOrmContext crews = Data.CreateCrews();
        MemberEntity ann = (await crews.Members.Where(m => m.Id == 1).Include(m => m.Badge).FirstOrDefaultAsync())!;
        BadgeEntity old = ann.Badge!, spare = (await crews.Badges.FindAsync(["X0"]))!;
        ann.Badge = spare;

        (await crews.SaveChangesAsync()).ShouldBe(2);

        old.MemberId.ShouldBeNull();
        spare.MemberId.ShouldBe(1);
    }

    [Fact(DisplayName = "Cohesion Test [Orm] - Save: Should keep the relationship when the entity is taken away and gets another one by its property")]
    public async Task SaveChangesAsync_TakenAwayWithNewForeignKey_MovesTheEntity()
    {
        await using IOrmContext crews = Data.CreateCrews();
        CrewEntity red = (await crews.Crews.Where(c => c.Id == 1).Include(c => c.Members).FirstOrDefaultAsync())!;
        MemberEntity ben = red.Members!.Single(m => m.Id == 2);
        red.Members!.Remove(ben);
        ben.CrewId = 2;

        (await crews.SaveChangesAsync()).ShouldBe(1);

        (await Data.ReadMembersAsync())[1].ShouldBe("Ben 2 Ann");
        ben.Crew.ShouldBeNull("the other crew was not loaded");
    }

    [Fact(DisplayName = "Cohesion Test [Orm] - Save: Should refuse to leave an entity without one that it needs")]
    public async Task SaveChangesAsync_TakenAwayWithoutAnother_Throws()
    {
        await using IOrmContext crews = Data.CreateCrews();
        CrewEntity red = (await crews.Crews.Where(c => c.Id == 1).Include(c => c.Members).FirstOrDefaultAsync())!;
        MemberEntity ben = red.Members!.Single(m => m.Id == 2);
        red.Members!.Remove(ben);
        Data.Statements.Clear();

        (await Should.ThrowAsync<InvalidOperationException>(async () => await crews.SaveChangesAsync())).Message.ShouldBe(
            "MemberEntity.CrewId needs a value, and this MemberEntity was taken away from its CrewEntity without getting another one. Remove it, or give it another one.");

        Data.Statements.ShouldBeEmpty();
        BadgeEntity badge = (await crews.Badges.FindAsync(["B2"]))!;
        badge.Member.ShouldBeNull();
        crews.Badges.Remove(badge);
        crews.Members.Remove(ben);
        (await crews.SaveChangesAsync()).ShouldBe(2);
        (await Data.ReadMembersAsync()).ShouldBe(["Ann 1 ", "Cleo 2 Ann"]);
    }
}
