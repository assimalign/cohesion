using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Documents.Client;
using Assimalign.Cohesion.Orm;
using Assimalign.Cohesion.Orm.Tests.Shop;

namespace Assimalign.Cohesion.Database.Documents.Orm.Tests;

public sealed class DocumentSaveFailureTests : SaveFailureTests<SaveFixture>
{
    [Fact(DisplayName = "Cohesion Test [Orm.Documents] - Failed save: Should tell that a value of a unique index is taken")]
    public async Task SaveChangesAsync_TakenUniqueValue_ReportsAlreadyExists()
    {
        await using CrewContext crews = Data.CreateCrews();
        crews.Crews.Add(new CrewEntity { Id = 3, Name = "Red" });

        OrmException error = await FailAsync(crews, OrmErrorCode.AlreadyExists);

        error.Message.ShouldBe("CrewEntity cannot be saved, because its key, or another value that only one document can have, is taken.");
        error.InnerException.ShouldBeOfType<DocumentClientException>();
        (await Data.Database.ExecuteAsync("SELECT RAW c.name FROM crews AS c ORDER BY c.name")).ShouldBe(["\"Blue\"", "\"Red\""]);
    }
}
