using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;

using Assimalign.Cohesion.OpenApi;
using Assimalign.Cohesion.Web.Hosting.Internal;

namespace Assimalign.Cohesion.Ide.Web.Internal;

internal sealed record ApiOperation(string Group, string Label, string? Summary,
    IReadOnlyList<ToolProperty> Properties, RequestTemplate Template);

internal sealed class ApiCatalog
{
    private const int documentLimit = 8 * 1024 * 1024;
    private readonly Dictionary<ToolNodeId, List<ToolNode>> _children = [];
    private readonly Dictionary<ToolNodeId, RequestTemplate> _requests = [];

    internal IEnumerable<string> Paths => _requests.Values.Select(request => request.Pattern);
    internal IReadOnlyList<ToolNode>? Children(ToolNodeId node) => _children.GetValueOrDefault(node);
    internal RequestTemplate? Request(ToolNodeId node) => _requests.GetValueOrDefault(node);

    internal ApiCatalog(string parent, IEnumerable<ApiOperation> operations, bool truncated = false,
        string? error = null, bool certificateWarning = false)
    {
        var groups = new List<ToolNode>();
        _children[parent] = groups;
        if (error is not null) { groups.Add(new($"{parent}/error", error, "info", false, "error", [])); }
        if (certificateWarning)
        {
            groups.Add(new($"{parent}/warning", LocalHttp.CertificateWarning, "info", false, "warning", []));
        }
        foreach (var group in operations.GroupBy(item => item.Group, StringComparer.Ordinal))
        {
            string id = $"{parent}/group/{Uri.EscapeDataString(group.Key)}";
            groups.Add(new(id, group.Key, "folder", true, "group", []));
            var leaves = new List<ToolNode>();
            _children[id] = leaves;
            foreach (var item in group)
            {
                string key = $"{id}/{leaves.Count}";
                _requests.Add(key, item.Template);
                leaves.Add(new(key, item.Label, "function", false, "request",
                    [new("web.request.new", "New request", "connection", true, true)], item.Summary, item.Properties));
            }
        }
        if (truncated)
        {
            groups.Add(new($"{parent}/limit", $"The route list stops at {WebDevelopmentFile.MaxRoutes} routes.", "info", false, "info", []));
        }
    }

    internal static ApiCatalog Routes(string parent, WebDevelopmentFile resource, string? error = null, bool certificateWarning = false)
        => new(parent, resource.Routes.Select(Describe), resource.RoutesTruncated, error, certificateWarning);

    private static ApiOperation Describe(WebRoute route)
    {
        string methods = route.Methods.Length == 0 ? "ANY" : string.Join(", ", route.Methods);
        string path = route.Pattern.TrimStart('/');
        int slash = path.IndexOf('/');
        string group = path.Length == 0 ? "/" : slash < 0 ? path : path[..slash];
        var properties = new List<ToolProperty> { new("Methods", methods), new("Pattern", route.Pattern) };
        if (route.Name is { } name) { properties.Add(new("Route name", name)); }
        return new(group, $"{methods} {route.Pattern}", null, properties,
            new(route.Methods.FirstOrDefault() ?? "GET", route.Pattern));
    }

    internal static async Task<ApiCatalog> LoadAsync(string parent, WebDevelopmentFile resource, OpenApiRoute document,
        CancellationToken cancellationToken = default)
    {
        using var http = LocalHttp.Create(resource.Endpoints, document.Document);
        ApiCatalog Fallback(string reason) => Routes(parent, resource, $"{document.Document} — {reason}", http?.AcceptedCertificate == true);
        if (http is null) { return Fallback(LocalHttp.TargetError); }

        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(10));
        using var request = new HttpRequestMessage { Method = HttpMethod.Get };
        try
        {
            using var response = await http.SendAsync(request, deadline.Token).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode) { return Fallback($"HTTP {(int)response.StatusCode} {response.ReasonPhrase}"); }
            await response.Content.LoadIntoBufferAsync(documentLimit, deadline.Token).ConfigureAwait(false);
            string text = await response.Content.ReadAsStringAsync(deadline.Token).ConfigureAwait(false);
            return new(parent, OpenApiOperations.Read(text, document.Format, deadline.Token),
                certificateWarning: http.AcceptedCertificate);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return Fallback("Timed out after 10 seconds.");
        }
        catch (HttpRequestException exception)
        {
            return Fallback(exception.HttpRequestError == HttpRequestError.ConfigurationLimitExceeded
                ? "Document exceeds 8 MiB." : $"Fetch failed ({exception.HttpRequestError}).");
        }
        catch (OpenApiException exception)
        {
            return Fallback(exception.Message);
        }
        catch (Exception exception) when (exception is InvalidCastException or FormatException or InvalidOperationException
            or IOException or ArgumentException or OverflowException)
        {
            return Fallback($"Cannot read the {document.Format} document. {exception.Message}");
        }
    }
}
