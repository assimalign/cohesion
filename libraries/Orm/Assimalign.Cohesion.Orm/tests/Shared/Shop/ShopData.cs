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
/// Has every entity of one shop, and compares what a database finds with what C# finds.
/// </summary>
/// <remarks>
/// The tests of each database fill a real one with the same entities. They only read them, so that a test class can share it.
/// </remarks>
public abstract class ShopData : IAsyncLifetime
{
    /// <summary>
    /// Gets all customers with everything that they lead to.
    /// </summary>
    internal List<CustomerEntity> Customers { get; private set; } = [];

    internal List<OrderEntity> Orders { get; private set; } = [];

    internal List<ProductEntity> Products { get; private set; } = [];

    internal List<OrderLineEntity> Lines { get; private set; } = [];

    /// <summary>
    /// Gets the statements that reached the database.
    /// </summary>
    internal abstract List<string> Statements { get; }

    public virtual async Task InitializeAsync()
    {
        await using IOrmContext shop = CreateShop();
        Customers = await shop.Customers.OrderBy(c => c.Id).Include(c => c.Profile).Include(c => c.Referred).Include(c => c.Orders).ToListAsync();
        Products = await shop.Products.OrderBy(p => p.Sku).Include(p => p.Topics).ThenInclude(t => t.Products).ToListAsync();
        Orders = await shop.Orders.OrderBy(o => o.Id).Include(o => o.Lines).ThenInclude(l => l.Product).ToListAsync();
        Lines = await shop.Lines.OrderBy(l => l.Order!.Id).ThenBy(l => l.Number).ToListAsync();
    }

    public abstract Task DisposeAsync();

    /// <summary>
    /// Creates a context that knows no entity yet.
    /// </summary>
    /// <returns>The context.</returns>
    internal abstract IOrmContext CreateShop();

    /// <summary>
    /// Compares what the database finds and counts with what C# finds for the same condition.
    /// </summary>
    /// <typeparam name="T">The entity class.</typeparam>
    /// <param name="query">The query for all entities in the order of <paramref name="known"/>.</param>
    /// <param name="known">All entities.</param>
    /// <param name="conditions">The conditions.</param>
    /// <returns>A task for the comparison.</returns>
    internal async Task CompareAsync<T>(Func<IOrmContext, IQueryable<T>> query, List<T> known, params Expression<Func<T, bool>>[] conditions)
    {
        List<string> differences = [];
        foreach (Expression<Func<T, bool>> condition in conditions)
        {
            await using IOrmContext shop = CreateShop();
            Func<T, bool> match = condition.Compile();
            T[] matches = [.. known.Where(item => Match(match, item))];
            string expected = Name(matches);

            string found = Name(await query(shop).Where(condition).ToListAsync());

            if (found != expected)
            {
                differences.Add($"{condition} finds {found}, and C# finds {expected}: {Statements[^1]}");
            }

            int count = await query(shop).Where(condition).CountAsync();

            if (count != matches.Length)
            {
                differences.Add($"{condition} counts {count}, and C# counts {matches.Length}: {Statements[^1]}");
            }
        }

        differences.ShouldBeEmpty();
    }

    // C# throws where something on the path is missing. Such a condition finds nothing in a database.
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
