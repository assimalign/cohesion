using System;
using System.Collections.Generic;
using System.Linq;
using System.Linq.Expressions;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

// Deviates from the repo RootNamespace rule per design decision: database tests share the same expectations.
namespace Assimalign.Cohesion.Orm.Tests.Shop;

/// <summary>
/// Compares what a database finds for a condition with what C# finds. The class with the tests of a database derives from it.
/// </summary>
public abstract class ShopConditionTests
{
    private readonly ShopData _shop;
    private readonly string _language;
    private readonly DateTime _day = new(2026, 2, 1);
    private readonly string? _none = null;
    private readonly int _two = 2;
    private readonly int? _nothing = null;
    private readonly DateTimeOffset? _from = null;
    private readonly DateTimeOffset? _to = null;
    private readonly CustomerLevel _level = CustomerLevel.Silver;
    private readonly string[] _names = ["Ada", "Linus", "Ada"];
    private readonly string?[] _mixed = ["ada@example.org", null];
    private readonly List<int> _ids = [1, 3];
    private readonly int[] _empty = [];

    protected ShopConditionTests(ShopData shop, string language)
    {
        _shop = shop;
        _language = language;
    }

    private CustomerEntity Ada => _shop.Customers[0];

    [Fact(DisplayName = "Cohesion Test [Orm] - Condition: Should calculate with numbers as C# does")]
    public Task Where_Number_FindsWhatCSharpFinds()
        => _shop.CompareAsync(shop => shop.Customers.OrderBy(c => c.Id), _shop.Customers,
            c => true,
            c => false,
            c => c.Id == new CustomerId(2),
            c => c.Id != new CustomerId(2),
            c => c.Id.Value > 2,
            c => c.Id.Value + 1 == 3,
            c => c.Id.Value % 2 == 1,
            c => c.Id.Value / 2 == 1,
            c => -c.Id.Value < -3);

    [Fact(DisplayName = "Cohesion Test [Orm] - Condition: Should compare texts as C# does")]
    public Task Where_Text_FindsWhatCSharpFinds()
        => _shop.CompareAsync(shop => shop.Customers.OrderBy(c => c.Id), _shop.Customers,
            c => c.Name == "Ada",
            c => c.Name != "Ada",
            c => c.Name.Equals("Ada"),
            c => c.Name.Equals("ADA", StringComparison.OrdinalIgnoreCase),
            c => string.Equals(c.Name, "alan", StringComparison.OrdinalIgnoreCase));

    [Fact(DisplayName = "Cohesion Test [Orm] - Condition: Should compare a value object with one value as C# does")]
    public Task Where_SingleValueObject_FindsWhatCSharpFinds()
        => _shop.CompareAsync(shop => shop.Customers.OrderBy(c => c.Id), _shop.Customers,
            c => c.Email == null,
            c => c.Email != null,
            c => c.Email.HasValue,
            c => !c.Email.HasValue,
            c => c.Email == "ada@example.org",
            c => c.Email == (EmailAddress)"ADA@example.org");

    [Fact(DisplayName = "Cohesion Test [Orm] - Condition: Should compare the values of a value object as C# does")]
    public Task Where_SeveralValueObject_FindsWhatCSharpFinds()
        => _shop.CompareAsync(shop => shop.Customers.OrderBy(c => c.Id), _shop.Customers,
            c => c.Home == null,
            c => c.Home != null,
            c => c.Home!.City != null,
            c => c.Home!.City == "London",
            c => c.Home!.Street == "1 Main St");

    [Fact(DisplayName = "Cohesion Test [Orm] - Condition: Should compare an enum as C# does")]
    public Task Where_Enum_FindsWhatCSharpFinds()
        => _shop.CompareAsync(shop => shop.Customers.OrderBy(c => c.Id), _shop.Customers,
            c => c.Level == CustomerLevel.Gold,
            c => c.Level != CustomerLevel.Gold,
            c => c.Level == _level,
            c => new[] { CustomerLevel.Gold, CustomerLevel.Basic }.Contains(c.Level),
            c => (int)c.Level == 1);

