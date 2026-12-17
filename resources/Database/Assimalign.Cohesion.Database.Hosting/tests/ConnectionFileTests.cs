using System;
using System.Diagnostics;
using System.Text;
using System.Text.Json.Nodes;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Hosting.Internal;

namespace Assimalign.Cohesion.Database.Hosting.Tests;

public sealed class ConnectionFileTests
{
    private const string document = """
        {
          "schema": 1,
          "processId": 42,
          "processStartTime": "2026-12-12T22:41:07.1230000Z",
          "application": "Shop",
          "resources": [{
            "kind": "database",
            "engine": "orders",
            "model": "Sql",
            "endpoints": ["cohesion-db://127.0.0.1:5740"],
            "databases": ["sales"]
          }]
        }
        """;

    [Fact(DisplayName = "Cohesion Test [Database.Hosting] - TryParse: Should ignore additions and preserve known fields")]
    public void TryParse_WithExtensions_ShouldRoundTripKnownFields()
    {
        // Arrange
        var json = JsonNode.Parse(document)!;
        json["future"] = new JsonObject { ["other"] = 10 };
        json["resources"]![0]!["authentication"] = "required";
        json["environment"] = "Local";
        json["cohesionVersion"] = "11.0.0-preview.1";
        json["projectPath"] = "Shop.csproj";

        // Act
        bool accepted = ConnectionFile.TryParse(Encoding.UTF8.GetBytes(json.ToJsonString()), out var parsed);

        // Assert
        accepted.ShouldBeTrue();
        var file = parsed.ShouldNotBeNull();
        file.ProcessStartTime.Kind.ShouldBe(DateTimeKind.Utc);
        file.Environment.ShouldBe("Local");
        file.CohesionVersion.ShouldBe("11.0.0-preview.1");
        file.ProjectPath.ShouldBe("Shop.csproj");
        byte[] bytes = file.Serialize();
        Encoding.UTF8.GetString(bytes).ShouldNotContain("authentication", Case.Sensitive);
        ConnectionFile.TryParse(bytes, out var copy).ShouldBeTrue();
        file.HasSameContent(copy.ShouldNotBeNull()).ShouldBeTrue();
    }

    [Theory(DisplayName = "Cohesion Test [Database.Hosting] - TryParse: Should require each document and resource field with its type")]
    [InlineData("schema", "\"1\"")]
    [InlineData("processId", "1.5")]
    [InlineData("processStartTime", "0")]
    [InlineData("application", "null")]
    [InlineData("resources", "{}")]
    [InlineData("kind", "false", true)]
    [InlineData("engine", "[]", true)]
    [InlineData("model", "42", true)]
    [InlineData("endpoints", "{}", true)]
    [InlineData("databases", "null", true)]
    public void TryParse_WithMissingOrMistypedField_ShouldRejectDocument(string field, string invalid, bool resource = false)
    {
        // Arrange
        var root = JsonNode.Parse(document)!;
        var parent = (resource ? root["resources"]![0]! : root).AsObject();
        parent.Remove(field).ShouldBeTrue();
        byte[] missing = Encoding.UTF8.GetBytes(root.ToJsonString());
        parent[field] = JsonNode.Parse(invalid);
        byte[] mistyped = Encoding.UTF8.GetBytes(root.ToJsonString());

        // Act
        bool acceptedMissing = ConnectionFile.TryParse(missing, out _);
        bool acceptedMistyped = ConnectionFile.TryParse(mistyped, out _);

        // Assert
        acceptedMissing.ShouldBeFalse();
        acceptedMistyped.ShouldBeFalse();
    }

