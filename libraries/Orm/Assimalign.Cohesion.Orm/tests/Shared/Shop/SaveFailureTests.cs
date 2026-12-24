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
public abstract class SaveFailureTests<TData> : SaveTestBase<TData> where TData : SaveData, new()
{
    [Fact(DisplayName = "Cohesion Test [Orm] - Failed save: Should store nothing, and save everything at the next attempt")]
    public async Task SaveChangesAsync_AfterAFailure_SavesEverything()
    {
        await using IOrmContext crews = Data.CreateCrews();
        (await crews.Members.FindAsync([1]))!.Name = "Anna";
        CrewEntity twin = new() { Id = 3, Name = "Red", Members = [new MemberEntity { Id = 4, Name = "Dan" }] };
        crews.Crews.Add(twin);
        crews.Badges.Remove((await crews.Badges.FindAsync(["X0"]))!);

        (await FailAsync(crews, OrmErrorCode.AlreadyExists)).InnerException.ShouldNotBeNull();

        (await Data.ReadMembersAsync()).ShouldBe(["Ann 1 ", "Ben 1 Ann", "Cleo 2 Ann"]);
        (await ReadBadgesAsync()).ShouldBe(["A1", "B2", "X0"]);
        twin.Members![0].CrewId.ShouldBe(0, "a failed save changes no entity");
        twin.Name = "Green";
        (await crews.SaveChangesAsync()).ShouldBe(4);
        (await Data.ReadMembersAsync()).ShouldBe(["Anna 1 ", "Ben 1 Anna", "Cleo 2 Anna", "Dan 3 "]);
        (await ReadBadgesAsync()).ShouldBe(["A1", "B2"]);

        Task<string[]> ReadBadgesAsync() => SaveData.ReadAsync(Data.CreateCrews(), c => c.Badges.OrderBy(b => b.Code), b => b.Code);
    }

    [Fact(DisplayName = "Cohesion Test [Orm] - Failed save: Should find a taken key without the database when it knows the entity")]
    public async Task SaveChangesAsync_KeyOfALoadedEntity_FailsBeforeSending()
    {
        await using IOrmContext context = Data.CreatePeople();
        await context.People.ToListAsync();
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

        (await FailAsync(context, OrmErrorCode.AlreadyExists)).Message.ShouldStartWith("PersonEntity cannot be saved, because its key,");

        (await Data.ReadPeopleAsync()).ShouldBe(["1 Ada, London, abc", "2 Grace, nowhere, def"]);
    }

