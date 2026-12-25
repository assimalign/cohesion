using System;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;

using Assimalign.Cohesion.Database.Graph.Client;
using Assimalign.Cohesion.Database.Graph.Orm.Internal;
using Assimalign.Cohesion.Orm;
using Assimalign.Cohesion.Orm.Internal;

namespace Assimalign.Cohesion.Database.Graph.Orm;

// Deviates from the repo interface-first rule per design decision: Database engines are concrete-first — abstract bases with protected cores and sealed model leaves (owner, 2026-10-04; database-area.md).
/// <summary>
/// Reads and saves the entities of one Graph database as a unit of work.
/// </summary>
/// <remarks>
/// <para>
/// An application derives a class from it, declares the nodes and edges in <see cref="ConfigureModel"/>, and offers its sets as
/// properties: <c>public IOrmQuerySet&lt;UserEntity&gt; Users =&gt; Set&lt;UserEntity&gt;();</c>.
/// </para>
/// <para>
/// Create a context for each unit of work, such as a request. It holds no connection of its own and is cheap to create,
/// because the <see cref="GraphClient"/> keeps the open connections and all contexts share it. A query takes a connection
/// while it runs, so that the queries of one context can run at the same time. Only a save needs the context for itself.
/// </para>
/// <para>
/// A node or an edge is the same object in every result of a context, and an entity that is loaded again keeps its values.
/// </para>
/// </remarks>
public abstract class GraphContext : IOrmContext
{
    private static readonly ConditionalWeakTable<Type, GraphModel> _models = [];

    private readonly UnitOfWork _work;

    /// <summary>
    /// Initializes a unit of work.
    /// </summary>
    /// <param name="client">The client for the database. The context does not dispose it.</param>
    /// <exception cref="ArgumentNullException"><paramref name="client"/> is null.</exception>
    protected GraphContext(GraphClient client)
    {
        ArgumentNullException.ThrowIfNull(client);
        _work = new UnitOfWork { Context = this, Client = client };
    }

    /// <inheritdoc />
    /// <exception cref="InvalidOperationException">The declarations in <see cref="ConfigureModel"/> are invalid.</exception>
    public IOrmModel Model => GetModel();

    /// <inheritdoc cref="IOrmContext.Set{T}" />
    public IOrmQuerySet<T> Set<T>()
        where T : class, IOrmEntity<T>
        => GetModel().Maps.TryGetValue(typeof(T), out EntityMap? map) ? new EntitySet<T>(_work, map)
            : throw new InvalidOperationException(string.Format(CultureInfo.CurrentCulture, ErrorMessages.EntityNotMapped, typeof(T).Name, GetType().Name));

    /// <inheritdoc />
    IOrmEntitySet<T> IOrmContext.Set<T>() => Set<T>();

    /// <inheritdoc />
    /// <exception cref="ObjectDisposedException">The context is disposed.</exception>
    public ValueTask<int> SaveChangesAsync(CancellationToken cancellationToken = default) => _work.SaveAsync(cancellationToken);

    /// <summary>
    /// Drops the changes that were not saved.
    /// </summary>
    /// <returns>A task for the disposal.</returns>
    public ValueTask DisposeAsync()
    {
        _work.IsDisposed = true;
        GC.SuppressFinalize(this);
        return DisposeAsyncCore();
    }

    /// <summary>
    /// Declares the nodes and edges of the database.
    /// </summary>
    /// <remarks>
    /// It runs once for each class of context, and all its objects share the model. So the declarations cannot depend
    /// on the object.
    /// </remarks>
    /// <param name="model">The builder for the model.</param>
    protected abstract void ConfigureModel(GraphModelBuilder model);

    /// <summary>
    /// Releases what a derived class holds.
    /// </summary>
    /// <returns>A task for the disposal.</returns>
    protected virtual ValueTask DisposeAsyncCore() => ValueTask.CompletedTask;

    private GraphModel GetModel() => _models.GetValue(GetType(), _ =>
    {
        GraphModelBuilder model = new();
        ConfigureModel(model);
        return (GraphModel)model.Build();
    });
}
