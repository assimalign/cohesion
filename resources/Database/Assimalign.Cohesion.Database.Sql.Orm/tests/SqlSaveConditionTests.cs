using System.Linq;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Orm;
using Assimalign.Cohesion.Orm.Tests.Shop;

namespace Assimalign.Cohesion.Database.Sql.Orm.Tests;

public sealed class SqlSaveConditionTests : SaveListConditionTests<SaveFixture>
{
    [Fact(DisplayName = "Cohesion Test [Orm.Sql] - Values: Should write a whole number as C# does")]
    public Task Where_NumberAsText_FindsWhatCSharpFinds()
        => CompareAsync([SampleData.CreateSmallest(1), SampleData.CreateLargest(2), SampleData.CreateSpace(3)],
            s => s.Int64.ToString() == "-9223372036854775808", s => s.UInt64.ToString() == "18446744073709551615", s => s.UInt64.ToString() == "5");

    [Fact(DisplayName = "Cohesion Test [Orm.Sql] - Values: Should compare the average of whole numbers with that of C#")]
    public async Task Where_AverageOfWholeNumbers_FindsWhatCSharpFinds()
    {
        await using IOrmContext shop = Data.CreateShop();
        shop.Set<CustomerEntity>().Add(new CustomerEntity { Id = new CustomerId(7), Name = "Edsger", Orders = [new OrderEntity { Id = 101 }, new OrderEntity { Id = 102 }, new OrderEntity { Id = 104 }] });
        await shop.SaveChangesAsync();
        double average = new[] { 101, 102, 104 }.Average();

        CustomerEntity? found = await shop.Customers.Where(c => c.Orders!.Average(o => o.Id) == average).FirstOrDefaultAsync();

        found!.Name.ShouldBe("Edsger");
        (await shop.Customers.Where(c => c.Id == new CustomerId(7)).Select(c => c.Orders!.Average(o => o.Id)).ToListAsync()).ShouldBe([average]);
    }
}
