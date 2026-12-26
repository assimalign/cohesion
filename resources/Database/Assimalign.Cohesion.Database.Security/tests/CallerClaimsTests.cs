using System.Linq;
using System.Security.Claims;
using System.Security.Principal;

using Shouldly;
using Xunit;

namespace Assimalign.Cohesion.Database.Security.Tests;

/// <summary>
/// Tests for the claims of a caller that name it and its groups.
/// </summary>
public sealed class CallerClaimsTests
{
    [Fact(DisplayName = "Cohesion Test [Database.Security] - Caller claims: the subject is the claim of a token, or else the claim of the runtime")]
    public void FindSubject_BothClaims_ShouldPreferTheTokenClaim()
    {
        // Arrange
        var runtime = new Claim(ClaimTypes.NameIdentifier, "S-1-5-21", null, "AD AUTHORITY");
        var token = new Claim("sub", "svc-deploy", null, "https://id.example");

        // Act
        var both = CallerClaims.FindSubject(Caller(runtime, token));
        var one = CallerClaims.FindSubject(Caller(new Claim(ClaimTypes.Name, "deploy"), runtime));
        var none = CallerClaims.FindSubject(Caller(new Claim(ClaimTypes.Name, "deploy")));

        // Assert: a claim added to an identity is a copy.
        both.ShouldNotBeNull().Value.ShouldBe("svc-deploy");
        both.Issuer.ShouldBe("https://id.example");
        one.ShouldNotBeNull().Value.ShouldBe("S-1-5-21");
        one.Issuer.ShouldBe("AD AUTHORITY");
        none.ShouldBeNull();
    }

    [Fact(DisplayName = "Cohesion Test [Database.Security] - Caller claims: the groups are the claims of a token and those of the runtime")]
    public void FindGroups_BothClaims_ShouldFindAll()
    {
        // Arrange
        var caller = Caller(new Claim("groups", "a"), new Claim(ClaimTypes.Role, "b"), new Claim(ClaimTypes.GroupSid, "c"),
            new Claim("Groups", "d"), new Claim("group", "e"), new Claim(ClaimTypes.GroupSid.ToUpperInvariant(), "f"));

        // Act
        var groups = CallerClaims.FindGroups(caller).Select(claim => claim.Value);

        // Assert
        groups.ShouldBe(["a", "c", "d", "f"]);
    }

    [Fact(DisplayName = "Cohesion Test [Database.Security] - Caller claims: only the caller's first identity counts")]
    public void Find_SecondIdentity_ShouldBeIgnored()
    {
        // Arrange
        var second = new ClaimsIdentity([new Claim("sub", "svc-deploy"), new Claim("groups", "operators")], "Test");
        var caller = new ClaimsPrincipal([new ClaimsIdentity(new GenericIdentity("deploy")), second]);
        var nobody = new ClaimsPrincipal();

        // Act / Assert
        CallerClaims.FindSubject(caller).ShouldBeNull();
        CallerClaims.FindGroups(caller).ShouldBeEmpty();
        CallerClaims.FindSubject(nobody).ShouldBeNull();
        CallerClaims.FindGroups(nobody).ShouldBeEmpty();
    }

    private static ClaimsPrincipal Caller(params Claim[] claims) => new(new ClaimsIdentity(claims, "Test"));
}
