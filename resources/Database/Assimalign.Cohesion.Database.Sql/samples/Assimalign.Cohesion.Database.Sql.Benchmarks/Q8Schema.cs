using Assimalign.Cohesion.Database.Sql.Schema;
using Assimalign.Cohesion.Database.Sql.Schema.Migrations;

namespace Assimalign.Cohesion.Database.Sql.Benchmarks;

/// <summary>
/// Q8's schema: 50 tables, each with a key, three more columns, an index and, from the second on, a
/// reference to the table before it, declared on an engine builder over a file-backed root. With <c>checks</c>, every table also declares a CHECK over the
/// registered function <c>has_text</c> (Q8C, E2 only).
/// </summary>
internal static class Q8Schema
{
    /// <summary>The number of tables.</summary>
    internal const int Tables = 50;

    /// <summary>Creates a builder that declares the schema's database over a root.</summary>
    /// <param name="root">The engine's root path.</param>
    /// <param name="checks">Whether every table declares a CHECK over a registered function.</param>
    /// <returns>The builder.</returns>
    internal static SqlDatabaseEngineBuilder CreateBuilder(string root, bool checks)
    {
        var builder = SqlDatabaseEngine.CreateBuilder("sql-benchmark-q8");
        builder.Options.RootPath = root;
#if !SQL_BENCHMARK_BASELINE
        if (checks)
        {
            builder.Functions.Add(SqlScalarFunction.Create("has_text", static (string text) => text.Length > 0, SqlFunctionVolatility.Immutable));
        }
#endif
        builder.AddDatabase(CreateSchema(checks));
        return builder;
    }

    internal static SqlSchema CreateSchema(bool checks)
        => SqlSchema.Create("q8", database => database.Schema(schema =>
        {
            for (int index = 0; index < Tables; index++)
            {
                string name = $"t{index:D2}";
                schema.Table(name, table =>
                {
                    table.Column("Id").BigintType().NotNull();
                    table.Column("Name").TextType();
                    table.Column("Value").BigintType().NotNull();
                    table.Column("ParentId").BigintType().NotNull();
                    table.Constraint($"PK_{name}").PrimaryKey("Id");
                    table.Index($"IX_{name}_Name").BTree("Name");
                    if (index > 0)
                    {
                        string parent = $"t{index - 1:D2}";
                        table.Constraint($"FK_{name}_{parent}_ParentId").ForeignKey("ParentId").References(parent, "Id");
                    }
#if !SQL_BENCHMARK_BASELINE
                    if (checks)
                    {
                        table.Constraint($"ck_{name}").Check("has_text(Name) AND Value >= 0");
                    }
#endif
                });
            }
        }));
}
