using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

// Deviates from the repo RootNamespace rule per design decision: database tests share the same expectations.
namespace Assimalign.Cohesion.Orm.Tests.Shop;

/// <summary>
/// Saves changes of two kinds. The class with the tests of a database derives from it when they are a transaction there.
/// </summary>
/// <typeparam name="TData">The database.</typeparam>
public abstract class SaveTransactionTests<TData> : SaveTestBase<TData> where TData : SaveData, new()
{
    [Theory(DisplayName = "Cohesion Test [Orm] - Transaction: Should only claim an outcome that it knows when the connection breaks")]
    [InlineData(0, OrmErrorCode.Unavailable)]
    [InlineData(1, OrmErrorCode.Unavailable)]
    [InlineData(2, OrmErrorCode.Unavailable)]
    [InlineData(3, OrmErrorCode.OutcomeUnknown)]
    public async Task SaveChangesAsync_BrokenConnection_ReportsWhatIsKnown(int statement, OrmErrorCode code)
    {
        await using IOrmContext context = Data.CreatePeople();
        context.People.Remove((await context.People.FindAsync([1]))!);
        context.People.Add(new PersonEntity { Id = 3, Name = "Alan", PasswordHash = "" });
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
        (await context.SaveChangesAsync()).ShouldBe(2, "the changes are still noted");
    }

    [Theory(DisplayName = "Cohesion Test [Orm] - Transaction: Should repeat a save after another one changed the same entity")]
    [InlineData(9)]
    [InlineData(10)]
    public async Task SaveChangesAsync_Conflicts_TriesTenTimes(int conflicts)
    {
        await using IOrmContext context = Data.CreatePeople();
        PersonEntity[] both = [(await context.People.FindAsync([1]))!, (await context.People.FindAsync([2]))!];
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

    [Fact(DisplayName = "Cohesion Test [Orm] - Transaction: Should store nothing after a cancellation in the middle, and everything later")]
    public async Task SaveChangesAsync_CancelledInTheMiddle_KeepsTheChanges()
    {
        await using IOrmContext context = Data.CreatePeople();
        context.People.Remove((await context.People.FindAsync([1]))!);
        context.People.Add(new PersonEntity { Id = 3, Name = "Alan", PasswordHash = "" });
        using CancellationTokenSource source = new();
        Data.Sending = text =>
        {
            if (text.StartsWith("INSERT", StringComparison.Ordinal))
            {
                source.Cancel();
            }
        };

        await Should.ThrowAsync<OperationCanceledException>(async () => await context.SaveChangesAsync(source.Token));

        Data.Sending = null;
        (await Data.ReadPeopleAsync()).ShouldBe(["1 Ada, London, abc", "2 Grace, nowhere, def"]);
        (await context.SaveChangesAsync()).ShouldBe(2);
        (await Data.ReadPeopleAsync()).ShouldBe(["2 Grace, nowhere, def", "3 Alan, nowhere, "]);
    }
}
