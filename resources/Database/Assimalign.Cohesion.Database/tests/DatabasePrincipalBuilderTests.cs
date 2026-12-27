using System;
using System.Diagnostics;
using System.Linq;
using System.Reflection;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Security;

namespace Assimalign.Cohesion.Database.Tests;

/// <summary>
/// The declaration of one principal: its name, its role and exactly one outside origin or a password.
/// </summary>
public sealed class DatabasePrincipalBuilderTests
{
    private const string issuer = "https://id.example";

    /// <summary>
    /// Gets origin texts that cannot be stored or compared.
    /// </summary>
    public static TheoryData<string?> InvalidTexts => new()
    {
        null,
        "",
        " \t",
        new string('a', 1025),
        "ada\uD800",
        "\uDC00ada",
    };

    /// <summary>
    /// Gets the shortest and the longest passwords, and characters that other rules often refuse.
    /// </summary>
    public static TheoryData<string> Passwords => new()
    {
        new string('a', 15),
        new string('a', 1024),
        new string(' ', 15),
        "\0 a\tb\r\nc \u0301 the end",
        string.Concat(Enumerable.Repeat("😀", 15)),
        string.Concat(Enumerable.Repeat("😀", 1024)),
    };

    /// <summary>
    /// Gets passwords of a wrong length, counted in characters, and invalid UTF-16.
    /// </summary>
    public static TheoryData<string> InvalidPasswords => new()
    {
        "",
        new string('a', 14),
        new string('a', 1025),
        string.Concat(Enumerable.Repeat("😀", 14)),
        string.Concat(Enumerable.Repeat("😀", 1025)),
        new string('a', 20) + "\uD83D",
        "\uDE00" + new string('a', 20),
        new string('a', 20) + "\uDE00\uD83D",
    };

    [Theory(DisplayName = "Cohesion Test [Database] - Principal declaration: it starts with a name, a role, no origin and no password")]
    [InlineData(DatabaseRole.Reader)]
    [InlineData(DatabaseRole.Writer)]
    [InlineData(DatabaseRole.Owner)]
    public void Constructor_NameAndRole_ShouldKeepBoth(DatabaseRole role)
    {
        // Act
        var principal = new DatabasePrincipalBuilder("CI-Deploy", role);

        // Assert
        principal.Name.Value.ShouldBe("CI-Deploy");
        principal.Role.ShouldBe(role);
        principal.Issuer.ShouldBeNull();
        principal.Subject.ShouldBeNull();
        principal.Group.ShouldBeNull();
        principal.Password.ShouldBeNull();
    }

    [Fact(DisplayName = "Cohesion Test [Database] - Principal declaration: the default name is refused")]
    public void Constructor_DefaultName_ShouldRefuse()
    {
        // Act
        var failure = Should.Throw<ArgumentException>(() => new DatabasePrincipalBuilder(default, DatabaseRole.Reader));

        // Assert
        failure.ParamName.ShouldBe("name");
        failure.Message.ShouldStartWith("A principal name has at most 128 characters", Case.Sensitive);
    }

    [Theory(DisplayName = "Cohesion Test [Database] - Principal declaration: a role without rights and an undefined role are refused")]
    [InlineData(DatabaseRole.None)]
    [InlineData((DatabaseRole)4)]
    [InlineData((DatabaseRole)(-1))]
    public void Constructor_NoRole_ShouldRefuse(DatabaseRole role)
    {
        // Act
        var failure = Should.Throw<ArgumentOutOfRangeException>(() => new DatabasePrincipalBuilder("ada", role));

        // Assert
        failure.ParamName.ShouldBe("role");
    }

    [Fact(DisplayName = "Cohesion Test [Database] - Principal declaration: a subject is kept exactly as written")]
    public void FromExternal_IssuerAndSubject_ShouldKeepBoth()
    {
        // Arrange
        var principal = new DatabasePrincipalBuilder("ada", DatabaseRole.Writer);

        // Act
        var returned = principal.FromExternal("HTTPS://ID.example ", " Ada");

        // Assert
        returned.ShouldBeSameAs(principal);
        principal.Issuer.ShouldBe("HTTPS://ID.example ");
        principal.Subject.ShouldBe(" Ada");
        principal.Group.ShouldBeNull();
    }

    [Fact(DisplayName = "Cohesion Test [Database] - Principal declaration: a group is kept exactly as written")]
    public void FromExternalGroup_IssuerAndGroup_ShouldKeepBoth()
    {
        // Arrange
        var principal = new DatabasePrincipalBuilder("analysts", DatabaseRole.Reader);

        // Act
        var returned = principal.FromExternalGroup(issuer, "Data-Analysts");

        // Assert
        returned.ShouldBeSameAs(principal);
        principal.Issuer.ShouldBe(issuer);
        principal.Group.ShouldBe("Data-Analysts");
        principal.Subject.ShouldBeNull();
    }

    [Fact(DisplayName = "Cohesion Test [Database] - Principal declaration: 1,024 characters are the longest issuer, subject and group")]
    public void FromExternal_LongestTexts_ShouldAccept()
    {
        // Arrange
        string text = new('a', 1024);

        // Act
        var subject = new DatabasePrincipalBuilder("ada", DatabaseRole.Reader).FromExternal(text, text);
        var group = new DatabasePrincipalBuilder("analysts", DatabaseRole.Reader).FromExternalGroup(text, text);

        // Assert
        (subject.Issuer, subject.Subject).ShouldBe((text, text));
        (group.Issuer, group.Group).ShouldBe((text, text));
    }

