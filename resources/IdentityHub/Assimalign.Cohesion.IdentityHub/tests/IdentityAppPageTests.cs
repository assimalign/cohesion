using System;
using System.Collections.Generic;

using Shouldly;
using Xunit;

namespace Assimalign.Cohesion.IdentityHub.Tests;

public class IdentityAppPageTests
{
    [Fact(DisplayName = "Cohesion Test [IdentityHub] - Constructor: Should copy the registrations and keep the continuation")]
    public void Constructor_WithRegistrations_ShouldCopyThem()
    {
        // Arrange
        var apps = new List<IdentityApp> { TestApps.Api() };

        // Act
        var page = new IdentityAppPage(apps, "next");
        apps.Add(TestApps.Web());

        // Assert
        page.Apps.Count.ShouldBe(1);
        page.Continuation.ShouldBe("next");
    }

    [Fact(DisplayName = "Cohesion Test [IdentityHub] - Constructor: Should accept an empty last page")]
    public void Constructor_WithNoRegistrationsAndNoContinuation_ShouldBeAnEmptyLastPage()
    {
        // Act
        var page = new IdentityAppPage([], null);

        // Assert
        page.Apps.ShouldBeEmpty();
        page.Continuation.ShouldBeNull();
    }

    [Fact(DisplayName = "Cohesion Test [IdentityHub] - Constructor: Should refuse a null list, a null registration, and an empty continuation")]
    public void Constructor_WithAnInvalidArgument_ShouldThrow()
    {
        // Act
        ArgumentNullException nullList = Should.Throw<ArgumentNullException>(() => new IdentityAppPage(null!, null));
        ArgumentException nullEntry = Should.Throw<ArgumentException>(() => new IdentityAppPage([null!], null));
        ArgumentException emptyContinuation = Should.Throw<ArgumentException>(() => new IdentityAppPage([], string.Empty));

        // Assert
        nullList.ParamName.ShouldBe("apps");
        nullEntry.ParamName.ShouldBe("apps");
        emptyContinuation.ParamName.ShouldBe("continuation");
    }

    [Fact(DisplayName = "Cohesion Test [IdentityHub] - Limits: Should match the store's page limits")]
    public void Limits_ShouldMatchTheStoreQueryLimits()
    {
        // Assert
        IdentityAppPage.DefaultLimit.ShouldBe(IdentityHubRecordQuery.DefaultLimit);
        IdentityAppPage.MaxLimit.ShouldBe(IdentityHubRecordQuery.MaxLimit);
    }
}
