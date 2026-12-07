using System;
using System.Linq;
using System.Threading.Tasks;
using Assimalign.Cohesion.Fabric;
using Assimalign.Cohesion.Fabric.Hosting;
using Assimalign.Cohesion.Fabric.Web;

using Playground.AppHost;


var manifests = new ResourceManagerRunner(false, false);
var builder = ApplicationBuilder.Create(
    "tenant",
    "storefront",
    manifests);

// Resolve external application state
//builder.AddExternalModel(_ =>
//{
//    return Task.FromResult<IResourceModel>(default!);
//});


// Define Identity Model
var reader = builder.Identity.AddRoleDefinition("storefront-reader", (context, resource) =>
{
    resource.Properties.Permissions.Add(new RoleDefinitionPermission
    {
        Value = "web.read"
    });
});


// Define Web Layer
var storefront = builder.Web.AddProject<Projects.PlaygroundWeb>("storefront", (context, resource) =>
{
    //var definition = context.Require<IdentityRoleDefinitionResource>("");

    resource.Properties.Cors.AllowedOrigins.Add("https://example.test");
    resource.Properties.UpstreamUrl = new ResourceValue<Uri>.Literal(new Uri("https://catalog.example.test"));


    //if (withExternalUrl)
    //{
    //    var catalog = context.RemoteModels.Single(manifest =>
    //        manifest.Tenant.Id.Equals(tenantId) && manifest.Application.Id.Equals(catalogId));
    //    var catalogWeb = catalog.GetResourceOfType<WebResource>().Single(resource => resource.Name == "catalog-api");
    //    resource.Properties.UpstreamUrl = catalogWeb.ReferenceUrl(catalog.Tenant.Name, catalog.Application.Name);
    //}
    //else
    //{
    //    resource.Properties.UpstreamUrl = new ResourceValue<Uri>.Literal(new Uri("https://catalog.example.test"));
    //}

    resource.WithIdentity("storefront-operations").AddRoleAssignment(reader, resource.Id);
});


builder.Kubernetes.AddGateway("public");
builder.Kubernetes.AddHttpRoute("storefront-route", "public", "storefront");


await using var app = builder.Build();



await app.RunAsync();



Console.ReadKey();