    [Fact(DisplayName = "Cohesion Test [Orm] - Condition: Should follow a reference as C# does")]
    public Task Where_Reference_FindsWhatCSharpFinds()
        => _shop.CompareAsync(shop => shop.Customers.OrderBy(c => c.Id), _shop.Customers,
            c => c.Referrer == null,
            c => c.Referrer != null,
            c => c.Referrer!.Name == "Ada",
            c => c.Referrer!.Referrer!.Name == "Ada",
            c => c.Referrer!.Referrer != null,
            c => c.Referrer == Ada,
            c => c.Referrer != Ada,
            c => c.Referrer!.Id == new CustomerId(1));

    [Fact(DisplayName = "Cohesion Test [Orm] - Condition: Should follow a one-to-one relationship as C# does")]
    public Task Where_OneToOne_FindsWhatCSharpFinds()
        => _shop.CompareAsync(shop => shop.Customers.OrderBy(c => c.Id), _shop.Customers,
            c => c.Profile == null,
            c => c.Profile != null,
            c => c.Profile!.Age > 0,
            c => c.Profile!.Age.HasValue,
            c => c.Profile!.Age!.Value == 54,
            c => Math.Max(c.Profile!.Age!.Value, 40) == 40,
            c => Math.Min(c.Profile!.Age!.Value, 40) == 40);

    [Fact(DisplayName = "Cohesion Test [Orm] - Condition: Should find a value in a list as C# does")]
    public Task Where_ListInMemory_FindsWhatCSharpFinds()
        => _shop.CompareAsync(shop => shop.Customers.OrderBy(c => c.Id), _shop.Customers,
            c => _names.Contains(c.Name),
            c => !_names.Contains(c.Name),
            c => _ids.Contains(c.Id.Value),
            c => _empty.Contains(c.Id.Value),
            c => !_mixed.Contains((string?)c.Email),
            c => _ids.Contains(c.Id.Value) && c.Name != "Ada",
            c => _ids.Contains(c.Id.Value) || c.Name == "Grace");

    [Theory(DisplayName = "Cohesion Test [Orm] - Condition: Should find what C# finds when an array or a list is asked for something that no row has")]
    [InlineData(true)]
    [InlineData(false)]
    public Task Where_ListWithoutTheEntity_FindsWhatCSharpFinds(bool isAdmin)
    {
        // C# passes an array to these functions as a span, and a list as itself.
        string[] roles = isAdmin ? ["reader", "admin"] : ["reader"];
        List<string> list = [.. roles];
        string?[] allowed = ["admin", null];
        OrderStatus[] states = isAdmin ? [OrderStatus.Open] : [];
        int?[] numbers = isAdmin ? [11, null] : [12];
        int[] ids = isAdmin ? [12, 11] : [10];
        byte[] key = [1, 2];
        byte[] other = isAdmin ? [1, 2] : [1];

        return _shop.CompareAsync(shop => shop.Orders.OrderBy(o => o.Id), _shop.Orders,
            o => roles.Contains("admin") || o.Status == OrderStatus.Paid,
            o => list.Contains("admin") || o.Status == OrderStatus.Paid,
            o => roles.Contains("ADMIN", StringComparer.OrdinalIgnoreCase) || o.Status == OrderStatus.Paid,
            o => roles.Any(r => allowed.Contains(r)) || o.Status == OrderStatus.Paid,
            o => states.Contains(OrderStatus.Open) || o.Status == OrderStatus.Paid,
            o => numbers.Contains(null) || o.Status == OrderStatus.Paid,
            o => key.SequenceEqual(other) || o.Status == OrderStatus.Paid,
            o => (roles.Contains("admin") ? o.Id : o.Id + 1) == 11,
            o => o.Id == ids.Max(),
            o => o.Id == ids.Min(),
            o => o.Id == numbers.Max());
    }

