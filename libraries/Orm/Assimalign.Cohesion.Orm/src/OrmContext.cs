using System;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;

namespace Assimalign.Cohesion.Orm;

// Deviates from the repo interface-first rule per design decision: the context of every database keeps its model and is disposed in the same way, and an interface would leave each of them to repeat it.
/// <summary>
/// Is the base class for the context of each database. It builds the model once for all contexts of a class.
/// </summary>
/// <remarks>
/// The context of a database overrides <see cref="Model"/> with the type of its own model, and gives its builder to the
/// application in a method of its own.
/// </remarks>
public abstract class OrmContext : IOrmContext
{
    private static readonly ConditionalWeakTable<Type, IOrmModel> _models = [];

    /// <summary>
    /// Gets the model, which all contexts of the same class share.
    /// </summary>
    /// <exception cref="InvalidOperationException">The declarations of the model are invalid.</exception>
    public virtual IOrmModel Model => _models.GetValue(GetType(), _ => BuildModel());

    /// <inheritdoc />
    public abstract IOrmEntitySet<T> Set<T>() where T : class, IOrmEntity<T>;

    /// <inheritdoc />
    /// <exception cref="ObjectDisposedException">The context is disposed.</exception>
    public abstract ValueTask<int> SaveChangesAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Drops the changes that were not saved.
    /// </summary>
    /// <returns>A task for the disposal.</returns>
    public ValueTask DisposeAsync()
    {
        GC.SuppressFinalize(this);
        return DisposeAsyncCore();
    }

    /// <summary>
    /// Builds the model from the declarations of the application. It runs once for each class of context.
    /// </summary>
    /// <returns>The model of the database.</returns>
    protected abstract IOrmModel BuildModel();

    /// <summary>
    /// Releases what a derived class holds. An override also calls this method.
    /// </summary>
    /// <returns>A task for the disposal.</returns>
    protected virtual ValueTask DisposeAsyncCore()
    {
        return ValueTask.CompletedTask;
    }
}
