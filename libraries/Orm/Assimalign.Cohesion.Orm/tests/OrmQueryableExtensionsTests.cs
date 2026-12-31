using System;
using System.Linq;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

namespace Assimalign.Cohesion.Orm.Tests;

public class OrmQueryableExtensionsTests
{
    [Fact(DisplayName = "Cohesion Test [Orm] - OrmQueryableExtensions: Should refuse to execute a query of anything but an entity set")]
    public async Task Execute_OtherQuery_ShouldThrow()
    {
        IQueryable<int> numbers = new OtherQuery<int>();

        Func<Task>[] calls =
        [
            async () => await numbers.ToListAsync(), async () => await numbers.FirstOrDefaultAsync(), async () => await numbers.CountAsync(),
            async () => await numbers.AnyAsync(), () => { numbers.AsAsyncEnumerable(); return Task.CompletedTask; }
        ];

        foreach (Func<Task> call in calls)
        {
            (await Should.ThrowAsync<NotSupportedException>(call)).Message.ShouldBe("The query does not come from an entity set, so no database can execute it.");
        }
    }

    [Fact(DisplayName = "Cohesion Test [Orm] - OrmQueryableExtensions: Should refuse to include in a query that cannot navigate")]
    public void Include_OtherQuery_ShouldThrow()
    {
        IQueryable<UserEntity> users = new OtherQuery<UserEntity>();
        const string Message = "Include cannot load a relationship of UserEntity here. The query does not come from a set that can navigate, or a Select comes before.";

        Should.Throw<NotSupportedException>(() => users.Include(user => user.Notifications)).Message.ShouldBe(Message);
        Should.Throw<NotSupportedException>(() => users.Include(user => user.Notifications!.First().User)).Message.ShouldBe(Message);
    }

    [Fact(DisplayName = "Cohesion Test [Orm] - OrmQueryableExtensions: Should refuse a missing query")]
    public async Task Execute_WithoutQuery_ShouldThrow()
    {
        IQueryable<UserEntity> users = null!;

        (await Should.ThrowAsync<ArgumentNullException>(async () => await users.ToListAsync())).ParamName.ShouldBe("query");
        (await Should.ThrowAsync<ArgumentNullException>(async () => await users.CountAsync())).ParamName.ShouldBe("query");
        Should.Throw<ArgumentNullException>(() => users.AsAsyncEnumerable()).ParamName.ShouldBe("query");
        Should.Throw<ArgumentNullException>(() => users.Include(user => user.Notifications)).ParamName.ShouldBe("query");
    }
}
