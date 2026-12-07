using System;

using Assimalign.Cohesion.Fabric.Providers;
using Assimalign.Cohesion.Fabric.Application.Hosting.Tests.TestObjects;

using static Assimalign.Cohesion.Fabric.Application.Hosting.Tests.TestObjects.AuthoringTestApp;

using Shouldly;
using Xunit;

namespace Assimalign.Cohesion.Fabric.Programs.Tests;

public sealed class OperableSettingsTests
{
    // guards #158 operable-settings-bare-star
    [Fact(DisplayName = "Cohesion Test [Fabric] - ReportOperableSettings: Should refuse bare wildcard")]
    public void ReportOperableSettings_BareWildcard_ShouldRefuse()
    {
        // Arrange
        var app = CreateApp();

        // Act
        var exception = Should.Throw<InvalidOperationException>(() =>
            app.TestPrograms.Add<Projects.Program>("api", new()
            {
                OperableSettings = ["*"],
            }));

        // Assert
        exception.Message.ShouldBe(
            "'api': OperableSettings = [\"*\"] would make every setting operable, wiring included. Name a key "
            + "(\"Checkout:MaxLines\") or a section (\"Checkout:*\").");
    }

    // guards #159 operable-settings-pattern-that-is-not-whole-segments
    [Fact(DisplayName = "Cohesion Test [Fabric] - ReportOperableSettings: Should refuse partial segment wildcard")]
    public void ReportOperableSettings_PartialSegmentWildcard_ShouldRefuse()
    {
        // Arrange
        var app = CreateApp();

        // Act
        var exception = Should.Throw<InvalidOperationException>(() =>
            app.TestPrograms.Add<Projects.Program>("api", new() { OperableSettings = ["Check*"] }));

        // Assert
        exception.Message.ShouldBe(
            "'api': \"Check*\" in OperableSettings is not a key pattern. Write an exact key (\"Checkout:MaxLines\"), or "
            + "whole segments followed by \":*\" (\"Checkout:*\").");
    }

    // guards #160 operable-settings-star-that-is-not-last
    [Fact(DisplayName = "Cohesion Test [Fabric] - ReportOperableSettings: Should refuse wildcard before last segment")]
    public void ReportOperableSettings_WildcardBeforeLastSegment_ShouldRefuse()
    {
        // Arrange
        var app = CreateApp();

        // Act
        var exception = Should.Throw<InvalidOperationException>(() =>
            app.TestPrograms.Add<Projects.Program>("api", new() { OperableSettings = ["Checkout:*:MaxLines"] }));

        // Assert
        exception.Message.ShouldBe(
            "'api': \"Checkout:*:MaxLines\" in OperableSettings is not a key pattern. Write an exact key "
            + "(\"Checkout:MaxLines\"), or whole segments followed by \":*\" (\"Checkout:*\").");
    }

    // guards #161 operable-settings-key-in-a-reserved-section
    [Fact(DisplayName = "Cohesion Test [Fabric] - ReportOperableSettings: Should refuse reserved section")]
    public void ReportOperableSettings_ReservedSection_ShouldRefuse()
    {
        // Arrange
        var app = CreateApp();

        // Act
        var exception = Should.Throw<InvalidOperationException>(() =>
            app.TestPrograms.Add<Projects.Program>("api", new() { OperableSettings = ["Authentication:*"] }));

        // Assert
        exception.Message.ShouldBe(
            "'api': \"Authentication:*\" in OperableSettings is in the section Authentication, which "
            + "Testing.Programs/programs reserves: its own host reads it, and only the type's provider lists an "
            + "operable key there. Remove it.");
    }

