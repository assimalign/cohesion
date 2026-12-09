using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;

using Assimalign.Cohesion.Fabric.Diagnostics;
using Assimalign.Cohesion.Fabric.ResourceManager.Client.Tests.TestObjects;
using Assimalign.Cohesion.Fabric.ResourceManager.Hosting;
using Assimalign.Cohesion.Fabric.Web;

using Shouldly;
using Xunit;

namespace Assimalign.Cohesion.Fabric.ResourceManager.Client.Tests;

public sealed class ResourceManagerHttpTests
{
    private const string displayPrefix = "Cohesion Test [Fabric.ResourceManager.Client] - ";
    private static readonly TenantId _tenant = new("test");
    private static readonly ApplicationId _application = new(_tenant, "storefront");

    [Fact(DisplayName = displayPrefix + "HTTP routes: Should deploy, list, read, change and invoke over loopback")]
    public async Task Operations_Loopback_ShouldRoundTrip()
    {
        await using var host = CreateBuilder().UseHttp(new IPEndPoint(IPAddress.Loopback, 0)).Build();
        host.HttpEndpoint.ShouldBeNull();
        await ((IResourceManager)host).StartAsync();
        var endpoint = host.HttpEndpoint.ShouldNotBeNull();
        endpoint.Port.ShouldBeGreaterThan(0);
        using var client = ResourceManagerClient.Create(ToUri(endpoint), _tenant);

        (await client.GetApplicationsAsync()).ShouldBeEmpty();
        var pathResource = new HttpPathResource("abcdefghijklmnopqrstuvwxyz-0123456789");
        var address = new ResourceAddress(_application, pathResource.Id);
        var web = CreateWebResource("api");
        web.Metadata["owner"] = "store";
        web.Bind(ResourceBinding.Create(pathResource));
        var model = new ResourceModel(_application,
            [new ResourceDefinition(web, [pathResource.Id]), new ResourceDefinition(pathResource, [])]);

        var deploy = await client.DeployAsync(model);
        deploy.Revision.ShouldBe(1);
        deploy.Diagnostics.Select(diagnostic => diagnostic.Resource).ShouldBe([pathResource.Id, web.Id]);
        deploy.Diagnostics.ShouldAllBe(diagnostic => diagnostic.Severity == ResourceDiagnosticSeverity.Warning);

        var second = new ApplicationId(_tenant, "second");
        (await client.DeployAsync(new ResourceModel(second, []))).Revision.ShouldBe(1);
        (await client.GetApplicationsAsync()).ShouldBe(
            [new ResourceApplicationSummary(_application, 1), new ResourceApplicationSummary(second, 1)]);
        var application = await client.GetApplicationAsync(_application);
        application.Revision.ShouldBe(1);
        application.Resources.Select(resource => resource.Id).ShouldBe([pathResource.Id, web.Id]);
        application.Resources[1].Metadata["owner"].ShouldBe("store");

        var unregistered = await Should.ThrowAsync<InvalidOperationException>(async () => await client.GetResourceAsync(address));
        unregistered.Message.ShouldContain(pathResource.Category.Value);
        client.AddResourceType<HttpPathResource>().AddResourceType<WebResource>();
        var read = await client.GetResourceAsync(address);
        read.Revision.ShouldBe(1);
        read.Resource.Id.ShouldBe(pathResource.Id);

        var action = new ResourceActionRequest(_tenant, _application, pathResource.Id, 1, "echo", "payload");
        (await client.InvokeActionAsync(action)).Output.ShouldBe("payload");
        var webAddress = new ResourceAddress(_application, web.Id);
        var change = Change(webAddress, 1, "https://example.test");
        var changed = await client.ChangeAsync(change);
        changed.Revision.ShouldBe(2);
        changed.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("TestWarning");
        var current = await client.GetResourceAsync(webAddress);
        current.Revision.ShouldBe(2);
        var typed = current.Resource.ShouldBeOfType<WebResource>();
        typed.Properties.Cors.AllowedOrigins.ShouldBe(["https://example.test"]);
        typed.Metadata["owner"].ShouldBe("store");
        typed.Bindings.ShouldHaveSingleItem().Reference.Id.ShouldBe(pathResource.Id);
        (await client.GetApplicationAsync(_application)).Revision.ShouldBe(2);

        var staleChange = await Should.ThrowAsync<InvalidOperationException>(async () => await client.ChangeAsync(change));
        staleChange.Message.ShouldBe("The request's deployment revision is no longer current.");
        var staleAction = await Should.ThrowAsync<InvalidOperationException>(async () => await client.InvokeActionAsync(action));
        staleAction.Message.ShouldBe(staleChange.Message);

        await ((IResourceManager)host).StopAsync();
        host.HttpEndpoint.ShouldBeNull();
        using var socket = new Socket(endpoint.AddressFamily, SocketType.Stream, ProtocolType.Tcp) { ExclusiveAddressUse = true };
        socket.Bind(endpoint);
    }

