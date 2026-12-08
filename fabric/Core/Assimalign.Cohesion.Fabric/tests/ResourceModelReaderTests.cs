using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

using Assimalign.Cohesion.Fabric.Serialization;

using Shouldly;
using Xunit;

namespace Assimalign.Cohesion.Fabric.Tests;

public sealed class ResourceModelReaderTests
{
    private const string map = "$.resources[0].properties.map";

    [Fact(DisplayName = "Cohesion Test [Fabric] - ReadProperties: Should return the keys in document order")]
    public async Task ReadProperties_WithKeyedObject_ShouldKeepDocumentOrder()
    {
        // Arrange
        var keys = new List<string>();
        var values = new List<long>();

        // Act
        await ReadAsync("{\"map\":{\"b\":1,\"a\":2,\"c\":3}}", reader =>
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
    public async Task ReadProperties_WithOnlyEnumeratedProperties_ShouldPassUnknownFieldCheck()
    {
        // Arrange
        var keys = new List<string>();

        // Act
        await ReadAsync("{\"map\":{\"x\":\"one\",\"y\":2}}", reader =>
        {
            reader.TryReadProperty("map", out var value).ShouldBeTrue();
            keys.AddRange(value!.ReadProperties().Select(static property => property.Key));
        });

        // Assert
        keys.ShouldBe(["x", "y"]);
    }

    [Fact(DisplayName = "Cohesion Test [Fabric] - ReadProperties: Should refuse a property inside an enumerated value that nobody read and name its path")]
    public async Task ReadProperties_WithUnreadNestedProperty_ShouldThrowNamingPath()
    {
        // Act
        var exception = await Should.ThrowAsync<InvalidDataException>(() => ReadAsync("{\"map\":{\"x\":{\"port\":1,\"extra\":true}}}", reader =>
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
    public async Task ReadProperties_ThenTryReadProperty_ShouldShareReader()
    {
        // Arrange
        ResourceModelReader? enumerated = null;
        ResourceModelReader? named = null;
        ResourceValue<string>? read = null;

        // Act
        await ReadAsync("{\"map\":{\"x\":{\"$ref\":\"tenants/t/applications/other/providers/tests/keyed/resources/two\",\"output\":\"url\"}}}", reader =>
        {
            reader.TryReadProperty("map", out var value).ShouldBeTrue();
            enumerated = value!.ReadProperties().Single().Value;
            value.TryReadProperty("x", out named).ShouldBeTrue();
            read = value.ReadValue("x", static item => item.ReadString());
        });

        // Assert
        named.ShouldBeSameAs(enumerated);
        var output = read.ShouldBeOfType<ResourceValue<string>.Output>();
        output.Reference.ShouldBe(new ResourceOutputReference("t", "other", new ResourceId("two", KeyedResource.KeyedCategory), "url"));
    }

    [Fact(DisplayName = "Cohesion Test [Fabric] - ReadProperties: Should give one reader to a property read by name before enumeration")]
    public async Task TryReadProperty_ThenReadProperties_ShouldShareReader()
    {
        // Arrange
        ResourceModelReader? named = null;
        ResourceModelReader? enumerated = null;

        // Act
        await ReadAsync("{\"map\":{\"x\":{\"port\":1}}}", reader =>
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
    public async Task ReadProperties_WithValueNotObject_ShouldThrowNamingField(string value)
    {
        // Act
        var exception = await Should.ThrowAsync<InvalidDataException>(() => ReadAsync("{\"map\":" + value + "}", reader =>
        {
            reader.TryReadProperty("map", out var item).ShouldBeTrue();
            _ = item!.ReadProperties();
        }));

        // Assert
        exception.Message.ShouldContain(map);
    }

    private static async Task ReadAsync(string properties, Action<ResourceModelReader> read)
    {
        var json = "{\"application\":\"tenants/t/applications/a\",\"resources\":[{\"id\":\"tests/keyed/one\",\"properties\":" + properties + "}]}";
        KeyedResource.Reading.Value = read;
        try
        {
            var context = new ResourceModelSerializerContext().Add<KeyedResource>();
            using var stream = new MemoryStream(Encoding.UTF8.GetBytes(json));
            var model = await ResourceModelSerializer.Default.DeserializeAsync(stream, context);
            model.Definitions.ShouldHaveSingleItem().Resource.ShouldBeOfType<KeyedResource>();
        }
        finally
        {
            KeyedResource.Reading.Value = null;
        }
    }

    private sealed class KeyedResource : Resource, IResourceReadable<KeyedResource>
    {
        internal static readonly AsyncLocal<Action<ResourceModelReader>?> Reading = new();

        internal static ResourceCategory KeyedCategory { get; } = new("tests", "keyed");

        private KeyedResource(ResourceName name)
        {
            Name = name;
        }

        public override ResourceName Name { get; }

        public override ResourceCategory Category => KeyedCategory;

        static ResourceCategory IResourceReadable<KeyedResource>.Category => KeyedCategory;

        static KeyedResource IResourceReadable<KeyedResource>.Read(ResourceAddress address, ResourceModelReader reader)
        {
            Reading.Value?.Invoke(reader);
            return new KeyedResource(address.Resource.Name);
        }
    }
}
