using System;
using System.Buffers;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace Assimalign.Cohesion.Ide.Web.Internal;

internal static class RequestRunner
{
    private const int displayLimit = 1024 * 1024;

    internal static async ValueTask<ToolPanel> RunAsync(QueryRequest query, string[] endpoints,
        CancellationToken cancellationToken = default)
    {
        var document = new HttpDocument(query.Text, cancellationToken);
        var views = new List<ToolView>();
        foreach (var (request, error) in document.Select(query.SelectionStart, query.SelectionEnd))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (request is null)
            {
                views.Add(new MessagesView([error!]));
                break;
            }
            using var http = LocalHttp.Create(endpoints, request.Target);
            if (http is null)
            {
                views.Add(Error(LocalHttp.TargetError, request.Range));
                break;
            }

            using var message = new HttpRequestMessage
            {
                Method = new HttpMethod(request.Method),
                Version = request.Version,
                VersionPolicy = HttpVersionPolicy.RequestVersionExact
            };
            if (!SetContent(message, request))
            {
                views.Add(Error("Invalid request header or content length.", request.Range));
                break;
            }

            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            deadline.CancelAfter(TimeSpan.FromSeconds(100));
            long start = Stopwatch.GetTimestamp();
            string? failure = null;
            try
            {
                using var response = await http.SendAsync(message, deadline.Token).ConfigureAwait(false);
                var body = await ReadBodyAsync(response.Content, deadline.Token).ConfigureAwait(false);
                var elapsed = Stopwatch.GetElapsedTime(start);
                views.Add(new PropertiesView([
                    new("Method", message.Method.Method),
                    new("URL", http.Address.GetLeftPart(UriPartial.Query)),
                    new("Status", $"{(int)response.StatusCode} {response.ReasonPhrase}".TrimEnd()),
                    new("Elapsed", $"{elapsed.TotalMilliseconds:0.###} ms"),
                    new("Body size", $"{body.Size} bytes")
                ]));
                string[][] headers = [.. response.Headers.Concat(response.Content.Headers)
                    .SelectMany(header => header.Value.Select(value => new[] { header.Key, value }))];
                views.Add(new TableView($"headers-{views.Count}", [new("Name", "String"), new("Value", "String")],
                    headers, headers.Length));
                views.Add(body.View);
                if (body.Truncated)
                {
                    views.Add(new MessagesView([new(ToolMessageSeverity.Warning, "Response body display limited to 1 MiB.")]));
                }
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                failure = "The HTTP request timed out after 100 seconds.";
            }
            catch (HttpRequestException exception)
            {
                // HttpClient exceptions may include raw header values. Report the category only.
                failure = $"The HTTP request failed ({exception.HttpRequestError}).";
            }
            catch (IOException)
            {
                failure = "The connection closed while reading the response.";
            }
            if (http.AcceptedCertificate)
            {
                views.Add(new MessagesView([new(ToolMessageSeverity.Warning, LocalHttp.CertificateWarning, Range: request.Range)]));
            }
            if (failure is not null)
            {
                views.Add(Error(failure, request.Range));
                if (!query.ContinueOnError) { break; }
            }
        }

        if (views.Count == 0)
        {
            int offset = query.SelectionStart ?? 0;
            views.Add(Error("No HTTP request at this position.", new(offset, query.SelectionEnd ?? offset)));
        }
        return new(Guid.NewGuid().ToString("N"), "HTTP response", views);
    }

    private static MessagesView Error(string text, TextRange range)
        => new([new(ToolMessageSeverity.Error, text, Range: range)]);

    private static bool SetContent(HttpRequestMessage message, HttpRequest request)
    {
        byte[] bytes = Encoding.UTF8.GetBytes(request.Body);
        if (bytes.Length > 0) { message.Content = new ByteArrayContent(bytes); }
        try
        {
            foreach (var (name, value) in request.Headers)
            {
                if (name.StartsWith("Content-", StringComparison.OrdinalIgnoreCase))
                {
                    message.Content ??= new ByteArrayContent(bytes);
                    message.Content.Headers.Add(name, value);
                }
                else
                {
                    message.Headers.Add(name, value);
                }
            }
            if (message.Headers.TransferEncodingChunked == true && message.Content is null) { return false; }
            return message.Content is null || message.Content.Headers.ContentLength == bytes.Length;
        }
        catch (Exception exception) when (exception is FormatException or InvalidOperationException or ArgumentException)
        {
            return false;
        }
    }

    internal static async Task<(TextView View, long Size, bool Truncated)> ReadBodyAsync(HttpContent content,
        CancellationToken cancellationToken = default)
    {
        var type = content.Headers.ContentType;
        string media = type?.MediaType?.ToLowerInvariant() ?? "application/octet-stream";
        bool json = media == "application/json" || media.EndsWith("+json", StringComparison.Ordinal);
        bool text = content.Headers.ContentEncoding.Count == 0 && (json || media.StartsWith("text/", StringComparison.Ordinal)
            || media.EndsWith("+xml", StringComparison.Ordinal) || media is "application/xml" or "application/javascript"
            or "application/yaml" or "application/x-www-form-urlencoded" || type?.CharSet is not null);

        using var stream = await content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        using var prefix = new MemoryStream();
        long size = 0;
        byte[] buffer = ArrayPool<byte>.Shared.Rent(16384);
        try
        {
            int read;
            while ((read = await stream.ReadAsync(buffer, cancellationToken).ConfigureAwait(false)) > 0)
            {
                if (text && size < displayLimit) { prefix.Write(buffer, 0, (int)Math.Min(read, displayLimit - size)); }
                size += read;
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }

        if (!text) { return (new($"{size} bytes of {media}"), size, false); }

        Encoding encoding = Encoding.UTF8;
        if (type?.CharSet is { } charset)
        {
            string name = charset.Trim('"');
            try { encoding = Encoding.GetEncoding(name); }
            catch (ArgumentException) { encoding = CodePagesEncodingProvider.Instance.GetEncoding(name) ?? Encoding.UTF8; }
        }

        bool truncated = size > displayLimit;
        string value = encoding.GetString(prefix.GetBuffer(), 0, (int)prefix.Length).TrimStart('\uFEFF');
        if (json && !truncated && value.Length > 0)
        {
            try
            {
                using var parsed = JsonDocument.Parse(value);
                using var pretty = new MemoryStream();
                using (var writer = new Utf8JsonWriter(pretty, new JsonWriterOptions { Indented = true }))
                {
                    parsed.RootElement.WriteTo(writer);
                }
                value = Encoding.UTF8.GetString(pretty.GetBuffer(), 0, (int)pretty.Length);
            }
            catch (JsonException) { /* Show malformed JSON verbatim. */ }
        }

        // Pretty-printing or transcoding can expand even a short response.
        if (Encoding.UTF8.GetByteCount(value) > displayLimit)
        {
            int length = 0;
            int remaining = displayLimit;
            foreach (var rune in value.EnumerateRunes())
            {
                remaining -= rune.Utf8SequenceLength;
                if (remaining < 0) { break; }
                length += rune.Utf16SequenceLength;
            }
            value = value[..length];
            truncated = true;
        }
        return (new(value, json ? "json" : null), size, truncated);
    }
}