    [Fact(DisplayName = "Cohesion Test [Orm] - Failed save: Should store nothing when an entity is gone")]
    public async Task SaveChangesAsync_RemovedByAnother_ReportsNotFound()
    {
        await using IOrmContext context = Data.CreatePeople();
        List<PersonEntity> both = await context.People.OrderBy(p => p.Id).ToListAsync();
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

    [Theory(DisplayName = "Cohesion Test [Orm] - Failed save: Should only claim an outcome that it knows when the connection breaks")]
    [InlineData(1, 0, OrmErrorCode.OutcomeUnknown)]
    [InlineData(2, 0, OrmErrorCode.Unavailable)]
    [InlineData(2, 1, OrmErrorCode.Unavailable)]
    [InlineData(2, 2, OrmErrorCode.Unavailable)]
    [InlineData(2, 3, OrmErrorCode.OutcomeUnknown)]
    public async Task SaveChangesAsync_BrokenConnection_ReportsWhatIsKnown(int changes, int statement, OrmErrorCode code)
    {
        await using IOrmContext context = Data.CreatePeople();
        context.People.Remove((await context.People.FindAsync([1]))!);
        if (changes == 2)
        {
            context.People.Add(new PersonEntity { Id = 3, Name = "Alan", PasswordHash = "" });
        }

        Data.Sending = _ =>
        {
            if (statement-- == 0)
            {
                Data.Sending = null;
                Data.Break();
            }
        };

        (await FailAsync(context, code)).Message.ShouldBe(code == OrmErrorCode.OutcomeUnknown
            ? "The connection was lost before the database confirmed the save, so the changes may or may not be stored."
            : "The database cannot be reached, so nothing was saved. The inner exception has the reason.");
        (await context.SaveChangesAsync()).ShouldBe(changes, "the changes are still noted");
    }

    [Theory(DisplayName = "Cohesion Test [Orm] - Conflict: Should repeat a save after another one changed the same entity")]
    [InlineData(9)]
    [InlineData(10)]
    public async Task SaveChangesAsync_Conflicts_TriesTenTimes(int conflicts)
    {
        await using IOrmContext context = Data.CreatePeople();
        List<PersonEntity> both = await context.People.OrderBy(p => p.Id).ToListAsync();
        both[0].City = "Paris";
        both[1].City = "Rome";
        int attempts = 0;
        Func<Task>? commit = null;
        Data.Sending = text =>
        {
            if (text == "BEGIN" && attempts++ < conflicts)
            {
                commit = Task.Run(Data.CompeteAsync).Result;
            }
            else if (Interlocked.Exchange(ref commit, null) is { } end)
            {
                // This is the change of the first person, which waits in the database a moment later.
                _ = Task.Delay(100).ContinueWith(_ => end());
            }
        };

        if (conflicts < 10)
        {
            (await context.SaveChangesAsync()).ShouldBe(2);
            (await Data.ReadPeopleAsync()).ShouldBe(["1 Rival, Paris, abc", "2 Grace, Rome, def"]);
        }
        else
        {
            (await FailAsync(context, OrmErrorCode.Conflict)).Message.ShouldEndWith("came in between at every attempt, so nothing was saved. Another save can succeed.");
            (await Data.ReadPeopleAsync()).ShouldBe(["1 Rival, London, abc", "2 Grace, nowhere, def"]);
        }
    }

    [Fact(DisplayName = "Cohesion Test [Orm] - Cancelled save: Should store nothing and save everything later")]
    public async Task SaveChangesAsync_Cancelled_KeepsTheChanges()
    {
        await using IOrmContext context = Data.CreatePeople();
        context.People.Remove((await context.People.FindAsync([1]))!);
        context.People.Add(new PersonEntity { Id = 3, Name = "Alan", PasswordHash = "" });
        using CancellationTokenSource early = new();
        await early.CancelAsync();
        Data.Statements.Clear();
        await Should.ThrowAsync<OperationCanceledException>(async () => await context.SaveChangesAsync(early.Token));
        Data.Statements.ShouldBeEmpty();
        using CancellationTokenSource late = new();
        Data.Sending = text =>
        {
            if (text.StartsWith("INSERT", StringComparison.Ordinal))
            {
                late.Cancel();
            }
        };

        await Should.ThrowAsync<OperationCanceledException>(async () => await context.SaveChangesAsync(late.Token));

        Data.Sending = null;
        (await Data.ReadPeopleAsync()).ShouldBe(["1 Ada, London, abc", "2 Grace, nowhere, def"]);
        (await context.SaveChangesAsync()).ShouldBe(2);
        (await Data.ReadPeopleAsync()).ShouldBe(["2 Grace, nowhere, def", "3 Alan, nowhere, "]);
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
            errors.Add(Record.Exception(() => context.People.ToListAsync().AsTask().GetAwaiter().GetResult()));
        };

        (await context.SaveChangesAsync()).ShouldBe(1);

        errors.Select(error => error?.Message).Distinct().ShouldBe(["This context is saving. Wait for the end of it before using the context again."]);
        errors.Count.ShouldBe(5);
        (await context.People.ToListAsync()).Count.ShouldBe(2);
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

        await context.People.ToListAsync();

        error.ShouldBeOfType<InvalidOperationException>().Message.ShouldBe("This context is running a query. Wait for the end of it before saving.");
        (await context.SaveChangesAsync()).ShouldBe(1);
    }

    private protected static async Task<OrmException> FailAsync(IOrmContext context, OrmErrorCode code)
    {
        OrmException error = await Should.ThrowAsync<OrmException>(async () => await context.SaveChangesAsync());
        error.Code.ShouldBe(code, error.ToString());
        return error;
    }
}
