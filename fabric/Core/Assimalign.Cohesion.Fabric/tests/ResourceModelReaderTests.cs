using System.IO;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using Assimalign.Cohesion.Fabric.Serialization;
using Assimalign.Cohesion.Fabric.Tests.TestObjects;
using Shouldly;
using Xunit;

namespace Assimalign.Cohesion.Fabric.Tests;

public sealed class ResourceModelReaderTests
{
    [Theory(DisplayName = "Cohesion Test [Fabric] - Manifest: Should round trip a scoped resource and refresh its full address")]
    [InlineData(false, "tenants/playground")]
    [InlineData(true, "tenants/playground/applications/storefront")]
    public async Task Serialize_WithScopedModel_ShouldRoundTrip(bool applicationScope, string path)
    {
        var tenant = new TenantId("playground");
        ResourceScope scope = applicationScope ? new ApplicationId(tenant, "storefront") : (ResourceScope)tenant;
        var settings = new ChangeableTestResource("settings");
        settings.Properties!.Label = "Storefront";
        var model = new ResourceModelBuilder(scope).AddResource(settings).Build();

        using var stream = new MemoryStream();
        await ResourceModelSerializer.Default.SerializeResourceModelAsync(stream, model);
        using var document = JsonDocument.Parse(stream.ToArray());
        stream.Position = 0;
        var restored = await ResourceModelSerializer.Default.DeserializeResourceModelAsync(stream);

        document.RootElement.GetProperty("scope").GetString().ShouldBe(path);
        document.RootElement.TryGetProperty("application", out _).ShouldBeFalse();
        restored.Scope.GetPath().ShouldBe(path);
        restored.Scope.IsTenant(out var tenantId).ShouldBe(!applicationScope);
        tenantId.ShouldBe(applicationScope ? default : tenant);
        restored.Scope.IsApplication(out var applicationId).ShouldBe(applicationScope);
        applicationId.ShouldBe(applicationScope ? new ApplicationId(tenant, "storefront") : default);
        var resource = restored.Definitions.ShouldHaveSingleItem().Resource.ShouldBeOfType<ChangeableTestResource>();
        resource.Properties!.Label.ShouldBe("Storefront");
        resource.RefreshedAddress.Value.ShouldBe($"{path}/providers/Tests/changeables/resources/settings");
    }

    [Theory(DisplayName = "Cohesion Test [Fabric] - Manifest: Should rewrite a legacy application as the canonical scope")]
    [InlineData("""{"definitions":[],"application":"tenants/a/applications/demo"}""")]
    [InlineData("""{"application":"tenants/a/applications/demo","scope":"tenants/a/applications/demo","definitions":[]}""")]
    [InlineData("""{"definitions":[],"scope":"tenants/a/applications/demo","application":"tenants/a/applications/demo"}""")]
    public async Task Read_WithLegacyApplication_ShouldWriteOnlyScope(string json)
    {
        using var input = new MemoryStream(Encoding.UTF8.GetBytes(json));
        var model = await ResourceModelSerializer.Default.DeserializeResourceModelAsync(input);
        using var output = new MemoryStream();
        await ResourceModelSerializer.Default.SerializeResourceModelAsync(output, model);

        model.Scope.IsApplication(out var application).ShouldBeTrue();
        application.ShouldBe(new ApplicationId(new TenantId("a"), "demo"));
        Encoding.UTF8.GetString(output.ToArray()).ShouldBe("""{"scope":"tenants/a/applications/demo","definitions":[]}""");
    }

    [Fact(DisplayName = "Cohesion Test [Fabric] - Read: Should accept resource fields and definition fields in any order")]
    public async Task Read_ShouldResolveCategoryAndIdInAnyOrder()
    {
        const string json = """
            {"definitions":[{"resource":{"properties":{"owner":"team","label":"hello"},"id":"Tests/changeables/one"},
            "category":"Tests/changeables"}],"application":"tenants/a/applications/demo"}
            """;
        using var stream = new MemoryStream(Encoding.UTF8.GetBytes(json));
        var model = await ResourceModelSerializer.Default.DeserializeResourceModelAsync(stream);
        model.Definitions.ShouldHaveSingleItem().Resource.ShouldBeOfType<ChangeableTestResource>().Properties!.Label.ShouldBe("hello");
    }

    [Fact(DisplayName = "Cohesion Test [Fabric] - Read: Should resolve a forward binding in a legacy resources array")]
    public async Task Read_WithLegacyResources_ShouldResolveForwardBinding()
    {
        const string json = """
            {
                "resources": [
                    {
                        "metadata": { "id": "nested" },
                        "bindings": [{ "resource": "Tests/changeables/two" }],
                        "properties": { "label": "first" },
                        "id": "Tests/changeables/one"
                    },
                    { "id": "Tests/changeables/two" }
                ],
                "application": "tenants/a/applications/demo"
            }
            """;
        using var stream = new MemoryStream(Encoding.UTF8.GetBytes(json));

        var model = await ResourceModelSerializer.Default.DeserializeResourceModelAsync(stream);

        var first = model.Definitions[0].Resource.ShouldBeOfType<ChangeableTestResource>();
        var second = model.Definitions[1].Resource;
        first.Properties!.Label.ShouldBe("first");
        first.Bindings.ShouldHaveSingleItem().Target.ShouldBeSameAs(second);
        first.DependsOn.ShouldBe([second.Id]);
    }