    [Theory(DisplayName = "Cohesion Test [Database.Hosting] - TryParse: Should reject malformed, unsupported or ambiguous files")]
    [InlineData("{", "[")]
    [InlineData("\"schema\": 1", "\"schema\": 2")]
    [InlineData("\"schema\": 1", "\"schema\": 2, \"schema\": 1")]
    [InlineData("42", "0")]
    [InlineData("42", "2147483648")]
    [InlineData("07.1230000Z", "07.1230000")]
    [InlineData("2026-12-12", "2026-12-32")]
    [InlineData("Shop", "\\uD800")]
    [InlineData("Shop", "")]
    [InlineData("Shop", "  ")]
    [InlineData("orders", "")]
    [InlineData("orders", "  ")]
    [InlineData("sales", "")]
    [InlineData("sales", "  ")]
    [InlineData("Sql", "")]
    [InlineData("\"resources\": [", "\"resources\": [null,")]
    [InlineData("\"resources\":", "\"environment\": false, \"resources\":")]
    [InlineData("\"resources\":", "\"cohesionVersion\": 11, \"resources\":")]
    [InlineData("\"resources\":", "\"projectPath\": null, \"resources\":")]
    [InlineData("\"cohesion-db://127.0.0.1:5740\"", "null")]
    [InlineData("\"sales\"", "true")]
    public void TryParse_WithInvalidContent_ShouldReturnFalse(string original, string replacement)
    {
        // Arrange
        byte[] bytes = Encoding.UTF8.GetBytes(document.Replace(original, replacement, StringComparison.Ordinal));

        // Act
        bool accepted = ConnectionFile.TryParse(bytes, out var file);

        // Assert
        accepted.ShouldBeFalse();
        file.ShouldBeNull();
    }

    [Fact(DisplayName = "Cohesion Test [Database.Hosting] - TryParse: Should skip foreign resources but count them toward the limit")]
    public void TryParse_WithOtherKinds_ShouldKeepOnlyDatabaseResources()
    {
        // Arrange
        var root = JsonNode.Parse(document)!;
        var items = root["resources"]!.AsArray();
        items.Insert(0, new JsonObject { ["kind"] = "other", ["engine"] = 42 });
        JsonNode other = new JsonObject { ["kind"] = "other" };
        while (items.Count < 64)
        {
            items.Add(other.DeepClone());
        }

        // Act
        bool accepted = ConnectionFile.TryParse(Encoding.UTF8.GetBytes(root.ToJsonString()), out var file);
        items.Add(other);
        bool aboveLimit = ConnectionFile.TryParse(Encoding.UTF8.GetBytes(root.ToJsonString()), out _);

        // Assert
        accepted.ShouldBeTrue();
        file.ShouldNotBeNull().Resources.ShouldHaveSingleItem().ShouldBeOfType<DatabaseResource>().Engine.ShouldBe("orders");
        aboveLimit.ShouldBeFalse();
    }

    /// <summary>
    /// The shared format keeps both known kinds in order and skips unrelated resources.
    /// </summary>
    [Fact(DisplayName = "Cohesion Test [Database.Hosting] - TryParse: mixed Web and Database resources round-trip without unknown kinds")]
    public void TryParse_MixedResources_ShouldPreserveBothKnownKinds()
    {
        // Arrange
        var database = new DatabaseResource("orders", "Sql", ["cohesion-db://127.0.0.1:5740"], ["sales"]);
        var web = new WebResource(["https://[::1]:5001"],
            [new WebRoute(["GET", "HEAD"], "/items/{id:int}", "item"), new WebRoute([], "/status")],
            [new OpenApiRoute("/orders.yml", "yaml")]);
        var expected = new ConnectionFile(42, DateTime.UtcNow, "Shop", [web, database]);
        var root = JsonNode.Parse(expected.Serialize())!;
        root["resources"]!.AsArray().Insert(1, new JsonObject { ["kind"] = "future", ["routes"] = 42 });
        byte[] bytes = Encoding.UTF8.GetBytes(root.ToJsonString());

        // Act
        ConnectionFile.TryParse(bytes, out var parsed).ShouldBeTrue();
        ConnectionFile.TryParse(bytes, out var filtered, resourceKind: "database").ShouldBeTrue();

        // Assert
        expected.HasSameContent(parsed.ShouldNotBeNull()).ShouldBeTrue();
        parsed.Serialize().ShouldBe(expected.Serialize());
        filtered.ShouldNotBeNull().Resources.ShouldHaveSingleItem().ShouldBeOfType<DatabaseResource>().Engine.ShouldBe("orders");
    }