    // guards #162 operable-settings-key-in-a-section-the-provider-lists
    [Fact(DisplayName = "Cohesion Test [Fabric] - ReportOperableSettings: Should refuse reserved section with provider pattern")]
    public void ReportOperableSettings_ReservedSectionWithProviderPattern_ShouldRefuse()
    {
        // Arrange
        var app = CreateApp();

        // Act
        var exception = Should.Throw<InvalidOperationException>(() =>
            app.TestPrograms.Add<Projects.Program>("api", new() { OperableSettings = ["Cors:Origins"] }));

        // Assert
        exception.Message.ShouldBe(
            "'api': \"Cors:Origins\" in OperableSettings is in the section Cors, which Testing.Programs/programs "
            + "reserves: its own host reads it, and only the type's provider lists an operable key there. It lists "
            + "Cors:*. Remove this one.");
    }

    // guards #163 operable-settings-key-that-is-set-to-a-reference
    [Fact(DisplayName = "Cohesion Test [Fabric] - ReportOperableSettings: Should refuse exact key uses reference")]
    public void ReportOperableSettings_ExactKeyUsesReference_ShouldRefuse()
    {
        // Arrange
        var app = CreateApp();

        // Act
        var exception = Should.Throw<InvalidOperationException>(() =>
            app.TestPrograms.Add<Projects.Program>("api", new()
            {
                Settings = new() { ["Checkout:MaxLines"] = app.Environment.Parameter("checkoutMaxLines") },
                OperableSettings = ["Checkout:MaxLines"],
            }));

        // Assert
        exception.Message.ShouldBe(
            "'api': OperableSettings lists \"Checkout:MaxLines\", and Settings sets \"Checkout:MaxLines\" to a "
            + "reference (an output, a parameter or a secret). That is wiring, and wiring takes the type's write "
            + "permission: remove the key from OperableSettings.");
    }

    // guards #164 operable-settings-pattern-twice
    [Fact(DisplayName = "Cohesion Test [Fabric] - ReportOperableSettings: Should refuse equivalent patterns")]
    public void ReportOperableSettings_EquivalentPatterns_ShouldRefuse()
    {
        // Arrange
        var app = CreateApp();

        // Act
        var exception = Should.Throw<InvalidOperationException>(() =>
            app.TestPrograms.Add<Projects.Program>("api", new()
                {
                    OperableSettings = ["Checkout:*", "checkout__*"],
                }));

        // Assert
        exception.Message.ShouldBe(
            "'api': OperableSettings has \"Checkout:*\" and \"checkout__*\", which are one pattern to the program: \"__\" "
            + "reads as \":\" and case does not count. Keep one.");
    }

    // guards #188 an-operable-section-leaves-out-a-key-set-to-a-reference
    [Fact(DisplayName = "Cohesion Test [Fabric] - ReportOperableSettings: Should leave out reference for section includes reference")]
    public void ReportOperableSettings_SectionIncludesReference_ShouldLeaveOutReference()
    {
        // Arrange
        var app = CreateApp("mixed");
        var upstream = app.Environment.Parameter("checkoutUpstream");

        // Act
        app.TestPrograms.Add<Projects.Program>("checkout", new()
        {
            Settings = new() { ["Checkout:MaxLines"] = "50", ["Checkout:Upstream"] = upstream },
            OperableSettings = ["Checkout:*"],
        });

        // Assert
        DeclaredApplication.Capture(app).Describe("checkout").ShouldContain("set to a reference, so not operable: Checkout:Upstream", Case.Sensitive);
    }

    // guards #189 an-operable-section-written-with-two-underscores-leaves-out-a-key-set-to-a-reference
    [Fact(DisplayName = "Cohesion Test [Fabric] - ReportOperableSettings: Should leave out reference for environment spelling includes reference")]
    public void ReportOperableSettings_EnvironmentSpellingIncludesReference_ShouldLeaveOutReference()
    {
        // Arrange
        var app = CreateApp("mixed");
        var upstream = app.Environment.Parameter("checkoutUpstream");

        // Act
        app.TestPrograms.Add<Projects.Program>("checkout-env", new()
        {
            Settings = new() { ["Checkout:Upstream"] = upstream },
            OperableSettings = ["Checkout__*"],
        });

        // Assert
        DeclaredApplication.Capture(app).Describe("checkout-env").ShouldContain("set to a reference, so not operable: Checkout:Upstream", Case.Sensitive);
    }
}
