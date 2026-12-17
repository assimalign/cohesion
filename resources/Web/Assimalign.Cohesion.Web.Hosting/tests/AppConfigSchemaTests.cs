using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

using Assimalign.Cohesion.Configuration;
using Assimalign.Cohesion.Configuration.Json;
using Assimalign.Cohesion.Http.Connections;
using Assimalign.Cohesion.JsonSchema;
using Assimalign.Cohesion.Web.Hosting.Internal;
using Assimalign.Cohesion.Web.Hosting.Tests.TestObjects;

using Shouldly;

using Xunit;

using Path = System.IO.Path;

namespace Assimalign.Cohesion.Web.Hosting.Tests;

/// <summary>
/// Holds <c>assets/schemas/appconfig.web.schema.json</c> to what the HTTP binder reads: every key the
/// binder reads is described, every key described is read, and the schema and the binder agree on
/// which documents are valid.
/// </summary>
/// <remarks>
/// The schema is stricter than the binder, so the agreement cases run in one
/// direction (a document the schema accepts binds): it names each endpoint protocol once (the binder
/// also accepts aliases such as <c>h2</c>), it spells enum values as documented (the binder ignores
/// case), it refuses unknown HTTP keys, and it expects a Boolean for the Local development files setting
/// (the host only opts out for Boolean false).
/// </remarks>
public class AppConfigSchemaTests
{
    private static readonly JsonSchemaEvaluationOptions _evaluation = new()
    {
        FormatAssertion = true,
        OutputFormat = JsonSchemaOutputFormat.Basic,
    };

    [Fact(DisplayName = "Cohesion Test [Web.Hosting] - AppConfig schema: Should describe every key the HTTP binder reads")]
    public void Bind_EveryKeyRead_ShouldBeDescribedBySchema()
    {
        // Arrange
        AppConfigSchema schema = AppConfigSchema.Load();

        // Act
        IReadOnlyCollection<string> paths = RecordEveryKeyTheBinderReads();
        string[] undescribed = paths
            .Where(path => !schema.TryResolve(path, new HashSet<string>(StringComparer.Ordinal)))
            .Order(StringComparer.Ordinal)
            .ToArray();

        // Assert
        paths.ShouldNotBeEmpty();
        undescribed.ShouldBeEmpty(
            $"The binder reads keys assets/schemas/{AppConfigSchema.FileName} does not describe: {string.Join(", ", undescribed)}");
    }

    [Fact(DisplayName = "Cohesion Test [Web.Hosting] - AppConfig schema: Should describe no key the HTTP binder ignores")]
    public void Schema_EveryKeyDescribed_ShouldBeReadByTheBinder()
    {
        // Arrange
        AppConfigSchema schema = AppConfigSchema.Load();
        HashSet<string> visited = new(StringComparer.Ordinal);

        // Act
        foreach (string path in RecordEveryKeyTheBinderReads())
        {
            schema.TryResolve(path, visited);
        }

        string[] unread = schema.PropertiesUnder(HttpServerConfiguration.DefaultSectionKey)
            .Concat(schema.PropertiesUnder("Cohesion"))
            .Where(pointer => !visited.Contains(pointer))
            .Order(StringComparer.Ordinal)
            .ToArray();

        // Assert
        unread.ShouldBeEmpty(
            $"assets/schemas/{AppConfigSchema.FileName} describes keys the binder never reads: {string.Join(", ", unread)}");
    }