    [Fact(DisplayName = "Cohesion Test [Orm] - Condition: Should find nothing in an array or a list that is null")]
    public Task Where_ListIsNull_FindsNothing()
    {
        int[]? noIds = null;
        List<int>? noList = null;

        // C# finds nothing in the array either, and throws for the list.
        return FindAsync(shop => shop.Customers.OrderBy(c => c.Id),
            (c => noIds!.Contains(c.Id.Value), ""),
            (c => !noIds!.Contains(c.Id.Value), "Ada, Grace, Linus,  alan , ALAN"),
            (c => noIds!.Contains(1) || c.Name == "Ada", "Ada"),
            (c => noList!.Contains(c.Id.Value), ""));
    }

    [Fact(DisplayName = "Cohesion Test [Orm] - Condition: Should find a part of a text as C# does")]
    public Task Where_PartOfText_FindsWhatCSharpFinds()
        => _shop.CompareAsync(shop => shop.Customers.OrderBy(c => c.Id), _shop.Customers,
            c => c.Name.StartsWith("A"),
            c => c.Name.StartsWith("A", StringComparison.Ordinal),
            c => c.Name.StartsWith("a", StringComparison.OrdinalIgnoreCase),
            c => c.Name.EndsWith("a"),
            c => c.Name.Contains("in"),
            c => c.Name.Contains("IN", StringComparison.OrdinalIgnoreCase),
            c => c.Name.Contains('A'),
            c => ((string)c.Email!.Value).StartsWith("100%"),
            c => ((string)c.Email!.Value).Contains("%"),
            c => c.Home!.Street.Contains("_"),
            c => c.Home!.City!.Contains("n%d"),
            c => c.Name.Contains(c.Name),
            c => c.Home!.Street.StartsWith(c.Name),
            c => c.Name.StartsWith(""));

    [Fact(DisplayName = "Cohesion Test [Orm] - Condition: Should evaluate text functions as C# does")]
    public Task Where_TextFunction_FindsWhatCSharpFinds()
        => _shop.CompareAsync(shop => shop.Customers.OrderBy(c => c.Id), _shop.Customers,
            c => c.Name.Length == 3,
            c => c.Name.ToLower() == "alan",
            c => c.Name.ToUpperInvariant() == "ADA",
            c => c.Name.Substring(1) == "da",
            c => c.Name.Substring(1, 1) == "r",
            c => c.Name.Replace("a", "o") == "Ado",
            c => c.Name + "!" == "Ada!",
            c => string.IsNullOrEmpty(c.Name),
            c => string.IsNullOrWhiteSpace(c.Name),
            c => string.Concat(c.Name, "-", c.Name) == "Ada-Ada",
            c => string.Compare(c.Name, "B") < 0,
            c => c.Name.CompareTo("Grace") >= 0);

    [Fact(DisplayName = "Cohesion Test [Orm] - Condition: Should evaluate a collection as C# does")]
    public Task Where_Collection_FindsWhatCSharpFinds()
        => _shop.CompareAsync(shop => shop.Customers.OrderBy(c => c.Id), _shop.Customers,
            c => c.Orders!.Any(),
            c => !c.Orders!.Any(),
            c => c.Orders!.Count == 2,
            c => c.Orders!.Count() == 2,
            c => c.Orders!.Count(o => o.Total > 5) == 1,
            c => c.Orders!.Any(o => o.Status == OrderStatus.Paid),
            c => c.Orders!.All(o => o.Total > 0),
            c => c.Orders!.All(o => o.Total > 5) && c.Level != CustomerLevel.Gold,
            c => c.Orders!.Where(o => o.Total > 5).Any(o => o.Note == null),
            c => c.Name == "Linus" || c.Orders!.Any(o => o.Total > 50),
            c => !(c.Level == CustomerLevel.Gold && c.Orders!.Any(o => o.Total > 50)),
            c => c.Orders!.Sum(o => o.Total) > 20,
            c => c.Orders!.Sum(o => o.Total) == 0,
            c => c.Orders!.Max(o => o.Total) > 20,
            c => c.Orders!.Min(o => o.PlacedAt) < _day,
            c => c.Orders!.Average(o => o.Total) > 1,
            c => c.Orders!.Select(o => o.Total).Max() == 99.99m);

