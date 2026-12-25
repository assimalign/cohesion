using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Orm;
using Assimalign.Cohesion.Orm.Tests.Shop;

namespace Assimalign.Cohesion.Database.Sql.Orm.Tests;

/// <summary>
/// Saves entities that share a row with another one, and entities with a second table.
/// </summary>
public class SqlSaveRowTests : IAsyncLifetime
{
    private const string profiles = """SELECT "Id", "Name", "Biography", "Age" FROM "Customer" ORDER BY "Id" """;
    private const string details = """SELECT "MemberId", "Motto" FROM "MemberDetails" ORDER BY "MemberId" """;

    private SqlTestDatabase _database = null!;

    public async Task InitializeAsync() => _database = await SqlTestDatabase.CreateAsync(ShopContext.Script, ShopContext.Rows, CrewContext.Script, CrewContext.Rows);

    public async Task DisposeAsync() => await _database.DisposeAsync();

    [Fact(DisplayName = "Cohesion Test [Orm.Sql] - Save: Should write a part into the row of its stored owner")]
    public async Task SaveChangesAsync_NewPart_UpdatesTheRow()
    {
        await using ShopContext shop = new(_database.Client);
        CustomerEntity grace = await GetCustomerAsync(shop, 2);
        grace.Name = "Admiral";
        grace.Profile = new CustomerProfileEntity { Biography = "Found the bug." };
        _database.Statements.Clear();

        (await shop.SaveChangesAsync()).ShouldBe(2);

        _database.Statements.ShouldBe(["""UPDATE "Customer" SET "Name" = @p0, "Biography" = @p1, "Age" = @p2 WHERE "Id" = @p3"""]);
        (await _database.ExecuteAsync(profiles)).ShouldBe(["1, Ada, Wrote the first program., 36", "2, Admiral, Found the bug., NULL", "3, Linus, NULL, 54"]);
        grace.Profile.Id.ShouldBe(grace.Id);
        (await shop.Set<CustomerProfileEntity>().FindAsync([grace.Id])).ShouldBeSameAs(grace.Profile);
    }

    [Fact(DisplayName = "Cohesion Test [Orm.Sql] - Save: Should clear only the columns of a part that was removed")]
    public async Task SaveChangesAsync_RemovedPart_ClearsItsColumns()
    {
        await using ShopContext shop = new(_database.Client);
        CustomerEntity ada = await GetCustomerAsync(shop, 1);
        CustomerEntity linus = await GetCustomerAsync(shop, 3);
        ada.Profile = null;
        shop.Set<CustomerProfileEntity>().Remove(linus.Profile!);

        (await shop.SaveChangesAsync()).ShouldBe(2);

        (await _database.ExecuteAsync(profiles)).ShouldBe(["1, Ada, NULL, NULL", "2, Grace, NULL, NULL", "3, Linus, NULL, NULL"]);
        linus.Profile.ShouldBeNull();
        (await shop.SaveChangesAsync()).ShouldBe(0);
    }

    [Fact(DisplayName = "Cohesion Test [Orm.Sql] - Save: Should replace a part by another one in the same row")]
    public async Task SaveChangesAsync_ReplacedPart_WritesTheNewOne()
    {
        await using ShopContext shop = new(_database.Client);
        CustomerEntity ada = await GetCustomerAsync(shop, 1);
        ada.Profile = new CustomerProfileEntity { Biography = "Another one." };
        _database.Statements.Clear();

        (await shop.SaveChangesAsync()).ShouldBe(2);

        _database.Statements.Count.ShouldBe(1);
        (await _database.ExecuteAsync(profiles))[0].ShouldBe("1, Ada, Another one., NULL");
        ada.Profile.Age = 37;
        (await shop.SaveChangesAsync()).ShouldBe(1);
        (await _database.ExecuteAsync(profiles))[0].ShouldBe("1, Ada, Another one., 37");
    }

