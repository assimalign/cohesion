using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Fabric.ResourceManager.Actions;
using Assimalign.Cohesion.Fabric.ResourceManager.Hosting.Tests.TestObjects;
using Assimalign.Cohesion.Fabric.ResourceManager.Provider;
using Assimalign.Cohesion.Fabric.Serialization;
using Assimalign.Cohesion.Fabric.Web;

namespace Assimalign.Cohesion.Fabric.ResourceManager.Hosting.Tests;

public sealed class ResourceManagerHttpTests
{
    private const string Prefix = "Cohesion Test [Fabric.ResourceManager.Hosting] - HTTP: Should ";
    private static readonly TenantId _tenant = new("contoso");
    private static readonly ApplicationId _application = new(_tenant, "storefront");

    [Theory(DisplayName = Prefix + "deploy, read, patch, invoke and delete either scope through the caller view")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Request_WithBearerCredential_ShouldUseSharedOperations(bool tenant)
    {
        ResourceScope scope = tenant ? _tenant : _application;
        var access = new TestAccessProvider(true);
        var provider = new RecordingProvider(ResourceCategory.WebApp, []);
        var model = Model(scope);
        var address = new ResourceAddress(scope, model.Definitions[0].Resource.Id);
        var path = scope.GetPath();
        await using var manager = Builder(provider).AddAccessProvider(access)
            .AddPatchContract<WebResourceProperties>(ResourceCategory.WebApp, patch => patch.Value<ProgramInfo>("program",
                (_, value) => new ProgramInfo { ProjectPath = value.GetString() }, (writer, value) => writer.WriteStringValue(value.ProjectPath)))
            .UsePipeline(pipeline => pipeline.UseTenantAction(ResourceCategory.WebApp, "tag", TagAsync)
                .UseApplicationAction(ResourceCategory.WebApp, "tag", TagAsync)).Build();
        await manager.StartAsync();
        using var client = Client(manager);
        var body = await WriteAsync(model);
        using var missing = await client.PostAsync(path, Json(body));
        missing.StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
        JsonElement.Parse(await missing.Content.ReadAsByteArrayAsync()).GetProperty("code").GetString().ShouldBe("credentialRequired");
        (await manager.DeployAsync(model)).Value.ShouldBeOfType<ResourceManagerError>().Code.ShouldBe("credentialRequired");
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", "accepted");

        using var post = await client.PostAsync(path, Json(body));
        post.StatusCode.ShouldBe(HttpStatusCode.OK);
        var published = JsonElement.Parse(await post.Content.ReadAsByteArrayAsync());
        published.GetProperty("scope").GetString().ShouldBe(path);
        published.GetProperty("revision").GetInt64().ShouldBe(1);
        post.Headers.ETag.ShouldNotBeNull().Tag.ShouldBe("\"1\"");
        using var scopeRead = await client.GetAsync(path);
        scopeRead.EnsureSuccessStatusCode();
        scopeRead.Headers.ETag.ShouldBe(post.Headers.ETag);
        var summary = JsonElement.Parse(await scopeRead.Content.ReadAsByteArrayAsync());
        summary.GetProperty("scope").GetString().ShouldBe(path);
        summary.GetProperty("revision").GetInt64().ShouldBe(1);
        summary.GetProperty("resources")[0].GetProperty("id").GetString().ShouldBe(address.Resource.Value);
        var list = JsonElement.Parse(await client.GetStringAsync(_tenant.Value + "/applications"));
        list.GetArrayLength().ShouldBe(tenant ? 0 : 1);

        using var unknown = await client.PatchAsync(address.Value, Json("""{"revision":1,"changes":[],"extra":true}"""));
        unknown.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        using var patch = await client.PatchAsync(address.Value,
            Json("""{"revision":1,"changes":[{"property":"program","value":"patched.csproj"}]}"""));
        patch.StatusCode.ShouldBe(HttpStatusCode.OK);
        JsonElement.Parse(await patch.Content.ReadAsByteArrayAsync()).GetProperty("revision").GetInt64().ShouldBe(2);
        patch.Headers.ETag.ShouldNotBeNull().Tag.ShouldBe("\"2\"");
        using var resourceRead = await client.GetAsync(address.Value);
        resourceRead.EnsureSuccessStatusCode();
        resourceRead.Headers.ETag.ShouldBe(patch.Headers.ETag);
        var read = JsonElement.Parse(await resourceRead.Content.ReadAsByteArrayAsync());
        read.GetProperty("resource").GetProperty("properties").GetProperty("program").GetProperty("projectPath")
            .GetString().ShouldBe("patched.csproj");
        using var invalidAction = await client.PostAsync(address.Value + "/actions/tag", Json("""{"revision":2,"input":"x","extra":0}"""));
        invalidAction.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        using var action = await client.PostAsync(address.Value + "/actions/tag", Json("""{"revision":2,"input":"changed"}"""));
        action.StatusCode.ShouldBe(HttpStatusCode.OK);
        action.Headers.ETag.ShouldNotBeNull().Tag.ShouldBe("\"3\"");
        var result = JsonElement.Parse(await action.Content.ReadAsByteArrayAsync());
        result.GetProperty("revision").GetInt64().ShouldBe(3);
        result.GetProperty("resource").GetProperty("metadata").GetProperty("tag").GetString().ShouldBe("changed");
        (await manager.AsCaller("accepted").GetResourceAsync(address)).Value.ShouldBeOfType<ResourceReadResult>()
            .Resource.Metadata["tag"].ShouldBe("changed");

        client.DefaultRequestHeaders.IfMatch.Add(new EntityTagHeaderValue("\"3\""));
        using var deleted = await client.DeleteAsync(path);
        deleted.StatusCode.ShouldBe(HttpStatusCode.OK);
        deleted.Headers.ETag.ShouldBe(action.Headers.ETag);
        using var absent = await client.GetAsync(path);
        absent.StatusCode.ShouldBe(HttpStatusCode.NotFound);
        access.Checks.ShouldAllBe(check => check.Credential == "accepted");
        access.Checks.ShouldContain(("accepted", "cohesion.fabric/application/deploy", (object)path));
        access.Checks.ShouldContain(("accepted", "cohesion.fabric/application/read", (object)path));
        access.Checks.ShouldContain(("accepted", "cohesion.web/app/read", (object)address));
        access.Checks.ShouldContain(("accepted", "cohesion.web/app/write", (object)address));
        access.Checks.ShouldContain(("accepted", "cohesion.web/app/actions/tag", (object)address));
        await manager.StopAsync();

        static Task<ResourceActionResult> TagAsync(ResourceActionContext action, System.Threading.CancellationToken cancellationToken)
        {
            action.Credential.ShouldBe("accepted");
            action.Resource.Metadata["tag"] = action.Input.GetString()!;
            return Task.FromResult<ResourceActionResult>(action.Resource);
        }
    }

    [Theory(DisplayName = Prefix + "reject mismatched, unknown and stale documents before provider calls")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DeployAsync_WithStaleRevision_ShouldReturnPreconditionFailedWithoutEffects(bool tenant)
    {
        ResourceScope scope = tenant ? _tenant : _application;
        ResourceScope other = tenant ? _application : _tenant;
        var log = new List<string>();
        await using var manager = Builder(new RecordingProvider(ResourceCategory.WebApp, log)).Build();
        await manager.StartAsync();
        using var client = Client(manager);
        var path = scope.GetPath();
        var body = await WriteAsync(Model(scope));
        using var mismatch = await client.PostAsync(other.GetPath(), Json(body));
        mismatch.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        JsonElement.Parse(await mismatch.Content.ReadAsByteArrayAsync()).GetProperty("code").GetString().ShouldBe("scopeMismatch");
        using var bad = await client.PostAsync(path, Json(body.Insert(1, "\"unexpected\":true,")));
        bad.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        JsonElement.Parse(await bad.Content.ReadAsByteArrayAsync()).GetProperty("code").GetString().ShouldBe("invalidDocument");
        log.ShouldBeEmpty();

        client.DefaultRequestHeaders.IfMatch.Add(new EntityTagHeaderValue("\"0\""));
        using var ok = await client.PostAsync(path, Json(body));
        ok.StatusCode.ShouldBe(HttpStatusCode.OK);
        log.Clear();
        using var stale = await client.PostAsync(path, Json(body));
        stale.StatusCode.ShouldBe(HttpStatusCode.PreconditionFailed);
        JsonElement.Parse(await stale.Content.ReadAsByteArrayAsync()).GetProperty("code").GetString().ShouldBe("revisionConflict");
        using var staleDelete = await client.DeleteAsync(path);
        staleDelete.StatusCode.ShouldBe(HttpStatusCode.PreconditionFailed);
        log.ShouldBeEmpty();
        (await manager.GetScopeAsync(scope)).Value.ShouldBeOfType<ResourceScopeResult>().Revision.ShouldBe(1);
        (await manager.GetScopeAsync(other)).Value.ShouldBeOfType<ResourceManagerError>().Code.ShouldBe("deploymentMissing");
        await manager.StopAsync();
    }

    [Fact(DisplayName = Prefix + "refuse denied credentials before providers and require access checks off loopback")]
    public async Task DeployAsync_WithDeniedBearer_ShouldReturnForbidden()
    {
        var provider = new RecordingProvider(ResourceCategory.WebApp, []);
        Should.Throw<InvalidOperationException>(() => Builder(provider).UseHttp(new IPEndPoint(IPAddress.Any, 0)).Build());
        await using var manager = Builder(provider).AddAccessProvider(new TestAccessProvider(false)).Build();
        await manager.StartAsync();
        using var client = Client(manager);
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", "denied");
        using var response = await client.PostAsync(_tenant.Value, Json(await WriteAsync(Model(_tenant))));
        response.StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        JsonElement.Parse(await response.Content.ReadAsByteArrayAsync()).GetProperty("code").GetString().ShouldBe("accessDenied");
        provider.Reconciled.ShouldBeEmpty();
        await manager.StopAsync();
    }

    [Theory(DisplayName = Prefix + "reject a pre-delete If-Match after an absent scope is redeployed")]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task DeployAsync_AfterDelete_ShouldRejectTheOldETag(bool file, bool tenant)
    {
        ResourceScope scope = tenant ? _tenant : _application;
        var directory = Directory.CreateTempSubdirectory();
        var log = new List<string>();
        var builder = Builder(new RecordingProvider(ResourceCategory.WebApp, log));
        if (file)
        {
            builder.UseFileStore(directory.FullName);
        }
        try
        {
            await using var manager = builder.Build();
            await manager.StartAsync();
            using var client = Client(manager);
            var path = scope.GetPath();
            var body = await WriteAsync(Model(scope));

            using var first = await client.PostAsync(path, Json(body));
            first.Headers.ETag.ShouldNotBeNull().Tag.ShouldBe("\"1\"");
            using var second = await client.PostAsync(path, Json(body));
            var oldTag = second.Headers.ETag.ShouldNotBeNull();
            oldTag.Tag.ShouldBe("\"2\"");
            client.DefaultRequestHeaders.IfMatch.Add(oldTag);
            using var deleted = await client.DeleteAsync(path);
            deleted.StatusCode.ShouldBe(HttpStatusCode.OK);
            deleted.Headers.ETag.ShouldBe(oldTag);
            client.DefaultRequestHeaders.IfMatch.Clear();
            using var missing = await client.GetAsync(path);
            missing.StatusCode.ShouldBe(HttpStatusCode.NotFound);
            missing.Headers.ETag.ShouldBeNull();
            JsonElement.Parse(await missing.Content.ReadAsByteArrayAsync()).GetProperty("code").GetString().ShouldBe("deploymentMissing");
            client.DefaultRequestHeaders.IfMatch.Add(new EntityTagHeaderValue("\"0\""));
            using var third = await client.PostAsync(path, Json(body));
            third.StatusCode.ShouldBe(HttpStatusCode.OK);
            third.Headers.ETag.ShouldNotBeNull().Tag.ShouldBe("\"3\"");
            JsonElement.Parse(await third.Content.ReadAsByteArrayAsync()).GetProperty("revision").GetInt64().ShouldBe(3);
            log.Clear();

            client.DefaultRequestHeaders.IfMatch.Clear();
            client.DefaultRequestHeaders.IfMatch.Add(oldTag);
            using var stale = await client.PostAsync(path, Json(body));
            stale.StatusCode.ShouldBe(HttpStatusCode.PreconditionFailed);
            JsonElement.Parse(await stale.Content.ReadAsByteArrayAsync()).GetProperty("code").GetString().ShouldBe("revisionConflict");
            log.ShouldBeEmpty();

            using var absent = await client.GetAsync(path + "/providers/cohesion.web/app/resources/absent");
            absent.StatusCode.ShouldBe(HttpStatusCode.NotFound);
            JsonElement.Parse(await absent.Content.ReadAsByteArrayAsync()).GetProperty("code").GetString().ShouldBe("resourceMissing");
            await manager.StopAsync();
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Theory(DisplayName = Prefix + "return 422 and a safe resource diagnostic for provider and action failures")]
    [InlineData("plan", "reconcileFailed", "ProviderFailed")]
    [InlineData("reconcile", "reconcileFailed", "ProviderFailed")]
    [InlineData("release", "releaseIncomplete", "ProviderFailed")]
    [InlineData("action", "actionFailed", "ActionFailed")]
    [InlineData("patch", "reconcileFailed", "ProviderFailed")]
    public async Task Request_WithThrowingProviderOrAction_ShouldReturnUnprocessableEntity(string operation, string code, string diagnostic)
    {
        const string detail = "private provider exception";
        var model = Model(_tenant);
        var address = new ResourceAddress(_tenant, model.Definitions[0].Resource.Id);
        var active = false;
        var operations = new List<string>();
        var provider = new RecordingProvider(ResourceCategory.WebApp, operations)
        {
            Plan = _ => active && operation == "plan" ? throw new ArgumentException(detail) : new ProviderResourcePlan(),
            Reconcile = _ => active && operation is "reconcile" or "patch"
                ? throw new InvalidDataException(detail)
                : new ProviderResourceReconcileResult { State = ProviderResourceReconcileState.Ready },
            Release = _ => active && operation == "release" ? throw new InvalidDataException(detail) : true
        };
        await using var manager = Builder(provider).AddPatchContract<WebResourceProperties>(ResourceCategory.WebApp,
                patch => patch.Value<ProgramInfo>("program", (_, value) => new ProgramInfo { ProjectPath = value.GetString() },
                    (writer, value) => writer.WriteStringValue(value.ProjectPath)))
            .UsePipeline(pipeline => pipeline.UseTenantAction(ResourceCategory.WebApp, "fail",
                (_, _) => throw new ArgumentException(detail))).Build();
        await manager.StartAsync();
        using var client = Client(manager);
        var path = model.Scope.GetPath();
        var body = await WriteAsync(model);
        using var published = await client.PostAsync(path, Json(body));
        published.StatusCode.ShouldBe(HttpStatusCode.OK);
        active = true;

        using var response = operation switch
        {
            "action" => await client.PostAsync(address.Value + "/actions/fail", Json("""{"revision":1,"input":null}""")),
            "release" => await client.DeleteAsync(path),
            "patch" => await client.PatchAsync(address.Value, Json("""{"revision":1,"changes":[{"property":"program","value":"next.csproj"}]}""")),
            _ => await client.PostAsync(path, Json(body))
        };

        response.StatusCode.ShouldBe(HttpStatusCode.UnprocessableEntity);
        var text = await response.Content.ReadAsStringAsync();
        text.ShouldNotContain(detail);
        var error = JsonElement.Parse(text);
        error.GetProperty("code").GetString().ShouldBe(code);
        var failure = error.GetProperty("diagnostics")[0];
        failure.GetProperty("code").GetString().ShouldBe(diagnostic);
        failure.GetProperty("severity").GetString().ShouldBe("error");
        failure.GetProperty("resource").GetString().ShouldBe(address.Resource.Value);
        const int revision = 1;
        error.GetProperty("revision").GetInt64().ShouldBe(revision);
        (await manager.GetScopeAsync(_tenant)).Value.ShouldBeOfType<ResourceScopeResult>().Revision.ShouldBe(revision);
        if (operation == "release")
        {
            var snapshot = (await manager.Context.Store.GetAsync(_tenant)).ShouldNotBeNull();
            snapshot.PendingReleases.ShouldHaveSingleItem().Id.ShouldBe(address.Resource);
            snapshot.Resources.ShouldHaveSingleItem().Id.ShouldBe(address.Resource);
            active = false;
            operations.Clear();
            client.DefaultRequestHeaders.IfMatch.Add(new EntityTagHeaderValue("\"1\""));
            using var retry = await client.DeleteAsync(path);
            retry.StatusCode.ShouldBe(HttpStatusCode.OK);
            operations.ShouldBe(["release api"]);
            (await manager.Context.Store.GetAsync(_tenant)).ShouldBeNull();
        }
        await manager.StopAsync();
    }

    [Fact(DisplayName = Prefix + "accept the same If-Match after a failed upgrade")]
    public async Task DeployAsync_WithFailedUpgrade_ShouldAcceptRetryWithTheSameIfMatch()
    {
        var model = Model(_tenant);
        var second = new WebResource("second");
        second.Properties!.Program = new ProgramInfo { ProjectPath = "second.csproj" };
        var upgrade = new ResourceModelBuilder(_tenant).AddResource(model.Definitions[0].Resource).AddResource(second).Build();
        var fail = true;
        var log = new List<string>();
        var provider = new RecordingProvider(ResourceCategory.WebApp, log)
        {
            Reconcile = context => new ProviderResourceReconcileResult
            {
                State = fail && context.Resource.Id == second.Id ? ProviderResourceReconcileState.Failed : ProviderResourceReconcileState.Ready
            }
        };
        await using var manager = Builder(provider).Build();
        await manager.StartAsync();
        using var client = Client(manager);
        using var first = await client.PostAsync(_tenant.Value, Json(await WriteAsync(model)));
        client.DefaultRequestHeaders.IfMatch.Add(first.Headers.ETag.ShouldNotBeNull());
        var body = await WriteAsync(upgrade);

        using var failed = await client.PostAsync(_tenant.Value, Json(body));

        failed.StatusCode.ShouldBe(HttpStatusCode.UnprocessableEntity);
        JsonElement.Parse(await failed.Content.ReadAsByteArrayAsync()).GetProperty("revision").GetInt64().ShouldBe(1);
        log[^1].ShouldBe("release second");
        log.ShouldNotContain("release api");
        fail = false;
        using var retried = await client.PostAsync(_tenant.Value, Json(body));
        retried.StatusCode.ShouldBe(HttpStatusCode.OK);
        retried.Headers.ETag.ShouldNotBeNull().Tag.ShouldBe("\"2\"");
        await manager.StopAsync();
    }

    [Theory(DisplayName = Prefix + "return 200 with warnings when a committed replacement leaves a pending release")]
    [InlineData(true, "ProviderFailed")]
    [InlineData(false, "ReleaseIncomplete")]
    public async Task DeployAsync_WithUnconfirmedRelease_ShouldReturnSuccessWithWarnings(bool throws, string code)
    {
        const string detail = "private release failure";
        var model = Model(_tenant);
        var provider = new RecordingProvider(ResourceCategory.WebApp, [])
        {
            Release = _ => throws ? throw new IOException(detail) : false
        };
        await using var manager = Builder(provider).Build();
        await manager.StartAsync();
        using var client = Client(manager);
        using var first = await client.PostAsync(_tenant.Value, Json(await WriteAsync(model)));
        client.DefaultRequestHeaders.IfMatch.Add(first.Headers.ETag.ShouldNotBeNull());

        using var replacement = await client.PostAsync(_tenant.Value, Json(await WriteAsync(new ResourceModel(_tenant, []))));

        replacement.StatusCode.ShouldBe(HttpStatusCode.OK);
        replacement.Headers.ETag.ShouldNotBeNull().Tag.ShouldBe("\"2\"");
        var text = await replacement.Content.ReadAsStringAsync();
        text.ShouldNotContain(detail);
        var response = JsonElement.Parse(text);
        response.GetProperty("revision").GetInt64().ShouldBe(2);
        var warning = response.GetProperty("diagnostics")[0];
        warning.GetProperty("code").GetString().ShouldBe(code);
        warning.GetProperty("severity").GetString().ShouldBe("warning");
        var snapshot = (await manager.Context.Store.GetAsync(_tenant)).ShouldNotBeNull();
        snapshot.Resources.ShouldBeEmpty();
        snapshot.PendingReleases.ShouldHaveSingleItem().Id.ShouldBe(model.Definitions[0].Resource.Id);
        await manager.StopAsync();
    }

    [Theory(DisplayName = Prefix + "report corrupt snapshots as store failures on reads and writes")]
    [InlineData("json")]
    [InlineData("foreign")]
    [InlineData("missing")]
    [InlineData("manifest")]
    [InlineData("resource")]
    public async Task Request_WithCorruptSnapshot_ShouldReturnStoreFailureLocallyAndOverHttp(string corruption)
    {
        var directory = Directory.CreateTempSubdirectory();
        var model = Model(_tenant);
        var address = new ResourceAddress(_tenant, model.Definitions[0].Resource.Id);
        var log = new List<string>();
        try
        {
            await using var manager = Builder(new RecordingProvider(ResourceCategory.WebApp, log)).UseFileStore(directory.FullName).Build();
            await manager.StartAsync();
            using var client = Client(manager);
            (await manager.DeployAsync(model)).Value.ShouldBeOfType<ResourceDeployResult>();
            var path = directory.GetFiles("scope-*.json").ShouldHaveSingleItem().FullName;
            var document = await File.ReadAllTextAsync(path);
            var manifest = JsonElement.Parse(document).GetProperty("manifest").GetRawText();
            var damaged = corruption switch
            {
                "json" => "{",
                "resource" => document.Replace(JsonElement.Parse(document).GetProperty("resources")[0]
                    .GetProperty("resource").GetRawText(), "{}", StringComparison.Ordinal),
                "foreign" => document.Replace(_tenant.Value, "tenants/foreign", StringComparison.Ordinal),
                "missing" => document.Replace(manifest, (await WriteAsync(new ResourceModel(_tenant, []))).Trim(), StringComparison.Ordinal),
                _ => document.Replace(manifest, """{"scope":"tenants/contoso","definitions":42}""", StringComparison.Ordinal)
            };
            damaged.ShouldNotBe(document);
            await File.WriteAllTextAsync(path, damaged);
            log.Clear();

            (await manager.GetScopeAsync(_tenant)).Value.ShouldBeOfType<ResourceManagerError>().Code.ShouldBe("storeFailure");
            (await manager.GetResourceAsync(address)).Value.ShouldBeOfType<ResourceManagerError>().Code.ShouldBe("storeFailure");
            (await manager.ListScopesAsync()).Value.ShouldBeOfType<ResourceManagerError>().Code.ShouldBe("storeFailure");
            (await manager.DeployAsync(model, 1)).Value.ShouldBeOfType<ResourceManagerError>().Code.ShouldBe("storeFailure");
            (await manager.DeleteAsync(_tenant, 1)).Value.ShouldBeOfType<ResourceManagerError>().Code.ShouldBe("storeFailure");
            (await manager.InvokeActionAsync(address, "check", JsonElement.Parse("null"), 1)).Value
                .ShouldBeOfType<ResourceManagerError>().Code.ShouldBe("storeFailure");
            foreach (var route in new[] { _tenant.Value, address.Value, _tenant.Value + "/applications" })
            {
                using var read = await client.GetAsync(route);
                await AssertStoreFailureAsync(read);
            }
            using var write = await client.PostAsync(_tenant.Value, Json(await WriteAsync(model)));
            await AssertStoreFailureAsync(write);
            using var patch = await client.PatchAsync(address.Value, Json("""{"revision":1,"changes":[]}"""));
            await AssertStoreFailureAsync(patch);
            log.ShouldBeEmpty();
            (await File.ReadAllTextAsync(path)).ShouldBe(damaged);
            await manager.StopAsync();
        }
        finally
        {
            directory.Delete(recursive: true);
        }

        static async Task AssertStoreFailureAsync(HttpResponseMessage response)
        {
            response.StatusCode.ShouldBe(HttpStatusCode.InternalServerError);
            JsonElement.Parse(await response.Content.ReadAsByteArrayAsync()).GetProperty("code").GetString().ShouldBe("storeFailure");
        }
    }

    [Theory(DisplayName = Prefix + "report unreadable or foreign tombstones as store failures before reconciliation")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DeployAsync_WithInvalidTombstone_ShouldReturnStoreFailureBeforeEffects(bool foreign)
    {
        var directory = Directory.CreateTempSubdirectory();
        var model = Model(_tenant);
        var log = new List<string>();
        try
        {
            await using var manager = Builder(new RecordingProvider(ResourceCategory.WebApp, log)).UseFileStore(directory.FullName).Build();
            (await manager.DeployAsync(model)).Value.ShouldBeOfType<ResourceDeployResult>();
            (await manager.DeleteAsync(_tenant, 1)).Value.ShouldBeOfType<ResourceDeployResult>();
            var path = directory.GetFiles("*.deleted", SearchOption.AllDirectories).ShouldHaveSingleItem().FullName;
            var body = foreign ? """{"scope":"tenants/foreign","revision":1}""" : "{";
            await File.WriteAllTextAsync(path, body);
            log.Clear();
            await manager.StartAsync();
            using var client = Client(manager);

            var local = await manager.DeployAsync(model, 0);
            using var response = await client.PostAsync(_tenant.Value, Json(await WriteAsync(model)));

            local.Value.ShouldBeOfType<ResourceManagerError>().Code.ShouldBe("storeFailure");
            response.StatusCode.ShouldBe(HttpStatusCode.InternalServerError);
            JsonElement.Parse(await response.Content.ReadAsByteArrayAsync()).GetProperty("code").GetString().ShouldBe("storeFailure");
            log.ShouldBeEmpty();
            (await File.ReadAllTextAsync(path)).ShouldBe(body);
            (await manager.GetScopeAsync(_tenant)).Value.ShouldBeOfType<ResourceManagerError>().Code.ShouldBe("deploymentMissing");
            await manager.StopAsync();
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Theory(DisplayName = Prefix + "distinguish action argument errors from undeclared actions")]
    [InlineData("check", "argument")]
    [InlineData("undeclared", "refused")]
    public async Task InvokeActionAsync_WithRejectedAction_ShouldReturnBadRequest(string verb, string code)
    {
        var model = Model(_tenant);
        var address = new ResourceAddress(_tenant, model.Definitions[0].Resource.Id);
        await using var manager = Builder(new RecordingProvider(ResourceCategory.WebApp, []))
            .UsePipeline(pipeline => pipeline.UseTenantAction(ResourceCategory.WebApp, "check", (_, _) =>
                Task.FromResult<ResourceActionResult>(new ResourceActionError("argument", "Missing input.")))).Build();
        await manager.StartAsync();
        (await manager.DeployAsync(model)).Value.ShouldBeOfType<ResourceDeployResult>();
        using var client = Client(manager);

        using var response = await client.PostAsync(address.Value + "/actions/" + verb, Json("""{"revision":1,"input":null}"""));

        response.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        JsonElement.Parse(await response.Content.ReadAsByteArrayAsync()).GetProperty("code").GetString().ShouldBe(code);
        (await manager.GetScopeAsync(_tenant)).Value.ShouldBeOfType<ResourceScopeResult>().Revision.ShouldBe(1);
    }

    [Fact(DisplayName = Prefix + "report missing providers as model admission errors")]
    public async Task DeployAsync_WithoutProvider_ShouldReturnInvalidModel()
    {
        await using var manager = Builder(new RecordingProvider(TestResource.Owners, [])).Build();
        await manager.StartAsync();
        using var client = Client(manager);

        using var result = await client.PostAsync(_tenant.Value, Json(await WriteAsync(Model(_tenant))));

        result.StatusCode.ShouldBe(HttpStatusCode.UnprocessableEntity);
        var error = JsonElement.Parse(await result.Content.ReadAsByteArrayAsync());
        error.GetProperty("code").GetString().ShouldBe("invalidModel");
        error.GetProperty("diagnostics")[0].GetProperty("code").GetString().ShouldBe("ProviderMissing");
    }

    [Theory(DisplayName = Prefix + "recover new effects and keep programming errors distinct from store failures and bad requests")]
    [InlineData("invalidOperation")]
    [InlineData("argument")]
    [InlineData("json")]
    public async Task DeployAsync_WithUnexpectedCommitException_ShouldRecoverAndReportServerError(string kind)
    {
        const string detail = "private commit detail";
        Exception failure = kind switch
        {
            "argument" => new ArgumentException(detail),
            "json" => new JsonException(detail),
            _ => new InvalidOperationException(detail)
        };
        var store = new RejectingStore { CommitException = failure };
        var log = new List<string>();
        var model = Model(_tenant);
        await using var manager = Builder(new RecordingProvider(ResourceCategory.WebApp, log)).UseStore(store).Build();
        await manager.StartAsync();
        using var client = Client(manager);

        var local = await Should.ThrowAsync<Exception>(() => manager.DeployAsync(model, 0).AsTask());
        local.ShouldBeSameAs(failure);
        log.ShouldBe(["plan api", "reconcile api", "release api"]);
        (await store.GetAsync(_tenant)).ShouldBeNull();
        log.Clear();
        using var response = await client.PostAsync(_tenant.Value, Json(await WriteAsync(model)));

        response.StatusCode.ShouldBe(HttpStatusCode.InternalServerError);
        var body = await response.Content.ReadAsStringAsync();
        JsonElement.Parse(body).GetProperty("code").GetString().ShouldBe("serverError");
        body.ShouldNotContain(detail);
        log.ShouldBe(["plan api", "reconcile api", "release api"]);
        (await store.GetAsync(_tenant)).ShouldBeNull();
    }

    private static ResourceManagerApplicationBuilder Builder(IResourceManagerProvider provider)
        => ResourceManagerApplication.CreateBuilder().UseTenant(_tenant.Name).AddPlatform(new TestPlatform(provider))
            .UseHttp(new IPEndPoint(IPAddress.Loopback, 0));

    private static HttpClient Client(ResourceManagerApplication manager)
    {
        var endpoint = manager.HttpEndpoint.ShouldNotBeNull();
        return new HttpClient
        {
            BaseAddress = new UriBuilder("http", endpoint.Address.ToString(), endpoint.Port).Uri,
            Timeout = TimeSpan.FromSeconds(15)
        };
    }

    private static ResourceModel Model(ResourceScope scope)
    {
        var web = new WebResource("api");
        web.Properties!.Program = new ProgramInfo { ProjectPath = "api.csproj" };
        return new ResourceModelBuilder(scope).AddResource(web).Build();
    }

    private static StringContent Json(string content) => new(content, Encoding.UTF8, "application/json");

    private static async Task<string> WriteAsync(ResourceModel model)
    {
        using var stream = new MemoryStream();
        await ResourceModelSerializer.Default.SerializeResourceModelAsync(stream, model);
        return Encoding.UTF8.GetString(stream.ToArray());
    }
}
