using System;
using System.Linq;
using System.Text;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.KeyValuePair.Client;

namespace Assimalign.Cohesion.Database.KeyValuePair.Orm.Tests;

public sealed class KeyValueFindTests : IAsyncLifetime
{
    private static readonly DateOnly _day = new(2026, 12, 24);
    private KeyValueTestDatabase _database = null!;

    public async Task InitializeAsync() => _database = await KeyValueTestDatabase.CreateAsync(ProjectContext.Entries);

    public async Task DisposeAsync() => await _database.DisposeAsync();

    [Fact(DisplayName = "Cohesion Test [Orm.KeyValuePair] - Lookup: Should read one entry, and only once")]
    public async Task FindAsync_StoredEntity_ReadsItAlone()
    {
        await using ProjectContext context = new(_database.Client);

        ProjectEntity project = (await context.Projects.FindAsync(["A"]))!;

        (project.Code, project.Title).ShouldBe(("A", "Apollo"));
        project.Boards.ShouldBeNull("nothing asked for them");
        project.Budget.ShouldBeNull();
        (await context.Projects.FindAsync(["A"])).ShouldBeSameAs(project);
        _database.Commands.ShouldBe(["GET @k"]);
        (await context.Projects.FindAsync(["C"])).ShouldBeNull();
    }

    [Fact(DisplayName = "Cohesion Test [Orm.KeyValuePair] - Lookup: Should find a nested entity by the key of its parent and its own")]
    public async Task FindAsync_NestedEntity_TakesTheKeyOfTheParentFirst()
    {
        await using ProjectContext context = new(_database.Client);

        BoardEntity board = (await context.Boards.FindAsync(["A", 9]))!;
        CardEntity card = (await context.Cards.FindAsync([new object[] { "A", 9 }, _day, 2]))!;
        CommentEntity comment = (await context.Set<CommentEntity>().FindAsync([new object[] { new object[] { "A", 9 }, _day, 1 }, 1]))!;
        BudgetEntity budget = (await context.Set<BudgetEntity>().FindAsync(["A"]))!;

        (board.ProjectCode, board.Number, board.Name).ShouldBe(("A", 9, "Now"));
        (card.Day, card.Position, card.Text).ShouldBe((_day, 2, "Suit"));
        comment.Text.ShouldBe("Full");
        budget.Amount.ShouldBe(12.50m);
        board.Project.ShouldBeNull("nothing asked for it");
    }

    [Fact(DisplayName = "Cohesion Test [Orm.KeyValuePair] - Lookup: Should load everything under an entity with one request")]
    public async Task FindWithChildrenAsync_SeveralLevels_LoadsAllOfThem()
    {
        await using ProjectContext context = new(_database.Client);

        ProjectEntity project = (await context.Projects.FindWithChildrenAsync(["A"]))!;

        _database.Commands.ShouldBe(["SCAN FROM @start TO @end"]);
        project.Title.ShouldBe("Apollo");
        project.Budget!.Amount.ShouldBe(12.50m);
        project.Budget.Project.ShouldBeSameAs(project);
        project.Boards!.Select(board => (board.ProjectCode, board.Number, board.Name)).ShouldBe([("A", 9, "Now"), ("A", 10, "Later")]);
        project.Boards!.ShouldAllBe(board => board.Project == project);
        project.Boards![0].Cards!.Select(card => (card.Day, card.Position, card.Text)).ShouldBe([(_day, 1, "Fuel"), (_day, 2, "Suit")]);
        project.Boards[0].Cards![0].Comments.ShouldHaveSingleItem().Text.ShouldBe("Full");
        project.Boards[0].Cards![1].Comments.ShouldBeEmpty("a list that was loaded is not null");
        project.Boards[1].Cards.ShouldBeEmpty();
    }

    [Fact(DisplayName = "Cohesion Test [Orm.KeyValuePair] - Lookup: Should load a part of a tree, and connect it with the rest later")]
    public async Task FindWithChildrenAsync_NestedEntity_LoadsWhatIsUnderIt()
    {
        await using ProjectContext context = new(_database.Client);

        BoardEntity board = (await context.Boards.FindWithChildrenAsync(["A", 9]))!;

        board.Cards!.Select(card => card.Text).ShouldBe(["Fuel", "Suit"]);
        board.Project.ShouldBeNull("it is above the board");
        ProjectEntity project = (await context.Projects.FindWithChildrenAsync(["A"]))!;
        project.Boards![0].ShouldBeSameAs(board);
        board.Project.ShouldBeSameAs(project);
    }

