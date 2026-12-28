using System;
using System.Globalization;
using System.Net.Sockets;
using System.Threading;

using Assimalign.Cohesion.Database;
using Assimalign.Cohesion.Database.Hosting;
using Assimalign.Cohesion.Database.Sql;
using Assimalign.Cohesion.Database.Sql.Schema.Migrations;

const int maxAttempts = 5;
using var lifetime = new CancellationTokenSource(TimeSpan.FromSeconds(90));
for (int attempt = 1; ; attempt++)
{
    DatabaseApplicationBuilder builder = DatabaseApplication.CreateBuilder(args);

    // An opt-in test handshake retains the ordinary SDK entry point and declaration.
    bool handshake = builder.Configuration["Sample:TestHandshake"] == "true";
    int port = handshake ? Random.Shared.Next(20000, 32000) : 5740;

    builder.AddSqlEngine("sample-sql", sql =>
    {
        sql.Options.RootPath = builder.Configuration["Sample:DataPath"] ?? "data";
        sql.AddServer(server => server.Listen(Uri.CreateEndpoint("cohesion-db", "127.0.0.1", port)));

        // The engine's build provisions the database before application Build returns; the SDK reads
        // this declaration to emit obj/.../cohesion/database/sample.schema.json at build time.
        sql.AddDatabase("sample", database => database.Schema(schema =>
        {
            schema.Table("orders", table =>
            {
                table.Column("Id").BigintType().NotNull();
                table.Constraint("PK_orders").PrimaryKey("Id");
                table.Column("Item").TextType();
                table.Index("IX_orders_Item").BTree("Item");
            });
        }));
    });

    DatabaseApplication application;
    try { application = builder.Build(); }
    catch (Assimalign.Cohesion.Database.Sql.Schema.SqlSchemaMigrationException refusal) when (handshake)
    {
        Console.Error.WriteLine($"{refusal.Diagnostics[0].Code} {refusal.Message}");
        return 1;
    }
    await using var lifetimeScope = application;
    if (!handshake) { await application.RunAsync(); break; }

    IDatabaseApplication host = application;
    try
    {
        await host.StartAsync(lifetime.Token);
    }
    // A Windows-reserved port reports AccessDenied; treat it as occupied, as the earlier reservation did.
    catch (SocketException failure) when (failure.SocketErrorCode is SocketError.AddressAlreadyInUse or SocketError.AccessDenied)
    {
        if (attempt >= maxAttempts)
        {
            throw new InvalidOperationException(
                $"The SQL fixture could not bind after {maxAttempts} attempts. Last port was {port}.", failure);
        }
        continue;
    }

    try
    {
        Console.WriteLine("READY|" + port.ToString(CultureInfo.InvariantCulture));
        await Console.Out.FlushAsync(lifetime.Token);
        if (await Console.In.ReadLineAsync(lifetime.Token) != "STOP")
        { throw new InvalidOperationException("The SQL SDK fixture expected STOP."); }
    }
    finally
    {
        using var shutdown = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await host.StopAsync(shutdown.Token);
    }
    Console.WriteLine("STOPPED");
    break;
}
return 0;

/// <summary>
/// Exposes the compiler-generated top-level entry point to in-process test factories.
/// </summary>
public partial class Program;
