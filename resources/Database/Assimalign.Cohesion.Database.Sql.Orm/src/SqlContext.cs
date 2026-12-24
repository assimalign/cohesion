using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;

using Assimalign.Cohesion.Database.Sql.Client;
using Assimalign.Cohesion.Database.Sql.Orm.Internal;
using Assimalign.Cohesion.Orm;

namespace Assimalign.Cohesion.Database.Sql.Orm;

// Deviates from the repo interface-first rule per design decision: Database engines are concrete-first — abstract bases with protected cores and sealed model leaves (owner, 2026-10-04; database-area.md).
/// <summary>
/// Reads and saves the entities of one SQL database as a unit of work.
/// </summary>
/// <remarks>
/// <para>
/// An application derives a class from it, declares the tables in <see cref="ConfigureModel"/>, and offers its sets as
/// properties: <c>public IOrmQuerySet&lt;UserEntity&gt; Users =&gt; Set&lt;UserEntity&gt;();</c>.
/// </para>
/// <para>
/// Create a context for each unit of work, such as a request. It holds no connection of its own and is cheap to create,
/// because the <see cref="SqlClient"/> keeps the open connections and all contexts share it. A query takes a connection
/// while it runs, so that the queries of one context can run at the same time.
/// </para>
/// <para>
/// A row is the same object in every result of a context, and an entity that is loaded again keeps its values.
/// </para>
/// </remarks>
public abstract class SqlContext : IOrmContext
{
    private static readonly ConditionalWeakTable<Type, SqlModel> _models = [];

    private readonly SqlClient _client;
    private readonly SqlTracker _tracker = new();
    private bool _isDisposed;

    /// <summary>
    /// Initializes a unit of work.
    /// </summary>
    /// <param name="client">The client for the database. The context does not dispose it.</param>
    /// <exception cref="ArgumentNullException"><paramref name="client"/> is null.</exception>
    protected SqlContext(SqlClient client)
    {
        ArgumentNullException.ThrowIfNull(client);
        _client = client;
    }

    /// <inheritdoc />
    /// <exception cref="InvalidOperationException">The declarations in <see cref="ConfigureModel"/> are invalid.</exception>
    public IOrmModel Model => GetModel();

    /// <inheritdoc cref="IOrmContext.Set{T}" />
    public IOrmQuerySet<T> Set<T>()
        where T : class, IOrmEntity<T>
        => GetModel().Maps.TryGetValue(typeof(T), out SqlEntityMap? map) ? new SqlEntitySet<T>(this, map)
            : throw new InvalidOperationException(string.Format(CultureInfo.CurrentCulture, ErrorMessages.EntityNotMapped, typeof(T).Name, GetType().Name));

    /// <inheritdoc />
    IOrmEntitySet<T> IOrmContext.Set<T>() => Set<T>();

    /// <inheritdoc />
    public ValueTask<int> SaveChangesAsync(CancellationToken cancellationToken = default) => throw new NotImplementedException();

    /// <summary>
    /// Drops the changes that were not saved.
    /// </summary>
    /// <returns>A task for the disposal.</returns>
    public ValueTask DisposeAsync()
    {
        _isDisposed = true;
        GC.SuppressFinalize(this);
        return DisposeAsyncCore();
    }

    /// <summary>
    /// Declares the tables of the database.
    /// </summary>
    /// <remarks>
    /// It runs once for each class of context, and all its objects share the model. So the declarations cannot depend
    /// on the object.
    /// </remarks>
    /// <param name="model">The builder for the model.</param>
    protected abstract void ConfigureModel(SqlModelBuilder model);

    /// <summary>
    /// Releases what a derived class holds.
    /// </summary>
    /// <returns>A task for the disposal.</returns>
    protected virtual ValueTask DisposeAsyncCore() => ValueTask.CompletedTask;

    internal async ValueTask<List<T>> QueryAsync<T>(SqlQueryPlan plan, CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(_isDisposed, this);
        SqlResultSet rows;
        SqlConnection connection = await _client.ConnectAsync(cancellationToken).ConfigureAwait(false);
        await using (connection.ConfigureAwait(false))
        {
            rows = await connection.QueryAsync(plan.Statement.CreateCommand(plan.Text), cancellationToken).ConfigureAwait(false);
        }

        lock (_tracker.Lock)
        {
            return plan.Read<T>(rows, _tracker);
        }
    }

    internal bool TryFind(SqlEntityMap map, EntityKey key, out object? entity)
    {
        lock (_tracker.Lock)
        {
            bool isKnown = _tracker.Keys.TryGetValue((map, key), out SqlEntry? entry);
            entity = entry?.Entity;
            return isKnown;
        }
    }

    private SqlModel GetModel() => _models.GetValue(GetType(), _ =>
    {
        SqlModelBuilder model = new();
        ConfigureModel(model);
        return (SqlModel)model.Build();
    });
}
