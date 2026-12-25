using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Orm;

namespace Assimalign.Cohesion.Database.KeyValuePair.Orm.Tests;

public sealed class KeyValueSaveTests : IAsyncLifetime
{
    private static readonly DateOnly _day = new(2026, 12, 24);
    private KeyValueTestDatabase _database = null!;

    public async Task InitializeAsync() => _database = await KeyValueTestDatabase.CreateAsync(ProjectContext.Entries);

    public async Task DisposeAsync() => await _database.DisposeAsync();

    [Fact(DisplayName = "Cohesion Test [Orm.KeyValuePair] - Save: Should store a new entity and all under it with one request")]
    public async Task SaveChangesAsync_NewTree_StoresEveryEntry()
    {
        await using ProjectContext context = new(_database.Client);
        ProjectEntity project = new()
        {
            Code = "C",
            Budget = new BudgetEntity { Amount = 7.50m },
            Boards =
            [
                new BoardEntity
                {
                    Number = 1,
                    Name = "\u00e9 <&\">",
                    Cards = [new CardEntity { Day = _day, Position = 5, Text = "One", Comments = [new CommentEntity { Id = 3 }] }]
                }
            ]
        };
        context.Projects.Add(project);

        (await context.SaveChangesAsync()).ShouldBe(5);

        _database.Commands.ShouldHaveSingleItem().ShouldStartWith("WRITE PUT ");
        (await _database.ReadAsync("projects/C")).ShouldBe(
        [
            """projects/C {"code":"C"}""",
            "projects/C/boards/1 {\"projectCode\":\"C\",\"number\":1,\"name\":\"\u00e9 <&\\\">\"}",
            """projects/C/boards/1/cards/2026-12-24/5 {"day":"2026-12-24","position":5,"text":"One"}""",
            """projects/C/boards/1/cards/2026-12-24/5/comments/3 {"id":3}""",
            """projects/C/budget {"amount":7.50}"""
        ]);
        project.Budget.Project.ShouldBeSameAs(project);
        project.Boards[0].Project.ShouldBeSameAs(project);
        project.Boards[0].ProjectCode.ShouldBe("C");
        (await context.SaveChangesAsync()).ShouldBe(0);
        _database.Commands.ShouldBeEmpty();
    }

    [Fact(DisplayName = "Cohesion Test [Orm.KeyValuePair] - Save: Should only write the entries that changed, and keep what the class does not have")]
    public async Task SaveChangesAsync_ChangedValues_KeepsUnknownProperties()
    {
        await _database.StoreAsync("""
            {
                "projects/A": { "Title": "Another property", "title": "Apollo", "tags": [1, 2.50, { "a": null }], "code": "wrong" },
                "projects/A/boards/9": { "name": "Now", "color": "red" }
            }
            """);
        await using ProjectContext context = new(_database.Client);
        ProjectEntity project = (await context.Projects.FindWithChildrenAsync(["A"]))!;
        project.Title = "Artemis";
        project.Boards![0].Name = null;
        project.Boards[1].Name = "Sometime";
        _database.Commands.Clear();

        (await context.SaveChangesAsync()).ShouldBe(3);

        _database.Commands.Count.ShouldBe(1);
        string[] entries = await _database.ReadAsync("projects/A");
        entries[0].ShouldBe("""projects/A {"Title":"Another property","title":"Artemis","tags":[1,2.50,{"a":null}],"code":"wrong"}""");
        entries.ShouldContain("""projects/A/boards/9 {"color":"red"}""");
        entries.ShouldContain("""projects/A/boards/10 {"projectCode":"A","number":10,"name":"Sometime"}""");
    }

    [Fact(DisplayName = "Cohesion Test [Orm.KeyValuePair] - Save: Should add an entity under one that it only names")]
    public async Task SaveChangesAsync_KeyOfTheParent_IsEnough()
    {
        await using ProjectContext context = new(_database.Client);
        context.Boards.Add(new BoardEntity { ProjectCode = "A", Number = 1, Name = "First" });
        context.Boards.Add(new BoardEntity { Project = new ProjectEntity { Code = "C" }, Number = 1 });

        (await context.SaveChangesAsync()).ShouldBe(3);

        _database.Commands.Select(command => command.Split(' ')[0]).ShouldBe(["EXISTS", "WRITE"], "only the project that the context does not know can be missing");
        (await _database.ReadAsync("projects/A/boards/1 ")).ShouldBeEmpty();
        (await _database.ReadAsync("projects/A/boards/1"))[0].ShouldBe("""projects/A/boards/1 {"projectCode":"A","number":1,"name":"First"}""");
        (await _database.ReadAsync("projects/C")).Length.ShouldBe(2);
    }

