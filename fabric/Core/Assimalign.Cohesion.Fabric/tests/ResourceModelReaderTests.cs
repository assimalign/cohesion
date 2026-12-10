using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;

using Assimalign.Cohesion.Fabric.Serialization;

using Shouldly;
using Xunit;

namespace Assimalign.Cohesion.Fabric.Tests;

public sealed class ResourceModelReaderTests
{
    private const string map = "$.map";

    [Fact(DisplayName = "Cohesion Test [Fabric] - ResourceModelReader: Should advance from a property name to its value")]
    public void Read_WithObjectTokens_ShouldAdvanceInDocumentOrder()
    {
        Read("{\"name\":\"one\",\"array\":[1,null]}", reader =>
        {
            reader.TokenType.ShouldBe(ResourceModelTokenType.StartObject);
            reader.Read().ShouldBeTrue();
            reader.TokenType.ShouldBe(ResourceModelTokenType.PropertyName);
            reader.ReadPropertyName().ShouldBe("name");
            reader.Read().ShouldBeTrue();
            reader.ReadString().ShouldBe("one");
            reader.Read().ShouldBeTrue();
            reader.ReadPropertyName().ShouldBe("array");
            reader.Read().ShouldBeTrue();
            reader.TokenType.ShouldBe(ResourceModelTokenType.StartArray);
            reader.Read().ShouldBeTrue();
            reader.ReadInt64().ShouldBe(1);
            reader.Read().ShouldBeTrue();
            reader.IsNull.ShouldBeTrue();
            reader.Read().ShouldBeTrue();
            reader.TokenType.ShouldBe(ResourceModelTokenType.EndArray);
            reader.Read().ShouldBeTrue();
            reader.TokenType.ShouldBe(ResourceModelTokenType.EndObject);
            reader.Read().ShouldBeFalse();
        });
    }

    [Fact(DisplayName = "Cohesion Test [Fabric] - ResourceModelReader: Should advance past a captured subtree and a skipped value")]
    public void Read_WithCapturedAndSkippedValues_ShouldContinueAtNextProperty()
    {
        Read("{\"child\":{\"count\":2},\"ignored\":[{\"x\":1}],\"last\":true}", reader =>
        {
            reader.Read().ShouldBeTrue();
            reader.ReadPropertyName().ShouldBe("child");
            reader.Read().ShouldBeTrue();
            var child = reader.ReadSubtree();
            reader.TokenType.ShouldBe(ResourceModelTokenType.EndObject);
            child.Read().ShouldBeTrue();
            child.ReadPropertyName().ShouldBe("count");
            child.Read().ShouldBeTrue();
            child.ReadInt64().ShouldBe(2);
            child.Read().ShouldBeTrue();
            child.TokenType.ShouldBe(ResourceModelTokenType.EndObject);

            reader.Read().ShouldBeTrue();
            reader.ReadPropertyName().ShouldBe("ignored");
            reader.Skip();
            reader.TokenType.ShouldBe(ResourceModelTokenType.EndArray);
            reader.Read().ShouldBeTrue();
            reader.ReadPropertyName().ShouldBe("last");
            reader.Read().ShouldBeTrue();
            reader.ReadBoolean().ShouldBeTrue();
        });
    }

    [Fact(DisplayName = "Cohesion Test [Fabric] - ReadProperties: Should return the keys in document order")]
    public void ReadProperties_WithKeyedObject_ShouldKeepDocumentOrder()
    {
        // Arrange
        var keys = new List<string>();
        var values = new List<long>();

        // Act
        Read("{\"map\":{\"b\":1,\"a\":2,\"c\":3}}", reader =>
        {
            reader.TryReadProperty("map", out var value).ShouldBeTrue();
            foreach (var (key, item) in value!.ReadProperties())
            {
                keys.Add(key);
                values.Add(item.ReadInt64());
            }
        });

        // Assert
        keys.ShouldBe(["b", "a", "c"]);
        values.ShouldBe([1L, 2L, 3L]);
    }