    [Fact(DisplayName = displayPrefix + "HTTP outcomes: Should preserve revision and diagnostics when validation refuses a deploy or change")]
    public async Task ValidationErrors_ShouldReturnUnchangedRevision()
    {
        await using var host = CreateBuilder().UseHttp(new IPEndPoint(IPAddress.Loopback, 0)).Build();
        await ((IResourceManager)host).StartAsync();
        using var client = ResourceManagerClient.Create(ToUri(host.HttpEndpoint.ShouldNotBeNull()), _tenant);
        using var raw = new HttpClient { BaseAddress = ToUri(host.HttpEndpoint.ShouldNotBeNull()) };
        using var rawDeploy = await raw.PutAsync("/tenants/test/applications/storefront",
            Json("""{"application":"tenants/test/applications/storefront","resources":[{"id":"cohesion.web/app/api","properties":{}}]}"""));
        ((int)rawDeploy.StatusCode).ShouldBe(422);
        (await client.GetApplicationsAsync()).ShouldBeEmpty();

        var web = CreateWebResource("api");
        var valid = new ResourceModelBuilder(_application).AddResource(web).Build();
        (await client.DeployAsync(valid)).Revision.ShouldBe(1);

        var invalid = new ResourceModelBuilder(_application).AddResource(new WebResource("api")).Build();
        var deploy = await client.DeployAsync(invalid);
        deploy.Revision.ShouldBe(1);
        deploy.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("WebProjectPathMissing");

        var address = new ResourceAddress(_application, web.Id);
        var change = await client.ChangeAsync(Change(address, 1, "https://*.example.test"));
        change.Revision.ShouldBe(1);
        var diagnostic = change.Diagnostics.ShouldHaveSingleItem();
        diagnostic.Code.ShouldBe("WebCorsOriginInvalid");
        diagnostic.Resource.ShouldBe(web.Id);
        diagnostic.Path.ShouldBe("cors.allowedOrigins[0]");

        using var rawChange = await raw.PatchAsync("/tenants/test/applications/storefront/providers/cohesion.web/app/resources/api",
            Json("""{"revision":1,"changes":[{"property":"cors","value":{"allowedOrigins":["https://*.example.test"]}}]}"""));
        ((int)rawChange.StatusCode).ShouldBe(422);
        (await client.GetApplicationAsync(_application)).Revision.ShouldBe(1);
    }

