using System;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;

namespace Assimalign.Cohesion.Orm;

// Deviates from the repo interface-first rule per design decision: each database exposes a model of its own, while all of them build and keep it the same way.
/// <summary>
/// Is the base class for the context of each database. It builds the model once and exposes it in the terms of the database.
/// </summary>
/// <typeparam name="TModel">The model of the database, such as one of tables and columns.</typeparam>
/// <typeparam name="TBuilder">The builder that declares and builds the model.</typeparam>
public abstract class OrmContext<TModel, TBuilder> : IOrmContext
    where TModel : class, IOrmModel
    where TBuilder : OrmModelBuilder, new()
{
    private static readonly ConditionalWeakTable<Type, IOrmModel> _models = [];

    /// <summary>
    /// Gets the model, which all contexts of the same class share.
    /// </summary>
    /// <exception cref="InvalidOperationException">The declarations in <see cref="ConfigureModel"/> are invalid.</exception>
    public TModel Model => (TModel)_models.GetValue(GetType(), _ =>
    {
        TBuilder model = new();
        ConfigureModel(model);
        return model.Build();
    });

    IOrmModel IOrmContext.Model => Model;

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
    /// Declares how the database stores the entities.
    /// </summary>
    /// <remarks>
    /// It runs once for each class of context, and all its objects share the model. So the declarations cannot depend
    /// on the object.
    /// </remarks>
    /// <param name="model">The builder for the model.</param>
    protected abstract void ConfigureModel(TBuilder model);

    /// <summary>
    /// Releases what a derived class holds. An override also calls this method.
    /// </summary>
    /// <returns>A task for the disposal.</returns>
    protected virtual ValueTask DisposeAsyncCore()
    {
        return ValueTask.CompletedTask;
    }
}
