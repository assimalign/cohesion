using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Graph.Client;
using Assimalign.Cohesion.Orm;
using Assimalign.Cohesion.Orm.Tests.Shop;

namespace Assimalign.Cohesion.Database.Graph.Orm.Tests;

/// <summary>
/// Saves more than one statement can take: 1,600 people, each with a name of 7,900 letters. A node cannot have much more than that.
/// </summary>
public sealed class GraphSaveTransactionTests : SaveTestBase<SaveFixture>
{
    private const int count = 1_600;
    private const string people = "MATCH (p:Person) RETURN MIN(p.id), MAX(p.id), COUNT(*), SUM(char_length(p.name))";

    [Fact(DisplayName = "Cohesion Test [Orm.Graph] - Transaction: Should divide long values over statements that are stored together")]
    public async Task SaveChangesAsync_LongValues_SendsATransaction()
    {
        await using PersonContext context = Add();

        (await context.SaveChangesAsync()).ShouldBe(count);

        const string part = """CALL () { FOR s IN @p0 MERGE (n:"Person" {"id": s[0]}) ON CREATE SET n."passwordHash" = s[1], n."name" = s[2], n."city" = s[3] ON MATCH SET n."id" = 1/0 }""";
        string[] parts = [.. Enumerable.Range(0, 3).Select(i => part.Replace("@p0", $"@p{i}", StringComparison.Ordinal))];
        Data.Statements.ShouldBe(["BEGIN", string.Join(" ", parts), parts[0], "COMMIT"]);
        (await Data.Database.ReadAsync(people)).ShouldBe([$"1, {count + 2}, {count + 2}, {count * 7_900 + 8}"]);
    }

    [Fact(DisplayName = "Cohesion Test [Orm.Graph] - Transaction: Should repeat a save of many entities after another one changed the same edge")]
    public async Task SaveChangesAsync_Conflicts_TriesTenTimes()
    {
        await using (GraphConnection connection = await Data.Database.Client.ConnectAsync())
        {
            await connection.ExecuteAsync("FOR id IN @ids INSERT (:Crew {id: id, name: ''})", new Dictionary<string, object?> { ["ids"] = Enumerable.Range(10_001, 10_000).ToArray() });
        }

        await using CrewContext crews = Data.CreateCrews();
        BadgeEntity badge = (await crews.Badges.Include(b => b.Member).Where(b => b.Code == "A1").FirstOrDefaultAsync())!;
        badge.Member = null;
        foreach (int id in Enumerable.Range(10_001, 10_000))
        {
            crews.Crews.Remove(new CrewEntity { Id = id });
        }

        int conflicts = 10;
        Func<Task>? commit = null;
        Data.Statements.Clear();
        Data.Sending = text =>
        {
            if (text == "BEGIN" && conflicts-- > 0)
            {
                commit = Task.Run(() => Data.CompeteAsync("MATCH (m:Member)-[e:BADGE]->(b:Badge {code: 'A1'}) DELETE e INSERT (m)-[:BADGE]->(b)")).Result;
            }
            else if (Interlocked.Exchange(ref commit, null) is { } end)
            {
                // The removal of the same edge waits in the database a moment later.
                _ = Task.Delay(100).ContinueWith(_ => end());
            }
        };

        (await FailAsync(crews, OrmErrorCode.Conflict)).Message.ShouldBe("Other changes to the same nodes came in between at every attempt, so nothing was saved. Another save can succeed.");

        (await Data.ReadBadgesAsync())[0].ShouldBe("A1 Ann");
        conflicts = 1;
        Data.Statements.Clear();
        (await crews.SaveChangesAsync()).ShouldBe(10_001);
        Data.Statements.Select(text => text.Split(' ')[0]).Where(word => word is "BEGIN" or "CALL").ShouldBe(["BEGIN", "CALL", "BEGIN", "CALL", "CALL"]);
        (await Data.ReadBadgesAsync())[0].ShouldBe("A1 ");
        (await Data.Database.ReadAsync("MATCH (c:Crew) RETURN MAX(c.id), COUNT(*)")).ShouldBe(["2, 2"]);
    }

    [Fact(DisplayName = "Cohesion Test [Orm.Graph] - Transaction: Should only claim an outcome that it knows when the connection breaks, and save everything later")]
    public async Task SaveChangesAsync_BrokenConnection_ReportsWhatIsKnown()
    {
        await using PersonContext context = Add();
        for (int last = 0; last <= 3; last++)
        {
            int statement = 0;
            Data.Sending = _ =>
            {
                if (statement++ == last)
                {
                    Data.Break();
                }
            };

            await FailAsync(context, last == 3 ? OrmErrorCode.OutcomeUnknown : OrmErrorCode.Unavailable);
            statement.ShouldBe(last + 1);
        }

        Data.Sending = null;
        (await context.SaveChangesAsync()).ShouldBe(count);
    }

    [Fact(DisplayName = "Cohesion Test [Orm.Graph] - Transaction: Should store nothing after a cancellation in the middle, and everything later")]
    public async Task SaveChangesAsync_CancelledInTheMiddle_KeepsTheChanges()
    {
        await using PersonContext context = Add();
        using CancellationTokenSource source = new();
        int statements = 0;
        Data.Sending = text =>
        {
            if (++statements == 3)
            {
                source.Cancel();
            }
        };

        await Should.ThrowAsync<OperationCanceledException>(async () => await context.SaveChangesAsync(source.Token));

        Data.Sending = null;
        (await Data.Database.ReadAsync(people)).ShouldBe(["1, 2, 2, 8"]);
        (await context.SaveChangesAsync()).ShouldBe(count);
    }

    private PersonContext Add()
    {
        PersonContext context = Data.CreatePeople();
        foreach (int id in Enumerable.Range(3, count))
        {
            context.People.Add(new PersonEntity { Id = id, Name = new string('x', 7_900), PasswordHash = "" });
        }

        return context;
    }
}
