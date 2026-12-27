using System;
using System.Linq;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Types;

namespace Assimalign.Cohesion.Database.Sql.Language.Tests;

public sealed class SqlUserParserTests
{
    [Fact(DisplayName = "Cohesion Test [Sql.Language] - USER forms retain names, guards and the chosen login")]
    public void Parse_Users_ShouldPreserveEachClause()
    {
        // Arrange
        var parser = new SqlQueryParser();
        SqlQueryExpression Parse(string text)
        {
            var parsed = (SqlQueryStatement)parser.Parse(text + ";");
            parsed.Diagnostics.ShouldBeEmpty();
            return parsed.SqlExpression;
        }

        // Act / Assert
        var create = Parse("create user if not exists \"Test login\" with password 'a''b' role reader")
            .ShouldBeOfType<SqlCreateUserExpression>();
        (create.Name, create.IfNotExists, create.Password, create.Role).ShouldBe(("Test login", true, "a'b", SqlUserRole.Reader));
        create.Text.ShouldBeNull();
        Parse("CREATE USER app WITH PASSWORD @Pass ROLE writer").ShouldBeOfType<SqlCreateUserExpression>()
            .PasswordParameter.ShouldBe("@Pass");
        var subject = Parse("CREATE USER a FROM EXTERNAL PROVIDER ISSUER 'a''b' SUBJECT 'App' ROLE owner")
            .ShouldBeOfType<SqlCreateUserExpression>();
        (subject.Issuer, subject.Subject, subject.Group, subject.Role).ShouldBe(("a'b", "App", (string?)null, SqlUserRole.Owner));
        Parse("CREATE USER b FROM EXTERNAL PROVIDER ISSUER 'x' GROUP 'g' ROLE writer")
            .ShouldBeOfType<SqlCreateUserExpression>().Group.ShouldBe("g");
        var alter = Parse("ALTER USER app WITH PASSWORD @pass ROLE writer").ShouldBeOfType<SqlAlterUserExpression>();
        (alter.PasswordParameter, alter.Role).ShouldBe(("@pass", (SqlUserRole?)SqlUserRole.Writer));
        Parse("ALTER USER app WITH PASSWORD 'text'").ShouldBeOfType<SqlAlterUserExpression>().Role.ShouldBeNull();
        Parse("ALTER USER app ROLE reader").ShouldBeOfType<SqlAlterUserExpression>().Password.ShouldBeNull();
        Parse("DROP USER IF EXISTS app").ShouldBeOfType<SqlDropUserExpression>().IfExists.ShouldBeTrue();
        Parse("DROP USER app").ShouldBeOfType<SqlDropUserExpression>().IfExists.ShouldBeFalse();
        var explain = Parse("EXPLAIN CREATE USER app WITH PASSWORD 'text' ROLE reader").ShouldBeOfType<SqlExplainExpression>();
        explain.Text.ShouldBeNull();
        explain.Statement.ShouldBeOfType<SqlCreateUserExpression>();
        Parse("SELECT 1").Text.ShouldBe("SELECT 1;");
    }

    [Fact(DisplayName = "Cohesion Test [Sql.Language] - USER vocabulary stays contextual")]
    public void Parse_UserWords_ShouldAllowTableAndColumnNames()
    {
        // Only the shorthand CREATE without TABLE gives USER a grammatical meaning.
        new SqlQueryParser().Parse("CREATE USER (user INT);").Diagnostics
            .ShouldContain(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error);
        foreach (string word in "user role password issuer subject external provider reader writer owner".Split(' '))
        {
            // Act / Assert
            var parser = new SqlQueryParser();
            parser.Parse($"CREATE TABLE {word} ({word} INT);").Diagnostics.ShouldBeEmpty(word);
            parser.Parse($"SELECT {word} FROM {word};").Diagnostics.ShouldBeEmpty(word);
        }
    }

    [Fact(DisplayName = "Cohesion Test [Sql.Language] - Invalid user statements point at the first wrong token")]
    public void Parse_InvalidUser_ShouldLocateFirstError()
    {
        // Arrange
        string[] invalid =
        [
            "CREATE USER ^(i INT)", "CREATE USER app WITH PASSWORD 'p'^;", "CREATE USER app WITH PASSWORD ^1 ROLE owner",
            "CREATE USER app WITH PASSWORD ^@ ROLE owner", "CREATE USER app WITH PASSWORD ^$p ROLE reader",
            "CREATE USER app FROM EXTERNAL ^ISSUER 'x' SUBJECT 'id' ROLE reader",
            "CREATE USER app FROM EXTERNAL PROVIDER ISSUER ^id GROUP 'g' ROLE reader",
            "CREATE USER app FROM EXTERNAL PROVIDER ISSUER 'x' ^ROLE writer", "ALTER USER x ^;",
            "ALTER USER x ^RENAME TO y", "ALTER USER x ROLE ^admin", "DROP USER IF ^NOT EXISTS x",
            "ALTER USER x ROLE reader ^WITH PASSWORD @p", "DROP USER x ^CASCADE",
        ];
        foreach (string form in invalid)
        {
            // Act
            var statement = new SqlQueryParser().Parse(form.Replace("^", "", StringComparison.Ordinal));

            // Assert
            var error = statement.Diagnostics.First(d => d.Severity == DiagnosticSeverity.Error);
            error.Code.ShouldBe("CS00003", form);
            error.Start.ShouldBe(form.IndexOf('^'), form);
        }
    }
}
