using System;
using System.Linq;

using Assimalign.Cohesion.Fabric;
using Assimalign.Cohesion.Fabric.Hosting;
using Assimalign.Cohesion.Fabric.Web;

using Playground.AppHost;

using ApplicationId = Assimalign.Cohesion.Fabric.ApplicationId;

if (Array.Exists(args, arg => arg is not ("--with-identity" or "--with-external-url" or "--with-kubernetes-route" or "--with-cors-action")))
{
    Console.Error.WriteLine("Usage: Playground.AppHost [--with-identity] [--with-external-url] [--with-kubernetes-route] [--with-cors-action]");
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
    var catalogBuilder = ApplicationBuilder.Create(tenant, catalogName, manifests);
    catalogBuilder.Model.Web.Add<Projects.PlaygroundWeb>("catalog-api", static (_, _) => { });
    await using var catalogApplication = catalogBuilder.Build();
    await catalogApplication.StartAsync();
    await catalogApplication.StopAsync();
}

var withKubernetesRoute = Array.IndexOf(args, "--with-kubernetes-route") >= 0;
var withCorsAction = Array.IndexOf(args, "--with-cors-action") >= 0;
var builder = ApplicationBuilder.Create(tenant, "storefront",
    new ResourceManagerRunner(withKubernetesRoute, withCorsAction));
if (withExternalUrl)
{
    builder.Model.AddExternalModel(_ => manifests.Get(tenantId, catalogId));
}

var withIdentity = Array.IndexOf(args, "--with-identity") >= 0;
const string readerRole = "storefront-reader";
if (withIdentity)
{
    builder.Model.Identity.AddRoleDefinition(readerRole, new RoleDefinition { Permissions = ["web.read"] });
}

builder.Model.Web.Add<Projects.PlaygroundWeb>("storefront", (context, web) =>
{
    web.Identity.AddRoleAssignment()



    web.Settings.Cors = new WebResourceCorsSettings { AllowedOrigins = ["https://example.test"] };
    if (withExternalUrl)
    {
        var catalog = context.RemoteModels.Single(manifest =>
            manifest.Tenant.Id.Equals(tenantId) && manifest.Application.Id.Equals(catalogId));
        var catalogWeb = catalog.Web.Get(WebResource.GetId("catalog-api"));
        web.Settings.UpstreamUrl = catalogWeb.ReferenceUrl(catalog.Tenant.Name, catalog.Application.Name);
    }
    else
    {
        web.Settings.UpstreamUrl = new ResourceValue<Uri>.Literal(new Uri("https://catalog.example.test"));
    }

    if (withIdentity)
    {
        var role = context.Require<IdentityRoleDefinitionResource>(IdentityRoleDefinitionResource.GetId(readerRole));
        web.WithIdentity(context, "storefront-operations").RoleAssignments
            .AddRole("storefront-reader-grant", role, web);
    }

    if (withCorsAction)
    {
        web.Actions.Add(WebResourceActions.SetCors);
    }
});

if (withKubernetesRoute)
{
    builder.Model.Kubernetes.AddGateway("public");
    builder.Model.Kubernetes.AddHttpRoute("storefront-route", "public", "storefront");
}

await using var application = builder.Build();
await application.StartAsync();
await application.StopAsync();

return 0;