    [Fact(DisplayName = "Cohesion Test [Orm.KeyValuePair] - Save: Should not ask for a parent that the context has loaded")]
    public async Task SaveChangesAsync_NewEntityInLoadedList_SendsOneRequest()
    {
        await using ProjectContext context = new(_database.Client);
        ProjectEntity project = (await context.Projects.FindWithChildrenAsync(["B"]))!;
        BoardEntity board = new() { Number = 2 };
        project.Boards!.Add(board);
        project.Budget = new BudgetEntity { Amount = 1 };
        _database.Commands.Clear();

        (await context.SaveChangesAsync()).ShouldBe(2);

        _database.Commands.Count.ShouldBe(1);
        (await _database.ReadAsync("projects/B/")).ShouldBe(["""projects/B/boards/2 {"projectCode":"B","number":2}""", """projects/B/budget {"amount":1}"""]);
        (await context.Boards.FindAsync(["B", 2])).ShouldBeSameAs(board);
    }

    [Fact(DisplayName = "Cohesion Test [Orm.KeyValuePair] - Save: Should delete what was taken away from the entity that its key names")]
    public async Task SaveChangesAsync_EntityTakenAway_DeletesIt()
    {
        await using ProjectContext context = new(_database.Client);
        ProjectEntity project = (await context.Projects.FindWithChildrenAsync(["A"]))!;
        project.Boards!.RemoveAt(1);
        project.Boards[0].Cards!.RemoveAt(1);
        project.Budget = null;

        (await context.SaveChangesAsync()).ShouldBe(3);

        (await _database.ReadAsync("projects/A/")).Select(entry => entry.Split(' ')[0]).ShouldBe(
            ["projects/A/boards/9", "projects/A/boards/9/cards/2026-12-24/1", "projects/A/boards/9/cards/2026-12-24/1/comments/1"]);
        (await context.Boards.FindAsync(["A", 10])).ShouldBeNull();
        (await context.SaveChangesAsync()).ShouldBe(0);
    }

