using System;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Connections.Tcp;
using Assimalign.Cohesion.Database.Client;
using Assimalign.Cohesion.Database.Execution;
using Assimalign.Cohesion.Database.Sql;
using Assimalign.Cohesion.Database.Sql.Client;
using Assimalign.Cohesion.Database.Sql.Schema;
using Assimalign.Cohesion.Database.Sql.Schema.Migrations;

namespace Assimalign.Cohesion.Database.Testing.Tests;

public sealed partial class DatabaseTcpSdkHostTests
{
    [Fact(DisplayName = "Cohesion Test [Database.Testing] - SDK startup refuses a destructive downgrade before accepting TCP and preserves newer data")]
    public async Task Start_OlderSqlExecutable_ShouldRefuseDestructiveChangeAndPreserveRows()
    {
        // Arrange: the actual SDK executable establishes its own exact declaration/hash.
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        string path = Path.Combine(Path.GetTempPath(), "cohesion-sdk-rollback", Guid.NewGuid().ToString("N"));
        try
        {
            await RunRollbackSampleAsync(path, refuse: false, timeout.Token);
            var newer = SqlSchema.Create("sample", db => db.Schema(schema => schema.Table("orders", table =>
            {
                table.Column("Id").BigintType().NotNull();
                table.Constraint("PK_orders").PrimaryKey("Id");
                table.Column("Item").TextType();
                table.Column("Newer").IntType();
                table.Index("IX_orders_Item").BTree("Item");
            })));
            var seed = SqlDatabaseEngine.CreateBuilder("seed");
            seed.Options.RootPath = path;
            seed.AddDatabase(newer);
            await using (var engine = await seed.BuildAsync(timeout.Token))
            {
                var database = await engine.OpenDatabaseAsync("sample", timeout.Token);
                await using var session = await database.CreateSessionAsync(timeout.Token);
                await session.ExecuteAsync("INSERT INTO orders (Id, Item, newer) VALUES (1, 'preserved', 42)", cancellationToken: timeout.Token);
            }

            // Act: Build must refuse the drop before the host starts its listener.
            await RunRollbackSampleAsync(path, refuse: true, timeout.Token);

            // Assert: the current declaration still verifies and the newer row survived.
            var verify = SqlDatabaseEngine.CreateBuilder("verify");
            verify.Options.RootPath = path;
            verify.AddDatabase("sample", database =>
            {
                database.Provisioning = SqlProvisioningMode.Verify;
                database.Schema(newer);
            });
            await using var reopened = await verify.BuildAsync(timeout.Token);
            var current = await reopened.OpenDatabaseAsync("sample", timeout.Token);
            await using var reader = await current.CreateSessionAsync(timeout.Token);
            await using var result = (DatabaseResultSet)await reader.ExecuteAsync(
                "SELECT newer FROM orders WHERE Id = 1", cancellationToken: timeout.Token);
            int count = 0;
            await foreach (var row in result.GetRowsAsync(timeout.Token)) { row.GetValue(0).ShouldBe(42); count++; }
            count.ShouldBe(1);
        }
        finally { if (Directory.Exists(path)) { Directory.Delete(path, recursive: true); } }
    }

    private static async Task RunRollbackSampleAsync(string path, bool refuse, CancellationToken token)
    {
        string directory = Path.Combine(AppContext.BaseDirectory, "SampleHost");
        string executable = Path.Combine(directory, "Assimalign.Cohesion.Database.SampleHost" + (OperatingSystem.IsWindows() ? ".exe" : string.Empty));
        File.Exists(executable).ShouldBeTrue("The packed-SDK SampleHost must be built and copied before acceptance tests.");
        var start = new ProcessStartInfo(executable)
        {
            WorkingDirectory = directory, UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
        };
        start.ArgumentList.Add("--Sample:DataPath=" + path);
        start.ArgumentList.Add("--Sample:TestHandshake=true");
        using var process = Process.Start(start) ?? throw new InvalidOperationException("Could not start the SQL SDK consumer.");
        var stderr = process.StandardError.ReadToEndAsync();
        Task<string>? output = null;
        try
        {
            if (refuse)
            {
                output = process.StandardOutput.ReadToEndAsync();
                await process.WaitForExitAsync(token);
                process.ExitCode.ShouldBe(1);
                (await output.WaitAsync(token)).ShouldNotContain("READY|");
                string reason = await stderr.WaitAsync(token);
                reason.ShouldContain("CS03105", Case.Sensitive);
                reason.ShouldContain("Newer", Case.Insensitive);
                return;
            }
            string ready = await ReadReadyAsync(process.StandardOutput, stderr, token);
            string[] fields = ready.Split('|');
            fields.Length.ShouldBe(2);
            output = process.StandardOutput.ReadToEndAsync();
            {
                int port = int.Parse(fields[1], CultureInfo.InvariantCulture);
                await using var client = SqlClient.Create(new SqlClientOptions
                {
                    Settings = DatabaseConnectionSettings.For(Uri.CreateEndpoint("cohesion-db", "127.0.0.1", port), "sample", "rollback"),
                    ConnectionFactory = new TcpConnectionFactory(),
                });
                await using var connection = await client.ConnectAsync(token);
                await connection.ExecuteAsync("INSERT INTO orders (Id, Item) VALUES (2, 'old application')", cancellationToken: token);
                (await connection.QueryAsync("SELECT Item FROM orders WHERE Id=2", cancellationToken: token))
                    .ShouldHaveSingleItem()[0].ShouldBe("old application");
            }
            await process.StandardInput.WriteLineAsync("STOP".AsMemory(), token);
            await process.StandardInput.FlushAsync(token);
            await process.WaitForExitAsync(token);
            string tail = await output.WaitAsync(token);
            process.ExitCode.ShouldBe(0, await stderr.WaitAsync(token));
            tail.ShouldContain("STOPPED", Case.Sensitive);
        }
        finally
        {
            await StopProcessAsync(process);
            _ = await stderr;
            if (output is not null) { _ = await output; }
        }
    }
}