    [Fact(DisplayName = displayPrefix + "HTTP outcomes: Should refuse malformed bodies, mismatched applications and missing deployments")]
    public async Task BadRequestsAndMissingDeployments_ShouldMapExceptions()
    {
        await using var host = CreateBuilder().UseHttp(new IPEndPoint(IPAddress.Loopback, 0)).Build();
        await ((IResourceManager)host).StartAsync();
        var endpoint = ToUri(host.HttpEndpoint.ShouldNotBeNull());
        using var client = ResourceManagerClient.Create(endpoint, _tenant);
        using var raw = new HttpClient { BaseAddress = endpoint };
        using var unreadable = await raw.PutAsync("/tenants/test/applications/storefront", Json("{"));
        await AssertErrorAsync(unreadable, HttpStatusCode.BadRequest, "invalidDocument");
        var safeError = await unreadable.Content.ReadAsStringAsync();
        safeError.ShouldNotContain("Exception");
        safeError.ShouldNotContain("StackTrace");

        using var mismatch = await raw.PutAsync("/tenants/test/applications/storefront",
            Json("""{"application":"tenants/test/applications/somewhere","resources":[]}"""));
        (await AssertErrorAsync(mismatch, HttpStatusCode.BadRequest, "argument"))
            .ShouldBe("The model's application must match the request.");
        using var invalidId = await raw.GetAsync("/tenants/test/applications/invalid!name");
        await AssertErrorAsync(invalidId, HttpStatusCode.BadRequest, "argument");
        var foreign = new ApplicationId(new TenantId("foreign"), _application.Name);
        await Should.ThrowAsync<KeyNotFoundException>(async () => await client.DeployAsync(new ResourceModel(foreign, [])));

        await Should.ThrowAsync<KeyNotFoundException>(async () => await client.GetApplicationAsync(_application));
        using var missing = await raw.GetAsync("/tenants/test/applications/storefront");
        missing.StatusCode.ShouldBe(HttpStatusCode.NotFound);

        var web = CreateWebResource("api");
        await client.DeployAsync(new ResourceModelBuilder(_application).AddResource(web).Build());
        await Should.ThrowAsync<KeyNotFoundException>(async () => await client.GetApplicationAsync(foreign));
        client.AddResourceType<WebResource>();
        await Should.ThrowAsync<KeyNotFoundException>(async () =>
            await client.GetResourceAsync(new ResourceAddress(_application, ResourceId.GetWebAppId("missing"))));

        var resourcePath = "/tenants/test/applications/storefront/providers/cohesion.web/app/resources/api";
        using var extra = await raw.PatchAsync(resourcePath,
            Json("""{"revision":1,"changes":[],"unknown":false}"""));
        extra.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        using var nested = await raw.PatchAsync(resourcePath,
            Json("""{"revision":1,"changes":[{"property":"cors","value":{"unknown":false}}]}"""));
        nested.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        await Should.ThrowAsync<InvalidDataException>(async () =>
            await client.ChangeAsync(new ResourceChangeRequest(new ResourceAddress(_application, web.Id), 1,
                [new ResourcePropertyChange("cors", "unreadable")])));
    }

    [Fact(DisplayName = displayPrefix + "Bearer credential: Should require credentials, check application scope and filter the list")]
    public async Task Credentials_ShouldAuthorizeAndFilter()
    {
        await using var host = CreateBuilder().UseHttp(new IPEndPoint(IPAddress.Loopback, 0))
            .AddAccessProvider(new HttpTestAccessProvider()).Build();
        await ((IResourceManager)host).StartAsync();
        var endpoint = ToUri(host.HttpEndpoint.ShouldNotBeNull());
        using var missing = ResourceManagerClient.Create(endpoint, _tenant);
        using var refused = ResourceManagerClient.Create(endpoint, _tenant, "refused");
        using var granted = ResourceManagerClient.Create(endpoint, _tenant, "granted");

        var unauthorized = await Should.ThrowAsync<HttpRequestException>(async () => await missing.GetApplicationsAsync());
        unauthorized.StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
        await Should.ThrowAsync<UnauthorizedAccessException>(async () =>
            await refused.DeployAsync(new ResourceModel(_application, [])));

        var hidden = new ApplicationId(_tenant, "private");
        var last = new ApplicationId(_tenant, "last");
        (await granted.DeployAsync(new ResourceModel(_application, []))).Revision.ShouldBe(1);
        (await granted.DeployAsync(new ResourceModel(hidden, []))).Revision.ShouldBe(1);
        (await granted.DeployAsync(new ResourceModel(last, []))).Revision.ShouldBe(1);
        using var raw = new HttpClient { BaseAddress = endpoint };
        const string wrongTenantPath = "/tenants/foreign/applications/storefront";
        using var missingBoth = await raw.GetAsync(wrongTenantPath);
        await AssertErrorAsync(missingBoth, HttpStatusCode.Unauthorized, "credentialRequired");

        raw.DefaultRequestHeaders.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", "granted");
        using var wrongTenant = await raw.GetAsync(wrongTenantPath);
        await AssertErrorAsync(wrongTenant, HttpStatusCode.NotFound, "deploymentMissing");

        raw.DefaultRequestHeaders.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", "refused");
        using var forbidden = await raw.GetAsync("/tenants/test/applications/storefront");
        await AssertErrorAsync(forbidden, HttpStatusCode.Forbidden, "accessDenied");

        await Should.ThrowAsync<UnauthorizedAccessException>(async () => await granted.GetApplicationAsync(hidden));
        (await granted.GetApplicationAsync(_application)).Revision.ShouldBe(1);
        (await granted.GetApplicationsAsync()).Select(result => result.Application).ShouldBe([_application, last]);
        (await refused.GetApplicationsAsync()).ShouldBeEmpty();
    }

