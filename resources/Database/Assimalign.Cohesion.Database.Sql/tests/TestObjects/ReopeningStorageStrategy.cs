using System.Collections.Generic;
using System.IO;
using System.Threading;

using Assimalign.Cohesion.Database.Sql.Internal;

namespace Assimalign.Cohesion.Database.Sql.Tests.TestObjects;

/// <summary>
/// Violates the create contract by handing the engine an existing database.
/// </summary>
internal sealed class ReopeningStorageStrategy : SqlStorageStrategy
{
    private readonly string _rootPath;
    private readonly FileSystemSqlStorageStrategy _inner;

    internal ReopeningStorageStrategy(string rootPath)
    {
        _rootPath = rootPath;
        _inner = new(rootPath);
    }

    /// <inheritdoc />
    public override SqlStorage CreateStorage(string name)
        => _inner.StorageExists(name) ? SqlTestCatalog.OpenStorage(Path.Combine(_rootPath, name)) : _inner.CreateStorage(name);

    /// <inheritdoc />
    public override SqlStorage OpenStorage(string name, bool resume = false, CancellationToken cancellationToken = default)
        => _inner.OpenStorage(name, resume, cancellationToken);

    /// <inheritdoc />
    public override void DropStorage(string name) => _inner.DropStorage(name);

    /// <inheritdoc />
    public override bool StorageExists(string name) => _inner.StorageExists(name);

    /// <inheritdoc />
    internal override IEnumerable<DatabaseName> GetDatabaseNames() => _inner.GetDatabaseNames();
}
