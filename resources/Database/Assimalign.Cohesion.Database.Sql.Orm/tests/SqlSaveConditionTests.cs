using System;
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

    [Fact(DisplayName = "Cohesion Test [Orm.Sql] - Values: Should combine the bits of whole numbers as C# does")]
    public async Task Where_BitsOfWholeNumbers_FindsWhatCSharpFinds()
    {
        await CompareAsync([SampleData.Create(1), SampleData.CreateSmallest(2), SampleData.CreateLargest(3), SampleData.CreateSpace(4)],
            s => (s.SByte & 4) != 0, s => (s.SByte | 1) == s.SByte, s => (s.Byte & s.SByte) == 0, s => ((s.SByte + s.UInt32) & 1) == 1, s => (s.Int64 & 1) == 0,
            s => (s.Maybe & 1) == 0, s => ((Small)s.SByte).HasFlag(Small.Two), s => (s.Flags & Permissions.Read) == Permissions.Read);
        await using IOrmContext context = Data.CreateSamples();

        NotSupportedException error = await Should.ThrowAsync<NotSupportedException>(async () => await context.Query<SampleEntity>().Where(s => (s.UInt64 & 1) == 1).ToListAsync());

        error.Message.ShouldStartWith("SQL cannot evaluate (entity.UInt64 & 1).");
    }

    private enum Small : sbyte
    {
        Two = 2
    }
}
