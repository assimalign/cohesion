using System;
using System.Globalization;
using System.Threading;
using System.Threading.Tasks;

using Assimalign.Cohesion.Database.Documents.Client;
using Assimalign.Cohesion.Database.Documents.Orm.Internal;
using Assimalign.Cohesion.Orm;
using Assimalign.Cohesion.Orm.Internal;

namespace Assimalign.Cohesion.Database.Documents.Orm;

// Deviates from the repo interface-first rule per design decision: Database engines are concrete-first — abstract bases with protected cores and sealed model leaves (owner, 2026-10-04; database-area.md).
/// <summary>
/// Reads and saves the entities of one Documents database as a unit of work.
/// </summary>
/// <remarks>
/// <para>
/// An application derives a class from it, declares the collections in <see cref="ConfigureModel"/>, and offers its
/// sets as properties:
/// <c>public DocumentOrmEntitySet&lt;UserEntity&gt; Users =&gt; Set&lt;UserEntity&gt;();</c>.
/// </para>
/// <para>
/// Create a context for each unit of work, such as a request. It holds no connection of its own and is cheap to create,
/// because the <see cref="DocumentClient"/> keeps the open connections and all contexts share it. A query takes a connection
/// while it runs, so that the queries of one context can run at the same time. Only a save needs the context for itself.
/// </para>
/// <para>
/// A document is the same object in every result of a context, and an entity that is loaded again keeps its values.
/// </para>
/// </remarks>
public abstract class DocumentOrmContext : OrmContext
{
    private readonly UnitOfWork _work;

    /// <summary>
    /// Initializes a unit of work.
    /// </summary>
    /// <param name="client">The client for the database. The context does not dispose it.</param>
    /// <exception cref="ArgumentNullException"><paramref name="client"/> is null.</exception>
    protected DocumentOrmContext(DocumentClient client)
    {
        ArgumentNullException.ThrowIfNull(client);
        _work = new UnitOfWork { Context = this, Client = client };
    }

    /// <inheritdoc />
    public sealed override DocumentOrmModel Model => (DocumentOrmModel)base.Model;

    /// <inheritdoc />
    public sealed override DocumentOrmEntitySet<T> Set<T>()
    {
        return Model.Maps.TryGetValue(typeof(T), out EntityMap? map) ? new DocumentOrmEntitySet<T>(_work, map)
            : throw new InvalidOperationException(string.Format(CultureInfo.CurrentCulture, ErrorMessages.EntityNotMapped, typeof(T).Name, GetType().Name));
    }

    /// <inheritdoc />
    public sealed override ValueTask<int> SaveChangesAsync(CancellationToken cancellationToken = default)
    {
        return _work.SaveAsync(cancellationToken);
    }

    /// <summary>
    /// Declares the collections that store the entities.
    /// </summary>
    /// <remarks>
    /// It runs once for each class of context, and all its objects share the model. So the declarations cannot depend
    /// on the object.
    /// </remarks>
    /// <param name="model">The builder for the model.</param>
    protected abstract void ConfigureModel(DocumentModelBuilder model);

    /// <inheritdoc />
    protected sealed override IOrmModel BuildModel()
    {
        DocumentModelBuilder model = new();
        ConfigureModel(model);
        return model.Build();
    }

    /// <inheritdoc />
    protected override ValueTask DisposeAsyncCore()
    {
        _work.IsDisposed = true;
        return base.DisposeAsyncCore();
    }
}