    [Theory(DisplayName = "Cohesion Test [Web.Hosting] - AppConfig schema: Should accept a document the HTTP binder accepts")]
    [InlineData("""{}""")]
    [InlineData("""{ "Cohesion": { "DevelopmentFiles": false, "OtherFeature": {} } }""")]
    [InlineData("""{ "$schema": "https://raw.githubusercontent.com/assimalign/cohesion/schemas/appconfig.web.schema.json", "Logging": { "Anything": true }, "Catalog": { "Name": "books" } }""")]
    [InlineData("""{ "Http": { "AllowAlternateSchemes": true, "AddDateHeader": false } }""")]
    [InlineData("""
        { "Http": { "Endpoints": {
            "Public": { "Protocol": "Https", "Host": "0.0.0.0", "Port": 443, "Certificate": { "Path": "server.crt", "KeyPath": "server.key" } },
            "Quic": { "Protocol": "Http3", "Host": "0.0.0.0", "Port": 443, "HandshakeTimeout": "00:00:10", "Certificate": { "Path": "server.pfx", "Password": "cohesion-test" } },
            "Internal": { "Protocol": "Http1", "Host": "localhost", "Port": 8080 } },
          "Limits": {
            "MaxConcurrentConnections": 1000, "MaxRequestLineSize": 8192, "MaxRequestHeaderCount": 100,
            "MaxRequestHeadersTotalSize": 32768, "MaxChunkFramingLineSize": 8192, "MaxRequestBodySize": 30000000,
            "KeepAliveTimeout": "00:02:10", "RequestHeadersTimeout": "00:00:30",
            "MinRequestBodyDataRate": { "BytesPerSecond": 240, "GracePeriod": "00:00:05" },
            "MinResponseDataRate": { "BytesPerSecond": 240, "GracePeriod": "00:00:05" },
            "Http2": { "MaxStreamsPerConnection": 100, "MaxRequestHeaderListSize": 16384 } } } }
        """)]
    [InlineData("""{ "Http": { "Endpoints": { "A": { "Protocol": "Http2", "Host": "::", "Port": 8080 }, "B": { "Host": "[::]", "Port": 8081 }, "C": { "Host": "192.168.1.10", "Port": 8082 }, "D": { "Host": "*", "Port": 0 } } } }""")]
    [InlineData("""{ "Http": { "Endpoints": { "A": { "Protocol": "h1", "Port": 0 }, "B": { "Protocol": "Http/1.1", "Port": 0 }, "C": { "Protocol": "Http1.1", "Port": 0 }, "D": { "Protocol": "h2", "Port": 0 }, "E": { "Protocol": "Http/2", "Port": 0 }, "F": { "Protocol": "Http2.0", "Port": 0 } } } }""")]
    [InlineData("""{ "Http": { "Endpoints": { "Quic": { "Protocol": "h3", "Port": 0, "Certificate": { "Path": "server.crt", "KeyPath": "server.key" }, "ClientCertificateMode": "AllowCertificate" } } } }""")]
    [InlineData("""{ "Http": { "Endpoints": { "S": { "Protocol": "Http1s", "Port": 0, "Certificate": { "Path": "server.pfx", "Password": "cohesion-test" }, "ClientCertificateMode": "RequireCertificate", "HandshakeTimeout": "infinite" }, "T": { "Protocol": "Http2s", "Port": 0, "Certificate": { "Path": "server.pem" }, "ClientCertificateMode": "AllowCertificate", "HandshakeTimeout": 0 } } } }""")]
    [InlineData("""{ "Http": { "Limits": { "MaxRequestBodySize": "unbounded", "KeepAliveTimeout": "infinite", "RequestHeadersTimeout": 45, "MinRequestBodyDataRate": "none", "MinResponseDataRate": { "BytesPerSecond": 120.5 }, "Http2": { "MaxResetStreamsPerWindow": 50, "MaxSettingsFramesPerWindow": 20, "MaxPingFramesPerWindow": 20, "FloodDetectionWindow": 10 } } } }""")]
    [InlineData("""{ "Http": { "Limits": { "MaxRequestBodySize": "none", "KeepAliveTimeout": "1.00:00:00", "RequestHeadersTimeout": "-1", "MinRequestBodyDataRate": "disabled", "MinResponseDataRate": { "GracePeriod": 3 } } } }""")]
    public void Evaluate_OnDocumentTheBinderAccepts_ShouldBeValid(string json)
    {
        // Arrange
        AppConfigSchema schema = AppConfigSchema.Load();
        using JsonDocument document = JsonDocument.Parse(json);
        using CertificateFiles files = CertificateFiles.Create();

        // Act
        JsonSchemaEvaluationResult result = schema.Document.Evaluate(document.RootElement, _evaluation);
        Exception? bindError = BindDocument(json, files);

        // Assert
        result.IsValid.ShouldBeTrue(Describe(result));
        bindError.ShouldBeNull();
    }

