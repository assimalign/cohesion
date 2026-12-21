using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Assimalign.Cohesion.Database.Sql;
using Assimalign.Cohesion.Database.Sql.Schema;
using Assimalign.Cohesion.Web.Health;

using Shouldly;
using Xunit;

namespace Assimalign.Cohesion.Database.Hosting.Tests;

[Collection(DatabaseProvisioningHealthCollection.Name)]
public sealed class DatabaseProvisioningHealthTests
{
    [Fact(DisplayName = "Cohesion Test [Database.Hosting] - 49a: the application Build token cancels SQL provisioning and the next Build converges")]
    public async Task Build_CanceledDuringSqlProvisioning_ShouldPropagateAndConverge()
    {
        // Arrange
        string path = Path.Combine(Path.GetTempPath(), "cohesion-host-49a", Guid.NewGuid().ToString("N"));
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var cancellation = new CancellationTokenSource();
        int calls = 0;
        try
        {
            const string schema = "CREATE TABLE items (Id INT NOT NULL); INSERT INTO items (Id) VALUES (1), (2), (3)";
            const string check = "ALTER TABLE items ADD CONSTRAINT ck_probe CHECK (provision_probe(Id))";
            var seed = SqlDatabaseEngine.CreateBuilder("seed");
            seed.Options.RootPath = path;
            await using (var engine = await seed.AddDatabase("health", db => db.Script("seed", schema)).BuildAsync(timeout.Token)) { }

            DatabaseApplicationBuilder builder = DatabaseApplication.CreateBuilder();
            builder.AddSqlEngine("sql", sql =>
            {
                sql.Options.RootPath = path;
                sql.Functions.Add(SqlScalarFunction.Create<int, bool>("provision_probe", value =>
                {
                    Interlocked.Increment(ref calls);
                    cancellation.Cancel();
                    return value > 0;
                }, SqlFunctionVolatility.Immutable));
                sql.AddDatabase("health", db => db.Script("seed", schema).Script("check", check));
            });

            // Act
            Should.Throw<OperationCanceledException>(() => builder.Build(cancellation.Token));
            var retry = DatabaseApplication.CreateBuilder();
            retry.AddSqlEngine("sql", sql =>
            {
                sql.Options.RootPath = path;
                sql.Functions.Add(SqlScalarFunction.Create<int, bool>("provision_probe", value => value > 0, SqlFunctionVolatility.Immutable));
                sql.AddDatabase("health", db => db.Script("seed", schema).Script("check", check));
            });
            await using var application = retry.Build(timeout.Token);

            // Assert
            calls.ShouldBeGreaterThan(0);
            (await application.Context.CheckAsync(timeout.Token)).Status.ShouldBe(HealthStatus.Healthy);
        }
        finally
        {
            if (Directory.Exists(path))
            {
                Directory.Delete(path, recursive: true);
            }
        }
    }
}
