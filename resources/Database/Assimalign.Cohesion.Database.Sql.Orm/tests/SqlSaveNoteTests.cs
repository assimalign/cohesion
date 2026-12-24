using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Orm.Tests.Shop;

namespace Assimalign.Cohesion.Database.Sql.Orm.Tests;

/// <summary>
/// Notes entities for a save with <c>Add</c>, <c>Update</c> and <c>Remove</c>.
/// </summary>
public class SqlSaveNoteTests : IAsyncLifetime
{
    private const string people = """SELECT * FROM "Person" ORDER BY "Id" """;

    private SqlTestDatabase _database = null!;

    public async Task InitializeAsync()
        => _database = await SqlTestDatabase.CreateAsync(ShopContext.Script, ShopContext.Rows, CrewContext.Script, CrewContext.Rows, PersonContext.Script);

    public async Task DisposeAsync() => await _database.DisposeAsync();

    [Fact(DisplayName = "Cohesion Test [Orm.Sql] - Note: Should find a noted entity by its key before the save")]
    public async Task FindAsync_NotedEntity_AnswersAsIfItWasSaved()
    {
        await using PersonContext context = new(_database.Client);
        PersonEntity alan = new() { Id = 3, Name = "Alan" };
        PersonEntity ada = (await context.People.FindAsync([1]))!;

        context.People.Add(alan);
        context.People.Remove(ada);
        _database.Statements.Clear();

        (await context.People.FindAsync([3])).ShouldBeSameAs(alan);
        (await context.People.FindAsync([1])).ShouldBeNull();
        _database.Statements.ShouldBeEmpty();
        alan.Id = 4;
        (await context.People.FindAsync([3])).ShouldBeNull();
    }

    [Fact(DisplayName = "Cohesion Test [Orm.Sql] - Note: Should save nothing for an entity that was added and removed")]
    public async Task Remove_AddedEntity_SavesNothing()
    {
        await using PersonContext context = new(_database.Client);
        PersonEntity alan = new() { Id = 3, Name = "Alan" };
        context.People.Add(alan);
        context.People.Add(alan);
        context.People.Remove(alan);
        _database.Statements.Clear();

        (await context.SaveChangesAsync()).ShouldBe(0);

        _database.Statements.ShouldBeEmpty();
        (await context.People.FindAsync([3])).ShouldBeNull();
    }

    [Fact(DisplayName = "Cohesion Test [Orm.Sql] - Note: Should take back a removal when the entity is added or updated again")]
    public async Task Add_RemovedEntity_KeepsIt()
    {
        await using PersonContext context = new(_database.Client);
        List<PersonEntity> both = await context.People.OrderBy(p => p.Id).ToListAsync();
        both.ForEach(context.People.Remove);
        context.People.Add(both[0]);
        context.People.Update(both[1]);
        both[1].City = "New York";
        _database.Statements.Clear();

        (await context.SaveChangesAsync()).ShouldBe(1);

        _database.Statements.ShouldBe(["""UPDATE "Person" SET "City" = @p0 WHERE "Id" = @p1"""], "the stored values are still known");
        (await _database.ExecuteAsync(people)).ShouldBe(["1, Ada, London, abc", "2, Grace, New York, def"]);
    }

    [Fact(DisplayName = "Cohesion Test [Orm.Sql] - Note: Should replace a removed entity by a new one with the same key")]
    public async Task Add_KeyOfRemovedEntity_DeletesFirst()
    {
        await using PersonContext context = new(_database.Client);
        PersonEntity next = new() { Id = 1, Name = "Augusta", PasswordHash = "xyz" };
        context.People.Add(next);
        context.People.Remove((await context.People.Where(p => p.Id == 1).FirstOrDefaultAsync())!);
        _database.Statements.Clear();

        (await context.SaveChangesAsync()).ShouldBe(2);

        _database.Statements.Select(statement => statement.Split(' ')[0]).ShouldBe(["BEGIN", "DELETE", "INSERT", "COMMIT"]);
        (await _database.ExecuteAsync(people)).ShouldBe(["1, Augusta, NULL, xyz", "2, Grace, NULL, def"]);
        (await context.People.FindAsync([1])).ShouldBeSameAs(next);
    }

    [Fact(DisplayName = "Cohesion Test [Orm.Sql] - Note: Should remove an entity that was never loaded")]
    public async Task Remove_DetachedEntity_DeletesTheRow()
    {
        await using PersonContext context = new(_database.Client);
        context.People.Remove(new PersonEntity { Id = 2 });

        (await context.SaveChangesAsync()).ShouldBe(1);

        _database.Statements[^1].ShouldBe("""DELETE FROM "Person" WHERE "Id" = @p0""");
        (await _database.ExecuteAsync(people)).ShouldBe(["1, Ada, London, abc"]);
    }