    [Theory(DisplayName = "Cohesion Test [Web.Hosting] - AppConfig schema: Should refuse a document the HTTP binder refuses")]
    [InlineData("""{ "Http": { "AddDateHeader": "proxy" } }""")]
    [InlineData("""{ "Http": { "AllowAlternateSchemes": "maybe" } }""")]
    [InlineData("""{ "Http": { "Endpoints": { "A": { "Protocol": "Http4", "Port": 80 } } } }""")]
    [InlineData("""{ "Http": { "Endpoints": { "A": { "Port": 70000 } } } }""")]
    [InlineData("""{ "Http": { "Endpoints": { "A": { "Host": "localhost" } } } }""")]
    [InlineData("""{ "Http": { "Endpoints": { "A": { "Host": "example.com", "Port": 80 } } } }""")]
    [InlineData("""{ "Http": { "Endpoints": { "A": { "Port": 80, "ClientCertificateMode": "RequireCertificate" } } } }""")]
    [InlineData("""{ "Http": { "Endpoints": { "A": { "Protocol": "Https", "Port": 443 } } } }""")]
    [InlineData("""{ "Http": { "Endpoints": { "A": { "Protocol": "Http/3", "Port": 443 } } } }""")]
    [InlineData("""{ "Http": { "Endpoints": { "A": { "Protocol": "h2", "Port": 80, "ClientCertificateMode": "AllowCertificate" } } } }""")]
    [InlineData("""{ "Http": { "Endpoints": { "A": { "Protocol": "Http3", "Port": 443, "Certificate": { "Path": " " } } } } }""")]
    [InlineData("""{ "Http": { "Endpoints": { "A": { "Protocol": "Https", "Port": 0, "Certificate": { "Path": "server.crt", "KeyPath": "server.key" }, "ClientCertificateMode": "Maybe" } } } }""")]
    [InlineData("""{ "Http": { "Endpoints": { "A": { "Protocol": "Https", "Port": 0, "Certificate": { "Path": "server.crt", "KeyPath": "server.key" }, "HandshakeTimeout": "soon" } } } }""")]
    [InlineData("""{ "Http": { "Limits": { "MaxConcurrentConnections": 0 } } }""")]
    [InlineData("""{ "Http": { "Limits": { "MaxRequestLineSize": 0 } } }""")]
    [InlineData("""{ "Http": { "Limits": { "MaxRequestHeaderCount": "many" } } }""")]
    [InlineData("""{ "Http": { "Limits": { "MaxRequestBodySize": "lots" } } }""")]
    [InlineData("""{ "Http": { "Limits": { "MaxRequestBodySize": -1 } } }""")]
    [InlineData("""{ "Http": { "Limits": { "KeepAliveTimeout": "soon" } } }""")]
    [InlineData("""{ "Http": { "Limits": { "KeepAliveTimeout": 0 } } }""")]
    [InlineData("""{ "Http": { "Limits": { "RequestHeadersTimeout": "00:00:00" } } }""")]
    [InlineData("""{ "Http": { "Limits": { "MinRequestBodyDataRate": "slow" } } }""")]
    [InlineData("""{ "Http": { "Limits": { "MinResponseDataRate": { "BytesPerSecond": 0 } } } }""")]
    [InlineData("""{ "Http": { "Limits": { "MinResponseDataRate": { "GracePeriod": "infinite" } } } }""")]
    [InlineData("""{ "Http": { "Limits": { "Http2": { "MaxStreamsPerConnection": 0 } } } }""")]
    [InlineData("""{ "Http": { "Limits": { "Http2": { "FloodDetectionWindow": "infinite" } } } }""")]
    public void Evaluate_OnDocumentTheBinderRefuses_ShouldBeInvalid(string json)
    {
        // Arrange
        AppConfigSchema schema = AppConfigSchema.Load();
        using JsonDocument document = JsonDocument.Parse(json);
        using CertificateFiles files = CertificateFiles.Create();

        // Act
        JsonSchemaEvaluationResult result = schema.Document.Evaluate(document.RootElement, _evaluation);
        Exception? bindError = BindDocument(json, files);

        // Assert
        result.IsValid.ShouldBeFalse();
        bindError.ShouldNotBeNull();
    }