    /// <summary>
    /// A Database-only reader does not depend on the shape of Web fields.
    /// </summary>
    /// <param name="invalid">An invalid Web resource body.</param>
    [Theory(DisplayName = "Cohesion Test [Database.Hosting] - TryParse: only readers of Web validate its fields")]
    [InlineData("""{"endpoints":[]}""")]
    [InlineData("""{"endpoints":["https://user@127.0.0.1:5001"],"routes":[]}""")]
    [InlineData("""{"endpoints":[],"routes":[{"pattern":"/","methods":["get"]}]}""")]
    [InlineData("""{"endpoints":[],"routes":[{"pattern":42,"methods":[]}]}""")]
    [InlineData("""{"endpoints":[],"routes":[],"routesTruncated":"true"}""")]
    [InlineData("""{"endpoints":[],"routes":[],"openApi":[{"document":"/api","format":"xml"}]}""")]
    public void TryParse_InvalidWebFields_ShouldStillAllowDatabaseDiscovery(string invalid)
    {
        // Arrange
        var root = JsonNode.Parse(document)!;
        var web = JsonNode.Parse(invalid)!;
        web["kind"] = "web";
        root["resources"]!.AsArray().Add(web);
        byte[] bytes = Encoding.UTF8.GetBytes(root.ToJsonString());

        // Act
        bool complete = ConnectionFile.TryParse(bytes, out _);
        bool filtered = ConnectionFile.TryParse(bytes, out var file, resourceKind: "database");

        // Assert
        complete.ShouldBeFalse();
        filtered.ShouldBeTrue();
        file.ShouldNotBeNull().Resources.ShouldHaveSingleItem().Kind.ShouldBe("database");
    }

    [Fact(DisplayName = "Cohesion Test [Database.Hosting] - TryParse: Should preserve an unknown database model exactly")]
    public void TryParse_WithUnknownModel_ShouldKeepModelName()
    {
        // Arrange
        byte[] bytes = Encoding.UTF8.GetBytes(document.Replace("Sql", "sql", StringComparison.Ordinal));

        // Act
        bool accepted = ConnectionFile.TryParse(bytes, out var file);

        // Assert
        accepted.ShouldBeTrue();
        file.ShouldNotBeNull().Resources.ShouldHaveSingleItem().ShouldBeOfType<DatabaseResource>().Model.ShouldBe("sql");
    }

    [Fact(DisplayName = "Cohesion Test [Database.Hosting] - TryParse: Should reject invalid UTF-8 even in an unknown property")]
    public void TryParse_WithInvalidUtf8_ShouldRejectDocument()
    {
        // Arrange
        var json = JsonNode.Parse(document)!;
        json["future"] = "value";
        byte[] bytes = Encoding.UTF8.GetBytes(json.ToJsonString());
        bytes[bytes.AsSpan().IndexOf("value"u8)] = 0xff;

        // Act
        bool accepted = ConnectionFile.TryParse(bytes, out var file);

        // Assert
        accepted.ShouldBeFalse();
        file.ShouldBeNull();
    }

    [Fact(DisplayName = "Cohesion Test [Database.Hosting] - TryParse: Should enforce the 1 MiB UTF-8 limit before parsing")]
    public void TryParse_WithPaddedDocument_ShouldAcceptExactlyTheByteLimit()
    {
        // Arrange
        byte[] bytes = Encoding.UTF8.GetBytes(document.PadRight(1024 * 1024 + 1));

        // Act
        bool atLimit = ConnectionFile.TryParse(bytes.AsMemory(0, bytes.Length - 1), out _);
        bool aboveLimit = ConnectionFile.TryParse(bytes, out _);

        // Assert
        atLimit.ShouldBeTrue();
        aboveLimit.ShouldBeFalse();
    }

    [Theory(DisplayName = "Cohesion Test [Database.Hosting] - TryParse: Should enforce each array limit independently")]
    [InlineData("resources", 64)]
    [InlineData("endpoints", 16)]
    [InlineData("databases", 256)]
    public void TryParse_WithBoundedCollections_ShouldAcceptOnlyUpToLimit(string field, int limit)
    {
        // Arrange
        var root = JsonNode.Parse(document)!;
        var items = (field == "resources" ? root : root["resources"]![0]!)[field]!.AsArray();
        while (items.Count < limit)
        {
            items.Add(items[0]!.DeepClone());
        }

        // Act
        bool atLimit = ConnectionFile.TryParse(Encoding.UTF8.GetBytes(root.ToJsonString()), out _);
        items.Add(items[0]!.DeepClone());
        bool aboveLimit = ConnectionFile.TryParse(Encoding.UTF8.GetBytes(root.ToJsonString()), out _);

        // Assert
        atLimit.ShouldBeTrue();
        aboveLimit.ShouldBeFalse();
    }