    [Fact(DisplayName = "Cohesion Test [Fabric] - Read: Should compare explicit prerequisites before adding binding dependencies")]
    public async Task Read_WithMatchingExplicitDependencies_ShouldKeepBindingDependency()
    {
        var model = await ReadWithOuterDependenciesAsync("[]");

        var first = model.Definitions[0].Resource;
        var second = model.Definitions[1].Resource;
        first.Bindings.ShouldHaveSingleItem().Target.ShouldBeSameAs(second);
        first.DependsOn.ShouldBe([second.Id]);
    }

    [Fact(DisplayName = "Cohesion Test [Fabric] - Read: Should reject conflicting prerequisites even when the binding implies the outer dependency")]
    public async Task Read_WithContradictoryExplicitDependencies_ShouldNameDependsOn()
    {
        var exception = await Should.ThrowAsync<JsonException>(() =>
            ReadWithOuterDependenciesAsync("""["Tests/changeables/two"]"""));

        exception.Message.ShouldContain("dependsOn", Case.Sensitive);
    }

    [Theory(DisplayName = "Cohesion Test [Fabric] - Read: Should name the missing or invalid manifest field")]
    [InlineData("""{"definitions":[]}""", "scope")]
    [InlineData("""{"scope":null,"definitions":[]}""", "scope")]
    [InlineData("""{"scope":{"tenant":"a"},"definitions":[]}""", "scope")]
    [InlineData("""{"scope":"tenants/A","definitions":[]}""", "scope")]
    [InlineData("""{"scope":"tenants/a/applications/","definitions":[]}""", "scope")]
    [InlineData("""{"scope":"tenants/a/providers/Tests/changeables/resources/one","definitions":[]}""", "scope")]
    [InlineData("""{"scope":"tenants/a","scope":"tenants/b","definitions":[]}""", "scope")]
    [InlineData("""{"application":"tenants/a","definitions":[]}""", "application")]
    [InlineData("""{"scope":"tenants/a","application":"tenants/a/applications/demo","definitions":[]}""", "scope")]
    [InlineData("""{"application":"tenants/a/applications/demo","scope":"tenants/b/applications/demo","definitions":[]}""", "scope")]
    [InlineData("""{"application":"tenants/a/applications/demo"}""", "definitions")]
    [InlineData("""{"application":"tenants/a/applications/demo","definitions":{}}""", "definitions")]
    [InlineData("""{"application":"tenants/a/applications/demo","resources":[],"definitions":[]}""", "definitions")]
    [InlineData("""{"application":"tenants/a/applications/demo","definitions":[{"resource":{}}]}""", "category")]
    [InlineData("""{"application":"tenants/a/applications/demo","definitions":[{"category":"Tests/changeables"}]}""", "resource")]
    public async Task Read_WithInvalidEnvelope_ShouldNameField(string json, string field)
    {
        using var stream = new MemoryStream(Encoding.UTF8.GetBytes(json));

        var exception = await Should.ThrowAsync<JsonException>(() => ResourceModelSerializer.Default.DeserializeResourceModelAsync(stream));

        exception.Message.ShouldContain(field, Case.Sensitive);
    }

    [Theory(DisplayName = "Cohesion Test [Fabric] - Read: Should refuse invalid fields and conflicting prerequisites")]
    [InlineData("""{"category":"Tests/other","resource":{"id":"Tests/changeables/one"}}""")]
    [InlineData("""{"category":"Tests/changeables","resource":{"id":"Tests/changeables/one","name":"two"}}""")]
    [InlineData("""{"category":"Tests/changeables","resource":{"id":"Tests/changeables/one","properties":{"unread":1}}}""")]
    [InlineData("""{"category":"Tests/changeables","resource":{"id":"Tests/changeables/one","properties":[]}}""")]
    [InlineData("""{"category":"Tests/changeables","resource":{"id":"Tests/changeables/one","dependsOn":[]},"dependsOn":["Tests/changeables/two"]}""")]
    [InlineData("""{"category":"Tests/changeables","resource":{"id":"invalid"}}""")]
    public async Task Read_WithInvalidDefinition_ShouldThrowJsonException(string entry)
    {
        var json = "{\"application\":\"tenants/a/applications/demo\",\"definitions\":[" + entry + "]}";
        using var stream = new MemoryStream(Encoding.UTF8.GetBytes(json));
        await Should.ThrowAsync<JsonException>(() => ResourceModelSerializer.Default.DeserializeResourceModelAsync(stream));
    }

    private static async Task<ResourceModel> ReadWithOuterDependenciesAsync(string dependencies)
    {
        var json = $$"""
            {
                "definitions": [
                    {
                        "dependsOn": {{dependencies}},
                        "resource": {
                            "bindings": [{ "resource": "Tests/changeables/two" }],
                            "id": "Tests/changeables/one",
                            "dependsOn": []
                        },
                        "category": "Tests/changeables"
                    },
                    { "category": "Tests/changeables", "resource": { "id": "Tests/changeables/two" } }
                ],
                "application": "tenants/a/applications/demo"
            }
            """;
        using var stream = new MemoryStream(Encoding.UTF8.GetBytes(json));
        return await ResourceModelSerializer.Default.DeserializeResourceModelAsync(stream);
    }
}