    [Fact(DisplayName = "Cohesion Test [Orm] - Condition: Should evaluate a collection of a collection as C# does")]
    public Task Where_NestedCollection_FindsWhatCSharpFinds()
        => _shop.CompareAsync(shop => shop.Customers.OrderBy(c => c.Id), _shop.Customers,
            c => c.Orders!.Any(o => o.Lines!.Any(l => l.Quantity > 2)),
            c => c.Orders!.Any(o => o.Lines!.Any(l => l.Product!.Name == "Compilers")),
            c => c.Orders!.Any(o => o.Note == c.Name),
            c => c.Orders!.Any(o => o.Total < c.Id.Value),
            c => c.Orders!.Any(o => o.Lines!.Any(l => l.Quantity == c.Id.Value)),
            c => c.Referrer!.Orders!.Any(o => o.Total > 50),
            c => c.Referrer!.Orders!.Count > c.Orders!.Count,
            c => c.Orders!.Any() && c.Referrer!.Referrer!.Orders!.Any(),
            c => c.Referred!.Any(r => r.Orders!.Count > 1),
            c => c.Referred!.Any(r => r.Name == c.Name),
            c => c.Referred!.Count(r => r.Referred!.Any(s => s.Name.Length > c.Name.Length)) == 1);

    [Fact(DisplayName = "Cohesion Test [Orm] - Condition: Should combine conditions as C# does")]
    public Task Where_Logic_FindsWhatCSharpFinds()
        => _shop.CompareAsync(shop => shop.Customers.OrderBy(c => c.Id), _shop.Customers,
            c => c.Name == "Ada" || c.Id.Value > 3,
            c => (c.Name == "Ada" || c.Id.Value > 3) && c.Home != null,
            c => !(c.Home!.City != "London"),
            c => c.Home!.City == "London" == true,
            c => (c.Home!.City == "London") != (c.Name == "Ada"),
            c => (c.Id.Value > 2 ? c.Name : c.Home!.City) == "London",
            c => (c.Id.Value > 2 ? "x" : "y") == "x",
            c => (c.Id.Value > 2 ? c.Id.Value : 0) == 3,
            c => _two > 1 && c.Id.Value == _two,
            c => _none != null && c.Name.Contains(_none!),
            c => _none == null || c.Name.Contains(_none!),
            c => c.Id.Value == _nothing,
            c => Math.Abs(c.Id.Value - 3) == 1,
            c => Math.Max(c.Id.Value, 3) == 3,
            c => c.Id.Value * 1.5 > 4.6,
            c => c.Id.Value * 1.5m > 4.6m);

    [Theory(DisplayName = "Cohesion Test [Orm] - Condition: Should find what C# finds, whether a variable decides a choice or the entity")]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Where_VariableInAChoice_FindsWhatCSharpFinds(bool isKnown)
    {
        OrderStatus? status = isKnown ? OrderStatus.Paid : null;
        CustomerLevel? level = isKnown ? CustomerLevel.Gold : null;
        DateTime? day = isKnown ? _day : null;
        string? name = isKnown ? "Ada" : null;
        EmailAddress? email = isKnown ? (EmailAddress?)"ada@example.org" : null;
        int? number = isKnown ? 3 : null;

        await _shop.CompareAsync(shop => shop.Orders.OrderBy(o => o.Id), _shop.Orders,
            o => o.Status == (status ?? o.Status),
            o => (status ?? o.Status) == OrderStatus.Paid,
            o => (isKnown ? OrderStatus.Shipped : o.Status) > OrderStatus.Open,
            o => (day ?? o.PlacedAt).Day == 1,
            o => o.Total > (number ?? 5.5m),
            o => o.Total >= (number ?? o.Total),
            o => (number ?? (long)o.Id) < 12);
        await _shop.CompareAsync(shop => shop.Customers.OrderBy(c => c.Id), _shop.Customers,
            c => (name ?? c.Name).Length == 3,
            c => (email ?? c.Email) == "ada@example.org",
            c => level.GetValueOrDefault(c.Level) == CustomerLevel.Gold,
            c => c.Level == level.GetValueOrDefault(c.Level),
            c => (isKnown || c.Id.Value > 2 ? "Ada" : c.Name).Length == 3,
            c => (c.Id.Value > 2 || isKnown ? "Ada" : c.Name).Length == 3,
            c => (c.Id.Value > 2 && !isKnown ? c.Name : "Ada").Length == 3,
            c => (double)(number ?? c.Id.Value) / (isKnown ? 2 : 4) > 1.2);
    }

