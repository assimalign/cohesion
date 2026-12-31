using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Linq.Expressions;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

// Deviates from the repo RootNamespace rule per design decision: database tests share the same expectations.
namespace Assimalign.Cohesion.Orm.Tests.Shop;

/// <summary>
/// Compares the results that a query creates with those of C#. The class with the tests of a database derives from it.
/// </summary>
public abstract class ShopSelectTests
{
    private readonly ShopData _shop;
    private readonly string _label = "x";
    private readonly int _three = 3;

    protected ShopSelectTests(ShopData shop)
    {
        _shop = shop;
    }

    [Fact(DisplayName = "Cohesion Test [Orm] - Select: Should return values and calculated values")]
    public async Task Select_Values_ReturnsWhatCSharpReturns()
    {
        await CompareCustomersAsync(c => c.Name, c => c.Name + "!", c => $"{c.Id.Value}-{c.Name}", c => _label);
        await CompareCustomersAsync(c => c.Id.Value, c => c.Name.Length, c => _three, c => (int)c.Level, c => c.Orders!.Count, c => c.Orders!.Count(o => o.Total > _three));
        await CompareCustomersAsync(c => c.Name == "Ada", c => c.Home != null, c => c.Orders!.Any(), c => c.Id.Value > 2 && c.Name != "Linus");
        await CompareCustomersAsync(c => (object)c.Name, c => c.Id.Value, c => c.Home, c => c.Profile == null ? null : c.Profile.Age, c => (int?)c.Orders!.Count);
        await CompareOrdersAsync(o => o.Total, o => o.Total * 2, o => o.Total / 4, o => Math.Round(o.Total, MidpointRounding.AwayFromZero));
        await CompareOrdersAsync(o => o.PlacedAt, o => o.PlacedAt.Date);
        await CompareOrdersAsync(o => o.PlacedAt.Year, o => o.PlacedAt.Second, o => o.Id / 3, o => o.Id % 3, o => o.Id * 1000, o => (int)o.Status, o => o.Status == OrderStatus.Paid ? 1 : 0);
        await CompareOrdersAsync(o => (double)o.Total, o => o.Id * 0.5);
        await CompareOrdersAsync(o => o.ShippedAt);
        await CompareOrdersAsync(o => o.PlacedAt.DayOfWeek);
        await CompareAsync(shop => shop.Products.OrderBy(p => p.Sku), _shop.Products, p => p.Weight, p => p.Weight * 2, p => p.Weight / 3);
    }

    [Fact(DisplayName = "Cohesion Test [Orm] - Select: Should build texts in C#, so that every format works")]
    public async Task Select_FormattedValues_ReturnsWhatCSharpReturns()
    {
        await CompareOrdersAsync(o => $"{o.Total:N2} on {o.PlacedAt:yyyy-MM-dd}", o => o.Id + ": " + o.Note, o => o.Total.ToString("0.000"), o => $"{o.Status,8}|{{{o.Id}}}");
        await CompareCustomersAsync(c => $"{c.Name}: {c.Orders!.Count:000}");
    }

    [Fact(DisplayName = "Cohesion Test [Orm] - Select: Should return value objects and create new ones")]
    public async Task Select_ValueObjects_ReturnsWhatCSharpReturns()
    {
        await CompareCustomersAsync(c => c.Id, c => new CustomerId(c.Id.Value + 1));
        await CompareCustomersAsync(c => c.Email);
        await CompareCustomersAsync(c => c.Level, c => c.Id.Value > 2 ? CustomerLevel.Gold : c.Level);
        await CompareCustomersAsync(c => c.Home, c => c.Id.Value > 2 ? null : c.Home, c => c.Home ?? new Address("none", c.Name), c => new Address(c.Name + _three, null));
    }