    [Fact(DisplayName = "Cohesion Test [Web.Hosting] - AppConfig schema: Should accept the examples it carries")]
    public void Evaluate_OnSchemaExamples_ShouldBeValid()
    {
        // Arrange
        AppConfigSchema schema = AppConfigSchema.Load();
        string text = File.ReadAllText(Path.Combine(RepositoryDirectory.Find(), "assets", "schemas", AppConfigSchema.FileName));
        using JsonDocument document = JsonDocument.Parse(text);

        // Act
        JsonSchemaEvaluationResult[] results = document.RootElement.GetProperty("examples").EnumerateArray()
            .Select(example => schema.Document.Evaluate(example, _evaluation))
            .ToArray();

        // Assert
        results.ShouldNotBeEmpty();
        results.ShouldAllBe(result => result.IsValid);
    }

    [Fact(DisplayName = "Cohesion Test [Web.Hosting] - AppConfig schema: Should leave every configuration read in Web.Hosting to the HTTP binder")]
    public void Source_ConfigurationReads_ShouldStayInTheBinder()
    {
        // Arrange — the recording tests cover what HttpServerConfiguration reads. A read anywhere else in
        // the runtime module would add a key they cannot see, so it fails here until the schema test
        // covers it too.
        string source = Path.Combine(RepositoryDirectory.Find(), "resources", "Web", "Assimalign.Cohesion.Web.Hosting", "src");
        Regex read = new(@"\.(GetEntry|GetValue|GetSection|GetChildren)\(|Configuration\[", RegexOptions.CultureInvariant);

        // Act
        string[] readers = Directory.EnumerateFiles(source, "*.cs", SearchOption.AllDirectories)
            .Where(file => !file.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.Ordinal))
            .Where(file => !string.Equals(Path.GetFileName(file), "HttpServerConfiguration.cs", StringComparison.Ordinal))
            .Where(file => read.IsMatch(File.ReadAllText(file)))
            .Select(file => Path.GetRelativePath(source, file))
            .ToArray();

