using System.Threading.Tasks;

using Xunit;

// Deviates from the repo RootNamespace rule per design decision: database tests share the same expectations.
namespace Assimalign.Cohesion.Orm.Tests.Shop;

/// <summary>
/// Gives each test a database of its own. The class with the tests of a database derives from one that derives from this.
/// </summary>
/// <typeparam name="TData">The database.</typeparam>
public abstract class SaveTestBase<TData> : IAsyncLifetime where TData : SaveData, new()
{
    private protected TData Data { get; } = new();

    public Task InitializeAsync() => Data.InitializeAsync();

    public Task DisposeAsync() => Data.DisposeAsync();
}
