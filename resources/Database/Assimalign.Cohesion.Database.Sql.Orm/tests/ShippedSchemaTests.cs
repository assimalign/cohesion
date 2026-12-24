using System.Collections.Generic;
using System.Linq;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Sql.Schema;
using Assimalign.Cohesion.Database.Sql.Orm.Internal;
using static Assimalign.Cohesion.Database.Sql.Orm.Tests.SqlModelBuilderTests;

namespace Assimalign.Cohesion.Database.Sql.Orm.Tests;

/// <summary>
/// The schema that ships with a database and the model of a client are two declarations. These tests hold one against the other.
/// </summary>
public class ShippedSchemaTests
{
    [Fact(DisplayName = "Cohesion Test [Orm.Sql] - Shipped schema: Should have the names a model uses by default")]
    public void Build_WithDefaultNames_ShouldMatchSchema()
    {
        // Arrange
        SqlCompiledSchema schema = SqlSchema.Compile("Social", database =>
        {
            database.Table<SchemaRows.User>(user =>
            {
                user.PrimaryKey(u => u.Id);
                user.Column(u => u.InfoGivenName);
                user.Column(u => u.InfoSurname);
            });
            database.Table<SchemaRows.UserNotification>(notification =>
            {
                notification.PrimaryKey(n => n.Id);
                notification.Column(n => n.Message);
                notification.References<SchemaRows.User>(n => n.UserId);
            });

            // A shipped schema cannot declare a key of two columns yet, so this table has none.
            database.Table<SchemaRows.Follows>(follows =>
            {
                follows.References<SchemaRows.User>(f => f.FollowerId);
                follows.References<SchemaRows.User>(f => f.FollowedId);
                follows.Column(f => f.Since);
            });
        });

        // Act
        SqlModel model = Build(SqlModelBuilderTests.ConfigureSocial);

        // Assert
        GetColumns(model).ShouldBe(GetColumns(schema), ignoreOrder: true);
    }

    [Fact(DisplayName = "Cohesion Test [Orm.Sql] - Shipped schema: Should serve a model that is not one to one with it")]
    public void Build_WithValueObjectAndTwoClassesOnOneTable_ShouldMatchSchema()
    {
        // Arrange
        SqlCompiledSchema schema = SqlSchema.Compile("Accounts", database => database.Table<SchemaRows.Account>(account =>
        {
            account.PrimaryKey(a => a.Id);
            account.Column(a => a.FirstName);
            account.Column(a => a.LastName);
            account.Column(a => a.Biography);
        }));

        // Act
        SqlModel model = Build(SqlModelBuilderTests.ConfigureAccount);

        // Assert
        model.Entities.Select(entity => entity.Type).ShouldBe([typeof(AccountEntity), typeof(AccountProfileEntity)]);
        GetColumns(model).ShouldBe(GetColumns(schema), ignoreOrder: true);
    }

    /// <summary>
    /// Checks that an entity split across two rows uses the schema's default column names.
    /// </summary>
    [Fact(DisplayName = "Cohesion Test [Orm.Sql] - Shipped schema: Should match one class on two tables")]
    public void Build_WithOneClassOnTwoTables_ShouldMatchSchema()
    {
        SqlCompiledSchema schema = SqlSchema.Compile("Users", database =>
        {
            database.Table<SchemaRows.User>(user => user.PrimaryKey(u => u.Id));
            database.Table<SchemaRows.UserInfo>(info =>
            {
                info.PrimaryKey(i => i.UserId);
                info.References<SchemaRows.User>(i => i.UserId);
                info.Column(i => i.GivenName);
                info.Column(i => i.Surname);
            });
        });

        SqlModel model = Build(SqlSplitTableTests.ConfigureUser);

        GetColumns(model).ShouldBe(GetColumns(schema), ignoreOrder: true);
    }

    private static IEnumerable<string> GetColumns(SqlModel model)
        => model.Tables.SelectMany(table => table.Values.Select(column => column.Name)
            .Concat(table.ForeignKeys.Select(key => key.Column))
            .Concat(table.Key)
            .Select(name => $"{table.Name}.{name}")).Distinct();

    private static IEnumerable<string> GetColumns(SqlCompiledSchema schema)
        => schema.Tables.SelectMany(table => table.Columns.Select(column => $"{table.Name}.{column.Name}"));
}