    [Fact(DisplayName = "Cohesion Test [Orm.Sql] - Note: Should remove the loaded entity when another object has its key")]
    public async Task Remove_AnotherObjectOfALoadedEntity_RemovesTheLoadedOne()
    {
        await using PersonContext context = new(_database.Client);
        PersonEntity ada = (await context.People.FindAsync([1]))!;
        context.People.Remove(new PersonEntity { Id = 1 });

        (await context.People.FindAsync([1])).ShouldBeNull();
        context.People.Add(ada);
        (await context.SaveChangesAsync()).ShouldBe(0);
    }

    [Fact(DisplayName = "Cohesion Test [Orm.Sql] - Note: Should not overwrite a value that the model of an entity does not have")]
    public async Task Update_EntityFromAModel_KeepsTheOtherValues()
    {
        await using PersonContext context = new(_database.Client);
        context.People.Update(new Person { Id = 1, Name = "Augusta", City = null });
        PersonEntity grace = new Person { Id = 2, Name = "Grace", City = "New York" };
        grace.PasswordHash = "new";
        context.People.Update(grace);

        (await context.SaveChangesAsync()).ShouldBe(2);

        _database.Statements.Where(statement => statement.StartsWith("UPDATE", StringComparison.Ordinal)).ShouldBe([
            """UPDATE "Person" SET "Name" = @p0, "City" = @p1 WHERE "Id" = @p2""",
            """UPDATE "Person" SET "PasswordHash" = @p0, "Name" = @p1, "City" = @p2 WHERE "Id" = @p3"""]);
        (await _database.ExecuteAsync(people)).ShouldBe(["1, Augusta, NULL, abc", "2, Grace, New York, new"]);
    }

    [Fact(DisplayName = "Cohesion Test [Orm.Sql] - Note: Should only save what changed after an update")]
    public async Task Update_ThenChange_WritesTheChange()
    {
        await using PersonContext context = new(_database.Client);
        PersonEntity ada = new Person { Id = 1, Name = "Augusta" };
        context.People.Update(ada);
        await context.SaveChangesAsync();
        ada.City = "Paris";
        _database.Statements.Clear();

        (await context.SaveChangesAsync()).ShouldBe(1);

        _database.Statements.ShouldBe(["""UPDATE "Person" SET "City" = @p0 WHERE "Id" = @p1"""]);
    }

    [Fact(DisplayName = "Cohesion Test [Orm.Sql] - Note: Should relate an updated entity to a loaded one")]
    public async Task Update_WithLoadedReference_WritesTheForeignKey()
    {
        await using ShopContext shop = new(_database.Client);
        CustomerEntity linus = (await shop.Customers.FindAsync([new CustomerId(3)]))!;
        shop.Orders.Update(new OrderEntity { Id = 10, Total = 1.25m, PlacedAt = new DateTime(2026, 1, 1), Customer = linus });
        shop.Orders.Update(new OrderEntity { Id = 11, Total = 2.25m, PlacedAt = new DateTime(2026, 1, 1) });

        (await shop.SaveChangesAsync()).ShouldBe(2);

        (await _database.ExecuteAsync("""SELECT "Id", "Total", "CustomerId" FROM "Order" WHERE "Id" < 12 ORDER BY "Id" """))
            .ShouldBe(["10, 1.25, 3", "11, 2.25, 1"], "a relationship without a value says nothing about the stored one");
    }

    [Fact(DisplayName = "Cohesion Test [Orm.Sql] - Note: Should find a change inside a stored list")]
    public async Task SaveChangesAsync_ChangedItem_WritesTheList()
    {
        await using ShopContext shop = new(_database.Client);
        ProductEntity book = (await shop.Products.FindAsync(["BOOK"]))!;
        book.Labels[1] = "new";
        book.Labels.Add("thick");

        (await shop.SaveChangesAsync()).ShouldBe(1);

        (await _database.ExecuteAsync("""SELECT ARRAY_TO_STRING("Labels", '|') FROM "Product" WHERE "Sku" = 'BOOK'""")).ShouldBe(["paper|new|thick"]);
    }