    [Fact(DisplayName = "Cohesion Test [Orm] - Condition: Should find what C# finds when the value for null has another type")]
    public Task Where_ValueOfAnotherTypeForNull_FindsWhatCSharpFinds()
        => _shop.CompareAsync(shop => shop.Customers.OrderBy(c => c.Id), _shop.Customers,
            c => (c.Orders!.Max(o => (int?)o.Id) ?? 11.5m) > 11,
            c => (c.Orders!.Max(o => (int?)o.Id) ?? 11.5) > 11,
            c => (c.Orders!.Max(o => (int?)o.Id) ?? 11L) > 11,
            c => c.Orders!.Max(o => (int?)o.Id).GetValueOrDefault(c.Id.Value) < 12);

    [Fact(DisplayName = "Cohesion Test [Orm] - Condition: Should find what C# finds when the model decides a choice")]
    public Task Where_RequiredReferenceInAChoice_FindsWhatCSharpFinds()
        => _shop.CompareAsync(shop => shop.Lines.OrderBy(l => l.Order!.Id).ThenBy(l => l.Number), _shop.Lines,
            l => (l.Order != null ? OrderStatus.Paid : OrderStatus.Open) == OrderStatus.Paid,
            l => (l.Order != null ? "Ada" : l.ProductSku).Length == 3,
            l => (double)(l.Order != null ? 3 : l.Quantity) / (l.Order != null ? 2 : l.Number) > 1.2);

    [Fact(DisplayName = "Cohesion Test [Orm] - Condition: Should not need the part of a choice that a variable excludes")]
    public async Task Where_PartExcludedByAVariable_FindsWhatCSharpFinds()
    {
        // No database rounds a half to the even number, and not every one can use the product in the list of a list.
        await _shop.CompareAsync(shop => shop.Orders.OrderBy(o => o.Id), _shop.Orders,
            o => _two > 1 || Math.Round(o.Total) == 8,
            o => Math.Round(o.Total) == 8 || _two > 1,
            o => (_two > 1 ? o.Total : Math.Round(o.Total)) == 5);
        await _shop.CompareAsync(shop => shop.Products.OrderBy(p => p.Sku), _shop.Products,
            p => p.Topics!.Any(t => t.Products!.Any(q => (_two > 1 ? q.Sku : p.Sku) == "MUG")));
    }

    [Fact(DisplayName = "Cohesion Test [Orm] - Condition: Should decide with the operators of a type that has its own")]
    public Task Where_VariablesWithTheirOwnOperators_FindsWhatCSharpFinds()
    {
        Switch on = new(true);
        Switch off = new(false);

        return _shop.CompareAsync(shop => shop.Orders.OrderBy(o => o.Id), _shop.Orders,
            o => on && off ? o.Id > 12 : o.Id > 20,
            o => on || off ? o.Id > 12 : o.Id > 20);
    }

    [Fact(DisplayName = "Cohesion Test [Orm] - Condition: Should compare the number of an enum, and decimals as C# does")]
    public Task Where_EnumNumberAndDecimal_FindsWhatCSharpFinds()
        => _shop.CompareAsync(shop => shop.Orders.OrderBy(o => o.Id), _shop.Orders,
            o => o.Status == OrderStatus.Paid,
            o => o.Status != OrderStatus.Paid,
            o => o.Status > OrderStatus.Open,
            o => (int)o.Status == 2,
            o => o.Total == 5,
            o => o.Total == 5.0m,
            o => o.Total > 5 && o.Total < 25,
            o => -o.Total > 7,
            o => o.Total / 2 > 10,
            o => o.Total * 2 == 41,
            o => (double)o.Total > 20.4,
            o => Math.Round(o.Total, MidpointRounding.AwayFromZero) == 8,
            o => Math.Round(o.Total, 1, MidpointRounding.AwayFromZero) == -7.3m,
            o => Math.Floor(o.Total) == -8,
            o => Math.Ceiling(o.Total) == -7);