    [Fact(DisplayName = "Cohesion Test [Orm.KeyValuePair] - Lookup: Should leave out what is not under the entity or not in the model")]
    public async Task FindWithChildrenAsync_OtherEntries_IgnoresThem()
    {
        await _database.StoreAsync("""
            {
                "projects/A.old": { "code": "A.old" },
                "projects/A/files/1": 1,
                "projects/A/boards": 2,
                "projects/A/boards/11/cards/2026-12-24/1": { "day": "2026-12-24", "position": 1, "text": "Its board is gone" },
                "projects/A/boards/9/cards/2026-12-24": 3,
                "projects/A/budget/1": 4
            }
            """);
        await using (KeyValueConnection connection = await _database.Client.ConnectAsync())
        {
            await connection.PutAsync((byte[])[.. "projects/A/"u8, 0xff], "5"u8.ToArray());
        }

        await using ProjectContext context = new(_database.Client);

        ProjectEntity project = (await context.Projects.FindWithChildrenAsync(["A"]))!;

        project.Boards!.Select(board => board.Number).ShouldBe([9, 10]);
        project.Boards!.Sum(board => board.Cards!.Count).ShouldBe(2);
        project.Budget!.Amount.ShouldBe(12.50m);
        (await context.Projects.FindAsync(["A-1"]))!.Title.ShouldBe("Apollo 1", "it is between the project and its boards in the order of the keys");
    }

    [Fact(DisplayName = "Cohesion Test [Orm.KeyValuePair] - Lookup: Should load empty lists for an entity that has nothing under it")]
    public async Task FindWithChildrenAsync_NothingUnderIt_LoadsEmptyLists()
    {
        await using ProjectContext context = new(_database.Client);

        ProjectEntity project = (await context.Projects.FindWithChildrenAsync(["B"]))!;

        project.Title.ShouldBeNull();
        project.Boards.ShouldBeEmpty();
        project.Budget.ShouldBeNull();
    }

    [Fact(DisplayName = "Cohesion Test [Orm.KeyValuePair] - Lookup: Should find nothing when only entries under the key are stored")]
    public async Task FindWithChildrenAsync_MissingEntity_ReturnsNull()
    {
        await _database.StoreAsync("""{ "projects/C/boards/1": { "number": 1 } }""");
        await using ProjectContext context = new(_database.Client);

        (await context.Projects.FindWithChildrenAsync(["C"])).ShouldBeNull();
        (await context.Projects.FindWithChildrenAsync(["D"])).ShouldBeNull();
    }

    [Fact(DisplayName = "Cohesion Test [Orm.KeyValuePair] - Lookup: Should only read the entry of a class that has no others under it")]
    public async Task FindWithChildrenAsync_ClassWithoutChildren_ReadsOneEntry()
    {
        await using ProjectContext context = new(_database.Client);

        (await context.Set<BudgetEntity>().FindWithChildrenAsync(["A"]))!.Amount.ShouldBe(12.50m);

        _database.Commands.ShouldBe(["GET @k"]);
    }

    [Fact(DisplayName = "Cohesion Test [Orm.KeyValuePair] - Lookup: Should keep the values of the entities that the context knows")]
    public async Task FindWithChildrenAsync_KnownEntities_KeepTheirValues()
    {
        await using ProjectContext context = new(_database.Client);
        ProjectEntity project = (await context.Projects.FindAsync(["A"]))!;
        BoardEntity board = (await context.Boards.FindAsync(["A", 9]))!;
        project.Title = "Artemis";
        await _database.StoreAsync("""
            {
                "projects/A": { "code": "A", "title": "Another" },
                "projects/A/boards/9": { "projectCode": "A", "number": 9, "name": "Another" },
                "projects/A/boards/11": { "projectCode": "A", "number": 11, "name": "New" }
            }
            """);

        (await context.Projects.FindWithChildrenAsync(["A"])).ShouldBeSameAs(project);

        project.Title.ShouldBe("Artemis");
        project.Boards!.Select(b => b.Name).ShouldBe(["Now", "Later", "New"]);
        project.Boards![0].ShouldBeSameAs(board);
    }

    [Fact(DisplayName = "Cohesion Test [Orm.KeyValuePair] - Lookup: Should answer as if the noted changes were saved")]
    public async Task FindWithChildrenAsync_NotedEntities_NeedsNoRequest()
    {
        await using ProjectContext context = new(_database.Client);
        ProjectEntity added = new() { Code = "C", Boards = [new BoardEntity { Number = 1 }] };
        context.Projects.Add(added);
        context.Projects.Remove(new ProjectEntity { Code = "A" });

        (await context.Projects.FindWithChildrenAsync(["C"])).ShouldBeSameAs(added);
        (await context.Projects.FindWithChildrenAsync(["A"])).ShouldBeNull();

        _database.Commands.ShouldBeEmpty();
    }