    [Fact(DisplayName = "Cohesion Test [Fabric] - ReadProperties: Should count a property that was only enumerated as read")]
    public void ReadProperties_WithOnlyEnumeratedProperties_ShouldPassUnknownFieldCheck()
    {
        // Arrange
        var keys = new List<string>();

        // Act
        Read("{\"map\":{\"x\":\"one\",\"y\":2}}", reader =>
        {
            reader.TryReadProperty("map", out var value).ShouldBeTrue();
            keys.AddRange(value!.ReadProperties().Select(static property => property.Key));
        });

        // Assert
        keys.ShouldBe(["x", "y"]);
    }

    [Fact(DisplayName = "Cohesion Test [Fabric] - ReadProperties: Should refuse a property inside an enumerated value that nobody read and name its path")]
    public void ReadProperties_WithUnreadNestedProperty_ShouldThrowNamingPath()
    {
        // Act
        var exception = Should.Throw<InvalidDataException>(() => Read("{\"map\":{\"x\":{\"port\":1,\"extra\":true}}}", reader =>
        {
            reader.TryReadProperty("map", out var value).ShouldBeTrue();
            foreach (var (_, item) in value!.ReadProperties())
            {
                item.ReadInt64("port", 0).ShouldBe(1);
            }
        }));

        // Assert
        exception.Message.ShouldContain("'extra'");
        exception.Message.ShouldContain(map + ".x");
    }

    [Fact(DisplayName = "Cohesion Test [Fabric] - ReadProperties: Should give one reader to a property read by name and by enumeration")]
    public void ReadProperties_ThenTryReadProperty_ShouldShareReader()
    {
        // Arrange
        ResourceModelReader? enumerated = null;
        ResourceModelReader? named = null;
        ResourceValue<string>? read = null;

        // Act
        Read("{\"map\":{\"x\":{\"$ref\":\"tenants/t/applications/other/providers/tests/keyed/resources/two\",\"output\":\"url\"}}}", reader =>
        {
            reader.TryReadProperty("map", out var value).ShouldBeTrue();
            enumerated = value!.ReadProperties().Single().Value;
            value.TryReadProperty("x", out named).ShouldBeTrue();
            read = value.ReadValue("x", static item => item.ReadString());
        });

        // Assert
        named.ShouldBeSameAs(enumerated);
        var output = read.ShouldBeOfType<ResourceValue<string>.Output>();
        output.Reference.ShouldBe(new ResourceOutputReference("t", "other", new ResourceId("two", new ResourceCategory("tests", "keyed")), "url"));
    }

    [Fact(DisplayName = "Cohesion Test [Fabric] - ReadProperties: Should give one reader to a property read by name before enumeration")]
    public void TryReadProperty_ThenReadProperties_ShouldShareReader()
    {
        // Arrange
        ResourceModelReader? named = null;
        ResourceModelReader? enumerated = null;

        // Act
        Read("{\"map\":{\"x\":{\"port\":1}}}", reader =>
        {
            reader.TryReadProperty("map", out var value).ShouldBeTrue();
            value!.TryReadProperty("x", out named).ShouldBeTrue();
            named!.ReadInt64("port", 0).ShouldBe(1);
            enumerated = value.ReadProperties().Single().Value;
        });

        // Assert
        enumerated.ShouldBeSameAs(named);
    }

    [Theory(DisplayName = "Cohesion Test [Fabric] - ReadProperties: Should refuse a value that is not an object and name the field")]
    [InlineData("[1,2]")]
    [InlineData("\"text\"")]
    [InlineData("3")]
    public void ReadProperties_WithValueNotObject_ShouldThrowNamingField(string value)
    {
        // Act
        var exception = Should.Throw<InvalidDataException>(() => Read("{\"map\":" + value + "}", reader =>
        {
            reader.TryReadProperty("map", out var item).ShouldBeTrue();
            _ = item!.ReadProperties();
        }));

        // Assert
        exception.Message.ShouldContain(map);
    }

    private static void Read(string properties, Action<ResourceModelReader> read)
    {
        ResourceModelSerializer.Default.DeserializeValue(Encoding.UTF8.GetBytes(properties), reader =>
        {
            read(reader);
            return true;
        });
    }
}