    [Fact(DisplayName = "Cohesion Test [Orm.Sql] - Save: Should delete a row with all of its parts")]
    public async Task SaveChangesAsync_RemovedOwner_ForgetsItsPart()
    {
        await using ShopContext shop = new(_database.Client);
        CustomerEntity linus = await GetCustomerAsync(shop, 3);
        linus.Profile!.Age = 55;
        shop.Customers.Remove(linus);
        _database.Statements.Clear();

        (await shop.SaveChangesAsync()).ShouldBe(2);

        _database.Statements.ShouldBe(["""DELETE FROM "Customer" WHERE "Id" = @p0"""]);
        (await shop.Set<CustomerProfileEntity>().FindAsync([linus.Id])).ShouldBeNull();
        (await shop.SaveChangesAsync()).ShouldBe(0);
    }

    [Fact(DisplayName = "Cohesion Test [Orm.Sql] - Save: Should give a loaded part to the entity that takes the row next")]
    public async Task SaveChangesAsync_PartOfReplacedOwner_IsWrittenWithTheNewOne()
    {
        await using ShopContext shop = new(_database.Client);
        CustomerEntity old = await GetCustomerAsync(shop, 3);
        CustomerProfileEntity profile = old.Profile!;
        shop.Customers.Remove(old);
        shop.Customers.Add(new CustomerEntity { Id = old.Id, Name = "Torvalds", Profile = profile });

        (await shop.SaveChangesAsync()).ShouldBe(2);

        (await _database.ExecuteAsync(profiles))[2].ShouldBe("3, Torvalds, NULL, 54");
        profile.Customer!.Name.ShouldBe("Torvalds");
    }

    [Fact(DisplayName = "Cohesion Test [Orm.Sql] - Save: Should give the row of a removed entity to a new one and its new part")]
    public async Task SaveChangesAsync_NewPartOfReplacedOwner_TakesTheKey()
    {
        await using ShopContext shop = new(_database.Client);
        CustomerEntity old = await GetCustomerAsync(shop, 3);
        shop.Customers.Remove(old);
        CustomerEntity customer = new() { Id = old.Id, Name = "Torvalds", Profile = new CustomerProfileEntity { Biography = "New" } };
        shop.Customers.Add(customer);

        await shop.SaveChangesAsync();

        (await _database.ExecuteAsync(profiles))[2].ShouldBe("3, Torvalds, New, NULL");
        (await shop.Set<CustomerProfileEntity>().FindAsync([old.Id])).ShouldBeSameAs(customer.Profile);
        (await shop.SaveChangesAsync()).ShouldBe(0);
    }

    [Theory(DisplayName = "Cohesion Test [Orm.Sql] - Save: Should not write a new part whose entity is removed")]
    [InlineData(true)]
    [InlineData(false)]
    public async Task SaveChangesAsync_NewPartOfRemovedOwner_GoesWithTheRow(bool hasReference)
    {
        await _database.ExecuteAsync("""INSERT INTO "Customer" ("Id", "Name", "Level") VALUES (5, 'Edsger', 'Basic')""");
        await using ShopContext shop = new(_database.Client);
        CustomerEntity customer = await GetCustomerAsync(shop, 5);
        shop.Set<CustomerProfileEntity>().Add(hasReference ? new CustomerProfileEntity { Customer = customer } : new CustomerProfileEntity { Id = customer.Id });
        shop.Customers.Remove(customer);
        _database.Statements.Clear();

        await shop.SaveChangesAsync();

        _database.Statements.ShouldBe(["""DELETE FROM "Customer" WHERE "Id" = @p0"""]);
        (await shop.SaveChangesAsync()).ShouldBe(0);
        _database.Statements.Count.ShouldBe(1);
    }