    [Fact(DisplayName = "Cohesion Test [Orm] - Condition: Should compare dates and their parts as C# does")]
    public Task Where_Date_FindsWhatCSharpFinds()
        => _shop.CompareAsync(shop => shop.Orders.OrderBy(o => o.Id), _shop.Orders,
            o => o.PlacedAt == new DateTime(2026, 2, 1, 12, 0, 0),
            o => o.PlacedAt > _day,
            o => o.PlacedAt >= _day && o.PlacedAt < _day.AddDays(1),
            o => o.PlacedAt.Date == _day,
            o => o.PlacedAt.Year == 2025,
            o => o.PlacedAt.Month == 2,
            o => o.PlacedAt.Day == 31,
            o => o.PlacedAt.Hour == 18,
            o => o.PlacedAt.Minute == 45,
            o => o.PlacedAt.Second == 59,
            o => o.PlacedAt.DayOfWeek == DayOfWeek.Sunday,
            o => ((int)o.PlacedAt.DayOfWeek - 6) / 2 == -1,
            o => o.PlacedAt.DayOfYear == 45);

    [Fact(DisplayName = "Cohesion Test [Orm] - Condition: Should compare moments with an offset as C# does")]
    public Task Where_Moment_FindsWhatCSharpFinds()
        => _shop.CompareAsync(shop => shop.Orders.OrderBy(o => o.Id), _shop.Orders,
            o => o.ShippedAt == null,
            o => o.ShippedAt != null,
            o => o.ShippedAt > new DateTimeOffset(2026, 2, 1, 0, 0, 0, TimeSpan.Zero),
            o => o.ShippedAt == new DateTimeOffset(2026, 2, 15, 9, 0, 0, TimeSpan.FromHours(2)),
            o => o.ShippedAt!.Value.Year == 2026,
            o => o.ShippedAt!.Value.Hour == 1,
            o => (o.Note != null ? _from : _to) == null,
            o => (o.Total > 0 ? o.ShippedAt : o.Note != null ? _from : _to) == null);

    [Fact(DisplayName = "Cohesion Test [Orm] - Condition: Should compare a text that can be missing as C# does")]
    public Task Where_OptionalText_FindsWhatCSharpFinds()
        => _shop.CompareAsync(shop => shop.Orders.OrderBy(o => o.Id), _shop.Orders,
            o => o.Note == null,
            o => o.Note != null,
            o => o.Note == "",
            o => string.IsNullOrEmpty(o.Note),
            o => string.IsNullOrWhiteSpace(o.Note),
            o => o.Note!.Length == 0,
            o => (o.Note ?? "none") == "none",
            o => o.Note + "!" == "!",
            o => o.Note == o.Customer!.Name,
            o => string.Equals(o.Note, "NO CUSTOMER", StringComparison.OrdinalIgnoreCase),
            o => !string.Equals(o.Note, "NO CUSTOMER", StringComparison.OrdinalIgnoreCase),
            o => string.Equals(o.Note, _none, StringComparison.OrdinalIgnoreCase),
            o => string.Equals(o.Note, o.Note, StringComparison.OrdinalIgnoreCase));

    [Fact(DisplayName = "Cohesion Test [Orm] - Condition: Should follow several references as C# does")]
    public Task Where_ReferencePath_FindsWhatCSharpFinds()
        => _shop.CompareAsync(shop => shop.Orders.OrderBy(o => o.Id), _shop.Orders,
            o => o.Customer == null,
            o => o.Customer != null,
            o => o.Customer == Ada,
            o => o.Customer != Ada,
            o => o.Customer!.Id == new CustomerId(1),
            o => o.Customer!.Name == "Ada",
            o => o.Customer!.Home!.City == "London",
            o => o.Customer!.Referrer == Ada,
            o => o.Customer!.Orders!.Count > 1,
            o => o.Customer!.Profile!.Age > 18,
            o => o.Customer!.Level == CustomerLevel.Gold);

