using System;

using Shouldly;
using Xunit;

namespace Assimalign.Cohesion.IdentityHub.Tests;

public class IdentityAppWriteResultTests
{
    [Fact(DisplayName = "Cohesion Test [IdentityHub] - Written: Should carry the stored version and count as applied")]
    public void Written_WithAVersion_ShouldCarryItAndBeApplied()
    {
        // Act
        IdentityAppWriteResult result = IdentityAppWriteResult.Written("7");

        // Assert
        result.Status.ShouldBe(IdentityAppWriteStatus.Written);
        result.Version.Value.ShouldBe("7");
        result.ConflictingAudience.Value.ShouldBeNull();
        result.IsApplied.ShouldBeTrue();
    }

    [Fact(DisplayName = "Cohesion Test [IdentityHub] - Written: Should refuse a default version")]
    public void Written_WithADefaultVersion_ShouldThrowArgumentException()
    {
        // Act
        ArgumentException exception = Should.Throw<ArgumentException>(() => IdentityAppWriteResult.Written(default));

        // Assert
        exception.ParamName.ShouldBe("version");
    }

    [Fact(DisplayName = "Cohesion Test [IdentityHub] - Removed: Should count as applied and carry no version")]
    public void Removed_ShouldBeAppliedWithNoVersion()
    {
        // Act
        IdentityAppWriteResult result = IdentityAppWriteResult.Removed;

        // Assert
        result.Status.ShouldBe(IdentityAppWriteStatus.Removed);
        result.Version.Value.ShouldBeNull();
        result.IsApplied.ShouldBeTrue();
    }

    [Fact(DisplayName = "Cohesion Test [IdentityHub] - Locked, IdConflict, VersionConflict: Should be refusals")]
    public void Refusals_ShouldNotBeApplied()
    {
        // Act
        IdentityAppWriteResult locked = IdentityAppWriteResult.Locked;
        IdentityAppWriteResult idConflict = IdentityAppWriteResult.IdConflict;
        IdentityAppWriteResult versionConflict = IdentityAppWriteResult.VersionConflict;

        // Assert
        locked.Status.ShouldBe(IdentityAppWriteStatus.Locked);
        idConflict.Status.ShouldBe(IdentityAppWriteStatus.IdConflict);
        versionConflict.Status.ShouldBe(IdentityAppWriteStatus.VersionConflict);
        locked.IsApplied.ShouldBeFalse();
        idConflict.IsApplied.ShouldBeFalse();
        versionConflict.IsApplied.ShouldBeFalse();
    }

    [Fact(DisplayName = "Cohesion Test [IdentityHub] - AudienceConflict: Should name the audience when it is known")]
    public void AudienceConflict_WithAndWithoutAnAudience_ShouldCarryWhatIsKnown()
    {
        // Act
        IdentityAppWriteResult named = IdentityAppWriteResult.AudienceConflict("api://orders");
        IdentityAppWriteResult unnamed = IdentityAppWriteResult.AudienceConflict();

        // Assert
        named.Status.ShouldBe(IdentityAppWriteStatus.AudienceConflict);
        named.ConflictingAudience.Value.ShouldBe("api://orders");
        named.IsApplied.ShouldBeFalse();
        unnamed.Status.ShouldBe(IdentityAppWriteStatus.AudienceConflict);
        unnamed.ConflictingAudience.Value.ShouldBeNull();
    }

    [Fact(DisplayName = "Cohesion Test [IdentityHub] - Default: Should be no outcome")]
    public void Default_ShouldBeNoOutcome()
    {
        // Act
        IdentityAppWriteResult result = default;

        // Assert
        result.Status.ShouldBe(IdentityAppWriteStatus.None);
        result.IsApplied.ShouldBeFalse();
    }
}
