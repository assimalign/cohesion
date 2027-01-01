using System;
using System.Diagnostics;
using System.Net;
using System.Reflection;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Client.Internal;
using Assimalign.Cohesion.Database.Protocol;
using Assimalign.Cohesion.Database.Tests;

namespace Assimalign.Cohesion.Database.Client.Tests;

/// <summary>
/// Tests for the <c>key=value;</c> connection-string surface.
/// </summary>
public class DatabaseConnectionSettingsTests
{
    /// <summary>
    /// Gets passwords that have no bytes: an attribute cannot hold a half surrogate pair.
    /// </summary>
    public static TheoryData<string> InvalidPasswords => new() { "", "a\uD83D", "\uDE00a", "\uFFFD\uDE00\uD83D" };

    [Theory(DisplayName = "Cohesion Test [Database.Client] - Settings factories validate supplied database names")]
    [MemberData(nameof(DatabaseNameCases.Names), MemberType = typeof(DatabaseNameCases))]
    public void Settings_DatabaseNameContract_ShouldMatchEngine(string name, string? reason)
    {
        // Arrange
        var endpoint = new Uri("tcp://database.internal:5740");

        // Act
        var typed = Record.Exception(() => DatabaseConnectionSettings.For(endpoint, name));
        var parsed = Record.Exception(() => DatabaseConnectionSettings.Parse($"Database={name}"));

        // Assert
        if (reason is null)
        {
            typed.ShouldBeNull();
            parsed.ShouldBeNull();
            return;
        }
        string message = $"{DatabaseNameCases.Rule} {reason}";
        typed.ShouldBeOfType<ArgumentException>().Message.ShouldStartWith(message, Case.Sensitive);
        if (name.Trim() != name && name.Trim().Length != 0) { parsed.ShouldBeNull(); }
        else
        {
            string expected = name.Trim().Length == 0 ? $"{DatabaseNameCases.Rule} The name is empty." : message;
            parsed.ShouldBeOfType<DatabaseSettingsException>().Message.ShouldBe(expected);
        }
    }

    [Theory(DisplayName = "Cohesion Test [Database.Client] - Database connection string values trim surrounding space")]
    [InlineData("Endpoint=db.internal:5740;Database=app\n")]
    [InlineData("Database = app;Endpoint=h")]
    [InlineData("Database=app ;Endpoint=h")]
    public void Parse_PaddedDatabase_ShouldTrimBeforeChecking(string text)
        => DatabaseConnectionSettings.Parse(text).Database.ShouldBe("app");

    [Fact(DisplayName = "Cohesion Test [Database.Client] - Settings: resource endpoints create typed connection settings")]
    public void For_ResourceEndpoint_ShouldPopulateSettings()
    {
        // Act
        var settings = DatabaseConnectionSettings.For(
            new Uri("tcp://database.internal:5740"),
            database: "orders",
            principal: "orders-api");

        // Assert
        settings.Database.ShouldBe("orders");
        settings.Principal.ShouldBe("orders-api");

        var endpoint = settings.EndPoint.ShouldBeOfType<DnsEndPoint>();
        endpoint.Host.ShouldBe("database.internal");
        endpoint.Port.ShouldBe(5740);
    }

    [Fact(DisplayName = "Cohesion Test [Database.Client] - Settings: resource IP literals create socket-ready DNS endpoints")]
    public void For_ResourceIpEndpoint_ShouldUseUnbracketedSocketHost()
    {
        // Act
        var settings = DatabaseConnectionSettings.For(
            new Uri("cohesion-db://127.0.0.1:5740"));

        // Assert
        var endpoint = settings.EndPoint.ShouldBeOfType<DnsEndPoint>();
        endpoint.Host.ShouldBe("127.0.0.1");
        endpoint.Port.ShouldBe(5740);
    }

    [Fact(DisplayName = "Cohesion Test [Database.Client] - Settings: IPv6 resource endpoints use an unbracketed socket host")]
    public void For_Ipv6ResourceEndpoint_ShouldUseUnbracketedSocketHost()
    {
        // Act
        var settings = DatabaseConnectionSettings.For(
            new Uri("tcp://[::1]:5740"));

        // Assert
        var endpoint = settings.EndPoint.ShouldBeOfType<DnsEndPoint>();
        endpoint.Host.ShouldBe("::1");
        endpoint.Port.ShouldBe(5740);
    }

