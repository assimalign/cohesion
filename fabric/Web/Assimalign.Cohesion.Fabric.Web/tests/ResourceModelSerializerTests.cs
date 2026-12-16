using System;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Tasks;

using Assimalign.Cohesion.Fabric.Serialization;
using Shouldly;
using Xunit;
using Xunit.Abstractions;

namespace Assimalign.Cohesion.Fabric.Web.Tests;

public sealed class ResourceModelSerializerTests
{
    private static readonly ApplicationId _storefront = new(new TenantId("playground"), "storefront");
    private const string application = "tenants/playground/applications/storefront";

    private readonly ITestOutputHelper _output;

    public ResourceModelSerializerTests(ITestOutputHelper output)
    {
        _output = output;
    }

    [Theory(DisplayName = "Cohesion Test [Fabric.Web] - ResourceModelSerializer: Should round trip a program image independently of its project path")]
    [InlineData("web/Storefront.csproj", "registry.example/storefront:1")]
    [InlineData(null, "registry.example/storefront:1")]
    [InlineData("web/Storefront.csproj", null)]
    [InlineData("web/Storefront.csproj", "")]
    public async Task Default_WithProgramImage_ShouldRoundTrip(string? project, string? image)
    {
        var web = new WebResource("storefront")
        {
            Properties = { Program = new ProgramInfo { ProjectPath = project, Image = image } },
        };
        var model = new ResourceModelBuilder(_storefront).AddResource(web).Build();
        string json = await WriteAsync(model);
        var copy = Single<WebResource>(await ReadAsync(json));

        copy.Properties.Program.ProjectPath.ShouldBe(project);
        copy.Properties.Program.Image.ShouldBe(string.IsNullOrEmpty(image) ? null : image);
        if (string.IsNullOrEmpty(image))
        {
            json.ShouldNotContain("\"image\"");
        }
        else
        {
            json.ShouldContain($"\"image\":\"{image}\"");
        }
    }

    [Fact(DisplayName = "Cohesion Test [Fabric.Web] - ResourceModelSerializer: Should round trip the playground model")]
    public async Task Default_WithPlaygroundModel_ShouldRoundTrip()
    {
        // Arrange
        var original = BuildPlaygroundModel();

        // Act
        var json = await WriteAsync(original);
        _output.WriteLine(json);
        var read = await ReadAsync(json);

        // Assert
        AssertPlaygroundRoundTrip(original, read);
    }

    [Fact(DisplayName = "Cohesion Test [Fabric.Web] - ResourceModelSerializer: Should round trip metadata and omit an empty dictionary")]
    public async Task Default_WithResourceMetadata_ShouldRoundTripAndOmitEmptyMetadata()
    {
        // Arrange
        var annotated = new WebResource("annotated");
        annotated.Metadata["owner"] = "payments";
        annotated.Metadata["Owner"] = "billing";
        var empty = new WebResource("empty");
        var original = new ResourceModelBuilder(_storefront).AddResource(annotated).AddResource(empty).Build();

        // Act
        var json = await WriteAsync(original);
        var read = await ReadAsync(json);

        // Assert
        json.ShouldContain("\"metadata\":{", Case.Sensitive);
        json.Split("\"metadata\"", StringSplitOptions.None).Length.ShouldBe(2);
        var metadata = read.Definitions[0].Resource.Metadata;
        metadata.Count.ShouldBe(2);
        metadata["owner"].ShouldBe("payments");
        metadata["Owner"].ShouldBe("billing");
        read.Definitions[1].Resource.Metadata.ShouldBeEmpty();
    }

