using System;
using System.Linq;

using Assimalign.Cohesion.Fabric;
using Assimalign.Cohesion.Fabric.Hosting;
using Assimalign.Cohesion.Fabric.Web;

using Playground.AppHost;

using ApplicationId = Assimalign.Cohesion.Fabric.ApplicationId;

if (Array.Exists(args, arg => arg is not ("--with-identity" or "--with-external-url")))
{
    Console.Error.WriteLine("Usage: Playground.AppHost [--with-identity] [--with-external-url]");
    return 2;
}

TenantName tenant = "playground";
ApplicationName catalogName = "catalog";
var tenantId = TenantId.FromName(tenant);
var catalogId = new ApplicationId(catalogName);
var manifests = new PlaygroundManifestStore();
var withExternalUrl = Array.IndexOf(args, "--with-external-url") >= 0;
if (withExternalUrl)
{
    IApplicationBuilder catalogBuilder = ApplicationBuilder.Create(tenant, catalogName, manifests);
    catalogBuilder.Web.Add<Projects.PlaygroundWeb>("catalog-api", static (_, _) => { });
    await using var catalogApplication = catalogBuilder.Build();
    await catalogApplication.StartAsync();
    await catalogApplication.StopAsync();
}

IApplicationBuilder builder = ApplicationBuilder.Create(tenant, "storefront", new ResourceManagerRunner());
if (withExternalUrl)
{
    builder.AddApplication(_ => manifests.Get(tenantId, catalogId));
}

var withIdentity = Array.IndexOf(args, "--with-identity") >= 0;
const string readerRole = "storefront-reader";
if (withIdentity)
{
    builder.Identity.AddRoleDefinition(readerRole, new RoleDefinition { Permissions = ["web.read"] });
}

builder.Web.Add<Projects.PlaygroundWeb>("storefront", (context, web) =>
{
    web.Settings.Cors = new WebResourceCorsSettings { AllowedOrigins = ["https://example.test"] };
    if (withExternalUrl)
    {
        var catalog = context.Applications.Single(manifest =>
            manifest.TenantId.Equals(tenantId) && manifest.ApplicationId.Equals(catalogId));
        var catalogWeb = catalog.Web.Get(WebResource.GetId("catalog-api"));
        web.Settings.UpstreamUrl = catalogWeb.ReferenceUrl(catalog.Tenant, catalog.Application);
    }
    else
    {
        web.Settings.UpstreamUrl = new ResourceValue<Uri>.Literal(new Uri("https://catalog.example.test"));
    }

    if (withIdentity)
    {
        var role = context.Require<IdentityRoleDefinitionResource>(IdentityRoleDefinitionResource.GetId(readerRole));
        web.RoleAssignments.AddRole("storefront-operations", role, "operations");
    }
});

await using var application = builder.Build();
await application.StartAsync();
await application.StopAsync();

return 0;
