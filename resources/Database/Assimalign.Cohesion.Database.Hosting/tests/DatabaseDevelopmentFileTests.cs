using System;
using System.Text;
using System.Text.Json.Nodes;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Hosting.Internal;

namespace Assimalign.Cohesion.Database.Hosting.Tests;

public sealed class DatabaseDevelopmentFileTests
{
    private const string document = """
        {
          "schema": 1,
          "engines": [{
            "name": "orders",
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
        json["engines"]![0]!["authentication"] = "required";

        // Act
        bool accepted = DatabaseDevelopmentFile.TryParse(Encoding.UTF8.GetBytes(json.ToJsonString()), out var parsed);

        // Assert
        accepted.ShouldBeTrue();
        var file = parsed.ShouldNotBeNull();
        byte[] bytes = file.Serialize();
        Encoding.UTF8.GetString(bytes).ShouldNotContain("authentication", Case.Sensitive);
        DatabaseDevelopmentFile.TryParse(bytes, out var copy).ShouldBeTrue();
        file.HasSameContent(copy.ShouldNotBeNull()).ShouldBeTrue();
    }

    [Theory(DisplayName = "Cohesion Test [Database.Hosting] - TryParse: Should require each document and engine field with its type")]
    [InlineData("schema", "\"1\"")]
    [InlineData("engines", "{}")]
    [InlineData("name", "[]", true)]
    [InlineData("model", "42", true)]
    [InlineData("endpoints", "{}", true)]
    [InlineData("databases", "null", true)]
    public void TryParse_WithMissingOrMistypedField_ShouldRejectDocument(string field, string invalid, bool resource = false)
    {
        // Arrange
        var root = JsonNode.Parse(document)!;
        var parent = (resource ? root["engines"]![0]! : root).AsObject();
        parent.Remove(field).ShouldBeTrue();
        byte[] missing = Encoding.UTF8.GetBytes(root.ToJsonString());
        parent[field] = JsonNode.Parse(invalid);
        byte[] mistyped = Encoding.UTF8.GetBytes(root.ToJsonString());

        // Act
        bool acceptedMissing = DatabaseDevelopmentFile.TryParse(missing, out _);
        bool acceptedMistyped = DatabaseDevelopmentFile.TryParse(mistyped, out _);

        // Assert
        acceptedMissing.ShouldBeFalse();
        acceptedMistyped.ShouldBeFalse();
    }

    [Theory(DisplayName = "Cohesion Test [Database.Hosting] - TryParse: Should reject malformed, unsupported or ambiguous files")]
    [InlineData("{", "[")]
    [InlineData("\"schema\": 1", "\"schema\": 2")]
    [InlineData("\"schema\": 1", "\"schema\": 2, \"schema\": 1")]
    [InlineData("orders", "\\uD800")]
    [InlineData("orders", "")]
    [InlineData("orders", "  ")]
    [InlineData("sales", "")]
    [InlineData("sales", "  ")]
    [InlineData("Sql", "")]
    [InlineData("\"engines\": [", "\"engines\": [null,")]
    [InlineData("\"cohesion-db://127.0.0.1:5740\"", "null")]
    [InlineData("\"sales\"", "true")]
    public void TryParse_WithInvalidContent_ShouldReturnFalse(string original, string replacement)
    {
        // Arrange
        byte[] bytes = Encoding.UTF8.GetBytes(document.Replace(original, replacement, StringComparison.Ordinal));

        // Act
        bool accepted = DatabaseDevelopmentFile.TryParse(bytes, out var file);

        // Assert
        accepted.ShouldBeFalse();
        file.ShouldBeNull();
    }

    [Fact(DisplayName = "Cohesion Test [Database.Hosting] - TryParse: Should preserve an unknown database model exactly")]
    public void TryParse_WithUnknownModel_ShouldKeepModelName()
    {
        // Arrange
        byte[] bytes = Encoding.UTF8.GetBytes(document.Replace("Sql", "sql", StringComparison.Ordinal));

        // Act
        bool accepted = DatabaseDevelopmentFile.TryParse(bytes, out var file);

        // Assert
        accepted.ShouldBeTrue();
        file.ShouldNotBeNull().Engines.ShouldHaveSingleItem().Model.ShouldBe("sql");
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
        bool accepted = DatabaseDevelopmentFile.TryParse(bytes, out var file);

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
        bool atLimit = DatabaseDevelopmentFile.TryParse(bytes.AsMemory(0, bytes.Length - 1), out _);
        bool aboveLimit = DatabaseDevelopmentFile.TryParse(bytes, out _);

        // Assert
        atLimit.ShouldBeTrue();
        aboveLimit.ShouldBeFalse();
    }

    [Theory(DisplayName = "Cohesion Test [Database.Hosting] - TryParse: Should enforce each array limit independently")]
    [InlineData("engines", 64)]
    [InlineData("endpoints", 16)]
    [InlineData("databases", 256)]
    public void TryParse_WithBoundedCollections_ShouldAcceptOnlyUpToLimit(string field, int limit)
    {
        // Arrange
        var root = JsonNode.Parse(document)!;
        var items = (field == "engines" ? root : root["engines"]![0]!)[field]!.AsArray();
        while (items.Count < limit)
        {
            items.Add(items[0]!.DeepClone());
        }

        // Act
        bool atLimit = DatabaseDevelopmentFile.TryParse(Encoding.UTF8.GetBytes(root.ToJsonString()), out _);
        items.Add(items[0]!.DeepClone());
        bool aboveLimit = DatabaseDevelopmentFile.TryParse(Encoding.UTF8.GetBytes(root.ToJsonString()), out _);

        // Assert
        atLimit.ShouldBeTrue();
        aboveLimit.ShouldBeFalse();
    }

    [Theory(DisplayName = "Cohesion Test [Database.Hosting] - TryParse: Should limit decoded strings at every level")]
    [InlineData("orders")]
    [InlineData("Sql")]
    [InlineData("cohesion-db://127.0.0.1:5740")]
    [InlineData("sales")]
    public void TryParse_WithLongString_ShouldAllowUpTo512Characters(string value)
    {
        // Arrange
        byte[] Replace(int length) => Encoding.UTF8.GetBytes(
            document.Replace($"\"{value}\"", $"\"{new string('é', length)}\"", StringComparison.Ordinal));

        // Act
        bool atLimit = DatabaseDevelopmentFile.TryParse(Replace(512), out _);
        bool aboveLimit = DatabaseDevelopmentFile.TryParse(Replace(513), out _);

        // Assert
        atLimit.ShouldBeTrue();
        aboveLimit.ShouldBeFalse();
    }
}