    [Theory(DisplayName = "Cohesion Test [Fabric.Web] - ResourceModelSerializer: Should refuse invalid metadata and name the field")]
    [InlineData("{\"\":\"payments\"}", "metadata")]
    [InlineData("{\"owner\":null}", "metadata.owner")]
    [InlineData("{\"owner\":42}", "metadata.owner")]
    [InlineData("{\"owner\":{}}", "metadata.owner")]
    [InlineData("null", "metadata")]
    public async Task Default_WithInvalidMetadata_ShouldThrowNamingField(string metadata, string field)
    {
        // Arrange
        var json = $$$$"""
            {"application":"{{{{application}}}}","definitions":[{"category":"cohesion.web/app","resource":{"id":"cohesion.web/app/storefront","metadata":{{{{metadata}}}},"properties":{}}}]}
            """;

        // Act
        var exception = await Should.ThrowAsync<JsonException>(() => ReadAsync(json));

        // Assert
        exception.Message.ShouldContain(field, Case.Sensitive);
    }

    [Fact(DisplayName = "Cohesion Test [Fabric.Web] - ResourceModelSerializer: Should refuse duplicate metadata keys")]
    public async Task Default_WithDuplicateMetadataKey_ShouldThrow()
    {
        // Arrange
        var json = $$$$"""
            {"application":"{{{{application}}}}","definitions":[{"category":"cohesion.web/app","resource":{"id":"cohesion.web/app/storefront","metadata":{"owner":"payments","owner":"billing"},"properties":{}}}]}
            """;

        // Act & Assert
        await Should.ThrowAsync<JsonException>(() => ReadAsync(json));
    }

    private static void AssertPlaygroundRoundTrip(ResourceModel original, ResourceModel read)
    {
        read.Scope.GetPath().ShouldBe(original.Scope.GetPath());
        read.Definitions.Select(static entry => entry.Resource.Id).ShouldBe(original.Definitions.Select(static entry => entry.Resource.Id));
        for (var index = 0; index < original.Definitions.Count; index++)
        {
            var expected = original.Definitions[index];
            var actual = read.Definitions[index];
            actual.Resource.DependsOn.ShouldBe(expected.Resource.DependsOn);
            Bindings(actual.Resource).ShouldBe(Bindings(expected.Resource));
            actual.GetType().ShouldBe(expected.GetType());
        }

        var web = Single<WebResource>(read);
        var originalWeb = Single<WebResource>(original);
        web.Properties.Program.ShouldBe(originalWeb.Properties.Program);
        web.Properties.Cors.AllowedOrigins.ShouldBe(originalWeb.Properties.Cors.AllowedOrigins);
        web.Properties.UpstreamUrl.ShouldBe(originalWeb.Properties.UpstreamUrl);

        var identity = Single<IdentityResource>(read);
        identity.Properties.IdentityId.ShouldBe(Single<IdentityResource>(original).Properties.IdentityId);
        identity.Properties.Description.ShouldBe("Runs the storefront.");
        Single<IdentityRoleDefinitionResource>(read).Properties.RoleId.ShouldBe(Single<IdentityRoleDefinitionResource>(original).Properties.RoleId);
        var assignment = Single<IdentityRoleAssignmentResource>(read).Properties;
        var originalAssignment = Single<IdentityRoleAssignmentResource>(original).Properties;
        assignment.IdentityId.ShouldBe(originalAssignment.IdentityId);
        assignment.IdentityResourceId.ShouldBe(originalAssignment.IdentityResourceId);
        assignment.RoleId.ShouldBe(originalAssignment.RoleId);
        assignment.ScopeId.ShouldBe(originalAssignment.ScopeId);

        web.Bindings.ShouldHaveSingleItem().Reference.ShouldBe(identity.Id);
        web.TryGetIdentity(out var attached).ShouldBeTrue();
        attached.ShouldBeSameAs(identity);
        identity.Bindings.ShouldHaveSingleItem().Target.ShouldBeSameAs(Single<IdentityRoleAssignmentResource>(read));
        web.Bindings[0].GetType().ShouldBe(originalWeb.Bindings[0].GetType());
    }