    [Theory(DisplayName = "Cohesion Test [Database] - Principal declaration: blank, too long and invalid UTF-16 origins are refused and leave no origin")]
    [MemberData(nameof(InvalidTexts), DisableDiscoveryEnumeration = true)]
    public void FromExternal_InvalidText_ShouldRefuseAndKeepNoOrigin(string? text)
    {
        // Arrange
        var principal = new DatabasePrincipalBuilder("ada", DatabaseRole.Reader);

        // Act
        var subjectIssuer = Should.Throw<ArgumentException>(() => principal.FromExternal(text!, "ada"));
        var subject = Should.Throw<ArgumentException>(() => principal.FromExternal(issuer, text!));
        var groupIssuer = Should.Throw<ArgumentException>(() => principal.FromExternalGroup(text!, "analysts"));
        var group = Should.Throw<ArgumentException>(() => principal.FromExternalGroup(issuer, text!));

        // Assert
        subjectIssuer.ParamName.ShouldBe("issuer");
        subject.ParamName.ShouldBe("subject");
        groupIssuer.ParamName.ShouldBe("issuer");
        group.ParamName.ShouldBe("group");
        (principal.Issuer, principal.Subject, principal.Group).ShouldBe((null, null, null));
    }

    [Fact(DisplayName = "Cohesion Test [Database] - Principal declaration: a refused text names the principal and the limit")]
    public void FromExternal_TooLongSubject_ShouldNamePrincipal()
    {
        // Arrange
        var principal = new DatabasePrincipalBuilder("ada", DatabaseRole.Reader);

        // Act
        var failure = Should.Throw<ArgumentException>(() => principal.FromExternal(issuer, new string('a', 1025)));

        // Assert
        failure.Message.ShouldStartWith("The subject of principal 'ada' must be valid UTF-16 with at most", Case.Sensitive);
    }

    [Theory(DisplayName = "Cohesion Test [Database] - Principal declaration: a password is kept exactly as written")]
    [MemberData(nameof(Passwords), DisableDiscoveryEnumeration = true)]
    public void FromPassword_AllowedText_ShouldKeepIt(string password)
    {
        // Arrange
        var principal = new DatabasePrincipalBuilder("ada", DatabaseRole.Owner);

        // Act
        var returned = principal.FromPassword(password);

        // Assert
        returned.ShouldBeSameAs(principal);
        principal.Password.ShouldBe(password);
        (principal.Issuer, principal.Subject, principal.Group).ShouldBe((null, null, null));
    }

    [Theory(DisplayName = "Cohesion Test [Database] - Principal declaration: a password of a wrong length or with invalid UTF-16 is refused without showing it")]
    [MemberData(nameof(InvalidPasswords), DisableDiscoveryEnumeration = true)]
    public void FromPassword_InvalidText_ShouldRefuseAndKeepNone(string password)
    {
        // Arrange
        var principal = new DatabasePrincipalBuilder("ada", DatabaseRole.Owner);

        // Act
        var failure = Should.Throw<ArgumentException>(() => principal.FromPassword(password));

        // Assert
        failure.ParamName.ShouldBe("password");
        failure.Message.ShouldBe("The password of principal 'ada' must be valid UTF-16 with 15 to 1024 characters. (Parameter 'password')");
        principal.Password.ShouldBeNull();
        principal.FromPassword("another password").Password.ShouldBe("another password");
    }

    [Fact(DisplayName = "Cohesion Test [Database] - Principal declaration: a null password is refused")]
    public void FromPassword_Null_ShouldRefuse()
    {
        // Arrange
        var principal = new DatabasePrincipalBuilder("ada", DatabaseRole.Owner);

        // Act
        var failure = Should.Throw<ArgumentNullException>(() => principal.FromPassword(null!));

        // Assert
        failure.ParamName.ShouldBe("password");
        principal.Password.ShouldBeNull();
    }

    [Fact(DisplayName = "Cohesion Test [Database] - Principal declaration: a debugger does not show the password")]
    public void Password_Debugger_ShouldHideIt()
    {
        // Act
        var password = typeof(DatabasePrincipalBuilder).GetProperty(nameof(DatabasePrincipalBuilder.Password))!;

        // Assert
        password.GetCustomAttribute<DebuggerBrowsableAttribute>()!.State.ShouldBe(DebuggerBrowsableState.Never);
        typeof(DatabasePrincipalBuilder).GetCustomAttribute<DebuggerDisplayAttribute>()!.Value.ShouldNotContain("Password");
    }

    [Theory(DisplayName = "Cohesion Test [Database] - Principal declaration: a second origin or password is refused and the first one stays")]
    [InlineData("subject", "subject")]
    [InlineData("subject", "group")]
    [InlineData("subject", "password")]
    [InlineData("group", "subject")]
    [InlineData("group", "group")]
    [InlineData("group", "password")]
    [InlineData("password", "subject")]
    [InlineData("password", "group")]
    [InlineData("password", "password")]
    public void FromExternal_SecondChoice_ShouldKeepFirst(string first, string second)
    {
        // Arrange
        var principal = new DatabasePrincipalBuilder("ada", DatabaseRole.Reader);
        Choose(first, "first");

        // Act
        var failure = Should.Throw<InvalidOperationException>(() => Choose(second, "second"));

        // Assert
        failure.Message.ShouldBe("Principal 'ada' already has an origin or a password. A principal has exactly one of them.");
        (principal.Issuer, principal.Subject, principal.Group, principal.Password).ShouldBe(first switch
        {
            "subject" => ("https://first.example", "first", null, null),
            "group" => ("https://first.example", null, "first", null),
            _ => (null, null, null, "the first password"),
        });

        void Choose(string kind, string value)
        {
            string from = $"https://{value}.example";
            _ = kind switch
            {
                "subject" => principal.FromExternal(from, value),
                "group" => principal.FromExternalGroup(from, value),
                _ => principal.FromPassword($"the {value} password"),
            };
        }
    }
}