    [Fact(DisplayName = "Cohesion Test [Orm.KeyValuePair] - Lookup: Should name an entry that the class cannot hold")]
    public async Task FindAsync_AnotherValue_NamesTheProperty()
    {
        await _database.StoreAsync("""
            {
                "projects/text": "text",
                "projects/number": { "title": 7 },
                "projects/A/boards/9/cards/2026-12-24/3": { },
                "projects/D": { "code": "D" },
                "projects/D/boards/07": { "number": 7 }
            }
            """);
        await using ProjectContext context = new(_database.Client);

        (await RefuseAsync(() => context.Projects.FindAsync(["text"]))).ShouldBe(
            "ProjectEntity is stored as a JSON object in projects/{code}, but an entry has another value there. Correct the entry, or keep other data under other keys.");
        (await RefuseAsync(() => context.Projects.FindAsync(["number"]))).ShouldBe(
            "ProjectEntity.Title is stored as String, but an entry has another value for it: Number. Change the type of the property, or correct the entry.");
        (await RefuseAsync(() => context.Cards.FindAsync([new object[] { "A", 9 }, _day, 3]))).ShouldBe(
            "CardEntity.Text does not allow null, but an entry has no value for text in projects/{code}/boards/{number}/cards/{day}/{position}. "
            + "Make the property nullable, or add the value to the entries.");
        (await RefuseAsync(() => context.Projects.FindWithChildrenAsync(["D"]))).ShouldBe(
            "BoardEntity.Number is stored as Int32, but an entry has another value for it: 07. Change the type of the property, or correct the entry.");

        static async Task<string> RefuseAsync<T>(Func<ValueTask<T>> find)
            => (await Should.ThrowAsync<InvalidOperationException>(async () => await find())).Message;
    }

    [Fact(DisplayName = "Cohesion Test [Orm.KeyValuePair] - Lookup: Should refuse a wrong key before asking the database")]
    public async Task FindWithChildrenAsync_WrongKey_ExplainsTheKey()
    {
        await using ProjectContext context = new(_database.Client);

        await RefuseAsync([9], "The key of BoardEntity has 2 part(s), not 1.");
        await RefuseAsync(["A", "9"], "Part 2 of the key of BoardEntity is a Int32, not a String.");
        await RefuseAsync([null!, 9], "Part 1 of the key of BoardEntity is a String, not a null.");
        await Should.ThrowAsync<ArgumentNullException>(async () => await context.Boards.FindWithChildrenAsync(null!));

        _database.Commands.ShouldBeEmpty();

        async Task RefuseAsync(object[] keys, string message)
        {
            (await Should.ThrowAsync<ArgumentException>(async () => await context.Boards.FindWithChildrenAsync(keys))).Message.ShouldStartWith(message);
            (await Should.ThrowAsync<ArgumentException>(async () => await context.Boards.FindAsync(keys))).Message.ShouldStartWith(message);
        }
    }

    [Fact(DisplayName = "Cohesion Test [Orm.KeyValuePair] - Lookup: Should find entities by keys with any text")]
    public async Task FindWithChildrenAsync_KeysWithSeparators_FindsTheEntities()
    {
        string[] codes = ["A/boards/9", "~1", "~", "/", "", " ", "\u00e9 \ud83d\ude00", "%2F", "a\tb"];
        await using (ProjectContext context = new(_database.Client))
        {
            foreach (string code in codes)
            {
                context.Projects.Add(new ProjectEntity { Code = code, Title = $"<{code}>", Boards = [new BoardEntity { Number = 1, Name = code }] });
            }

            (await context.SaveChangesAsync()).ShouldBe(2 * codes.Length);
        }

        await using ProjectContext other = new(_database.Client);
        foreach (string code in codes)
        {
            ProjectEntity? project = await other.Projects.FindWithChildrenAsync([code]);

            project?.Title.ShouldBe($"<{code}>");
            (project?.Boards).ShouldNotBeNull(code).ShouldHaveSingleItem().Name.ShouldBe(code);
        }

        (await _database.ReadAsync("projects/A~1")).Select(entry => entry.Split(' ')[0]).ShouldBe(["projects/A~1boards~19", "projects/A~1boards~19/boards/1"]);
    }
}