    [Fact(DisplayName = displayPrefix + "HTTP listener: Should require an access provider for non-loopback binds")]
    public void Build_NonLoopbackWithoutProvider_ShouldRefuse()
        => Should.Throw<InvalidOperationException>(() => CreateBuilder().UseHttp(new IPEndPoint(IPAddress.Any, 0)).Build());

    [Fact(DisplayName = displayPrefix + "Wire format: Should write IDs and diagnostic severity as strings")]
    public async Task WireFormat_ShouldWriteStrings()
    {
        await using var host = CreateBuilder().UseHttp(new IPEndPoint(IPAddress.Loopback, 0)).Build();
        await ((IResourceManager)host).StartAsync();
        using var raw = new HttpClient { BaseAddress = ToUri(host.HttpEndpoint.ShouldNotBeNull()) };
        const string path = "/tenants/test/applications/storefront";
        using var deploy = await raw.PutAsync(path, Json("""
            {"application":"tenants/test/applications/storefront","resources":[{"id":"cohesion.web/app/api","metadata":{"owner":"store"},"properties":{"program":{"projectPath":"web/app.csproj"}}}]}
            """));
        deploy.StatusCode.ShouldBe(HttpStatusCode.OK);
        (await deploy.Content.ReadAsStringAsync()).ShouldBe("""
            {"revision":1,"diagnostics":[{"severity":"warning","code":"TestWarning","message":"Applied with a warning.","path":null,"resource":"cohesion.web/app/api"}]}
            """);

        using var application = await raw.GetAsync(path);
        application.StatusCode.ShouldBe(HttpStatusCode.OK);
        (await application.Content.ReadAsStringAsync()).ShouldBe("""
            {"application":"tenants/test/applications/storefront","revision":1,"resources":[{"id":"cohesion.web/app/api","metadata":{"owner":"store"}}]}
            """);

        const string actions = path + "/providers/cohesion.web/app/resources/api/actions";
        using var action = await raw.PostAsync(actions + "/echo", Json("""{"revision":1,"input":"reply"}"""));
        action.StatusCode.ShouldBe(HttpStatusCode.OK);
        (await action.Content.ReadAsStringAsync()).ShouldBe("""{"output":"reply"}""");

        using var undeclared = await raw.PostAsync(actions + "/unknown", Json("""{"revision":1,"input":"reply"}"""));
        await AssertErrorAsync(undeclared, HttpStatusCode.BadRequest, "refused");

        using var missingReader = await raw.PostAsync(actions + "/structured", Json("""{"revision":1,"input":{}}"""));
        (await AssertErrorAsync(missingReader, HttpStatusCode.BadRequest, "invalidDocument"))
            .ShouldBe("Action 'structured' requires a resource model reader for its input.");
    }

    [Theory(DisplayName = displayPrefix + "HTTP address: Should refuse a standalone dot segment before sending")]
    [InlineData(".")]
    [InlineData("..")]
    public async Task Address_DotSegment_ShouldRefuse(string segment)
    {
        using var client = ResourceManagerClient.Create(new Uri("http://127.0.0.1"), _tenant);
        var id = new ResourceId("api", new ResourceCategory("test", segment));
        await Should.ThrowAsync<ArgumentException>(async () => await client.GetResourceAsync(new ResourceAddress(_application, id)));
        await Should.ThrowAsync<ArgumentException>(async () => await client.InvokeActionAsync(
            new ResourceActionRequest(_tenant, _application, ResourceId.GetWebAppId("api"), 1, segment, "input")));
    }