    [Fact(DisplayName = "Cohesion Test [Orm] - Select: Should read and evaluate only the side of a choice that is known to count")]
    public async Task Select_ChoiceKnownBefore_LeavesOutTheOtherSide()
    {
        await using IOrmContext shop = _shop.CreateShop();
        _shop.Statements.Clear();
        DateTime? from = null;

        List<DateTime> dates = await shop.Orders.OrderBy(o => o.Id).Select(o => from == null ? o.PlacedAt : from.Value).ToListAsync();
        List<string?> texts = await shop.Orders.OrderBy(o => o.Id).Select(o => from != null ? o.Note : $"Order {o.Id}").ToListAsync();

        dates.ShouldBe(_shop.Orders.Select(o => o.PlacedAt));
        texts.ShouldBe(["Order 10", "Order 11", "Order 12", "Order 13", "Order 20", "Order 21"]);
        _shop.Statements[1].ShouldNotContain("Note", Case.Insensitive);
    }

    [Theory(DisplayName = "Cohesion Test [Orm] - Select: Should return what C# returns, whether a variable decides a choice or the entity")]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Select_VariableInAChoice_ReturnsWhatCSharpReturns(bool isKnown)
    {
        OrderStatus? status = isKnown ? OrderStatus.Paid : null;
        CustomerLevel? level = isKnown ? CustomerLevel.Gold : null;
        DateTime? day = isKnown ? new(2026, 2, 1) : null;
        int? number = isKnown ? 3 : null;

        await CompareOrdersAsync(o => (int)(isKnown ? status : o.Status)!.Value, o => (day ?? o.PlacedAt).Day);
        await CompareOrdersAsync(o => (double)(isKnown ? 3 : o.Id) / (isKnown ? 2 : 4));
        await CompareCustomersAsync(c => level.GetValueOrDefault(c.Level));
        await CompareCustomersAsync(c => number ?? c.Orders!.Sum(o => o.Total));
    }

    [Fact(DisplayName = "Cohesion Test [Orm] - Select: Should return what C# returns when the value for null has another type")]
    public async Task Select_ValueOfAnotherTypeForNull_ReturnsWhatCSharpReturns()
    {
        await CompareCustomersAsync(c => c.Orders!.Max(o => (int?)o.Id) ?? 1.5m, c => (c.Orders!.Max(o => (int?)o.Id) ?? 1.5m) + 1);
        await CompareCustomersAsync(c => c.Orders!.Max(o => (int?)o.Id) ?? 1.5, c => (int?)c.Orders!.Max(o => (decimal?)o.Total) ?? 1.5);
        await CompareCustomersAsync(c => c.Orders!.Max(o => (int?)o.Id).GetValueOrDefault(c.Id.Value));
        await CompareCustomersAsync(c => (int?)c.Orders!.Max(o => (decimal?)o.Total) != null, c => (int?)c.Orders!.Max(o => (decimal?)o.Total) == null);
    }

    [Theory(DisplayName = "Cohesion Test [Orm] - Select: Should convert the values as C# does, also when the database has no such conversion")]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Select_Conversion_ReturnsWhatCSharpReturns(bool isKnown)
    {
        await CompareOrdersAsync(o => (int)o.Total, o => (int)(isKnown ? o.Total : 5.5m), o => (int)(o.Id > 11 ? o.Total : 5.5m), o => (byte)(o.Id * 1000), o => (int)(o.Note == null ? 1.5 : o.Id));
        await CompareOrdersAsync(o => o.PlacedAt, o => isKnown ? o.PlacedAt : DateTimeOffset.UnixEpoch);
        await CompareOrdersAsync(o => $"{(int)o.Total:000}", o => ((long)o.Total).ToString(), o => (string)(EmailAddress)$"{o.Id}@EXAMPLE.org");
        await CompareOrdersAsync(o => (OrderStatus)(o.Id % 3), o => (OrderStatus)(isKnown ? o.Id % 3 : o.Total));
        await CompareOrdersAsync(o => (IComparable)o.Id, o => (IComparable?)o.Note);
        // The type decides what null becomes.
        await CompareOrdersAsync(o => (Tag)o.Note, o => (Tag)(isKnown ? o.Note : _label), o => (Tag)(o.Id > 11 ? o.Note : _label));
    }

