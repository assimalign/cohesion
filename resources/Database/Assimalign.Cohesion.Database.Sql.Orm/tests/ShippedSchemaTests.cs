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
        SqlCompiledSchema schema = SqlSchema.Compile("Social", db => db.Schema(database =>
        {
            database.Table("User", user =>
            {
                user.Column("Id").BigintType().NotNull();
                user.Constraint("PK_User").PrimaryKey("Id");
                user.Column("InfoGivenName").TextType();
                user.Column("InfoSurname").TextType();
            });
            database.Table("UserNotification", notification =>
            {
                notification.Column("Id").BigintType().NotNull();
                notification.Constraint("PK_UserNotification").PrimaryKey("Id");
                notification.Column("Message").TextType();
                notification.Column("UserId").BigintType().NotNull();
                notification.Constraint("FK_UserNotification_User_UserId").ForeignKey("UserId").References("User", "Id");
            });

            database.Table("Follows", follows =>
            {
                follows.Constraint("PK_Follows").PrimaryKey("FollowerId", "FollowedId");
                follows.Column("FollowerId").BigintType().NotNull();
                follows.Constraint("FK_Follows_User_FollowerId").ForeignKey("FollowerId").References("User", "Id");
                follows.Column("FollowedId").BigintType().NotNull();
                follows.Constraint("FK_Follows_User_FollowedId").ForeignKey("FollowedId").References("User", "Id");
                follows.Column("Since").TimestampType().NotNull();
            });
        }));

        // Act
        SqlModel model = Build(SqlModelBuilderTests.ConfigureSocial);

        // Assert
        GetColumns(model).ShouldBe(GetColumns(schema), ignoreOrder: true);
    }

    [Fact(DisplayName = "Cohesion Test [Orm.Sql] - Shipped schema: Should serve a model that is not one to one with it")]
    public void Build_WithValueObjectAndTwoClassesOnOneTable_ShouldMatchSchema()
    {
        // Arrange
        SqlCompiledSchema schema = SqlSchema.Compile("Accounts", db => db.Schema(database => database.Table("Account", account =>
        {
            account.Column("Id").BigintType().NotNull();
            account.Constraint("PK_Account").PrimaryKey("Id");
            account.Column("FirstName").TextType();
            account.Column("LastName").TextType();
            account.Column("Biography").TextType();
        })));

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
        SqlCompiledSchema schema = SqlSchema.Compile("Users", db => db.Schema(database =>
        {
            database.Table("User", user => { user.Column("Id").BigintType().NotNull(); user.Constraint("PK_User").PrimaryKey("Id"); });
            database.Table("UserInfo", info =>
            {
                info.Column("UserId").BigintType().NotNull();
                info.Constraint("PK_UserInfo").PrimaryKey("UserId");
                info.Constraint("FK_UserInfo_User_UserId").ForeignKey("UserId").References("User", "Id");
                info.Column("GivenName").TextType();
                info.Column("Surname").TextType();
            });
        }));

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