    [Fact(DisplayName = "Cohesion Test [Fabric.Web] - ResourceModelSerializer: Should fill get-only lists on read")]
    public async Task Default_WithGetOnlyLists_ShouldFillThem()
    {
        // Arrange
        var original = BuildPlaygroundModel();

        // Act
        var read = await ReadAsync(await WriteAsync(original));

        // Assert
        Single<WebResource>(read).Properties.Cors.AllowedOrigins.ShouldBe(["https://example.test", "https://admin.example.test"]);
        Single<IdentityRoleDefinitionResource>(read).Properties.Permissions.Select(static permission => permission.Value)
            .ShouldBe(["cohesion.web/app/read", "cohesion.web/app/write"]);
    }

    [Theory(DisplayName = "Cohesion Test [Fabric.Web] - ResourceModelSerializer: Should round trip a literal and an output upstream URL")]
    [InlineData(false, "tenants/playground")]
    [InlineData(true, "tenants/playground/applications/catalog")]
    public async Task Default_WithUpstreamUrls_ShouldRoundTripBoth(bool applicationScoped, string upstreamPath)
    {
        // Arrange
        var literal = new WebResource("literal");
        literal.Properties.UpstreamUrl = new ResourceValue<Uri>.Literal(new Uri("https://catalog.example.test"));
        var output = new WebResource("output");
        var tenant = new TenantId("playground");
        ResourceScope upstreamScope = applicationScoped ? new ApplicationId(tenant, "catalog") : tenant;
        output.Properties.UpstreamUrl = WebResource.ReferenceUrl(upstreamScope, "catalog-api");
        var original = new ResourceModelBuilder(_storefront).AddResource(literal).AddResource(output).Build();

        // Act
        var json = await WriteAsync(original);
        _output.WriteLine(json);
        var read = await ReadAsync(json);

        // Assert
        json.ShouldContain("\"upstreamUrl\":\"https://catalog.example.test\"");
        json.ShouldContain($"\"upstreamUrl\":{{\"$ref\":\"{upstreamPath}/providers/cohesion.web/app/resources/catalog-api\",\"output\":\"url\"}}", Case.Sensitive);
        var resources = read.Definitions.Select(static entry => (WebResource)entry.Resource).ToList();
        resources[0].Properties.UpstreamUrl.ShouldBe(literal.Properties.UpstreamUrl);
        resources[1].Properties.UpstreamUrl.ShouldBe(output.Properties.UpstreamUrl);
    }

    [Theory(DisplayName = "Cohesion Test [Fabric.Web] - ResourceModelSerializer: Should refuse a document it cannot read and name the cause")]
    [InlineData("{\"application\":\"" + application + "\",\"definitions\":[{\"category\":\"cohesion.web/app\",\"resource\":{\"id\":\"cohesion.web/app/storefront\",\"properties\":{\"bogus\":1}}}]}", "bogus")]
    [InlineData("{\"application\":\"" + application + "\",\"definitions\":[],\"extra\":1}", "extra")]
    [InlineData("{\"application\":\"" + application + "\",\"definitions\":[{\"category\":\"cohesion.web/app\",\"resource\":{\"id\":\"cohesion.web/app/storefront\",\"extra\":1,\"properties\":{}}}]}", "extra")]
    [InlineData("{\"application\":\"" + application + "\",\"definitions\":[{\"category\":\"cohesion.unknown/thing\",\"resource\":{\"id\":\"cohesion.unknown/thing/storefront\",\"properties\":{}}}]}", "cohesion.unknown/thing")]
    [InlineData("{\"application\":\"" + application + "\",\"definitions\":[{\"category\":\"cohesion.web/app\",\"resource\":{\"id\":\"cohesion.web/app/storefront\",\"bindings\":[{\"resource\":\"cohesion.identity/identity/ghost\"}],\"properties\":{}}}]}", "cohesion.identity/identity/ghost")]
    [InlineData("{\"application\":\"" + application + "\",\"definitions\":[{\"category\":\"cohesion.identity/identity\",\"resource\":{\"id\":\"cohesion.identity/identity/worker\",\"properties\":{\"identityId\":\"3f1c2a5e-0000-0000-0000-000000000000\"}}}]}", "identityId")]
    public async Task Default_WithUnreadableDocument_ShouldThrow(string json, string cause)
    {
        // Act
        var exception = await Should.ThrowAsync<JsonException>(() => ReadAsync(json));

        // Assert
        _output.WriteLine(exception.Message);
        exception.Message.ShouldContain(cause);
    }

