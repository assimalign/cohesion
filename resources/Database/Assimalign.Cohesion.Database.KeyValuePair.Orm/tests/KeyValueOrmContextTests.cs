using System;
using System.Linq;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.KeyValuePair.Client;
using Assimalign.Cohesion.Orm;
using Assimalign.Cohesion.Orm.Tests;

namespace Assimalign.Cohesion.Database.KeyValuePair.Orm.Tests;

public sealed class KeyValueOrmContextTests : IAsyncLifetime
{
    private KeyValueTestDatabase _database = null!;

    public async Task InitializeAsync() => _database = await KeyValueTestDatabase.CreateAsync(ProjectContext.Entries);

    public async Task DisposeAsync() => await _database.DisposeAsync();

    [Fact(DisplayName = "Cohesion Test [Orm.KeyValuePair] - Context: Should build the model once for all contexts of a class")]
    public async Task Model_SeveralContexts_IsBuiltOnce()
    {
        await using CountingContext first = new(_database.Client);
        await using CountingContext second = new(_database.Client);

        KeyValueOrmModel model = first.Model;

        second.Model.ShouldBeSameAs(model);
        ((IOrmContext)second).Model.ShouldBeSameAs(model);
        second.Set<SimpleEntity>().ShouldNotBeNull();
        CountingContext.Count.ShouldBe(1);
        model.Entities.Select(entity => entity.Type).ShouldBe([typeof(SimpleEntity)]);
    }

    [Fact(DisplayName = "Cohesion Test [Orm.KeyValuePair] - Context: Should name an entity that is not in the model")]
    public async Task Set_EntityOutsideTheModel_Throws()
    {
        await using ProjectContext context = new(_database.Client);

        Should.Throw<InvalidOperationException>(() => context.Set<SimpleEntity>())
            .Message.ShouldBe("SimpleEntity is not in the model of ProjectContext. Declare its entry in ConfigureModel.");
        Should.Throw<InvalidOperationException>(() => ((IOrmContext)context).Set<SimpleEntity>());
    }

    [Fact(DisplayName = "Cohesion Test [Orm.KeyValuePair] - Context: Should run several lookups at the same time")]
    public async Task FindWithChildrenAsync_InParallel_ShareTheEntities()
    {
        await using ProjectContext context = new(_database.Client);

        ProjectEntity?[] projects = await Task.WhenAll(Enumerable.Range(0, 20)
            .Select(i => Task.Run(async () => await (i % 2 == 0 ? context.Projects.FindWithChildrenAsync(["A"]) : context.Projects.FindAsync(["A"])))));

        projects.ShouldAllBe(project => project != null && project == projects[0]);
        projects[0]!.Boards!.Select(board => board.Number).ShouldBe([9, 10]);
    }

    [Fact(DisplayName = "Cohesion Test [Orm.KeyValuePair] - Context: Should leave the client open when it is disposed")]
    public async Task DisposeAsync_Twice_OnlyEndsTheContext()
    {
        ProjectContext context = new(_database.Client);

        await context.DisposeAsync();
        await context.DisposeAsync();

        await Should.ThrowAsync<ObjectDisposedException>(async () => await context.Projects.FindAsync(["A"]));
        await Should.ThrowAsync<ObjectDisposedException>(async () => await context.Projects.FindWithChildrenAsync(["A"]));
        await using ProjectContext next = new(_database.Client);
        (await next.Projects.FindAsync(["A"])).ShouldNotBeNull();
    }

    [Fact(DisplayName = "Cohesion Test [Orm.KeyValuePair] - Context: Should let the exception of the client through when a lookup fails")]
    public async Task FindAsync_StoppedServer_ThrowsTheClientException()
    {
        await using ProjectContext context = new(_database.Client);
        await _database.StopAsync();

        await Should.ThrowAsync<KeyValueClientException>(async () => await context.Projects.FindAsync(["A"]));
        await Should.ThrowAsync<KeyValueClientException>(async () => await context.Projects.FindWithChildrenAsync(["A"]));
    }

    [Fact(DisplayName = "Cohesion Test [Orm.KeyValuePair] - Context: Should need a client")]
    public void Constructor_WithoutClient_Throws()
        => Should.Throw<ArgumentNullException>(() => new ProjectContext(null!)).ParamName.ShouldBe("client");

    private sealed class CountingContext : KeyValueOrmContext
    {
        public CountingContext(KeyValueClient client)
            : base(client)
        {
        }

        public static int Count { get; private set; }

        protected override void ConfigureModel(KeyValueModelBuilder model)
        {
            Count++;
            model.Entry<SimpleEntity>();
        }
    }
}
