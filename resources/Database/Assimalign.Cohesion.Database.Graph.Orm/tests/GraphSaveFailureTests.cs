using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Graph.Client;
using Assimalign.Cohesion.Orm;
using Assimalign.Cohesion.Orm.Tests.Shop;

namespace Assimalign.Cohesion.Database.Graph.Orm.Tests;

public sealed class GraphSaveFailureTests : SaveFailureTests<SaveFixture>
{
    [Fact(DisplayName = "Cohesion Test [Orm.Graph] - Failed save: Should give the answer of the database when a node is too large")]
    public async Task SaveChangesAsync_NodeTooLarge_HasTheInnerException()
    {
        await using PersonContext context = Data.CreatePeople();
        PersonEntity person = (await context.People.FindAsync([1]))!;
        person.PasswordHash = new string('x', 9 * 1024 * 1024);
        await context.SaveChangesAsync();
        person.City = new string('x', 9 * 1024 * 1024);

        OrmException error = await FailAsync(context, OrmErrorCode.Unknown);

        error.Message.ShouldBe("The database refused the changes, so nothing was saved. The inner exception has its answer.");
        error.InnerException.ShouldBeOfType<GraphClientException>().Message.ShouldContain("exceeds 16 MiB");
    }
}
