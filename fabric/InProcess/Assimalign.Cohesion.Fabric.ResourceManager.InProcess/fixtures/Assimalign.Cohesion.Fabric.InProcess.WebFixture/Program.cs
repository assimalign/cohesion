using System.Threading.Tasks;

using Assimalign.Cohesion.Http;
using Assimalign.Cohesion.Web.Api;
using Assimalign.Cohesion.Web.Hosting;
using Assimalign.Cohesion.Web.Routing;

var builder = WebApplication.CreateBuilder(args);
builder.Services.AddRouting();

await using var app = builder.Build();
app.UseRouting();
app.MapGet("/", static context =>
{
    context.Response.StatusCode = HttpStatusCode.Ok;
    return Task.CompletedTask;
});

await app.RunAsync();