    [Fact(DisplayName = "Cohesion Test [Orm] - Select: Should return what C# finds in an array")]
    public async Task Select_Array_ReturnsWhatCSharpReturns()
    {
        string[] names = ["Ada", "Linus"];
        int[] ids = [3, 2];

        await CompareCustomersAsync(c => names.Contains("Ada"), c => names.Contains(_label), c => names.Contains(c.Name), c => c.Id.Value > ids.Min());
        await CompareCustomersAsync(c => new { c.Name, Highest = ids.Max(), Id = ids.Contains(_three) ? c.Id.Value : 0 });
    }

    [Fact(DisplayName = "Cohesion Test [Orm] - Select: Should return entities and related entities")]
    public async Task Select_Entities_ReturnsWhatCSharpReturns()
    {
        await CompareCustomersAsync(c => c, c => c.Referrer, c => c.Id.Value > 2 ? c : c.Referrer);
        await CompareCustomersAsync(c => (Customer?)c.Referrer, c => c.Referrer ?? c);
        await CompareOrdersAsync(o => o.Customer);
    }

    [Fact(DisplayName = "Cohesion Test [Orm] - Select: Should create objects, also inside objects")]
    public async Task Select_NewObjects_ReturnsWhatCSharpReturns()
    {
        await CompareCustomersAsync(c => new { c.Id, c.Name });
        await CompareCustomersAsync(c => new { c.Name, Count = c.Orders!.Count, Last = c.Orders!.Max(o => (DateTime?)o.PlacedAt), Sum = c.Orders!.Sum(o => o.Total) });
        await CompareCustomersAsync(c => new { Customer = c, c.Referrer, City = c.Home == null ? null : c.Home.City });
        await CompareCustomersAsync(c => new { Nested = new { c.Name, Inner = new { c.Id.Value } }, Items = new[] { c.Name, _label } });
        await CompareCustomersAsync(c => new CustomerRow(c.Id, c.Name, c.Home, c.Orders!.Count, c.Orders!.Any()));
        await CompareCustomersAsync(c => new Customer { Id = c.Id, Name = c.Name.ToUpper() });
        await CompareCustomersAsync(c => new List<string> { c.Name, _label });
        await CompareOrdersAsync(o => new { o.Customer, o.Id, Missing = (string?)null, Big = o.Total > 10 });
        await CompareOrdersAsync(o => o.Customer == null ? null : new { o.Customer.Name });
    }

    [Fact(DisplayName = "Cohesion Test [Orm] - Select: Should give each result an object of its own")]
    public async Task Select_NewObjectWithoutTheEntity_CreatesOneForEachResult()
    {
        await using IOrmContext shop = _shop.CreateShop();

        var created = await shop.Customers.Select(c => new { Customer = new Customer(), Tags = new List<string> { "new" }, Items = new int[] { 1 } }).ToListAsync();

        created.Select(x => x.Customer).Distinct().Count().ShouldBe(5);
        created.Select(x => x.Tags).Distinct().Count().ShouldBe(5);
        created.Select(x => x.Items).Distinct().Count().ShouldBe(5);
    }

    [Fact(DisplayName = "Cohesion Test [Orm] - Select: Should return null for a value of a missing entity when the type allows it")]
    public async Task Select_ValueOfMissingEntity_ReturnsNull()
    {
        await using IOrmContext shop = _shop.CreateShop();
        IQueryable<OrderEntity> orders = shop.Orders.OrderBy(o => o.Id);

        Show(await orders.Select(o => o.Customer!.Name).ToListAsync()).ShouldBe("['Ada', 'Ada', 'Grace', null, ' alan ', ' alan ']");
        Show(await orders.Select(o => (int?)o.Customer!.Id.Value).ToListAsync()).ShouldBe("[1, 1, 2, null, 4, 4]");
        (await orders.Select(o => (CustomerId?)o.Customer!.Id).ToListAsync()).Select(id => id?.Value).ShouldBe([1, 1, 2, null, 4, 4]);
        Show(await orders.Select(o => o.Customer!.Home!.City).ToListAsync()).ShouldBe("['London', 'London', null, null, null, null]");
        Show(await orders.Select(o => o.Customer!.Name ?? "nobody").ToListAsync()).ShouldBe("['Ada', 'Ada', 'Grace', 'nobody', ' alan ', ' alan ']");
        Show(await orders.Select(o => (double?)o.Lines!.Average(l => l.Quantity)).ToListAsync()).ShouldBe("[2, 1, 2, null, null, null]");
        Show(await orders.Select(o => (double?)o.Lines!.Max(l => l.Quantity)).ToListAsync()).ShouldBe("[3, 1, 2, null, null, null]");
        Show(await orders.Select(o => (long?)(int)o.Customer!.Profile!.Age!).ToListAsync()).ShouldBe("[36, 36, null, null, null, null]");
        Show(await shop.Customers.OrderBy(c => c.Id).Take(3).Select(c => (string?)c.Email).ToListAsync()).ShouldBe("['ada@example.org', 'grace@example.org', null]");
    }