    [Fact(DisplayName = displayPrefix + "HTTP address: Should probe every permitted ASCII character and non-ASCII text")]
    public async Task Address_ShouldProbeEveryCategoryCharacter()
    {
        var characters = Enumerable.Range(0, 128).Select(static value => (char)value)
            .Where(static value => value is not ('/' or ' ' or '\t' or '\r' or '\n')).ToArray();
        const string unicode = "é雪🚀";
        var permitted = characters.Where(static value => value is not ('\0' or '#' or '?')).ToArray();
        var namespaces = permitted.Select(static value => $"probe{value}end")
            .Append($"probe{unicode}end").Append("all" + new string(permitted) + unicode).ToArray();
        var resources = namespaces.Select(ns => new HttpPathResource("api", new ResourceCategory(ns, "item"))).ToArray();
        var providers = resources.Select(resource => (IResourceManagerProvider)new HttpTestProvider(resource.Category)).ToArray();
        await using var host = ResourceManagerBuilder.Create().UseTenant(_tenant.Name).AddPlatform(new HttpTestPlatform(providers))
            .UseHttp(new IPEndPoint(IPAddress.Loopback, 0)).Build();
        await ((IResourceManager)host).StartAsync();

        var model = new ResourceModel(_application, resources.Select(resource => new ResourceDefinition(resource, [])).ToArray());
        (await host.DeployAsync(model)).Revision.ShouldBe(1);

        using var raw = new HttpClient { BaseAddress = ToUri(host.HttpEndpoint.ShouldNotBeNull()) };
        foreach (var resource in resources)
        {
            var path = $"/tenants/test/applications/storefront/providers/{Uri.EscapeDataString(resource.Category.Namespace)}/item/resources/api";
            using var response = await raw.GetAsync(path);
            response.StatusCode.ShouldBe(HttpStatusCode.OK, $"GET {path}");
            using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
            body.RootElement.GetProperty("resource").GetProperty("id").GetString().ShouldBe(resource.Id.Value, $"GET {path}");
        }

        await AssertConnectionEndsAsync(raw, "/tenants/test/applications/storefront/providers/probe%00end/item/resources/api");
        await AssertConnectionEndsAsync(raw, "/tenants/test/applications/storefront/providers/probe%23end/item/resources/api");
        await AssertConnectionEndsAsync(raw, "/tenants/test/applications/storefront/providers/probe%3Fend/item/resources/api");
    }

    [Theory(DisplayName = displayPrefix + "HTTP address: Should refuse unsupported path characters before sending")]
    [InlineData("\0")]
    [InlineData("#")]
    [InlineData("?")]
    [InlineData("/")]
    public async Task Address_UnsupportedCharacter_ShouldRefuse(string character)
    {
        using var client = ResourceManagerClient.Create(new Uri("http://127.0.0.1"), _tenant);
        if (character != "/")
        {
            var id = new ResourceId("api", new ResourceCategory($"probe{character}end", "item"));
            var pathError = await Should.ThrowAsync<ArgumentException>(async () =>
                await client.GetResourceAsync(new ResourceAddress(_application, id)));
            pathError.Message.ShouldContain("NUL, '#' or '?'");
        }

        var verbError = await Should.ThrowAsync<ArgumentException>(async () => await client.InvokeActionAsync(
            new ResourceActionRequest(_tenant, _application, ResourceId.GetWebAppId("api"), 1, $"echo{character}answer", "input")));
        verbError.Message.ShouldContain("an action verb cannot contain '/'");
    }

    [Fact(DisplayName = displayPrefix + "HTTP address: Should refuse a base path prefix and a foreign tenant before sending")]
    public async Task Address_PrefixAndForeignTenant_ShouldRefuse()
    {
        Should.Throw<ArgumentException>(() => ResourceManagerClient.Create(new Uri("http://127.0.0.1/tenants/test"), _tenant))
            .Message.ShouldContain("path prefix");
        using var client = ResourceManagerClient.Create(new Uri("http://127.0.0.1/"), _tenant);
        var tenant = new TenantId("foreign");
        var application = new ApplicationId(tenant, _application.Name);
        var address = new ResourceAddress(application, ResourceId.GetWebAppId("api"));
        var expected = "Tenant 'foreign' is not served by this resource manager.";

        (await Assert.ThrowsAsync<KeyNotFoundException>(() => client.DeployAsync(new ResourceModel(application, [])).AsTask())).Message.ShouldBe(expected);
        (await Assert.ThrowsAsync<KeyNotFoundException>(() => client.GetApplicationAsync(application).AsTask())).Message.ShouldBe(expected);
        (await Assert.ThrowsAsync<KeyNotFoundException>(() => client.GetResourceAsync(address).AsTask())).Message.ShouldBe(expected);
        (await Assert.ThrowsAsync<KeyNotFoundException>(() => client.ChangeAsync(Change(address, 1, "https://example.test")).AsTask())).Message.ShouldBe(expected);
        var action = new ResourceActionRequest(tenant, application, address.Resource, 1, "echo", "input");
        (await Assert.ThrowsAsync<KeyNotFoundException>(() => client.InvokeActionAsync(action).AsTask())).Message.ShouldBe(expected);
    }

