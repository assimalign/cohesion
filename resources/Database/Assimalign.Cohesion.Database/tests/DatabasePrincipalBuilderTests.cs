using System;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Security;

namespace Assimalign.Cohesion.Database.Tests;

/// <summary>
/// The declaration of one principal: its name, its role and exactly one outside origin.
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

    [Theory(DisplayName = "Cohesion Test [Database] - Principal declaration: it starts with a name, a role and no origin")]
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

    [Theory(DisplayName = "Cohesion Test [Database] - Principal declaration: a second origin is refused and the first one stays")]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void FromExternal_SecondOrigin_ShouldKeepFirst(bool firstIsGroup, bool secondIsGroup)
    {
        // Arrange
        var principal = new DatabasePrincipalBuilder("ada", DatabaseRole.Reader);
        Choose(firstIsGroup, "first");

        // Act
        var failure = Should.Throw<InvalidOperationException>(() => Choose(secondIsGroup, "second"));

        // Assert
        failure.Message.ShouldBe("Principal 'ada' already has an origin. A principal has exactly one.");
        principal.Issuer.ShouldBe("https://first.example");
        (principal.Subject, principal.Group).ShouldBe(firstIsGroup ? (null, "first") : ("first", null));

        void Choose(bool isGroup, string value)
        {
            string from = $"https://{value}.example";
            _ = isGroup ? principal.FromExternalGroup(from, value) : principal.FromExternal(from, value);
        }
    }
}
