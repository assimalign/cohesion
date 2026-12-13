using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Diagnostics.Tracing;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Http;
using Assimalign.Cohesion.Testing;
using Assimalign.Cohesion.Web.Routing.Internal;
using Assimalign.Cohesion.Web.Routing.Tests.TestObjects;

namespace Assimalign.Cohesion.Web.Routing.Tests;

[Collection(nameof(WebRoutingEventSourceCollection))]
public sealed class WebRoutingEventSourceTests
{
    [Fact(DisplayName = "Cohesion Test [Web.Routing] - EventSource: Should use the assembly name")]
    public void GetName_RoutingSource_ShouldEqualAssemblyName()
    {
        // Act
        string name = EventSource.GetName(typeof(WebRoutingEventSource));

        // Assert
        name.ShouldBe(typeof(WebRoutingEventSource).Assembly.GetName().Name);
    }

    [Fact(DisplayName = "Cohesion Test [Web.Routing] - EventSource: Should generate a strict manifest")]
    [UnconditionalSuppressMessage("Trimming", "IL2026:RequiresUnreferencedCode", Justification = "Test-only manifest validation reflects over the source. Test assemblies are untrimmed.")]
    [UnconditionalSuppressMessage("Trimming", "IL2111:DynamicallyAccessedMembers", Justification = "Test-only manifest validation reflects over the source. Test assemblies are untrimmed.")]
    public void GenerateManifest_StrictMode_ShouldSucceed()
    {
        // Act
        string? manifest = EventSource.GenerateManifest(typeof(WebRoutingEventSource), null, EventManifestOptions.Strict);

        // Assert
        manifest.ShouldNotBeNullOrEmpty();
    }

    [Fact(DisplayName = "Cohesion Test [Web.Routing] - EventSource: Should report routes in registration order on the first build")]
    public void Build_WithMappedRoutes_ShouldReportEachRouteOnce()
    {
        // Arrange
        using EventSourceRecorder events = new(WebRoutingEventSource.Log, EventLevel.Verbose);
        RouterBuilder builder = new();
        builder.Map(new Route(HttpMethod.Get, "~/books/{id:int}"));
        builder.Map(new Route([HttpMethod.Post, HttpMethod.Get], "books"));
        builder.Map(new Route(Array.Empty<HttpMethod>(), "/fallback"));

        // Act
        IRouter first = builder.Build();
        IReadOnlyList<EventWrittenEventArgs> initialEvents = events.Events;
        IRouter second = builder.Build();

        // Assert
        initialEvents.Count.ShouldBe(3);
        AssertRouteMapped(initialEvents[0], "GET", "/books/{id:int}");
        AssertRouteMapped(initialEvents[1], "POST, GET", "/books");
        AssertRouteMapped(initialEvents[2], "*", "/fallback");
        second.ShouldBeSameAs(first);
        events.Events.Count.ShouldBe(3);
        events.Events.ShouldNotContain(item => item.EventId == 0);
    }

    [Fact(DisplayName = "Cohesion Test [Web.Routing] - EventSource: Should report an empty template for a patternless route")]
    public void Build_WithAPatternlessRoute_ShouldReportAnEmptyTemplate()
    {
        // Arrange
        using EventSourceRecorder events = new(WebRoutingEventSource.Log, EventLevel.Verbose);
        RouterBuilder builder = new();
        builder.Map(new PatternlessRoute());

        // Act
        builder.Build();

        // Assert
        AssertRouteMapped(events.Events.ShouldHaveSingleItem(), "*", string.Empty);
    }

    [Fact(DisplayName = "Cohesion Test [Web.Routing] - EventSource: Should emit no events when the route table fails to build")]
    public void Build_WithDuplicateRouteNames_ShouldEmitNoEvents()
    {
        // Arrange
        using EventSourceRecorder events = new(WebRoutingEventSource.Log, EventLevel.Verbose);
        RouterBuilder builder = new();
        builder.Map(HttpMethod.Get, "/books", new RecordingRouterRouteHandler()).WithName("books");
        builder.Map(HttpMethod.Get, "/other-books", new RecordingRouterRouteHandler()).WithName("books");

        // Act
        Should.Throw<InvalidOperationException>(() => builder.Build());

        // Assert
        events.Events.ShouldBeEmpty();
    }

    private static void AssertRouteMapped(EventWrittenEventArgs entry, string methods, string routeTemplate)
    {
        entry.EventId.ShouldBe(1);
        entry.EventName.ShouldBe("RouteMapped");
        entry.Level.ShouldBe(EventLevel.Verbose);
        entry.PayloadNames.ShouldBe(["methods", "routeTemplate"]);
        entry.Payload.ShouldBe(new object[] { methods, routeTemplate });
    }
}