    [Theory(DisplayName = "Cohesion Test [Orm] - Select: Should return null for a value that is missing in a choice when the type allows it")]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Select_MissingValueInAChoice_ReturnsNull(bool isKnown)
    {
        await using IOrmContext shop = _shop.CreateShop();
        IQueryable<OrderEntity> orders = shop.Orders.OrderBy(o => o.Id);

        // The first choice is made before the query is sent, unless the variable leaves it to the order.
        Show(await orders.Select(o => (int?)(isKnown || o.Id > 0 ? o.Customer!.Id.Value : 0)).ToListAsync()).ShouldBe("[1, 1, 2, null, 4, 4]");
        Show(await orders.Select(o => (CustomerLevel?)(isKnown || o.Id > 0 ? o.Customer!.Level : CustomerLevel.Basic)).ToListAsync()).ShouldBe("[Gold, Gold, Silver, null, Gold, Gold]");
        Show(await orders.Select(o => (int?)(o.Customer!.Profile!.Age ?? o.Customer!.Id.Value)).ToListAsync()).ShouldBe("[36, 36, 2, null, 4, 4]");
        Show(await orders.Select(o => (double?)(isKnown || o.Id > 0 ? o.Lines!.Max(l => l.Quantity) : 0)).ToListAsync()).ShouldBe("[3, 1, 2, null, null, null]");
        Show(await orders.Select(o => (double?)(isKnown || o.Id > 0 ? o.Lines!.Average(l => l.Quantity) : 1.5) ?? 0.5).ToListAsync()).ShouldBe("[2, 1, 2, 0.5, 0.5, 0.5]");
        Show(await orders.Select(o => o.Id + ": " + (isKnown || o.Id > 0 ? o.Lines!.Max(l => l.Quantity) : 0)).ToListAsync())
            .ShouldBe("['10: 3', '11: 1', '12: 2', '13: ', '20: ', '21: ']");
    }

    [Fact(DisplayName = "Cohesion Test [Orm] - Select: Should name the value that is missing when the type does not allow null")]
    public async Task Select_MissingValueOfNumber_Throws()
    {
        await using IOrmContext shop = _shop.CreateShop();

        InvalidOperationException error = await Should.ThrowAsync<InvalidOperationException>(async () => await shop.Orders.Select(o => o.Customer!.Id.Value).ToListAsync());

        error.Message.ShouldBe("entity.Customer.Id.Value has no value in a result, and its type does not allow null. Select it as a type that does.");
        (await Should.ThrowAsync<InvalidOperationException>(async () => await shop.Orders.Select(o => (long)o.Customer!.Profile!.Age!).ToListAsync()))
            .Message.ShouldStartWith("entity.Customer.Profile.Age has no value in a result");
        (await shop.Orders.OrderBy(o => o.Id).Select(o => o.Customer == null ? 0 : o.Customer.Id.Value).ToListAsync()).ShouldBe([1, 1, 2, 0, 4, 4]);

        // The value is known to be missing before the query is sent, and only a result makes that an error.
        int? none = null;
        IQueryable<int> missing = shop.Orders.Where(o => o.Note == "No customer").Select(o => (o.Id == none ? o.Id : none)!.Value);
        (await Should.ThrowAsync<InvalidOperationException>(async () => await missing.ToListAsync())).Message.ShouldContain("has no value in a result");
        (await shop.Orders.Where(o => o.Id < 0).Select(o => (o.Id == none ? o.Id : none)!.Value).ToListAsync()).ShouldBeEmpty();
    }