    [Theory(DisplayName = "Cohesion Test [Database.Hosting] - TryParse: Should limit decoded strings at every level")]
    [InlineData("Shop")]
    [InlineData("orders")]
    [InlineData("database")]
    [InlineData("Sql")]
    [InlineData("cohesion-db://127.0.0.1:5740")]
    [InlineData("sales")]
    public void TryParse_WithLongString_ShouldAllowUpTo512Characters(string value)
    {
        // Arrange
        byte[] Replace(int length) => Encoding.UTF8.GetBytes(
            document.Replace($"\"{value}\"", $"\"{new string('é', length)}\"", StringComparison.Ordinal));

        // Act
        bool atLimit = ConnectionFile.TryParse(Replace(512), out _);
        bool aboveLimit = ConnectionFile.TryParse(Replace(513), out _);

        // Assert
        atLimit.ShouldBeTrue();
        aboveLimit.ShouldBeFalse();
    }

    [Fact(DisplayName = "Cohesion Test [Database.Hosting] - FileName: Should sanitize only the file name and truncate at 64 characters")]
    public void FileName_WithUnsafeCharacters_ShouldKeepOriginalApplication()
    {
        // Arrange
        string application = "Aa9._- /é" + new string('z', 80);
        var file = new ConnectionFile(42, DateTime.UtcNow, application, []);

        // Act
        string name = file.FileName;
        string numbered = ConnectionFile.GetFileName(file.ProcessId, file.Application, 12);
        string web = ConnectionFile.GetFileName(file.ProcessId, file.Application, 0, web: true);
        string numberedWeb = ConnectionFile.GetFileName(file.ProcessId, file.Application, 12, web: true);

        // Assert
        name.ShouldBe("42-Aa9._-___" + new string('z', 55) + ".json");
        numbered.ShouldBe("42-Aa9._-___" + new string('z', 55) + ".12.json");
        web.ShouldBe("42-Aa9._-___" + new string('z', 55) + ".web.json");
        numberedWeb.ShouldBe("42-Aa9._-___" + new string('z', 55) + ".web.12.json");
        ConnectionFile.TryParse(file.Serialize(), out var parsed).ShouldBeTrue();
        parsed.ShouldNotBeNull().Application.ShouldBe(application);
    }

    [Theory(DisplayName = "Cohesion Test [Database.Hosting] - TryGetProcessId: Should restrict a sweep to owned file shapes")]
    [InlineData("42-Shop.json", true)]
    [InlineData("42-Shop.1.json", true)]
    [InlineData("42-Shop.web.json", true)]
    [InlineData("42-Shop.web.1.json", true)]
    [InlineData("42-Shop.web.12.json.b130.tmp", true)]
    [InlineData("42-Shop.12.json.b130.tmp", true)]
    [InlineData("42-Shop.json.b130.tmp", true)]
    [InlineData("42.tmp", true)]
    [InlineData("42.json", false)]
    [InlineData("42Shop.json", false)]
    [InlineData("42-Shop.json.old", false)]
    [InlineData("x42-Shop.tmp", false)]
    [InlineData("2147483648-Shop.json", false)]
    public void TryGetProcessId_WithDirectoryEntry_ShouldRecognizeOnlyMatchingNames(string name, bool matches)
    {
        // Act
        bool found = ConnectionFile.TryGetProcessId(name, out int processId);

        // Assert
        found.ShouldBe(matches);
        if (found)
        {
            processId.ShouldBe(42);
        }
    }

    [Fact(DisplayName = "Cohesion Test [Database.Hosting] - IsLive: Should tolerate small differences in the observed process start")]
    public void IsLive_WithProcessStartSkew_ShouldDistinguishAReusedId()
    {
        // Arrange
        using Process process = Process.GetCurrentProcess();
        DateTime start = process.StartTime.ToUniversalTime();

        // Act
        bool near = ConnectionFile.IsLive(process.Id, start.AddSeconds(1));
        bool far = ConnectionFile.IsLive(process.Id, start.AddSeconds(-5));

        // Assert
        near.ShouldBeTrue();
        far.ShouldBeFalse();
    }
}
