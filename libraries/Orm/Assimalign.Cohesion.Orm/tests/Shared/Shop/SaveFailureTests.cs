using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

// Deviates from the repo RootNamespace rule per design decision: database tests share the same expectations.
namespace Assimalign.Cohesion.Orm.Tests.Shop;

/// <summary>
/// Saves what a database refuses, or what does not reach it. The class with the tests of a database derives from it.
/// </summary>
/// <typeparam name="TData">The database.</typeparam>
public abstract class SaveFailureTests<TData> : SaveTestBase<TData> where TData : PersonData, new()
{
    [Fact(DisplayName = "Cohesion Test [Orm] - Failed save: Should find a taken key without the database when it knows the entity")]
    public async Task SaveChangesAsync_KeyOfALoadedEntity_FailsBeforeSending()
    {
        await using IOrmContext context = Data.CreatePeople();
        await context.People.FindAsync([1]);
        context.People.Add(new PersonEntity { Id = 1, Name = "Another", PasswordHash = "" });
        Data.Statements.Clear();

        (await FailAsync(context, OrmErrorCode.AlreadyExists)).InnerException.ShouldBeNull();

        Data.Statements.ShouldBeEmpty();
    }

    [Fact(DisplayName = "Cohesion Test [Orm] - Failed save: Should tell that a key is taken")]
    public async Task SaveChangesAsync_KeyOfAnUnknownEntity_ReportsAlreadyExists()
    {
        await using IOrmContext context = Data.CreatePeople();
        context.People.Add(new PersonEntity { Id = 3, Name = "Alan", PasswordHash = "" });
        context.People.Add(new PersonEntity { Id = 1, Name = "Another", PasswordHash = "" });

        (await FailAsync(context, OrmErrorCode.AlreadyExists)).Message.ShouldStartWith("PersonEntity cannot be saved, because its key");

        (await Data.ReadPeopleAsync()).ShouldBe(["1 Ada, London, abc", "2 Grace, nowhere, def"]);
    }

    [Fact(DisplayName = "Cohesion Test [Orm] - Failed save: Should store nothing when an entity is gone")]
    public async Task SaveChangesAsync_RemovedByAnother_ReportsNotFound()
    {
        await using IOrmContext context = Data.CreatePeople();
        PersonEntity[] both = [(await context.People.FindAsync([1]))!, (await context.People.FindAsync([2]))!];
        await using IOrmContext other = Data.CreatePeople();
        other.People.Remove(new PersonEntity { Id = 2 });
        await other.SaveChangesAsync();
        both[0].City = "Paris";
        both[1].City = "Rome";

        (await FailAsync(context, OrmErrorCode.NotFound)).Message.ShouldStartWith("PersonEntity cannot be saved, because its ");

        (await Data.ReadPeopleAsync()).ShouldBe(["1 Ada, London, abc"]);
        context.People.Remove(both[1]);
        await FailAsync(context, OrmErrorCode.NotFound);
    }

    [Fact(DisplayName = "Cohesion Test [Orm] - Failed save: Should tell that the database cannot be reached")]
    public async Task SaveChangesAsync_StoppedServer_ReportsUnavailable()
    {
        await using IOrmContext context = Data.CreatePeople();
        context.People.Remove((await context.People.FindAsync([1]))!);
        await Data.StopAsync();

        OrmException error = await FailAsync(context, OrmErrorCode.Unavailable);

        error.Message.ShouldBe("The database cannot be reached, so nothing was saved. The inner exception has the reason.");
        await FailAsync(context, OrmErrorCode.Unavailable);
    }

    [Fact(DisplayName = "Cohesion Test [Orm] - Failed save: Should not claim to know the outcome when the connection breaks")]
    public async Task SaveChangesAsync_BrokenConnection_ReportsOutcomeUnknown()
    {
        await using IOrmContext context = Data.CreatePeople();
        context.People.Remove((await context.People.FindAsync([1]))!);
        Data.Sending = _ =>
        {
            Data.Sending = null;
            Data.Break();
        };

        (await FailAsync(context, OrmErrorCode.OutcomeUnknown)).Message.ShouldBe(
            "The connection was lost before the database confirmed the save, so the changes may or may not be stored.");
        (await context.SaveChangesAsync()).ShouldBe(1, "the change is still noted");
    }

    [Fact(DisplayName = "Cohesion Test [Orm] - Cancelled save: Should send nothing and save everything later")]
    public async Task SaveChangesAsync_Cancelled_KeepsTheChanges()
    {
        await using IOrmContext context = Data.CreatePeople();
        context.People.Remove((await context.People.FindAsync([1]))!);
        using CancellationTokenSource source = new();
        await source.CancelAsync();
        Data.Statements.Clear();

        await Should.ThrowAsync<OperationCanceledException>(async () => await context.SaveChangesAsync(source.Token));

        Data.Statements.ShouldBeEmpty();
        (await context.SaveChangesAsync()).ShouldBe(1);
        (await Data.ReadPeopleAsync()).ShouldBe(["2 Grace, nowhere, def"]);
    }

    [Fact(DisplayName = "Cohesion Test [Orm] - Save: Should have the context for itself")]
    public async Task SaveChangesAsync_WhileItRuns_RefusesOthers()
    {
        await using IOrmContext context = Data.CreatePeople();
        PersonEntity ada = (await context.People.FindAsync([1]))!;
        ada.City = "Paris";
        List<Exception?> errors = [];
        Data.Sending = _ =>
        {
            Data.Sending = null;
            errors.Add(Record.Exception(() => context.People.Add(new PersonEntity { Id = 7 })));
            errors.Add(Record.Exception(() => context.People.Update(new PersonEntity { Id = 7 })));
            errors.Add(Record.Exception(() => context.People.Remove(ada)));
            errors.Add(Record.Exception(() => context.SaveChangesAsync().AsTask().GetAwaiter().GetResult()));
            errors.Add(Record.Exception(() => context.People.FindAsync([1]).AsTask().GetAwaiter().GetResult()));
        };

        (await context.SaveChangesAsync()).ShouldBe(1);

        errors.Select(error => error?.Message).Distinct().ShouldBe(["This context is saving. Wait for the end of it before using the context again."]);
        errors.Count.ShouldBe(5);
        (await context.People.FindAsync([2])).ShouldNotBeNull();
    }

    [Fact(DisplayName = "Cohesion Test [Orm] - Save: Should wait for the queries of its context")]
    public async Task SaveChangesAsync_WhileAQueryRuns_Throws()
    {
        await using IOrmContext context = Data.CreatePeople();
        (await context.People.FindAsync([1]))!.City = "Paris";
        Exception? error = null;
        Data.Sending = _ =>
        {
            Data.Sending = null;
            error = Record.Exception(() => context.SaveChangesAsync().AsTask().GetAwaiter().GetResult());
        };

        await context.People.FindAsync([2]);

        error.ShouldBeOfType<InvalidOperationException>().Message.ShouldBe("This context is running a query. Wait for the end of it before saving.");
        (await context.SaveChangesAsync()).ShouldBe(1);
    }
}