    [Fact(DisplayName = displayPrefix + "HTTP refusals: Should match direct requests and distinguish malformed input")]
    public async Task Refusals_ObjectAndDocument_ShouldAgree()
    {
        await using var host = CreateBuilder().UseHttp(new IPEndPoint(IPAddress.Loopback, 0)).Build();
        await ((IResourceManager)host).StartAsync();
        var endpoint = ToUri(host.HttpEndpoint.ShouldNotBeNull());
        using var client = ResourceManagerClient.Create(endpoint, _tenant);
        using var raw = new HttpClient { BaseAddress = endpoint };
        var web = CreateWebResource("api");
        var immutable = CreateWebResource("immutable");
        immutable.AllowStateChange = false;
        await host.DeployAsync(new ResourceModelBuilder(_application).AddResource(web).AddResource(immutable).Build());

        var address = new ResourceAddress(_application, web.Id);
        var value = new WebCorsProperties();
        await CompareChangeAsync(new ResourceChangeRequest(new ResourceAddress(_application, immutable.Id), 1,
            [new ResourcePropertyChange("unknown", "ignored")]), "does not allow state change");
        await CompareChangeAsync(new ResourceChangeRequest(address, 1,
            [new ResourcePropertyChange("unknown", "ignored")]), "not writable");
        await CompareChangeAsync(new ResourceChangeRequest(address, 1,
            [new ResourcePropertyChange("cors", value), new ResourcePropertyChange("cors", "ignored")]), "more than once");

        var action = new ResourceActionRequest(_tenant, _application, web.Id, 1, "unknown", "input");
        var direct = await Should.ThrowAsync<InvalidOperationException>(() => host.InvokeActionAsync(action).AsTask());
        var remote = await Assert.ThrowsAsync<InvalidOperationException>(() => client.InvokeActionAsync(action).AsTask());
        remote.Message.ShouldBe(direct.Message);

        var wrongInput = action with { Action = "echo", Input = 42 };
        var directInput = await Should.ThrowAsync<ArgumentException>(() => host.InvokeActionAsync(wrongInput).AsTask());
        var remoteInput = await Assert.ThrowsAsync<InvalidDataException>(() => client.InvokeActionAsync(wrongInput).AsTask());
        remoteInput.Message.ShouldBe(directInput.Message);
        remoteInput.Message.ShouldNotContain("Parameter");
        using var wrongInputResponse = await raw.PostAsync("/tenants/test/applications/storefront/providers/cohesion.web/app/resources/api/actions/echo",
            Json("""{"revision":1,"input":42}"""));
        (await AssertErrorAsync(wrongInputResponse, HttpStatusCode.BadRequest, "invalidDocument")).ShouldBe(directInput.Message);

        var empty = new ResourceChangeRequest(address, 1, []);
        var directEmpty = await Should.ThrowAsync<ArgumentException>(() => host.ChangeAsync(empty).AsTask());
        var remoteEmpty = await Assert.ThrowsAsync<ArgumentException>(() => client.ChangeAsync(empty).AsTask());
        remoteEmpty.Message.ShouldBe(directEmpty.Message);
        remoteEmpty.Message.ShouldNotContain("Parameter");

        const string resourcePath = "/tenants/test/applications/storefront/providers/cohesion.web/app/resources/api";
        var nameless = new ResourceChangeRequest(address, 1, [new ResourcePropertyChange("", value)]);
        var directNameless = await Should.ThrowAsync<ArgumentException>(() => host.ChangeAsync(nameless).AsTask());
        using var noProperty = await raw.PatchAsync(resourcePath, Json("""{"revision":1,"changes":[{"value":{}}]}"""));
        (await AssertErrorAsync(noProperty, HttpStatusCode.BadRequest, "argument")).ShouldBe(directNameless.Message);

        var valueless = new ResourceChangeRequest(address, 1, [new ResourcePropertyChange("cors", null)]);
        var directValueless = await Should.ThrowAsync<ArgumentException>(() => host.ChangeAsync(valueless).AsTask());
        var remoteValueless = await Assert.ThrowsAsync<ArgumentException>(() => client.ChangeAsync(valueless).AsTask());
        remoteValueless.Message.ShouldBe(directValueless.Message);
        using var noValue = await raw.PatchAsync(resourcePath, Json("""{"revision":1,"changes":[{"property":"cors"}]}"""));
        (await AssertErrorAsync(noValue, HttpStatusCode.BadRequest, "argument")).ShouldBe(directValueless.Message);

        async Task CompareChangeAsync(ResourceChangeRequest request, string messagePart)
        {
            var local = await Should.ThrowAsync<InvalidOperationException>(() => host.ChangeAsync(request).AsTask());
            var overHttp = await Assert.ThrowsAsync<InvalidOperationException>(() => client.ChangeAsync(request).AsTask());
            local.Message.ShouldContain(messagePart, Case.Insensitive);
            overHttp.Message.ShouldBe(local.Message);
        }
    }

