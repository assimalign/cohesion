using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.KeyValuePair.Client;
using Assimalign.Cohesion.Orm;
using Assimalign.Cohesion.Orm.Tests.Shop;

namespace Assimalign.Cohesion.Database.KeyValuePair.Orm.Tests;

public sealed class KeyValueSaveFailureTests : SaveFailureTests<PersonFixture>
{
    [Theory(DisplayName = "Cohesion Test [Orm.KeyValuePair] - Failed save: Should not remove an entity that has others under it")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SaveChangesAsync_RemovedParent_NeedsItsChildrenRemoved(bool isLoaded)
    {
        await Data.Database.StoreAsync(ProjectContext.Entries);
        await using ProjectContext context = new(Data.Database.Client);
        ProjectEntity project = isLoaded ? (await context.Projects.FindWithChildrenAsync(["A"]))! : new ProjectEntity { Code = "A" };
        context.Projects.Remove(project);

        (await FailAsync(context, OrmErrorCode.StillReferenced)).Message.ShouldBe(
            "ProjectEntity cannot be removed, because other entries are stored under it. Load them with FindWithChildrenAsync and remove them as well.");

        context.Set<BudgetEntity>().Remove(new BudgetEntity { Project = new ProjectEntity { Code = "A" } });
        context.Boards.Remove(new BoardEntity { ProjectCode = "A", Number = 9 });
        context.Boards.Remove(new BoardEntity { ProjectCode = "A", Number = 10 });
        (await FailAsync(context, OrmErrorCode.StillReferenced)).Message.ShouldStartWith("BoardEntity cannot be removed, because other entries are stored under it.");
        (await Data.Database.ReadAsync("projects/A/")).Length.ShouldBe(6);
    }

    [Fact(DisplayName = "Cohesion Test [Orm.KeyValuePair] - Failed save: Should remove an entity when only entries of others are under it")]
    public async Task SaveChangesAsync_EntriesOutsideTheModel_StayWhereTheyAre()
    {
        await Data.Database.StoreAsync("""{ "projects/B": { }, "projects/B/files/1": 1, "projects/B/boards": 2, "projects/B/boards/1/cards/2026-12-24/1": { } }""");
        await using ProjectContext context = new(Data.Database.Client);
        context.Projects.Remove((await context.Projects.FindWithChildrenAsync(["B"]))!);

        (await context.SaveChangesAsync()).ShouldBe(1);

        (await Data.Database.ReadAsync("projects/B")).Select(entry => entry.Split(' ')[0]).ShouldBe(["projects/B/boards", "projects/B/boards/1/cards/2026-12-24/1", "projects/B/files/1"]);
    }

    [Fact(DisplayName = "Cohesion Test [Orm.KeyValuePair] - Failed save: Should not add an entity under one that is missing")]
    public async Task SaveChangesAsync_MissingParent_ReportsReferenceNotFound()
    {
        await Data.Database.StoreAsync(ProjectContext.Entries);
        await using ProjectContext context = new(Data.Database.Client);
        BoardEntity board = new() { ProjectCode = "X", Number = 1 };
        context.Boards.Add(board);
        context.Boards.Add(new BoardEntity { ProjectCode = "B", Number = 1 });

        (await FailAsync(context, OrmErrorCode.ReferenceNotFound)).Message.ShouldBe(
            "BoardEntity cannot be saved, because the entity that it is stored under is not in the database.");

        (await Data.Database.ReadAsync("projects/B/")).ShouldBeEmpty("the other one is not saved alone");
        context.Projects.Add(new ProjectEntity { Code = "X" });
        (await context.SaveChangesAsync()).ShouldBe(3);
    }

    [Fact(DisplayName = "Cohesion Test [Orm.KeyValuePair] - Failed save: Should not add an entity under one that the save removes")]
    public async Task SaveChangesAsync_NewEntityUnderARemovedOne_ReportsStillReferenced()
    {
        await Data.Database.StoreAsync(ProjectContext.Entries);
        await using ProjectContext context = new(Data.Database.Client);
        context.Projects.Remove((await context.Projects.FindAsync(["B"]))!);
        context.Boards.Add(new BoardEntity { ProjectCode = "B", Number = 1 });

        await FailAsync(context, OrmErrorCode.StillReferenced);

        (await Data.Database.ReadAsync("projects/B")).ShouldBe(["""projects/B { "code": "B" }"""]);
    }

    [Fact(DisplayName = "Cohesion Test [Orm.KeyValuePair] - Failed save: Should try again when somebody else changed an entry, and keep both changes")]
    public async Task SaveChangesAsync_EntryChangedByAnother_KeepsBothChanges()
    {
        await using PersonContext context = new(Data.Database.Client);
        PersonEntity ada = (await context.Set<PersonEntity>().FindAsync([1]))!;
        PersonEntity grace = (await context.Set<PersonEntity>().FindAsync([2]))!;
        ada.City = "Paris";
        grace.City = "Rome";
        await Data.Database.StoreAsync("""{ "people/1": { "id": 1, "name": "Ada Lovelace", "city": "Oxford", "passwordHash": "abc", "age": 36 } }""");

        (await context.SaveChangesAsync()).ShouldBe(2);

        Data.Database.Commands.Select(command => command.Split(' ')[0]).ShouldBe(["WRITE", "GET", "WRITE"], "only the changed entry is read again");
        (await Data.Database.ReadAsync("people/")).ShouldBe(
        [
            """people/1 {"id":1,"name":"Ada Lovelace","city":"Paris","passwordHash":"abc","age":36}""",
            """people/2 {"id":2,"name":"Grace","passwordHash":"def","city":"Rome"}"""
        ]);
    }

    [Fact(DisplayName = "Cohesion Test [Orm.KeyValuePair] - Failed save: Should give up when somebody else is always faster")]
    public async Task SaveChangesAsync_EntryAlwaysChanged_ReportsConflict()
    {
        await using PersonContext context = new(Data.Database.Client);
        (await context.Set<PersonEntity>().FindAsync([1]))!.City = "Paris";
        int attempts = 0;
        await using KeyValueClient client = Data.Database.CreateClient();
        Data.Sending = command =>
        {
            if (command.StartsWith("WRITE", StringComparison.Ordinal))
            {
                attempts++;
                Compete(client).GetAwaiter().GetResult();
            }
        };

        OrmException error = await FailAsync(context, OrmErrorCode.Conflict);

        error.Message.ShouldBe("Other changes to the same entries came in between at every attempt, so nothing was saved. Another save can succeed.");
        attempts.ShouldBe(10);
        Data.Sending = null;
        (await context.SaveChangesAsync()).ShouldBe(1);
        (await Data.ReadPeopleAsync())[0].ShouldBe("1 Another, Paris, abc");

        static async Task Compete(KeyValueClient client)
        {
            await using KeyValueConnection connection = await client.ConnectAsync();
            await connection.PutAsync("people/1"u8.ToArray(), """{"id":1,"name":"Another","passwordHash":"abc"}"""u8.ToArray());
        }
    }

    [Fact(DisplayName = "Cohesion Test [Orm.KeyValuePair] - Failed save: Should name the entity whose entry is too large")]
    public async Task SaveChangesAsync_LargeEntry_NamesTheClass()
    {
        await using ProjectContext context = new(Data.Database.Client);
        context.Projects.Add(new ProjectEntity { Code = "A", Boards = [new BoardEntity { Number = 1, Name = new string('x', 9_000) }] });

        OrmException error = await FailAsync(context, OrmErrorCode.Unknown);

        error.Message.ShouldBe("BoardEntity cannot be saved, because its entry is too large. The inner exception has the size and the limit.");
        error.InnerException.ShouldBeOfType<KeyValueClientException>().Diagnostics[0].Code.ShouldBe("CV06105");
        (await Data.Database.ReadAsync("projects")).ShouldBeEmpty();
    }

    [Fact(DisplayName = "Cohesion Test [Orm.KeyValuePair] - Failed save: Should tell that the changes do not fit into one request")]
    public async Task SaveChangesAsync_LargeSave_ReportsIt()
    {
        await using ProjectContext context = new(Data.Database.Client);
        List<BoardEntity> boards = [.. Enumerable.Range(1, 2_500).Select(i => new BoardEntity { Number = i, Name = new string('x', 7_000) })];
        ProjectEntity project = new() { Code = "A", Boards = boards };
        context.Projects.Add(project);

        OrmException error = await FailAsync(context, OrmErrorCode.Unknown);

        error.Message.ShouldBe(
            "The changes are too large for one request, so nothing was saved. Save fewer entities together. The inner exception has the size and the limit.");
        (await Data.Database.ReadAsync("projects")).ShouldBeEmpty();
        project.Boards = boards[..10];
        (await context.SaveChangesAsync()).ShouldBe(11);
    }

    [Fact(DisplayName = "Cohesion Test [Orm.KeyValuePair] - Failed save: Should name the entity whose key is too long")]
    public async Task SaveChangesAsync_LongKey_NamesTheClass()
    {
        await Data.Database.StoreAsync(ProjectContext.Entries);
        await using ProjectContext context = new(Data.Database.Client);
        context.Projects.Add(new ProjectEntity { Code = new string('x', 1_100) });
        context.Boards.Add(new BoardEntity { ProjectCode = "A", Number = 1, Name = new string('x', 5_000) });

        OrmException error = await FailAsync(context, OrmErrorCode.Unknown);

        error.Message.ShouldBe("ProjectEntity cannot be saved, because its entry is too large. The inner exception has the size and the limit.");
        error.InnerException!.Message.ShouldBe("Index key of 1109 bytes exceeds the 1024-byte maximum.");
    }
}