    [Fact(DisplayName = "Cohesion Test [Orm] - Condition: Should follow the references of a collection as C# does")]
    public Task Where_CollectionPath_FindsWhatCSharpFinds()
        => _shop.CompareAsync(shop => shop.Orders.OrderBy(o => o.Id), _shop.Orders,
            o => o.Lines!.Count == 0,
            o => o.Lines!.Any(l => l.ProductSku == "BOOK"),
            o => o.Lines!.Any(l => l.Product!.Weight > 1),
            o => o.Lines!.Sum(l => l.Quantity) == 4,
            o => (o.Lines!.Sum(l => l.Quantity) - 1) / 2 == 1,
            o => o.Lines!.Sum(l => l.Quantity * l.Product!.Weight) > 2.9,
            o => o.Lines!.Any(l => l.Product!.Topics!.Any(t => t.Name == "Writing")),
            o => o.Lines!.Average(l => l.Quantity) == 2,
            o => o.Lines!.Max(l => (int?)l.Quantity) == null,
            o => o.Lines!.Any(l => l.Order == o),
            o => o.Lines!.Any(l => l.Number == o.Lines!.Count));

    [Fact(DisplayName = "Cohesion Test [Orm] - Condition: Should search from both sides of a many-to-many relationship as C# does")]
    public Task Where_ManyToMany_FindsWhatCSharpFinds()
        => _shop.CompareAsync(shop => shop.Products.OrderBy(p => p.Sku), _shop.Products,
            p => p.Weight > 0.3,
            p => p.Weight == 0.1,
            p => p.Weight == 1.5,
            p => p.Weight * 2 == 3,
            p => p.Name.Contains("100%"),
            p => p.Name.EndsWith("%"),
            p => p.Topics!.Any(),
            p => p.Topics!.Any(t => t.Name == "Writing"),
            p => p.Topics!.Count == 2,
            p => p.Topics!.Any(t => t.Products!.Any(q => q.Weight < 1)),
            p => _names.Contains(p.Name),
            p => new[] { "BOOK", "PEN" }.Contains(p.Sku),
            p => string.Compare(p.Sku, "MUG") > 0,
            p => p.Name.Length > p.Sku.Length * 2);

    [Fact(DisplayName = "Cohesion Test [Orm] - Condition: Should compare an entity whose key has a relationship as C# does")]
    public Task Where_RelationshipInKey_FindsWhatCSharpFinds()
        => _shop.CompareAsync(shop => shop.Lines.OrderBy(l => l.Order!.Id).ThenBy(l => l.Number), _shop.Lines,
            l => l.Number == 1,
            l => l.Order!.Id == 10,
            l => l.Order!.Total > 10,
            l => l.Product!.Sku == "BOOK",
            l => l.Product!.Name == "Compilers",
            l => l.Order!.Customer!.Name == "Ada",
            l => l.Order!.Lines!.Count == 2,
            l => l.Order == _shop.Orders[0],
            l => l.Order == null);

