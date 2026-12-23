using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;

using Assimalign.Cohesion.Database.Sql.Internal;
using Assimalign.Cohesion.Database.Sql.Storage;
using Assimalign.Cohesion.Database.Storage;
using Assimalign.Cohesion.Database.Storage.Tests;

namespace Assimalign.Cohesion.Database.Sql.Tests.TestObjects;

/// <summary>
/// Exposes the journal of a single fresh database to a controlled flush.
/// </summary>
internal sealed class CatalogPublicationStorageStrategy : SqlStorageStrategy
{
    internal CatalogWriteStream Journal { get; } = new();

    public override SqlStorage CreateStorage(string databaseName)
        => SqlTestCatalog.CreateStorage(Handle(new MemoryStream()), Handle(Journal),
            Handle(new MemoryStream()), databaseName);

    private static StorageStream Handle(MemoryStream stream) => new(new SimulatedDurableFileHandle(stream));

    public override SqlStorage OpenStorage(string databaseName, bool resume = false, CancellationToken cancellationToken = default)
        => throw new NotSupportedException();

    public override bool StorageExists(string databaseName) => false;

    internal override IEnumerable<DatabaseName> GetDatabaseNames() => [];

    public override void DropStorage(string databaseName) => throw new NotSupportedException();
}
