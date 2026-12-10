using System;
using System.IO;
using System.Linq;
using System.Text;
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
        var json = $$$"""
            {"application":"{{{application}}}","resources":[{"id":"cohesion.web/app/storefront","metadata":{{{metadata}}},"properties":{}}]}
            """;

        // Act
        var exception = await Should.ThrowAsync<InvalidDataException>(() => ReadAsync(json));

        // Assert
        exception.Message.ShouldContain(field, Case.Sensitive);
    }

    [Fact(DisplayName = "Cohesion Test [Fabric.Web] - ResourceModelSerializer: Should refuse duplicate metadata keys")]
    public async Task Default_WithDuplicateMetadataKey_ShouldThrow()
    {
        // Arrange
        var json = $$$"""
            {"application":"{{{application}}}","resources":[{"id":"cohesion.web/app/storefront","metadata":{"owner":"payments","owner":"billing"},"properties":{}}]}
            """;

        // Act & Assert
        await Should.ThrowAsync<InvalidDataException>(() => ReadAsync(json));
    }

    private static void AssertPlaygroundRoundTrip(IResourceModel original, IResourceModel read)
    {
        read.Application.ShouldBe(original.Application);
        read.Definitions.Select(static entry => entry.Resource.Id).ShouldBe(original.Definitions.Select(static entry => entry.Resource.Id));
        for (var index = 0; index < original.Definitions.Count; index++)
        {
            var expected = original.Definitions[index];
            var actual = read.Definitions[index];
            actual.DependsOn.ShouldBe(expected.DependsOn);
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

        web.TryGetIdentity(out var attached).ShouldBeTrue();
        attached.ShouldBeSameAs(identity);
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

    [Fact(DisplayName = "Cohesion Test [Fabric.Web] - ResourceModelSerializer: Should round trip a literal and an output upstream URL")]
    public async Task Default_WithUpstreamUrls_ShouldRoundTripBoth()
    {
        // Arrange
        var literal = new WebResource("literal");
        literal.Properties.UpstreamUrl = new ResourceValue<Uri>.Literal(new Uri("https://catalog.example.test"));
        var output = new WebResource("output");
        output.Properties.UpstreamUrl = WebResource.ReferenceUrl("playground", "catalog", "catalog-api");
        var original = new ResourceModelBuilder(_storefront).AddResource(literal).AddResource(output).Build();

        // Act
        var json = await WriteAsync(original);
        _output.WriteLine(json);
        var read = await ReadAsync(json);

        // Assert
        json.ShouldContain("\"upstreamUrl\":\"https://catalog.example.test\"");
        json.ShouldContain("\"upstreamUrl\":{\"$ref\":\"tenants/playground/applications/catalog/providers/cohesion.web/app/resources/catalog-api\",\"output\":\"url\"}");
        var resources = read.Definitions.Select(static entry => (WebResource)entry.Resource).ToList();
        resources[0].Properties.UpstreamUrl.ShouldBe(literal.Properties.UpstreamUrl);
        resources[1].Properties.UpstreamUrl.ShouldBe(output.Properties.UpstreamUrl);
    }

    [Theory(DisplayName = "Cohesion Test [Fabric.Web] - ResourceModelSerializer: Should refuse a document it cannot read and name the cause")]
    [InlineData("{\"application\":\"" + application + "\",\"resources\":[{\"id\":\"cohesion.web/app/storefront\",\"properties\":{\"bogus\":1}}]}", "bogus")]
    [InlineData("{\"application\":\"" + application + "\",\"resources\":[],\"extra\":1}", "extra")]
    [InlineData("{\"application\":\"" + application + "\",\"resources\":[{\"id\":\"cohesion.web/app/storefront\",\"extra\":1,\"properties\":{}}]}", "extra")]
    [InlineData("{\"application\":\"" + application + "\",\"resources\":[{\"id\":\"cohesion.unknown/thing/storefront\",\"properties\":{}}]}", "cohesion.unknown/thing")]
    [InlineData("{\"application\":\"" + application + "\",\"resources\":[{\"id\":\"cohesion.web/app/storefront\",\"bindings\":[{\"resource\":\"cohesion.identity/identity/ghost\"}],\"properties\":{}}]}", "cohesion.identity/identity/ghost")]
    [InlineData("{\"application\":\"" + application + "\",\"resources\":[{\"id\":\"cohesion.identity/identity/worker\",\"properties\":{\"identityId\":\"3f1c2a5e-0000-0000-0000-000000000000\"}}]}", "identityId")]
    public async Task Default_WithUnreadableDocument_ShouldThrow(string json, string cause)
    {
        // Act
        var exception = await Should.ThrowAsync<InvalidDataException>(() => ReadAsync(json));

        // Assert
        _output.WriteLine(exception.Message);
        exception.Message.ShouldContain(cause);
    }

    [Fact(DisplayName = "Cohesion Test [Fabric.Web] - ResourceModelSerializer: Should refuse a property the type never reads and name its path")]
    public async Task Default_WithUnreadNestedProperty_ShouldThrow()
    {
        // Arrange
        var json = "{\"application\":\"" + application + "\",\"resources\":[{\"id\":\"cohesion.web/app/storefront\",\"properties\":{\"program\":{\"projectPath\":\"src/Storefront/Storefront.csproj\",\"entryPoint\":\"Main\"}}}]}";

        // Act
        var exception = await Should.ThrowAsync<InvalidDataException>(() => ReadAsync(json));

        // Assert
        _output.WriteLine(exception.Message);
        exception.Message.ShouldContain("'entryPoint' at '$.resources[0].properties.program'");
        exception.Message.ShouldContain("cohesion.web/app/storefront");
    }

    [Fact(DisplayName = "Cohesion Test [Fabric.Web] - ResourceModelSerializer: Should refuse a string read from an object")]
    public async Task Default_WithObjectForString_ShouldThrow()
    {
        // Arrange
        var json = "{\"application\":\"" + application + "\",\"resources\":[{\"id\":\"cohesion.identity/identity/worker\",\"properties\":{\"description\":{\"text\":\"Runs the worker.\"}}}]}";

        // Act
        var exception = await Should.ThrowAsync<InvalidDataException>(() => ReadAsync(json));

        // Assert
        _output.WriteLine(exception.Message);
        exception.Message.ShouldContain("'$.resources[0].properties.description' is not a string");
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
        var explicitNulls = "{\"application\":\"" + application + "\",\"resources\":[{\"id\":\"cohesion.web/app/bare\",\"properties\":{\"program\":{\"projectPath\":null,\"assemblyName\":null},\"cors\":{\"allowedOrigins\":null},\"upstreamUrl\":null}}]}";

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

    private static IResourceModel BuildPlaygroundModel()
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

    private static async Task<string> WriteAsync(IResourceModel model)
    {
        using var stream = new MemoryStream();
        await ResourceModelSerializer.Default.SerializeResourceModelAsync(model, stream);
        return Encoding.UTF8.GetString(stream.ToArray());
    }

    private static ResourceModelSerializerContext CreateContext()
        => new ResourceModelSerializerContext()
            .Add<WebResource>()
            .Add<IdentityResource>()
            .Add<IdentityRoleDefinitionResource>()
            .Add<IdentityRoleAssignmentResource>();

    private static async Task<IResourceModel> ReadAsync(string json)
    {
        var context = new ResourceModelSerializerContext()
            .Add<WebResource>()
            .Add<IdentityResource>()
            .Add<IdentityRoleDefinitionResource>()
            .Add<IdentityRoleAssignmentResource>();
        using var stream = new MemoryStream(Encoding.UTF8.GetBytes(json));
        return await ResourceModelSerializer.Default.DeserializeResourceModelAsync(stream, context);
    }

    private static TResource Single<TResource>(IResourceModel model) where TResource : IResource
        => model.Definitions.Select(static entry => entry.Resource).OfType<TResource>().Single();

    private static (ResourceId Reference, ResourceBindingOrder Order)[] Bindings(IResource resource)
        => resource is IBindableResource bindable
            ? [.. bindable.Bindings.Select(static binding => (binding.Reference.Id, binding.Order))]
            : [];
}
