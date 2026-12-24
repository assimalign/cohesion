using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Sql.Client;
using Assimalign.Cohesion.Orm;
using Assimalign.Cohesion.Orm.Tests.Shop;

namespace Assimalign.Cohesion.Database.Sql.Orm.Tests;

public sealed class SqlSaveFailureTests : SaveFailureTests<SaveFixture>
{
    [Fact(DisplayName = "Cohesion Test [Orm.Sql] - Failed save: Should tell that a row has the value, or that a row is gone")]
    public async Task SaveChangesAsync_TakenValueAndDeletedRow_ReportTheRow()
    {
        await using CrewContext crews = Data.CreateCrews();
        CrewEntity twin = new() { Id = 3, Name = "Red" };
        crews.Crews.Add(twin);

        OrmException error = await FailAsync(crews, OrmErrorCode.AlreadyExists);

        error.Message.ShouldBe("CrewEntity cannot be saved, because its key, or another value that only one row can have, is taken.");
        error.InnerException.ShouldBeOfType<SqlClientException>().Diagnostics[0].Code.ShouldBe("CS03037");
        crews.Crews.Remove(twin);
        crews.Crews.Remove(new CrewEntity { Id = 99 });
        (await FailAsync(crews, OrmErrorCode.NotFound)).Message.ShouldBe("CrewEntity cannot be saved, because its row is not in the database any more.");
    }

    [Fact(DisplayName = "Cohesion Test [Orm.Sql] - Failed save: Should tell which side of a foreign key is wrong")]
    public async Task SaveChangesAsync_ForeignKey_ReportsTheSide()
    {
        await using ShopContext shop = Data.CreateShop();
        shop.Customers.Remove((await shop.Customers.FindAsync([new CustomerId(1)]))!);

        (await FailAsync(shop, OrmErrorCode.StillReferenced)).Message.ShouldBe(
            "CustomerEntity cannot be removed, because other rows refer to it. Remove them as well, or let the database decide what happens to them.");

        await using CrewContext crews = Data.CreateCrews();
        MemberEntity member = new() { Id = 9, Name = "Nobody", CrewId = 99 };
        crews.Members.Add(member);
        (await FailAsync(crews, OrmErrorCode.ReferenceNotFound)).Message.ShouldBe("MemberEntity cannot be saved, because it refers to a row that is not in the database.");
        member.CrewId = 1;
        (await crews.SaveChangesAsync()).ShouldBe(1);
        member.CrewId = 99;
        await FailAsync(crews, OrmErrorCode.ReferenceNotFound);
    }

    [Fact(DisplayName = "Cohesion Test [Orm.Sql] - Failed save: Should tell that the database checked the changes at the end")]
    public async Task SaveChangesAsync_DeferredForeignKey_ReportsTheEnd()
    {
        await Data.Database.ExecuteAsync(
            "CREATE TABLE \"Setting\" (\"Id\" INT PRIMARY KEY REFERENCES \"Crew\" (\"Id\") DEFERRABLE INITIALLY DEFERRED, \"Value\" TEXT)");
        await using SettingContext context = new(Data.Database.Client);
        context.Settings.Add(new SettingEntity { Id = 1 });
        await context.SaveChangesAsync();
        context.Settings.Add(new SettingEntity { Id = 99 });
        (await FailAsync(context, OrmErrorCode.ReferenceNotFound)).Message.ShouldBe("SettingEntity cannot be saved, because it refers to a row that is not in the database.");
        context.Settings.Remove((await context.Settings.FindAsync([1]))!);

        OrmException error = await FailAsync(context, OrmErrorCode.Unknown);

        error.Message.ShouldBe("The database refused the changes at the end of the save. The inner exception has its answer.");
        error.InnerException.ShouldBeOfType<SqlClientException>().Diagnostics[0].Code.ShouldBe("CS03039");
        (await Data.Database.ExecuteAsync("SELECT \"Id\" FROM \"Setting\"")).ShouldBe(["1"]);
    }

    [Fact(DisplayName = "Cohesion Test [Orm.Sql] - Failed save: Should tell that a column needs a value that its property can lack")]
    public async Task SaveChangesAsync_MissingColumnValue_HasTheInnerException()
    {
        await using PersonContext context = Data.CreatePeople();
        context.People.Add(new PersonEntity { Id = 3, Name = "Alan" });

        OrmException error = await FailAsync(context, OrmErrorCode.ValueMissing);

        error.Message.ShouldBe("PersonEntity cannot be saved, because a column has no value and needs one.");
        error.InnerException.ShouldBeOfType<SqlClientException>();
    }

    [Fact(DisplayName = "Cohesion Test [Orm.Sql] - Failed save: Should give the answer of the database when it has no code of its own")]
    public async Task SaveChangesAsync_TextTooLong_HasTheInnerException()
    {
        await using PersonContext context = Data.CreatePeople();
        (await context.People.FindAsync([1]))!.City = new string('x', 100);

        OrmException error = await FailAsync(context, OrmErrorCode.Unknown);

        error.Message.ShouldBe("PersonEntity cannot be saved. The inner exception has the answer of the database.");
        error.InnerException.ShouldBeOfType<SqlClientException>().Diagnostics[0].Code.ShouldBe("CS02012");
    }
}
