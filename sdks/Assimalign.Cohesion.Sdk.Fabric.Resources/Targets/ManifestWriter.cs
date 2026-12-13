using System;
using System.IO;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Threading.Tasks;

using Assimalign.Cohesion.Fabric;
using Assimalign.Cohesion.Fabric.Serialization;

namespace Assimalign.Cohesion.Sdk.Fabric.Resources;

internal static class ManifestWriter
{
    private static async Task Main(string[] args)
    {
        if (args.Length == 2 && args[0] == "--submit")
        {
            var destinationUri = Environment.GetEnvironmentVariable("COHESION_MANIFEST_DEPLOYMENT_URI");
            await SubmitAsync(args[1], new Uri(destinationUri!, UriKind.Absolute)).ConfigureAwait(false);
            return;
        }

        var model = await DomainProvider.Create().BuildModelAsync().ConfigureAwait(false);
        if (args.Length > 1)
        {
            var images = new ProgramImages
            {
                ProjectFile = args[1],
                Configuration = args[2],
                ImagesFile = EmptyToNull(args[3]),
                Registry = EmptyToNull(args[4]),
                Archive = EmptyToNull(args[5])
            };
            model = await images.ApplyAsync(model).ConfigureAwait(false);
        }

        var destination = Path.GetFullPath(args[0]);
        var temporary = destination + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            await using (var stream = File.Create(temporary))
            {
                await ResourceModelSerializer.Default.SerializeResourceModelAsync(stream, model).ConfigureAwait(false);
            }
            File.Move(temporary, destination, overwrite: true);
        }
        finally
        {
            File.Delete(temporary);
        }
    }

    private static async Task SubmitAsync(string manifest, Uri deployment)
    {
        using var client = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false });
        using var file = File.OpenRead(manifest);
        using var request = new HttpRequestMessage(HttpMethod.Post, deployment);
        request.Content = new StreamContent(file);
        request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
        if (Environment.GetEnvironmentVariable("COHESION_RESOURCE_MANAGER_TOKEN") is { Length: > 0 } token)
        {
            if (deployment.Scheme != Uri.UriSchemeHttps && !deployment.IsLoopback)
            {
                throw new InvalidOperationException("Use HTTPS to publish an authenticated manifest.");
            }
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        }
        using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
    }

    private static string? EmptyToNull(string value) => string.IsNullOrWhiteSpace(value) ? null : value;
}