    [Fact(DisplayName = "Cohesion Test [Fabric.Web] - ResourceModelSerializer: Should refuse a property the type never reads and name its path")]
    public async Task Default_WithUnreadNestedProperty_ShouldThrow()
    {
        // Arrange
        var json = "{\"application\":\"" + application + "\",\"definitions\":[{\"category\":\"cohesion.web/app\",\"resource\":{\"id\":\"cohesion.web/app/storefront\",\"properties\":{\"program\":{\"projectPath\":\"src/Storefront/Storefront.csproj\",\"entryPoint\":\"Main\"}}}}]}";

        // Act
        var exception = await Should.ThrowAsync<JsonException>(() => ReadAsync(json));

        // Assert
        _output.WriteLine(exception.Message);
        exception.Message.ShouldContain("entryPoint");
    }

    [Fact(DisplayName = "Cohesion Test [Fabric.Web] - ResourceModelSerializer: Should refuse a string read from an object")]
    public async Task Default_WithObjectForString_ShouldThrow()
    {
        // Arrange
        var json = "{\"application\":\"" + application + "\",\"definitions\":[{\"category\":\"cohesion.identity/identity\",\"resource\":{\"id\":\"cohesion.identity/identity/worker\",\"properties\":{\"description\":{\"text\":\"Runs the worker.\"}}}}]}";

        // Act
        var exception = await Should.ThrowAsync<JsonException>(() => ReadAsync(json));

        // Assert
        _output.WriteLine(exception.Message);
        exception.Message.ShouldContain("description");
    }

    [Fact(DisplayName = "Cohesion Test [Fabric.Web] - ResourceModelSerializer: Should round trip null and absent optional values")]
    public async Task Default_WithNullAndAbsentValues_ShouldRoundTrip()
    {
        // Arrange
        var builder = new ResourceModelBuilder(_storefront);
        var role = builder.Identity.AddRoleDefinition("bare-role", (_, definition) =>
            definition.Properties.Permissions.Add(new RoleDefinitionPermission { Value = "cohesion.web/app/read" }));
        builder.AddResource(_ =>
        {
            var web = new WebResource("bare");
            web.WithIdentity("bare-identity").AddRoleAssignment(role, web.Id);
            return web;
        });
        var original = builder.Build();
        var explicitNulls = "{\"application\":\"" + application + "\",\"definitions\":[{\"category\":\"cohesion.web/app\",\"resource\":{\"id\":\"cohesion.web/app/bare\",\"properties\":{\"program\":{\"projectPath\":null,\"assemblyName\":null},\"cors\":{\"allowedOrigins\":null},\"upstreamUrl\":null}}}]}";

        // Act
        var json = await WriteAsync(original);
        _output.WriteLine(json);
        var read = await ReadAsync(json);
        var nulls = await ReadAsync(explicitNulls);

        // Assert
        json.ShouldNotContain("upstreamUrl");
        json.ShouldNotContain("description");
        json.ShouldNotContain("roleValue");
        json.ShouldContain("\"program\":{}");
        var web = Single<WebResource>(read).Properties;
        web.UpstreamUrl.ShouldBeNull();
        web.Program.ShouldBe(new ProgramInfo());
        Single<IdentityResource>(read).Properties.Description.ShouldBeNull();
        var definition = Single<IdentityRoleDefinitionResource>(read).Properties;
        definition.RoleValue.Value.ShouldBeNull();
        definition.Description.ShouldBeNull();
        definition.Permissions.ShouldBe([new RoleDefinitionPermission { Value = "cohesion.web/app/read" }]);
        var bare = Single<WebResource>(nulls).Properties;
        bare.UpstreamUrl.ShouldBeNull();
        bare.Program.ShouldBe(new ProgramInfo());
        bare.Cors.AllowedOrigins.ShouldBeEmpty();
    }