    [Fact(DisplayName = "Cohesion Test [Database.Client] - Settings: IDN resource endpoints use an ASCII-compatible socket host")]
    public void For_IdnResourceEndpoint_ShouldUseAsciiCompatibleSocketHost()
    {
        // Act
        var settings = DatabaseConnectionSettings.For(
            new Uri("tcp://münich.example:5740"));

        // Assert
        var endpoint = settings.EndPoint.ShouldBeOfType<DnsEndPoint>();
        endpoint.Host.ShouldBe("xn--mnich-kva.example");
        endpoint.Port.ShouldBe(5740);
    }

    [Fact(DisplayName = "Cohesion Test [Database.Client] - Settings: a null resource endpoint is rejected")]
    public void For_NullResourceEndpoint_ShouldRejectAddress()
    {
        // Act
        Action action = () => DatabaseConnectionSettings.For(null!);

        // Assert
        Should.Throw<ArgumentNullException>(action).ParamName.ShouldBe("endpoint");
    }

    [Fact(DisplayName = "Cohesion Test [Database.Client] - Settings: connection strings parse database, principal, endpoint, and pool size")]
    public void Parse_FullConnectionString_ShouldPopulateSettings()
    {
        // Act
        var settings = DatabaseConnectionSettings.Parse("Database=app;Principal=chase;Endpoint=db.example.test:9042;MaxPoolSize=3");

        // Assert
        settings.Database.ShouldBe("app");
        settings.Principal.ShouldBe("chase");
        settings.MaxPoolSize.ShouldBe(3);

        var endpoint = settings.EndPoint.ShouldBeOfType<DnsEndPoint>();
        endpoint.Host.ShouldBe("db.example.test");
        endpoint.Port.ShouldBe(9042);
    }

    [Fact(DisplayName = "Cohesion Test [Database.Client] - Settings: endpoints without a port take the default port")]
    public void Parse_EndpointWithoutPort_ShouldUseDefaultPort()
    {
        // Act
        var settings = DatabaseConnectionSettings.Parse("Database=app;Endpoint=localhost");

        // Assert
        var endpoint = settings.EndPoint.ShouldBeOfType<DnsEndPoint>();
        endpoint.Host.ShouldBe("localhost");
        endpoint.Port.ShouldBe(DatabaseConnectionSettings.DefaultPort);
        settings.Principal.ShouldBe("anonymous"); // default identity
        settings.MaxPoolSize.ShouldBe(DatabaseConnectionSettings.DefaultMaxPoolSize);
    }

    [Theory(DisplayName = "Cohesion Test [Database.Client] - Settings: a password in quotes may have any character")]
    [InlineData("Password=secret", "secret")]
    [InlineData("password = secret words ", "secret words")]
    [InlineData("PASSWORD=a=b", "a=b")]
    [InlineData("Password=it's", "it's")]
    [InlineData("Password='a;b'", "a;b")]
    [InlineData("Password=\"a;b=c\"", "a;b=c")]
    [InlineData("Password='it''s'", "it's")]
    [InlineData("Password=\"say \"\"hi\"\"\"", "say \"hi\"")]
    [InlineData("Password='say \"hi\"'", "say \"hi\"")]
    [InlineData("Password=''''", "'")]
    [InlineData("Password = ' a ' ", " a ")]
    public void Parse_Password_ShouldKeepIt(string part, string expected)
    {
        // Act
        var first = DatabaseConnectionSettings.Parse($"{part};Database=app;Endpoint=h");
        var last = DatabaseConnectionSettings.Parse($"Database=app;Endpoint=h;{part}");

        // Assert
        (first.Password, first.Database).ShouldBe((expected, "app"));
        (last.Password, last.Database).ShouldBe((expected, "app"));
    }

    [Fact(DisplayName = "Cohesion Test [Database.Client] - Settings: every value may be in quotes")]
    public void Parse_QuotedValues_ShouldReadThem()
    {
        // Act
        var settings = DatabaseConnectionSettings.Parse("""Database='app';;Principal="o'neil; dba";Endpoint='h:9042';MaxPoolSize="3";""");

        // Assert
        settings.Database.ShouldBe("app");
        settings.Principal.ShouldBe("o'neil; dba");
        settings.Password.ShouldBeNull();
        settings.EndPoint.ShouldBe(new DnsEndPoint("h", 9042));
        settings.MaxPoolSize.ShouldBe(3);
    }

