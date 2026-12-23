using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;

using Assimalign.Cohesion.Database.Sql.Storage;
using Assimalign.Cohesion.Database.Storage;
using Assimalign.Cohesion.Database.Storage.Tests;

namespace Assimalign.Cohesion.Database.Sql.Tests.TestObjects;

/// <summary>
/// Exposes the catalog journal of a single fresh database to a controlled flush.
/// </summary>
internal sealed class CatalogPublicationStorageStrategy : SqlTestStorageStrategy
{
    internal CatalogWriteStream Journal { get; } = new();

    protected override SqlStorage CreateStorageCore(Target target)
        => SqlTestCatalog.CreateStorage(Handle(new MemoryStream()), Handle(target.IsCatalog ? Journal : new MemoryStream()),
            Handle(new MemoryStream()), target.Label);

    private static StorageStream Handle(MemoryStream stream) => new(new SimulatedDurableFileHandle(stream));

    protected override SqlStorage OpenStorageCore(Target target, CancellationToken cancellationToken, bool readOnly)
        => throw new NotSupportedException();

    protected override bool StorageExistsCore(Target target) => false;

    internal override IEnumerable<DatabaseName> GetDatabaseNames() => [];

    public override void DropStorage(string databaseName) => throw new NotSupportedException();
}
