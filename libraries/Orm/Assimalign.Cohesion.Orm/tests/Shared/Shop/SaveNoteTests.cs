using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

// Deviates from the repo RootNamespace rule per design decision: database tests share the same expectations.
namespace Assimalign.Cohesion.Orm.Tests.Shop;

/// <summary>
/// Notes entities for a save with <c>Add</c>, <c>Update</c> and <c>Remove</c>. The class with the tests of a database derives from it.
/// </summary>
/// <typeparam name="TData">The database.</typeparam>
public abstract class SaveNoteTests<TData> : SaveTestBase<TData> where TData : SaveData, new()
{
    [Fact(DisplayName = "Cohesion Test [Orm] - Note: Should send nothing when nothing changed")]
    public async Task SaveChangesAsync_NothingChanged_SendsNothing()
    {
        await using IOrmContext shop = Data.CreateShop();
        await shop.Customers.Include(c => c.Profile).Include(c => c.Referrer).Include(c => c.Orders, o => o.Include(o => o.Lines, l => l.Include(l => l.Product))).ToListAsync();
        await shop.Products.Include(p => p.Topics).ToListAsync();
        Data.Statements.Clear();

        (await shop.SaveChangesAsync()).ShouldBe(0);

        Data.Statements.ShouldBeEmpty();
    }

    [Fact(DisplayName = "Cohesion Test [Orm] - Note: Should find a noted entity by its key before the save")]
    public async Task FindAsync_NotedEntity_AnswersAsIfItWasSaved()
    {
        await using IOrmContext context = Data.CreatePeople();
        PersonEntity alan = new() { Id = 3, Name = "Alan" };
        PersonEntity ada = (await context.People.FindAsync([1]))!;

        context.People.Add(alan);
        context.People.Remove(ada);
        Data.Statements.Clear();

        (await context.People.FindAsync([3])).ShouldBeSameAs(alan);
        (await context.People.FindAsync([1])).ShouldBeNull();
        Data.Statements.ShouldBeEmpty();
        alan.Id = 4;
        (await context.People.FindAsync([3])).ShouldBeNull();
    }

    [Fact(DisplayName = "Cohesion Test [Orm] - Note: Should save nothing for an entity that was added and removed")]
    public async Task Remove_AddedEntity_SavesNothing()
    {
        await using IOrmContext context = Data.CreatePeople();
        PersonEntity alan = new() { Id = 3, Name = "Alan" };
        context.People.Add(alan);
        context.People.Add(alan);
        context.People.Remove(alan);
        Data.Statements.Clear();

        (await context.SaveChangesAsync()).ShouldBe(0);

        Data.Statements.ShouldBeEmpty();
        (await context.People.FindAsync([3])).ShouldBeNull();
    }

    [Fact(DisplayName = "Cohesion Test [Orm] - Note: Should only write the values that changed, so that another change stays")]
    public async Task SaveChangesAsync_ChangedInTwoContexts_StoresBothChanges()
    {
        await using IOrmContext context = Data.CreatePeople();
        PersonEntity ada = (await context.People.FindAsync([1]))!;
        await using IOrmContext other = Data.CreatePeople();
        (await other.People.FindAsync([1]))!.Name = "Augusta";
        await other.SaveChangesAsync();
        ada.City = "Paris";

        (await context.SaveChangesAsync()).ShouldBe(1);

        (await Data.ReadPeopleAsync())[0].ShouldBe("1 Augusta, Paris, abc");
    }

    [Fact(DisplayName = "Cohesion Test [Orm] - Note: Should take back a removal when the entity is added or updated again")]
    public async Task Add_RemovedEntity_KeepsIt()
    {
        await using IOrmContext context = Data.CreatePeople();
        List<PersonEntity> both = await context.People.OrderBy(p => p.Id).ToListAsync();
        both.ForEach(context.People.Remove);
        context.People.Add(both[0]);
        context.People.Update(both[1]);
        both[1].City = "New York";
        Data.Statements.Clear();

        (await context.SaveChangesAsync()).ShouldBe(1, "the stored values are still known");

        Data.Statements.Count.ShouldBe(1);
        (await Data.ReadPeopleAsync()).ShouldBe(["1 Ada, London, abc", "2 Grace, New York, def"]);
    }

    [Fact(DisplayName = "Cohesion Test [Orm] - Note: Should replace a removed entity by a new one with the same key")]
    public async Task Add_KeyOfRemovedEntity_RemovesFirst()
    {
        await using IOrmContext context = Data.CreatePeople();
        PersonEntity next = new() { Id = 1, Name = "Augusta", PasswordHash = "xyz" };
        context.People.Add(next);
        context.People.Remove((await context.People.Where(p => p.Id == 1).FirstOrDefaultAsync())!);

        (await context.SaveChangesAsync()).ShouldBe(2);

        (await Data.ReadPeopleAsync()).ShouldBe(["1 Augusta, nowhere, xyz", "2 Grace, nowhere, def"]);
        (await context.People.FindAsync([1])).ShouldBeSameAs(next);
    }

