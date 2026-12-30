using System;
using System.Linq;
using System.Threading.Tasks;

// Deviates from the repo RootNamespace rule per design decision: database tests share the same expectations.
namespace Assimalign.Cohesion.Orm.Tests.Shop;

/// <summary>
/// Has a database that one test can change: a shop with three customers, two crews, and two people. It can be queried.
/// </summary>
public abstract class SaveData : PersonData
{
    internal abstract IOrmContext CreateShop();

    internal abstract IOrmContext CreateCrews();

    /// <summary>
    /// Renames the first person to <c>Rival</c>, so that a save of this person has to wait.
    /// </summary>
    /// <returns>A function that ends the wait, and lets the save conflict.</returns>
    internal abstract Task<Func<Task>> CompeteAsync();

    /// <summary>
    /// Reads what is stored with a context of its own.
    /// </summary>
    /// <typeparam name="T">The entity class.</typeparam>
    /// <typeparam name="TResult">What to compare.</typeparam>
    /// <param name="context">The context. It is disposed.</param>
    /// <param name="query">The query.</param>
    /// <param name="describe">Finds what to compare of an entity.</param>
    /// <returns>The result for each entity.</returns>
    internal static async Task<TResult[]> ReadAsync<T, TResult>(IOrmContext context, Func<IOrmContext, IQueryable<T>> query, Func<T, TResult> describe)
    {
        await using (context)
        {
            return [.. (await query(context).ToListAsync()).Select(describe)];
        }
    }

    internal Task<string[]> ReadOrdersAsync()
        => ReadAsync(CreateShop(), shop => shop.Orders.OrderBy(o => o.Id).Include(o => o.Customer), o => $"{o.Id} {o.Customer?.Name}");

    internal Task<string[]> ReadMembersAsync()
        => ReadAsync(CreateCrews(), crews => crews.Members.OrderBy(m => m.Id).Include(m => m.Crew).Include(m => m.Mentor), m => $"{m.Name} {m.Crew?.Id} {m.Mentor?.Name}");

    internal Task<string[]> ReadBadgesAsync()
        => ReadAsync(CreateCrews(), crews => crews.Badges.OrderBy(b => b.Code).Include(b => b.Member), b => $"{b.Code} {b.Member?.Name}");
}