    [Theory(DisplayName = "Cohesion Test [Orm.KeyValuePair] - Save: Should not store what is new under an entity that the save removes")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SaveChangesAsync_NewEntityUnderRemovedOne_DoesNotStoreIt(bool isTakenAway)
    {
        await using ProjectContext context = new(_database.Client);
        ProjectEntity project = (await context.Projects.FindWithChildrenAsync(["A"]))!;
        BoardEntity board = project.Boards!.Single(board => board.Number == 10);
        board.Cards!.Add(new CardEntity { Day = _day, Position = 1, Comments = [new CommentEntity { Id = 1 }] });
        if (isTakenAway)
        {
            project.Boards!.Remove(board);
        }
        else
        {
            context.Boards.Remove(board);
        }

        (await context.SaveChangesAsync()).ShouldBe(1);

        (await _database.ReadAsync("projects/A/boards/10")).ShouldBeEmpty();
    }

    [Fact(DisplayName = "Cohesion Test [Orm.KeyValuePair] - Save: Should remove an entity together with all under it")]
    public async Task SaveChangesAsync_RemovedTree_DeletesEveryEntry()
    {
        await using ProjectContext context = new(_database.Client);
        ProjectEntity project = (await context.Projects.FindWithChildrenAsync(["A"]))!;
        CardEntity[] cards = [.. project.Boards!.SelectMany(board => board.Cards!)];
        context.Projects.Remove(project);
        context.Set<BudgetEntity>().Remove(project.Budget!);
        cards.SelectMany(card => card.Comments!).ToList().ForEach(context.Set<CommentEntity>().Remove);
        cards.ToList().ForEach(context.Cards.Remove);
        project.Boards!.ForEach(context.Boards.Remove);

        (await context.SaveChangesAsync()).ShouldBe(7);

        (await _database.ReadAsync()).Select(entry => entry.Split(' ')[0]).ShouldBe(["projects/A-1", "projects/B"]);
    }

    [Fact(DisplayName = "Cohesion Test [Orm.KeyValuePair] - Save: Should replace an entity, and give the new one its place")]
    public async Task SaveChangesAsync_ReplacedEntity_WritesTheNewOne()
    {
        await _database.StoreAsync("""{ "projects/A/budget": { "amount": 5, "currency": "USD" } }""");
        await using ProjectContext context = new(_database.Client);
        ProjectEntity project = (await context.Projects.FindWithChildrenAsync(["A"]))!;
        project.Budget = new BudgetEntity { Amount = 9 };
        BoardEntity board = new() { Number = 10, Name = "Another" };
        project.Boards![1] = board;

        (await context.SaveChangesAsync()).ShouldBe(4, "two entities are gone, and two are new");

        string[] entries = await _database.ReadAsync("projects/A/b");
        entries.ShouldContain("""projects/A/budget {"amount":9}""", "it is another entity, so nothing of the old one stays");
        entries.ShouldContain("""projects/A/boards/10 {"projectCode":"A","number":10,"name":"Another"}""");
        (await context.Boards.FindAsync(["A", 10])).ShouldBeSameAs(board);
    }

    [Fact(DisplayName = "Cohesion Test [Orm.KeyValuePair] - Save: Should leave what is stored under an entity to the one that replaces it")]
    public async Task SaveChangesAsync_ReplacedParent_KeepsTheEntriesUnderIt()
    {
        await using ProjectContext context = new(_database.Client);
        ProjectEntity old = (await context.Projects.FindWithChildrenAsync(["A"]))!;
        BoardEntity[] boards = [.. old.Boards!];
        string[] entries = await _database.ReadAsync("projects/A/");
        ProjectEntity project = new() { Code = "A", Title = "Artemis" };
        context.Projects.Remove(old);
        context.Projects.Add(project);

        (await context.SaveChangesAsync()).ShouldBe(2);

        (await _database.ReadAsync("projects/A/")).ShouldBe(entries);
        (await context.Projects.FindWithChildrenAsync(["A"])).ShouldBeSameAs(project);
        project.Boards!.ShouldBe(boards);
        project.Boards!.ShouldAllBe(board => board.Project == project);
    }

    [Fact(DisplayName = "Cohesion Test [Orm.KeyValuePair] - Save: Should refuse to move an entity, because its key would change")]
    public async Task SaveChangesAsync_AnotherParent_Throws()
    {
        await using ProjectContext context = new(_database.Client);
        BoardEntity board = (await context.Boards.FindAsync(["A", 10]))!;
        board.Project = (await context.Projects.FindAsync(["B"]))!;

        (await Should.ThrowAsync<InvalidOperationException>(async () => await context.SaveChangesAsync())).Message.ShouldBe(
            "The key of a stored BoardEntity changed, and a key cannot change. Add a new BoardEntity with the other key, and remove this one.");
    }

    [Fact(DisplayName = "Cohesion Test [Orm.KeyValuePair] - Save: Should save changes of an entity that was not loaded")]
    public async Task Update_NewObject_ReadsTheEntryFirst()
    {
        await _database.StoreAsync("""{ "projects/A": { "title": "Apollo", "tags": 5 } }""");
        await using ProjectContext context = new(_database.Client);
        context.Projects.Update(new ProjectEntity { Code = "A", Title = "Artemis" });
        context.Boards.Update(new BoardEntity { ProjectCode = "A", Number = 9 });

        (await context.SaveChangesAsync()).ShouldBe(2);

        _database.Commands.Select(command => command.Split(' ')[0]).ShouldBe(["GET", "GET", "WRITE"]);
        string[] entries = await _database.ReadAsync("projects/A");
        entries[0].ShouldBe("""projects/A {"title":"Artemis","tags":5}""");
        entries.ShouldContain("""projects/A/boards/9 {"projectCode":"A","number":9}""");
    }

    [Fact(DisplayName = "Cohesion Test [Orm.KeyValuePair] - Save: Should refuse a list of an entity that was not loaded")]
    public async Task Update_ListOfUnknownEntity_Throws()
    {
        await using ProjectContext context = new(_database.Client);
        context.Projects.Update(new ProjectEntity { Code = "A", Boards = [new BoardEntity { Number = 1 }] });

        (await Should.ThrowAsync<InvalidOperationException>(async () => await context.SaveChangesAsync())).Message.ShouldBe(
            "ProjectEntity.Boards leads to a BoardEntity that this context has neither loaded nor noted, so it cannot tell whether that one is new. Add it if it is new, or load it first.");
    }

    [Fact(DisplayName = "Cohesion Test [Orm.KeyValuePair] - Save: Should store many entities together")]
    public async Task SaveChangesAsync_ManyEntities_SendsOneRequest()
    {
        await using ProjectContext context = new(_database.Client);
        context.Projects.Add(new ProjectEntity { Code = "C", Boards = [.. Enumerable.Range(1, 2_000).Select(i => new BoardEntity { Number = i, Name = $"Board {i}" })] });

        (await context.SaveChangesAsync()).ShouldBe(2_001);

        _database.Commands.Count.ShouldBe(1);
        await using ProjectContext other = new(_database.Client);
        List<BoardEntity> boards = (await other.Projects.FindWithChildrenAsync(["C"]))!.Boards!;
        boards.Select(board => board.Number).ShouldBe(Enumerable.Range(1, 2_000));
    }
}
