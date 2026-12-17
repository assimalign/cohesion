using System.Linq;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Ide.Web.Internal;
using Assimalign.Cohesion.Web.Hosting.Internal;

namespace Assimalign.Cohesion.Ide.Web.Tests;

/// <summary>
/// Checks the shared presentation of local routes and live API descriptions.
/// </summary>
public sealed class ApiCatalogTests
{
    [Fact(DisplayName = "Cohesion Test [Tooling.Ide.Web] - Routes: Should group by segment and keep methods, names and the limit")]
    public void Routes_ConstrainedAndCatchAllPaths_ShouldPrepareEditableRequests()
    {
        // Arrange
        var web = new WebDevelopmentFile([], [
            new([], "/"),
            new(["POST", "PUT"], "/orders", "create"),
            new(["GET"], "/orders/{id:int}/{**rest?}"),
            new(["GET"], "status")], [], true);

        // Act
        var catalog = ApiCatalog.Routes("app", web);
        var groups = catalog.Children("app")!;
        var root = catalog.Children(groups[0].Id)!.Single();
        var orders = catalog.Children(groups[1].Id)!;

        // Assert
        groups.Select(group => group.Label).ShouldBe(["/", "orders", "status", "The route list stops at 4096 routes."]);
        root.Label.ShouldBe("ANY /");
        catalog.Request(root.Id)!.Render().ShouldBe("GET /");
        orders[0].Label.ShouldBe("POST, PUT /orders");
        orders[0].Properties!.Single(property => property.Name == "Route name").Value.ShouldBe("create");
        catalog.Request(orders[0].Id)!.Render().ShouldBe("POST /orders");
        catalog.Request(orders[1].Id)!.Render().ShouldBe("@id = \n@rest = \n\nGET /orders/{{id}}/{{rest}}");
        catalog.Request(catalog.Children(groups[2].Id)!.Single().Id)!.Render().ShouldBe("GET /status");
    }

    [Fact(DisplayName = "Cohesion Test [Tooling.Ide.Web] - OpenAPI: JSON should supply operation and schema examples")]
    public void Read_JsonComponents_ShouldResolvePathParametersAndJsonBody()
    {
        // Arrange
        const string text = """
            {"openapi":"3.1.0","info":{"title":"Orders","version":"1"},"paths":{
              "/orders/{id}":{"parameters":[{"name":"id","in":"path","required":true,"example":18}],
                "post":{"tags":["sales","other"],"operationId":"create","summary":"Create order",
                  "parameters":[{"name":"mode","in":"query"}],
                  "requestBody":{"content":{
                    "application/json":{"schema":{"$ref":"#/components/schemas/Order"}},"text/plain":{}}},
                  "responses":{"200":{"description":"OK"}}}}},
             "components":{"schemas":{"Order":{"type":"object","example":{"items":[true,null,"tea",2]}}}}}
            """;

        // Act
        var operation = OpenApiOperations.Read(text, "json").Single();

        // Assert
        operation.Group.ShouldBe("sales");
        operation.Label.ShouldBe("POST /orders/{id}");
        operation.Summary.ShouldBe("Create order");
        operation.Properties.Select(p => p.Value).ShouldBe(["create", "Create order", "id (path, required)",
            "mode (query, optional)", "application/json, text/plain"]);
        operation.Template.Render().ShouldBe("@id = 18\n\nPOST /orders/{{id}}\nContent-Type: application/json\n\n" +
            "{\n  \"items\": [\n    true,\n    null,\n    \"tea\",\n    2\n  ]\n}");
    }

    [Fact(DisplayName = "Cohesion Test [Tooling.Ide.Web] - OpenAPI: Path examples should stay on a single line")]
    public void Read_StructuredPathExample_ShouldKeepTheDeclarationCompact()
    {
        // Arrange
        const string text = """
            {"openapi":"3.1.0","info":{"title":"Orders","version":"1"},"paths":{
              "/orders/{ids}":{"get":{"parameters":[{"name":"ids","in":"path","required":true,"example":[1,2]}],
                "responses":{"200":{"description":"OK"}}}}}}
            """;

        // Act
        string request = OpenApiOperations.Read(text, "json").Single().Template.Render();

        // Assert
        request.ShouldBe("@ids = [1,2]\n\nGET /orders/{{ids}}");
    }

    [Fact(DisplayName = "Cohesion Test [Tooling.Ide.Web] - OpenAPI: YAML should list each operation under its first tag")]
    public void Read_YamlWithoutExamples_ShouldUseDefaultGroupAndEmptyBody()
    {
        // Arrange
        const string text = """
            openapi: 3.1.0
            info:
              title: Orders
              version: '1'
            paths:
              /orders:
                get:
                  summary: All orders
                post:
                  tags:
                    - writes
                  requestBody:
                    content:
                      application/json:
                        schema:
                          type: object
            """;

        // Act
        var items = OpenApiOperations.Read(text, "yaml").ToArray();

        // Assert
        items.Select(item => item.Label).ShouldBe(["GET /orders", "POST /orders"]);
        items.Select(item => item.Group).ShouldBe(["default", "writes"]);
        items[0].Template.Render().ShouldBe("GET /orders");
        items[1].Template.Render().ShouldBe("POST /orders\nContent-Type: application/json\n\n{}");
    }
}