    [Theory(DisplayName = "Cohesion Test [Database.Client] - Settings: an error never shows what could be a part of a password")]
    [InlineData("Database=app;Password", 2)]
    [InlineData("Database=app;Password=", 2)]
    [InlineData("Database=app;Password=''", 2)]
    [InlineData("Password='a;Database=app", 1)]
    [InlineData("Password='a'b;Database=app", 1)]
    [InlineData("Password=a;b;Database=app", 2)]
    [InlineData("Password=a;=b;Database=app", 2)]
    [InlineData("Password=a;b=c;Database=app", 2, "Part 2 of the connection string has an unknown key. Put a password with a semicolon in quotes.")]
    [InlineData("Passwort=a;Database=app", 1, "Unknown connection string key 'Passwort'.")]
    public void Parse_MalformedPassword_ShouldNotShowIt(string text, int part, string? message = null)
    {
        // Act
        var failure = Should.Throw<DatabaseClientException>(() => DatabaseConnectionSettings.Parse(text));

        // Assert
        failure.Code.ShouldBe(ProtocolErrorCode.Internal);
        failure.InnerException.ShouldBeNull();
        failure.Message.ShouldBe(message
            ?? $"Part {part} of the connection string is malformed. Expected key=value, with a value in quotes when it has a semicolon.");
    }

    [Theory(DisplayName = "Cohesion Test [Database.Client] - Settings: a password without characters or with invalid UTF-16 is refused and the last one stays")]
    [MemberData(nameof(InvalidPasswords), DisableDiscoveryEnumeration = true)]
    public void Password_InvalidText_ShouldKeepTheLastOne(string password)
    {
        // Arrange
        var settings = new DatabaseConnectionSettings { Password = "secret" };

        // Act
        var assigned = Should.Throw<ArgumentException>(() => settings.Password = password);
        var parsed = Should.Throw<DatabaseClientException>(() => DatabaseConnectionSettings.Parse($"Password={password}"));

        // Assert
        assigned.Message.ShouldBe("The password must be valid UTF-16 and not empty. (Parameter 'value')");
        parsed.Message.ShouldBe(password.Length == 0
            ? "Part 1 of the connection string is malformed. Expected key=value, with a value in quotes when it has a semicolon."
            : "The password must be valid UTF-16 and not empty.");
        settings.Password.ShouldBe("secret");
    }

    [Fact(DisplayName = "Cohesion Test [Database.Client] - Settings: a password may have any character of Unicode, and null removes it")]
    public void Password_AnyText_ShouldKeepIt()
    {
        // Arrange
        const string text = "\0 \r\n;'\"\uFFFD\uD83D\uDE00";
        var settings = new DatabaseConnectionSettings();

        // Act and assert
        settings.Password.ShouldBeNull();
        settings.Password = text;
        settings.Password.ShouldBe(text);
        settings.Password = null;
        settings.Password.ShouldBeNull();
    }

    [Fact(DisplayName = "Cohesion Test [Database.Client] - Settings: a debugger does not show the password")]
    public void Password_Debugger_ShouldHideIt()
        => typeof(DatabaseConnectionSettings).GetProperty(nameof(DatabaseConnectionSettings.Password))!
            .GetCustomAttribute<DebuggerBrowsableAttribute>()!.State.ShouldBe(DebuggerBrowsableState.Never);

    [Fact(DisplayName = "Cohesion Test [Database.Client] - Settings: unknown keys and malformed pairs fail loudly")]
    public void Parse_UnknownKeyOrMalformedPair_ShouldThrow()
    {
        // Act / Assert
        Should.Throw<DatabaseClientException>(() => DatabaseConnectionSettings.Parse("Database=app;Driver=tcp"))
            .Message.ShouldContain("Driver");

        Should.Throw<DatabaseClientException>(() => DatabaseConnectionSettings.Parse("Database"));

        Should.Throw<DatabaseClientException>(() => DatabaseConnectionSettings.Parse("Database=app;MaxPoolSize=zero"))
            .Code.ShouldBe(ProtocolErrorCode.Internal);
    }
}
