using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Sql.Tests.TestObjects;
using Assimalign.Cohesion.Database.Storage;

namespace Assimalign.Cohesion.Database.Sql.Tests;

public sealed partial class SqlDeferredProvisioningTests
{
    [Fact(DisplayName = "Cohesion Test [Sql] - Temp directory segments cannot collide with database names (#1789)")]
    public async Task Create_TempSegmentNames_ShouldRefuseCollidingConfiguration()
    {
        // Arrange
        string root = Path.Combine(Path.GetTempPath(), "cohesion-temp-segment-" + Guid.NewGuid().ToString("N"));
        string segment = "cohesion-" + Guid.NewGuid().ToString("N") + ".ctmp";

        // Act / Assert: a run-shaped valid database name cannot be a temp directory segment.
        Should.Throw<ArgumentOutOfRangeException>(() => SqlDatabaseEngine.Create("temp-segment", new()
        { RootPath = root, TempDirectory = Path.Combine(root, segment) })).ParamName.ShouldBe("TempDirectory");
        await using var engine = SqlDatabaseEngine.Create("reserved-segment", new());
        await Should.ThrowAsync<ArgumentException>(async () => await engine.CreateDatabaseAsync(".cohesion-temp", CancellationToken.None));
        Directory.Exists(root).ShouldBeFalse();
    }
}