    [Theory(DisplayName = displayPrefix + "HTTP faults: Should hide provider exceptions and response serialization failures")]
    [InlineData("argument")]
    [InlineData("missing")]
    [InlineData("access")]
    [InlineData("document")]
    [InlineData("operation")]
    [InlineData("output")]
    public async Task Faults_ShouldReturnGenericServerError(string fault)
    {
        var provider = new HttpTestProvider(ResourceCategory.WebApp)
        {
            ActionResult = () => fault switch
            {
                "argument" => throw new ArgumentException("provider failure"),
                "missing" => throw new KeyNotFoundException("provider failure"),
                "access" => throw new UnauthorizedAccessException("provider failure"),
                "document" => throw new InvalidDataException("provider failure"),
                "operation" => throw new InvalidOperationException("provider failure"),
                _ => new ResourceActionResult(1m)
            }
        };
        await using var host = ResourceManagerBuilder.Create().UseTenant(_tenant.Name).AddPlatform(new HttpTestPlatform(provider))
            .UseHttp(new IPEndPoint(IPAddress.Loopback, 0)).Build();
        await ((IResourceManager)host).StartAsync();
        await host.DeployAsync(new ResourceModelBuilder(_application).AddResource(CreateWebResource("api")).Build());

        using var raw = new HttpClient { BaseAddress = ToUri(host.HttpEndpoint.ShouldNotBeNull()) };
        using var response = await raw.PostAsync("/tenants/test/applications/storefront/providers/cohesion.web/app/resources/api/actions/echo",
            Json("""{"revision":1,"input":"hello"}"""));
        (await AssertErrorAsync(response, HttpStatusCode.InternalServerError, "serverError"))
            .ShouldBe("The resource manager could not complete the request.");
    }

    // Pins the known HTTP/1.1 defect where %00, %23 and %3F close the connection before the server sends a 400.
    // Change the three calls to assert 400 when the library sends a response.
    private static async Task AssertConnectionEndsAsync(HttpClient client, string path)
    {
        var exception = await Assert.ThrowsAsync<HttpRequestException>(() => client.GetAsync(path));
        exception.InnerException.ShouldBeOfType<HttpIOException>($"GET {path}").HttpRequestError.ShouldBe(HttpRequestError.ResponseEnded);
    }

    private static async Task<string> AssertErrorAsync(HttpResponseMessage response, HttpStatusCode status, string code)
    {
        response.StatusCode.ShouldBe(status);
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        body.RootElement.GetProperty("code").GetString().ShouldBe(code);
        var message = body.RootElement.GetProperty("message").GetString().ShouldNotBeNull();
        message.ShouldNotContain(" (Parameter '");
        return message;
    }

    private static ResourceManagerBuilder CreateBuilder()
        => ResourceManagerBuilder.Create().UseTenant(_tenant.Name)
            .AddPlatform(new HttpTestPlatform(new HttpTestProvider(ResourceCategory.WebApp), new HttpTestProvider(HttpPathResource.PathCategory)))
            .AddResourceType<WebResource>().AddResourceType<HttpPathResource>();

    private static WebResource CreateWebResource(ResourceName name)
        => new(name) { Properties = { Program = new ProgramInfo { ProjectPath = "web/app.csproj" } } };

    private static ResourceChangeRequest Change(ResourceAddress address, long revision, string origin)
        => new(address, revision, [new ResourcePropertyChange("cors", new WebCorsProperties { AllowedOrigins = { origin } })]);

    private static Uri ToUri(IPEndPoint endpoint) => new UriBuilder("http", endpoint.Address.ToString(), endpoint.Port).Uri;

    private static StringContent Json(string body) => new(body, Encoding.UTF8, "application/json");
}