    [Fact(DisplayName = "Cohesion Test [Orm] - Condition: Should treat every value of a missing entity or value object as null")]
    public async Task Where_MissingEntityOrValueObject_HasNoValue()
    {
        // C# would throw for the order without a customer, and for the customer without an address, a profile or an e-mail address.
        await FindAsync(shop => shop.Orders.OrderBy(o => o.Id),
            (o => o.Customer!.Name != "Ada", "Order 12, Order 13, Order 20, Order 21"),
            (o => o.Customer!.Home == null, "Order 13"),
            (o => o.Customer!.Email == null, "Order 13"),
            (o => o.Customer!.Profile == null, "Order 12, Order 13"));
        await FindAsync(shop => shop.Customers.OrderBy(c => c.Id),
            (c => c.Home!.City == null, "Grace, Linus,  alan "),
            (c => string.IsNullOrEmpty(c.Home!.City), "Grace, Linus,  alan "),
            (c => !(c.Home!.City == "London"), "Grace, Linus,  alan , ALAN"),
            (c => !(c.Name == "Ada" || c.Home!.City == "London"), "Grace, Linus,  alan , ALAN"),
            (c => (c.Home!.City == "London") == (c.Name == "Ada"), "Ada, Grace, Linus,  alan , ALAN"),
            (c => c.Profile!.Biography == null, "Grace, Linus, ALAN"),
            (c => c.Profile!.Age == null, "Grace,  alan "),
            (c => c.Profile!.Age == _nothing, "Grace,  alan "),
            (c => c.Profile!.Age.GetValueOrDefault() == 0, "Grace,  alan , ALAN"),
            (c => (c.Profile!.Age ?? -1) == -1, "Grace,  alan "),
            (c => (c.Profile!.Age ?? -1.5m) == -1.5m, "Grace,  alan "),
            (c => c.Email == _none, "Linus"),
            (c => (string?)c.Email != "ada@example.org", "Grace, Linus,  alan , ALAN"),
            (c => _mixed.Contains((string?)c.Email), "Ada, Linus"),
            (c => c.Name + c.Email == "Linus", "Linus"));
    }

    [Fact(DisplayName = "Cohesion Test [Orm] - Condition: Should refuse what the database cannot evaluate, and send nothing")]
    public async Task Where_ExpressionWithoutATranslation_Refuses()
    {
        await RefuseAsync(shop => shop.Customers,
            (c => c.Home == new Address("1 Main St", "London"), "(entity.Home == new Address(\"1 Main St\", \"London\"))."),
            (c => c.Name[0] == 'A', "entity.Name.get_Chars(0)."),
            (c => c.Id.Value > 1 ^ c.Id.Value > 2, "((entity.Id.Value > 1) ^ (entity.Id.Value > 2))."));
        await RefuseAsync(shop => shop.Orders,
            (o => (int)o.Total == 20, "Convert(entity.Total, Int32)."),
            (o => Math.Round(o.Total) == 8, "Round(entity.Total)."),
            (o => o.ShippedAt < o.PlacedAt, "Convert(entity.PlacedAt, DateTimeOffset)."),
            (o => o.PlacedAt.AddDays(1) > _day, "entity.PlacedAt.AddDays(1)."));
        await RefuseAsync(shop => shop.Products,
            (p => (float)p.Weight > 0.3f, "Convert(entity.Weight, Single)."));
    }

    private async Task FindAsync<T>(Func<IOrmContext, IQueryable<T>> query, params (Expression<Func<T, bool>> Condition, string Expected)[] conditions)
    {
        foreach (var (condition, expected) in conditions)
        {
            await using IOrmContext shop = _shop.CreateShop();

            List<T> found = await query(shop).Where(condition).ToListAsync();
            int count = await query(shop).Where(condition).CountAsync();

            ShopData.Name(found).ShouldBe(expected, condition.ToString());
            count.ShouldBe(found.Count, condition.ToString());
        }
    }

    private async Task RefuseAsync<T>(Func<IOrmContext, IQueryable<T>> query, params (Expression<Func<T, bool>> Condition, string Message)[] conditions)
    {
        foreach (var (condition, message) in conditions)
        {
            await using IOrmContext shop = _shop.CreateShop();
            _shop.Statements.Clear();

            NotSupportedException error = await Should.ThrowAsync<NotSupportedException>(async () => await query(shop).Where(condition).ToListAsync());

            error.Message.ShouldStartWith($"{_language} cannot evaluate {message}");
            _shop.Statements.ShouldBeEmpty();
        }
    }

    private readonly record struct Switch(bool IsOn)
    {
        public static Switch operator &(Switch a, Switch b) => new(a.IsOn && b.IsOn);

        public static Switch operator |(Switch a, Switch b) => new(a.IsOn || b.IsOn);

        public static bool operator true(Switch value) => value.IsOn;

        public static bool operator false(Switch value) => !value.IsOn;
    }
}