    [Fact(DisplayName = "Cohesion Test [Orm] - Select: Should point to Include for a collection")]
    public async Task Select_Collection_Refuses()
    {
        await using IOrmContext shop = _shop.CreateShop();
        _shop.Statements.Clear();

        await RefuseAsync(shop.Customers.Select(c => c.Orders), "Select cannot return the collection entity.Orders. Load it with Include, or select a value of it such as its count.");
        await RefuseAsync(shop.Customers.Select(c => new { c.Name, Orders = c.Orders!.Select(o => o.Id).ToList() }), "Select cannot return the collection entity.Orders.Select(o => o.Id).ToList().");

        _shop.Statements.ShouldBeEmpty();
    }

    [Fact(DisplayName = "Cohesion Test [Orm] - Select: Should filter and order by selected values")]
    public async Task Select_FollowedByMore_ContinuesWithTheSelectedValues()
    {
        await using IOrmContext shop = _shop.CreateShop();

        var busy = await shop.Customers.Select(c => new { c.Name, Orders = c.Orders!.Count }).Where(x => x.Orders > 0).OrderBy(x => x.Name).Take(2).ToListAsync();
        var streets = await shop.Customers.OrderBy(c => c.Id).Select(c => new { c.Name, c.Home }).Select(x => x.Home!.Street + x.Name).ToListAsync();
        List<CustomerEntity> buyers = await shop.Orders.OrderBy(o => o.Id).Select(o => o.Customer!).Where(c => c.Name != "Ada").ToListAsync();

        Show(busy).ShouldBe("[{ Name =  alan , Orders = 2 }, { Name = Ada, Orders = 2 }]");
        Show(streets).ShouldBe("['1 Main StAda', '2 Navy RdGrace', 'Linus', '1 Main St alan ', 'Main_St 3ALAN']");
        ShopData.Name(buyers).ShouldBe("Grace, null,  alan ,  alan ");
    }

    [Fact(DisplayName = "Cohesion Test [Orm] - Select: Should calculate with what belongs to a page or to the results of a condition")]
    public async Task Select_FunctionsAfterPageOrCondition_ReturnsWhatCSharpReturns()
    {
        CustomerId[] ids = [new(4), new(9), new(1)];
        (Func<IQueryable<CustomerEntity>, IQueryable<CustomerEntity>> Query, Func<IEnumerable<CustomerEntity>, IEnumerable<CustomerEntity>> Known)[] starts =
        [
            (query => query, known => known),
            (query => query.Take(2), known => known.Take(2)),
            (query => query.Skip(1).Take(3), known => known.Skip(1).Take(3)),
            (query => query.Skip(3), known => known.Skip(3)),
            (query => query.Take(4).Where(c => c.Level != CustomerLevel.Gold).Take(1), known => known.Take(4).Where(c => c.Level != CustomerLevel.Gold).Take(1)),
            (query => query.Where(c => c.Name != "Ada"), known => known.Where(c => c.Name != "Ada")),
            (query => query.Where(c => c.Orders!.Count > 0 && c.Name != "Ada").Take(1), known => known.Where(c => c.Orders!.Count > 0 && c.Name != "Ada").Take(1)),
            (query => query.Where(c => c.Id == new CustomerId(1)), known => known.Where(c => c.Id == new CustomerId(1))),
            (query => query.Where(c => ids.Contains(c.Id)).Take(1), known => known.Where(c => ids.Contains(c.Id)).Take(1)),
            (query => query.Where(c => c.Orders!.Any(o => o.Total > 10)).Where(c => ids.Contains(c.Id)), known => known.Where(c => c.Orders!.Any(o => o.Total > 10)).Where(c => ids.Contains(c.Id))),
            (query => query.OrderBy(c => c.Orders!.Count).ThenBy(c => c.Id.Value).Skip(1).Take(3), known => known.OrderBy(c => c.Orders!.Count).ThenBy(c => c.Id.Value).Skip(1).Take(3))
        ];

        await CompareAllAsync(c => c.Orders!.Count);
        await CompareAllAsync(c => new { c.Name, Orders = c.Orders!.Count, High = c.Orders!.Count(o => o.Total > 10), Sum = c.Orders!.Sum(o => o.Total), Last = c.Orders!.Max(o => (int?)o.Id) });
        await CompareAllAsync(c => new { Customer = c, c.Referrer, HasOpen = c.Orders!.Any(o => o.Status == OrderStatus.Open) });
        await CompareAllAsync(c => new { Lines = c.Orders!.Sum(o => o.Lines!.Count), Items = c.Orders!.Sum(o => o.Lines!.Sum(l => l.Quantity)) });
        await CompareAllAsync(c => new { Own = c.Orders!.Count, Referred = c.Referrer == null ? -1 : c.Referrer.Referred!.Count });

        async Task CompareAllAsync<T>(Expression<Func<CustomerEntity, T>> selector)
        {
            foreach (var start in starts)
            {
                await CompareAsync(shop => start.Query(shop.Customers.OrderBy(c => c.Id)), [.. start.Known(_shop.Customers)], selector);
            }
        }
    }