    [Fact(DisplayName = "Cohesion Test [Orm.Sql] - Save: Should refuse a second part for a row, which the database would not notice")]
    public async Task SaveChangesAsync_SecondPart_Throws()
    {
        await using ShopContext shop = new(_database.Client);
        await shop.Set<CustomerProfileEntity>().FindAsync([new CustomerId(1)]);
        CustomerEntity ada = (await shop.Customers.FindAsync([new CustomerId(1)]))!;
        ada.Profile = new CustomerProfileEntity { Biography = "Overwrites the loaded one." };

        OrmException error = await Should.ThrowAsync<OrmException>(async () => await shop.SaveChangesAsync());

        error.Code.ShouldBe(OrmErrorCode.AlreadyExists);
        error.Message.ShouldBe("CustomerProfileEntity cannot be saved, because its key, or another value that only one row can have, is taken.");
    }

    [Fact(DisplayName = "Cohesion Test [Orm.Sql] - Save: Should have a row in the second table only for an entity with a value in it")]
    public async Task SaveChangesAsync_SecondTable_HasARowWhenItHasAValue()
    {
        await using CrewContext crews = new(_database.Client);
        List<MemberEntity> members = await crews.Members.OrderBy(m => m.Id).ToListAsync();
        members[0].Motto = null;
        members[1].Motto = "Steady";
        crews.Members.Add(new MemberEntity { Id = 4, Name = "Dan", CrewId = 1 });
        crews.Members.Add(new MemberEntity { Id = 5, Name = "Eve", CrewId = 1, Photo = [1, 2] });

        (await crews.SaveChangesAsync()).ShouldBe(4);

        (await _database.ExecuteAsync(details)).ShouldBe(["2, Steady", "5, NULL"]);
        members[1].Motto = "Faster";
        _database.Statements.Clear();
        (await crews.SaveChangesAsync()).ShouldBe(1);
        _database.Statements.ShouldBe(["""UPDATE "MemberDetails" SET "Motto" = @p0 WHERE "MemberId" = @p1"""]);
        (await _database.ExecuteAsync(details)).ShouldBe(["2, Faster", "5, NULL"]);
    }

    [Fact(DisplayName = "Cohesion Test [Orm.Sql] - Save: Should delete the row in the second table before the other one")]
    public async Task SaveChangesAsync_RemovedEntityWithSecondTable_DeletesBothRows()
    {
        await using CrewContext crews = new(_database.Client);
        crews.Members.Remove(new MemberEntity { Id = 3 });
        foreach (string code in new[] { "A1", "B2" })
        {
            crews.Badges.Remove((await crews.Badges.FindAsync([code]))!);
        }

        crews.Members.Remove(new MemberEntity { Id = 1 });
        crews.Members.Remove((await crews.Members.FindAsync([2]))!);

        (await crews.SaveChangesAsync()).ShouldBe(5);

        (await _database.ExecuteAsync("""SELECT COUNT(*) FROM "Member" """)).ShouldBe(["0"]);
        (await _database.ExecuteAsync(details)).ShouldBeEmpty();
    }

    [Fact(DisplayName = "Cohesion Test [Orm.Sql] - Save: Should write all values of an entity that was only noted for an update")]
    public async Task SaveChangesAsync_UpdatedEntity_WritesAllValues()
    {
        await using CrewContext crews = new(_database.Client);
        crews.Members.Update(new MemberEntity { Id = 1, Name = "Anna", CrewId = 2 });
        crews.Members.Update(new MemberEntity { Id = 2, Name = "Benny", CrewId = 2, Motto = "New" });

        (await crews.SaveChangesAsync()).ShouldBe(2);

        (await _database.ExecuteAsync("""SELECT "Id", "Name", "CrewId", "MentorId" FROM "Member" WHERE "Id" < 3 ORDER BY "Id" """))
            .ShouldBe(["1, Anna, 2, NULL", "2, Benny, 2, 1"], "the mentor has no property for its key, and it was not loaded");
        (await _database.ExecuteAsync(details)).ShouldBe(["2, New"]);
        (await crews.SaveChangesAsync()).ShouldBe(0);
    }

    private static async Task<CustomerEntity> GetCustomerAsync(ShopContext shop, int id)
        => (await shop.Customers.Where(c => c.Id == new CustomerId(id)).Include(c => c.Profile).FirstOrDefaultAsync())!;
}
