using System;
using System.Collections.Generic;
using System.Linq;
using System.Linq.Expressions;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Orm;

namespace Assimalign.Cohesion.Database.Sql.Orm.Tests;

/// <summary>
/// Serves one shop to all tests of a class. They only read, so that they can share it.
/// </summary>
public sealed class ShopFixture : IAsyncLifetime
{
    // Spaces, wildcards, letters in both cases, empty texts and negative amounts, where SQL and C# could differ.
    private const string rows = """
        INSERT INTO "Customer" VALUES (4, ' alan ', 'alan@example.org', '1 Main St', NULL, 'Gold', 2, '', NULL),
            (5, 'ALAN', '100%@example.org', 'Main_St 3', 'Lon%don', 'Silver', 2, NULL, 0);
        INSERT INTO "Order" VALUES (20, 1, -7.25, TIMESTAMP '2025-12-31 23:59:59', TIMESTAMPTZ '2026-01-01 01:00:00+00:00', '', 4),
            (21, 2, 7.50, TIMESTAMP '2026-02-01 12:00:00', TIMESTAMPTZ '2026-02-02 01:00:00+00:00', ' 	x', 4);
        """;

    internal SqlTestDatabase Database { get; private set; } = null!;

    /// <summary>
    /// Gets all customers with everything that they lead to.
    /// </summary>
    internal List<CustomerEntity> Customers { get; private set; } = [];

    internal List<OrderEntity> Orders { get; private set; } = [];

    internal List<ProductEntity> Products { get; private set; } = [];

    internal List<OrderLineEntity> Lines { get; private set; } = [];

    public async Task InitializeAsync()
    {
        Database = await SqlTestDatabase.CreateAsync(ShopContext.Script, ShopContext.Rows, rows);
        await using ShopContext shop = CreateShop();
        Customers = await shop.Customers.OrderBy(c => c.Id).Include(c => c.Profile).Include(c => c.Referred).Include(c => c.Orders).ToListAsync();
        Products = await shop.Products.OrderBy(p => p.Sku).Include(p => p.Topics, t => t.Include(t => t.Products)).ToListAsync();
        Orders = await shop.Orders.OrderBy(o => o.Id).Include(o => o.Lines, l => l.Include(l => l.Product)).ToListAsync();
        Lines = await shop.Set<OrderLineEntity>().OrderBy(l => l.Order!.Id).ThenBy(l => l.Number).ToListAsync();
    }

    public async Task DisposeAsync() => await Database.DisposeAsync();

    internal ShopContext CreateShop() => new(Database.Client);

    /// <summary>
    /// Compares what the database finds with what C# finds for the same condition.
    /// </summary>
    /// <typeparam name="T">The entity class.</typeparam>
    /// <param name="query">The query for all entities in the order of <paramref name="known"/>.</param>
    /// <param name="known">All entities.</param>
    /// <param name="conditions">The conditions.</param>
    /// <returns>A task for the comparison.</returns>
    internal async Task CompareAsync<T>(Func<ShopContext, IOrmQuery<T>> query, List<T> known, params Expression<Func<T, bool>>[] conditions)
    {
        List<string> differences = [];
        foreach (Expression<Func<T, bool>> condition in conditions)
        {
            await using ShopContext shop = CreateShop();
            Func<T, bool> match = condition.Compile();
            string expected = Name(known.Where(item => Match(match, item)));

            string found = Name(await query(shop).Where(condition).ToListAsync());

            if (found != expected)
            {
                differences.Add($"{condition} finds {found}, and C# finds {expected}: {Database.Statements[^1]}");
            }
        }

        differences.ShouldBeEmpty();
    }

    // C# throws where something on the path is missing. Such a condition finds nothing in SQL.
    private static bool Match<T>(Func<T, bool> match, T item)
    {
        try
        {
            return match(item);
        }
        catch (Exception error) when (error is NullReferenceException or InvalidOperationException)
        {
            return false;
        }
    }

    internal static string Name<T>(IEnumerable<T> items) => string.Join(", ", items.Select(item => Name(item)));

    private static string Name(object? item) => item switch
    {
        null => "null",
        CustomerEntity customer => customer.Name,
        CustomerProfileEntity profile => $"Profile {profile.Id.Value}",
        OrderEntity order => $"Order {order.Id}",
        OrderLineEntity line => $"{line.ProductSku} {line.Number}",
        ProductEntity product => product.Sku,
        TopicEntity topic => topic.Name,
        _ => FormattableString.Invariant($"{item}")
    };
}