    [Fact(DisplayName = "Cohesion Test [Fabric.Web] - ResourceModelSerializer: Should round trip an empty list")]
    public async Task Default_WithEmptyLists_ShouldRoundTrip()
    {
        // Arrange
        var builder = new ResourceModelBuilder(_storefront);
        builder.Identity.AddRoleDefinition("empty-role", static (_, _) => { });
        builder.AddResource(new WebResource("empty"));
        var original = builder.Build();

        // Act
        var json = await WriteAsync(original);
        _output.WriteLine(json);
        var read = await ReadAsync(json);

        // Assert
        json.ShouldContain("\"allowedOrigins\":[]");
        json.ShouldContain("\"permissions\":[]");
        Single<WebResource>(read).Properties.Cors.AllowedOrigins.ShouldBeEmpty();
        Single<IdentityRoleDefinitionResource>(read).Properties.Permissions.ShouldBeEmpty();
    }

    [Fact(DisplayName = "Cohesion Test [Fabric.Web] - Storefront manifest: Should serialize the authored application as JSON")]
    public async Task Storefront_ShouldSerializeExpectedManifest()
    {
        var expected = await ReadStorefrontFixtureAsync();
        expected["scope"] = expected["application"]!.DeepClone();
        expected.Remove("application");
        var definitions = expected["definitions"]!.AsArray();
        definitions[2]!["resource"]!["name"] = "storefront-operations";
        var assignment = definitions[3]!.AsObject();
        assignment["resource"]!["name"] = "storefront-operations-storefront-reader";
        assignment["resource"]!["dependsOn"] = assignment["dependsOn"]!.DeepClone();
        assignment.Remove("dependsOn");

        var json = await WriteAsync(BuildPlaygroundModel());
        var actual = JsonNode.Parse(json)!;
        using var pretty = new MemoryStream();
        using (var writer = new Utf8JsonWriter(pretty, new JsonWriterOptions { Indented = true }))
        {
            actual.WriteTo(writer);
        }
        _output.WriteLine(Encoding.UTF8.GetString(pretty.ToArray()));
        JsonNode.DeepEquals(expected, actual).ShouldBeTrue();
    }

    [Fact(DisplayName = "Cohesion Test [Fabric.Web] - Storefront manifest: Should read four typed resources and infer binding prerequisites")]
    public async Task Storefront_ShouldReadPostedManifestAndInferBindingEdges()
    {
        var fixture = await ReadStorefrontFixtureAsync();
        var model = await ReadAsync(fixture.ToJsonString());
        AssertPlaygroundRoundTrip(BuildPlaygroundModel(), model);

        var entries = fixture["definitions"]!.AsArray();
        entries[1]!["resource"]!.AsObject().Remove("dependsOn");
        entries[3]!["dependsOn"]!.AsArray().RemoveAt(1);
        var inferred = await ReadAsync(fixture.ToJsonString());
        Single<WebResource>(inferred).DependsOn.ShouldBe([Single<IdentityResource>(inferred).Id]);
        Single<IdentityRoleAssignmentResource>(inferred).DependsOn.ShouldBe(
            [Single<IdentityRoleDefinitionResource>(inferred).Id, Single<IdentityResource>(inferred).Id]);
        JsonNode.DeepEquals(JsonNode.Parse(await WriteAsync(model)), JsonNode.Parse(await WriteAsync(inferred))).ShouldBeTrue();
    }

