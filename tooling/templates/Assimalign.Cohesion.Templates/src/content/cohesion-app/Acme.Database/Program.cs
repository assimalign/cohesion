using System;
using System.IO;

using Assimalign.Cohesion.Database;
using Assimalign.Cohesion.Database.Hosting;
using Assimalign.Cohesion.Database.Sql;
using Assimalign.Cohesion.Database.Sql.Schema.Migrations;
using Assimalign.Cohesion.Hosting;

DatabaseApplicationBuilder builder = DatabaseApplication.CreateBuilder(args);

// The SQL engine, named once. Its callback runs while the application is built, so configuration
// (appconfig.json, environment variables, --Database:DataPath=... or --Database:Endpoint=...
// arguments) has its final values here. Acme.Api reads the same endpoint from its own configuration.
builder.AddSqlEngine("acme-sql", sql =>
{
    sql.Options.RootPath = builder.Configuration["Database:DataPath"] ?? Path.Combine(AppContext.BaseDirectory, "data");
    sql.AddServer(server => server.Listen(new Uri(builder.Configuration["Database:Endpoint"] ?? "cohesion-db://localhost:5740")));

    // The engine's build creates the database when it does not exist and applies this schema
    // before the server accepts its first connection. The unnamed schema is dbo.
    sql.AddDatabase("customers", database => database.Schema(schema =>
    {
        schema.Table("Customers", table =>
        {
            table.Column("Id").BigintType().NotNull();
            table.Column("Name").TextType();
            table.Column("Email").TextType();
            table.Constraint("PK_Customers").PrimaryKey("Id");
            table.Index("IX_Customers_Email").BTree("Email");
        });
    }));
});

await using DatabaseApplication application = builder.Build();
await application.RunAsync();