        // Assert
        readers.ShouldBeEmpty(
            $"Configuration is read outside HttpServerConfiguration; describe the keys in assets/schemas/{AppConfigSchema.FileName} and record them in {nameof(AppConfigSchemaTests)}: {string.Join(", ", readers)}");
    }

    // Binds a document that declares every key the binder reads: one endpoint per protocol, each TLS
    // form of certificate, and every limit.
    private static IReadOnlyCollection<string> RecordEveryKeyTheBinderReads()
    {
        using CertificateFiles files = CertificateFiles.Create();
        RecordingConfiguration configuration = new(SeededConfiguration.Build(new Dictionary<string, string?>
        {
            ["Cohesion:DevelopmentFiles"] = "false",
            ["Http:AllowAlternateSchemes"] = "false",
            ["Http:AddDateHeader"] = "true",
            ["Http:Endpoints:Plain:Protocol"] = "Http1",
            ["Http:Endpoints:Plain:Host"] = "localhost",
            ["Http:Endpoints:Plain:Port"] = "0",
            ["Http:Endpoints:Clear:Protocol"] = "Http2",
            ["Http:Endpoints:Clear:Port"] = "0",
            ["Http:Endpoints:Secure:Protocol"] = "Https",
            ["Http:Endpoints:Secure:Port"] = "0",
            ["Http:Endpoints:Secure:Certificate:Path"] = files.PemCertificatePath,
            ["Http:Endpoints:Secure:Certificate:KeyPath"] = files.PemKeyPath,
            ["Http:Endpoints:Secure:ClientCertificateMode"] = "AllowCertificate",
            ["Http:Endpoints:Secure:HandshakeTimeout"] = "5",
            ["Http:Endpoints:One:Protocol"] = "Http1s",
            ["Http:Endpoints:One:Port"] = "0",
            ["Http:Endpoints:One:Certificate:Path"] = files.PfxPath,
            ["Http:Endpoints:One:Certificate:Password"] = CertificateFiles.Password,
            ["Http:Endpoints:Two:Protocol"] = "Http2s",
            ["Http:Endpoints:Two:Port"] = "0",
            ["Http:Endpoints:Two:Certificate:Path"] = files.PemBundlePath,
            ["Http:Endpoints:Quic:Protocol"] = "Http3",
            ["Http:Endpoints:Quic:Port"] = "0",
            ["Http:Endpoints:Quic:Certificate:Path"] = files.PemCertificatePath,
            ["Http:Endpoints:Quic:Certificate:KeyPath"] = files.EncryptedPemKeyPath,
            ["Http:Endpoints:Quic:Certificate:Password"] = CertificateFiles.Password,
            ["Http:Limits:MaxConcurrentConnections"] = "100",
            ["Http:Limits:MaxRequestLineSize"] = "4096",
            ["Http:Limits:MaxRequestHeaderCount"] = "50",
            ["Http:Limits:MaxRequestHeadersTotalSize"] = "16384",
            ["Http:Limits:MaxChunkFramingLineSize"] = "2048",
            ["Http:Limits:MaxRequestBodySize"] = "1048576",
            ["Http:Limits:KeepAliveTimeout"] = "00:01:00",
            ["Http:Limits:RequestHeadersTimeout"] = "00:00:15",
            ["Http:Limits:MinRequestBodyDataRate:BytesPerSecond"] = "100",
            ["Http:Limits:MinRequestBodyDataRate:GracePeriod"] = "00:00:10",
            ["Http:Limits:MinResponseDataRate:BytesPerSecond"] = "100",
            ["Http:Limits:MinResponseDataRate:GracePeriod"] = "00:00:10",
            ["Http:Limits:Http2:MaxStreamsPerConnection"] = "50",
            ["Http:Limits:Http2:MaxRequestHeaderListSize"] = "8192",
            ["Http:Limits:Http2:MaxResetStreamsPerWindow"] = "20",
            ["Http:Limits:Http2:MaxSettingsFramesPerWindow"] = "20",
            ["Http:Limits:Http2:MaxPingFramesPerWindow"] = "20",
            ["Http:Limits:Http2:FloodDetectionWindow"] = "00:00:10",
        }));
        List<X509Certificate2> owned = [];

        try
        {
            HttpServerConfiguration.IsDevelopmentFilesEnabled(configuration).ShouldBeFalse();
            HttpServerConfiguration.BindOrDefault(
                configuration,
                HttpServerConfiguration.DefaultSectionKey,
                new HttpConnectionListenerOptions(),
                HttpServerConfiguration.DevelopmentEndPoint,
                owned.Add,
                files.Directory,
                static _ => { });
        }
        finally
        {
            foreach (X509Certificate2 certificate in owned)
            {
                certificate.Dispose();
            }
        }

        return configuration.Paths;
    }

    // Binds the document as appconfig.json would be bound, with the certificate files as the content root.
    private static Exception? BindDocument(string json, CertificateFiles files)
    {
        List<X509Certificate2> owned = [];
        using MemoryStream stream = new(Encoding.UTF8.GetBytes(json));
        IConfiguration configuration = new ConfigurationBuilder().AddJsonStream(stream, leaveOpen: true).Build();

        try
        {
            _ = HttpServerConfiguration.IsDevelopmentFilesEnabled(configuration);
            HttpServerConfiguration.BindOrDefault(
                configuration,
                HttpServerConfiguration.DefaultSectionKey,
                new HttpConnectionListenerOptions(),
                HttpServerConfiguration.DevelopmentEndPoint,
                owned.Add,
                files.Directory,
                static _ => { });
            return null;
        }
        // The cases expect the binder's whole range of refusals: InvalidOperationException for a value
        // it cannot parse, ArgumentOutOfRangeException from a limit's setter.
        catch (Exception exception) when (exception is InvalidOperationException or ArgumentException or PlatformNotSupportedException)
        {
            return exception;
        }
        finally
        {
            foreach (X509Certificate2 certificate in owned)
            {
                certificate.Dispose();
            }

            (configuration as IDisposable)?.Dispose();
        }
    }

    private static string Describe(JsonSchemaEvaluationResult result)
    {
        return string.Join(
            Environment.NewLine,
            result.Errors.Select(error => $"{error.InstanceLocation}: {error.KeywordLocation} {error.Error}"));
    }
}
