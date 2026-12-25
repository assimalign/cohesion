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
public abstract class SaveNoteTests<TData> : SaveTestBase<TData> where TData : PersonData, new()
{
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
        PersonEntity[] both = [(await context.People.FindAsync([1]))!, (await context.People.FindAsync([2]))!];
        both.ToList().ForEach(context.People.Remove);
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
        PersonEntity ada = (await context.People.FindAsync([1]))!;
        PersonEntity next = new() { Id = 1, Name = "Augusta", PasswordHash = "xyz" };
        context.People.Add(next);
        context.People.Remove(ada);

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

    [Fact(DisplayName = "Cohesion Test [Orm] - Note: Should refuse everything after the context was disposed")]
    public async Task Notes_AfterDisposal_Throw()
    {
        IOrmContext context = Data.CreatePeople();
        IOrmEntitySet<PersonEntity> people = context.People;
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