    [Fact(DisplayName = "Cohesion Test [Orm.Sql] - Note: Should refuse what the context already knows to be wrong")]
    public async Task Notes_WithoutSense_Throw()
    {
        await using PersonContext context = new(_database.Client);
        PersonEntity ada = (await context.People.FindAsync([1]))!;

        Should.Throw<InvalidOperationException>(() => context.People.Add(ada))
            .Message.ShouldBe("This PersonEntity is already stored. Add is only for a new one, and saving finds what changed in it.");
        Should.Throw<InvalidOperationException>(() => context.People.Update(new PersonEntity { Id = 1 }))
            .Message.ShouldBe("This context already has another object for the same PersonEntity. Get it with FindAsync, and change that one.");
        Should.Throw<ArgumentNullException>(() => context.People.Add(null!)).ParamName.ShouldBe("entity");
        Should.Throw<ArgumentNullException>(() => context.People.Update(null!)).ParamName.ShouldBe("entity");
        Should.Throw<ArgumentNullException>(() => context.People.Remove(null!)).ParamName.ShouldBe("entity");
        ada.Id = 5;
        (await Should.ThrowAsync<InvalidOperationException>(async () => await context.SaveChangesAsync()))
            .Message.ShouldBe("The key of a stored PersonEntity changed, and a key cannot change. Add a new PersonEntity with the other key, and remove this one.");
    }

    [Fact(DisplayName = "Cohesion Test [Orm.Sql] - Note: Should refuse an unknown entity behind one that was not loaded, because it can be stored or new")]
    public async Task Update_UnknownRelatedEntity_Throws()
    {
        await using ShopContext shop = new(_database.Client);
        CustomerEntity ada = new() { Id = new CustomerId(1), Name = "Ada", Orders = [new OrderEntity { Id = 50 }] };
        shop.Customers.Update(ada);

        (await Should.ThrowAsync<InvalidOperationException>(async () => await shop.SaveChangesAsync())).Message.ShouldBe(
            "CustomerEntity.Orders leads to a OrderEntity that this context has neither loaded nor noted, so it cannot tell whether that one is new. Add it if it is new, or load it first.");
        shop.Orders.Add(ada.Orders[0]);
        (await shop.SaveChangesAsync()).ShouldBe(2);
        (await _database.ExecuteAsync("""SELECT "CustomerId" FROM "Order" WHERE "Id" = 50""")).ShouldBe(["1"]);
    }

    [Fact(DisplayName = "Cohesion Test [Orm.Sql] - Note: Should refuse a many-to-many list of an entity that was not loaded")]
    public async Task Update_ManyToManyList_Throws()
    {
        await using ShopContext shop = new(_database.Client);
        TopicEntity writing = (await shop.Set<TopicEntity>().FindAsync([2]))!;
        shop.Products.Update(new ProductEntity { Sku = "MUG", Name = "Mug", Topics = [writing] });

        (await Should.ThrowAsync<InvalidOperationException>(async () => await shop.SaveChangesAsync())).Message.ShouldBe(
            "ProductEntity.Topics has changes, but this context has not loaded the list and cannot tell what to store. Load it with Include before changing it.");
    }

    [Fact(DisplayName = "Cohesion Test [Orm.Sql] - Note: Should refuse an object of a derived class, because its other values would be lost")]
    public async Task Add_DerivedClass_Throws()
    {
        await using SettingContext context = new(_database.Client);

        Should.Throw<InvalidOperationException>(() => context.Settings.Add(new SecretSettingEntity())).Message.ShouldBe(
            "A SecretSettingEntity cannot be saved as SettingEntity, because each class has a table of its own. Use the set or a relationship of its own class.");
        Should.Throw<InvalidOperationException>(() => context.Settings.Update(new SecretSettingEntity()));
        Should.Throw<InvalidOperationException>(() => context.Settings.Remove(new SecretSettingEntity()));
        (await context.SaveChangesAsync()).ShouldBe(0);
    }

    [Fact(DisplayName = "Cohesion Test [Orm.Sql] - Note: Should refuse everything after the context was disposed")]
    public async Task Notes_AfterDisposal_Throw()
    {
        PersonContext context = new(_database.Client);
        context.People.Add(new PersonEntity { Id = 9, Name = "Not saved", PasswordHash = "" });
        await context.DisposeAsync();

        Should.Throw<ObjectDisposedException>(() => context.People.Add(new PersonEntity()));
        Should.Throw<ObjectDisposedException>(() => context.People.Update(new PersonEntity()));
        Should.Throw<ObjectDisposedException>(() => context.People.Remove(new PersonEntity()));
        await Should.ThrowAsync<ObjectDisposedException>(async () => await context.People.FindAsync([1]));
        await Should.ThrowAsync<ObjectDisposedException>(async () => await context.SaveChangesAsync());
        (await _database.ExecuteAsync(people)).Length.ShouldBe(2);
    }

    private sealed class SecretSettingEntity : SettingEntity;
}