    [Fact(DisplayName = "Cohesion Test [Fabric.Web] - ResourceModelSerializer: Should round trip a standalone resource through the default serializer")]
    public async Task Standalone_ShouldUseGeneratedConverter()
    {
        using var stream = new MemoryStream();
        var web = new WebResource("standalone");
        web.Properties!.Program.AssemblyName = "Standalone";
        await ResourceModelSerializer.Default.SerializeResourceAsync(stream, web);
        stream.Position = 0;
        var restored = await ResourceModelSerializer.Default.DeserializeResourceAsync<WebResource>(stream);
        restored.Id.ShouldBe(web.Id);
        restored.Properties!.Program.AssemblyName.ShouldBe("Standalone");
    }

    [Fact(DisplayName = "Cohesion Test [Fabric.Web] - ResourceModelSerializer: Should read nested properties before the resource ID")]
    public async Task Standalone_WithPropertiesBeforeId_ShouldReadPropertiesAndMetadata()
    {
        const string json = """
            {
              "properties": { "program": { "assemblyName": "Standalone" } },
              "metadata": { "owner": "storefront" },
              "id": "cohesion.web/app/standalone"
            }
            """;
        using var stream = new MemoryStream(Encoding.UTF8.GetBytes(json));
        var resource = await ResourceModelSerializer.Default.DeserializeResourceAsync<WebResource>(stream);

        resource.Name.Value.ShouldBe("standalone");
        resource.Properties!.Program.AssemblyName.ShouldBe("Standalone");
        resource.Metadata["owner"].ShouldBe("storefront");
    }

    private static async Task<JsonObject> ReadStorefrontFixtureAsync()
    {
        var path = Path.Combine(AppContext.BaseDirectory, "Fixtures", "storefront.json");
        return JsonNode.Parse(await File.ReadAllTextAsync(path))!.AsObject();
    }

    private static ResourceModel BuildPlaygroundModel()
    {
        var builder = new ResourceModelBuilder(_storefront);
        var reader = builder.Identity.AddRoleDefinition("storefront-reader", (_, role) =>
        {
            role.Properties.RoleValue = "Storefront.Read";
            role.Properties.Permissions.Add(new RoleDefinitionPermission { Name = "read", Value = "cohesion.web/app/read" });
            role.Properties.Permissions.Add(new RoleDefinitionPermission { Name = "write", Value = "cohesion.web/app/write" });
        });
        builder.AddResource(_ =>
        {
            var web = new WebResource("storefront");
            web.Metadata["description"] = "Storefront web application";
            web.Properties.Program = new ProgramInfo { ProjectPath = "src/Storefront/Storefront.csproj", AssemblyName = "Storefront" };
            web.Properties.Cors.AllowedOrigins.Add("https://example.test");
            web.Properties.Cors.AllowedOrigins.Add("https://admin.example.test");
            web.Properties.UpstreamUrl = new ResourceValue<Uri>.Literal(new Uri("https://catalog.example.test"));
            var identity = web.WithIdentity("storefront-operations");
            identity.Properties.Description = "Runs the storefront.";
            identity.AddRoleAssignment(reader, web.Id);
            return web;
        });
        return builder.Build();
    }

    private static async Task<string> WriteAsync(ResourceModel model)
    {
        using var stream = new MemoryStream();
        await ResourceModelSerializer.Default.SerializeResourceModelAsync(stream, model);
        return Encoding.UTF8.GetString(stream.ToArray());
    }

    private static async Task<ResourceModel> ReadAsync(string json)
    {
        using var stream = new MemoryStream(Encoding.UTF8.GetBytes(json));
        return await ResourceModelSerializer.Default.DeserializeResourceModelAsync(stream);
    }

    private static TResource Single<TResource>(ResourceModel model) where TResource : Resource
        => model.Definitions.Select(static entry => entry.Resource).OfType<TResource>().Single();

    private static (ResourceId Reference, ResourceBindingOrder Order)[] Bindings(Resource resource)
        => [.. resource.Bindings.Select(static binding => (binding.Reference, binding.Order))];
}