    [Fact(DisplayName = "Cohesion Test [Orm] - Select: Should refuse to filter by an object that only C# can create")]
    public async Task Where_OnCreatedObject_Refuses()
    {
        await using IOrmContext shop = _shop.CreateShop();

        await RefuseAsync(shop.Customers.Select(c => new CustomerRow(c.Id, c.Name, c.Home, 0, false)).Where(x => x.Name == "Ada"),
            "Select creates new CustomerRow(");
    }

    private static async Task RefuseAsync<T>(IQueryable<T> query, string message)
    {
        NotSupportedException error = await Should.ThrowAsync<NotSupportedException>(async () => await query.ToListAsync());
        error.Message.ShouldStartWith(message);
    }

    private Task CompareCustomersAsync<T>(params Expression<Func<CustomerEntity, T>>[] selectors)
        => CompareAsync(shop => shop.Customers.OrderBy(c => c.Id), _shop.Customers, selectors);

    private Task CompareOrdersAsync<T>(params Expression<Func<OrderEntity, T>>[] selectors)
        => CompareAsync(shop => shop.Orders.OrderBy(o => o.Id), _shop.Orders, selectors);

    private async Task CompareAsync<TEntity, T>(Func<IOrmContext, IQueryable<TEntity>> query, List<TEntity> known, params Expression<Func<TEntity, T>>[] selectors)
    {
        foreach (Expression<Func<TEntity, T>> selector in selectors)
        {
            await using IOrmContext shop = _shop.CreateShop();

            List<T> found = await query(shop).Select(selector).ToListAsync();
            int count = await query(shop).Select(selector).CountAsync();

            Show(found).ShouldBe(Show(known.Select(selector.Compile())), selector.ToString());
            count.ShouldBe(known.Count, selector.ToString());
        }
    }

    // Entities of two contexts are different objects, so the comparison uses their names. A database can add or drop zeros at the end of a decimal.
    private static string Show(object? value) => value switch
    {
        null => "null",
        string text => $"'{text}'",
        decimal number => number.ToString("0.####", CultureInfo.InvariantCulture),
        DateTime or DateTimeOffset => ((IFormattable)value).ToString("O", CultureInfo.InvariantCulture),
        CustomerEntity or OrderEntity or ProductEntity => ShopData.Name([value]),
        Customer customer => $"Customer {customer.Id} {customer.Name}",
        IEnumerable items => $"[{string.Join(", ", items.Cast<object?>().Select(Show))}]",
        _ => FormattableString.Invariant($"{value}")
    };

    public sealed record CustomerRow(object Id, string Name, object? Home, int Orders, bool HasOrders);

    private readonly record struct Tag(string Text)
    {
        public static explicit operator Tag(string? text) => new(text ?? "none");
    }
}