    [Fact(DisplayName = "Cohesion Test [Orm] - Note: Should remove an entity that was never loaded")]
    public async Task Remove_DetachedEntity_RemovesIt()
    {
        await using IOrmContext context = Data.CreatePeople();
        context.People.Remove(new PersonEntity { Id = 2 });

        (await context.SaveChangesAsync()).ShouldBe(1);

        (await Data.ReadPeopleAsync()).ShouldBe(["1 Ada, London, abc"]);
    }

    [Fact(DisplayName = "Cohesion Test [Orm] - Note: Should remove the loaded entity when another object has its key")]
    public async Task Remove_AnotherObjectOfALoadedEntity_RemovesTheLoadedOne()
    {
        await using IOrmContext context = Data.CreatePeople();
        PersonEntity ada = (await context.People.FindAsync([1]))!;
        context.People.Remove(new PersonEntity { Id = 1 });

        (await context.People.FindAsync([1])).ShouldBeNull();
        context.People.Add(ada);
        (await context.SaveChangesAsync()).ShouldBe(0);
    }

    [Fact(DisplayName = "Cohesion Test [Orm] - Note: Should not overwrite a value that the model of an entity does not have")]
    public async Task Update_EntityFromAModel_KeepsTheOtherValues()
    {
        await using IOrmContext context = Data.CreatePeople();
        context.People.Update(new Person { Id = 1, Name = "Augusta", City = null });
        PersonEntity grace = new Person { Id = 2, Name = "Grace", City = "New York" };
        grace.PasswordHash = "new";
        context.People.Update(grace);

        (await context.SaveChangesAsync()).ShouldBe(2);

        (await Data.ReadPeopleAsync()).ShouldBe(["1 Augusta, nowhere, abc", "2 Grace, New York, new"]);
    }

    [Fact(DisplayName = "Cohesion Test [Orm] - Note: Should only save what changed after an update")]
    public async Task Update_ThenChange_StoresTheChange()
    {
        await using IOrmContext context = Data.CreatePeople();
        PersonEntity ada = new Person { Id = 1, Name = "Augusta" };
        context.People.Update(ada);
        await context.SaveChangesAsync();
        await using IOrmContext other = Data.CreatePeople();
        (await other.People.FindAsync([1]))!.Name = "Ada";
        await other.SaveChangesAsync();
        ada.City = "Paris";

        (await context.SaveChangesAsync()).ShouldBe(1);

        (await Data.ReadPeopleAsync())[0].ShouldBe("1 Ada, Paris, abc");
    }

    [Fact(DisplayName = "Cohesion Test [Orm] - Note: Should write all values of an entity that was only noted for an update")]
    public async Task Update_NewObject_StoresAllValues()
    {
        await using IOrmContext crews = Data.CreateCrews();
        crews.Members.Update(new MemberEntity { Id = 1, Name = "Anna", CrewId = 2 });
        crews.Members.Update(new MemberEntity { Id = 2, Name = "Benny", CrewId = 2, Motto = "New" });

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

    [Fact(DisplayName = "Cohesion Test [Orm] - Note: Should find a change inside a stored list")]
    public async Task SaveChangesAsync_ChangedItem_StoresTheList()
    {
        await using IOrmContext shop = Data.CreateShop();
        ProductEntity book = (await shop.Products.FindAsync(["BOOK"]))!;
        book.Labels[1] = "new";
        book.Labels.Add("thick");

        (await shop.SaveChangesAsync()).ShouldBe(1);

        (await SaveData.ReadAsync(Data.CreateShop(), s => s.Products.Where(p => p.Sku == "BOOK"), p => string.Join("|", p.Labels))).ShouldBe(["paper|new|thick"]);
    }

    [Fact(DisplayName = "Cohesion Test [Orm] - Note: Should refuse what the context already knows to be wrong")]
    public async Task Notes_WithoutSense_Throw()
    {
        await using IOrmContext context = Data.CreatePeople();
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

    [Fact(DisplayName = "Cohesion Test [Orm] - Note: Should refuse everything after the context was disposed")]
    public async Task Notes_AfterDisposal_Throw()
    {
        IOrmContext context = Data.CreatePeople();
        IOrmQuerySet<PersonEntity> people = context.People;
        people.Add(new PersonEntity { Id = 9, Name = "Not saved", PasswordHash = "" });
        await context.DisposeAsync();

        Should.Throw<ObjectDisposedException>(() => people.Add(new PersonEntity()));
        Should.Throw<ObjectDisposedException>(() => people.Update(new PersonEntity()));
        Should.Throw<ObjectDisposedException>(() => people.Remove(new PersonEntity()));
        await Should.ThrowAsync<ObjectDisposedException>(async () => await people.FindAsync([1]));
        await Should.ThrowAsync<ObjectDisposedException>(async () => await context.SaveChangesAsync());
        (await Data.ReadPeopleAsync()).Length.ShouldBe(2);
    }
}
