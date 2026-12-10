using System;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;

using Assimalign.Cohesion.Fabric.Serialization;
using Assimalign.Cohesion.Fabric.Storage.ResourceModel;

using Shouldly;
using Xunit;
using Xunit.Abstractions;

namespace Assimalign.Cohesion.Fabric.Storage.Tests;

public sealed class VolumeResourceTests
{
    private static readonly ApplicationId _application = new(new TenantId("tenant"), "app");
    private const string application = "tenants/tenant/applications/app";

    private readonly ITestOutputHelper _output;

    public VolumeResourceTests(ITestOutputHelper output)
    {
        _output = output;
    }

    [Fact(DisplayName = "Cohesion Test [Storage] - VolumeResource: Should round trip a volume through the serializer")]
    public async Task Serializer_WithVolume_ShouldRoundTrip()
    {
        // Arrange
        var volume = new VolumeResource("data");
        volume.Properties.CapacityBytes = 10L << 30;
        volume.Properties.AccessMode = VolumeAccessMode.ReadWriteMany;
        volume.Properties.Reclaim = VolumeReclaim.Retain;
        var original = new ResourceModelBuilder(_application).AddResource(volume).Build();

        // Act
        var json = await WriteAsync(original);
        _output.WriteLine(json);
        var read = await ReadAsync(json);

        // Assert
        json.ShouldContain("\"properties\":{\"capacityBytes\":10737418240,\"accessMode\":\"ReadWriteMany\",\"reclaim\":\"Retain\"}", Case.Sensitive);
        var entry = read.Definitions.ShouldHaveSingleItem();
        entry.ShouldBeOfType<VolumeResourceDefinition>();
        var copy = entry.Resource.ShouldBeOfType<VolumeResource>();
        copy.Id.ShouldBe(ResourceId.GetStorageVolumeId("data"));
        copy.Properties.CapacityBytes.ShouldBe(10L << 30);
        copy.Properties.AccessMode.ShouldBe(VolumeAccessMode.ReadWriteMany);
        copy.Properties.Reclaim.ShouldBe(VolumeReclaim.Retain);
    }

    [Fact(DisplayName = "Cohesion Test [Storage] - VolumeResource: Should read a volume without an access mode as ReadWriteOnce")]
    public async Task Serializer_WithoutAccessMode_ShouldDefaultAccessMode()
    {
        // Arrange
        var json = Document("{\"capacityBytes\":10737418240}");

        // Act
        var read = await ReadAsync(json);

        // Assert
        var volume = read.Definitions.ShouldHaveSingleItem().Resource.ShouldBeOfType<VolumeResource>();
        volume.Properties.CapacityBytes.ShouldBe(10737418240);
        volume.Properties.AccessMode.ShouldBe(VolumeAccessMode.ReadWriteOnce);
        volume.Properties.Reclaim.ShouldBe(VolumeReclaim.Delete);
    }

    [Theory(DisplayName = "Cohesion Test [Storage] - VolumeResource: Should refuse a document it cannot read and name the cause")]
    [InlineData("{\"accessMode\":\"ReadWriteMany\"}", "capacityBytes")]
    [InlineData("{\"capacityBytes\":1,\"accessMode\":\"ReadOnly\"}", "accessMode")]
    [InlineData("{\"capacityBytes\":1,\"accessMode\":\"2\"}", "accessMode")]
    [InlineData("{\"capacityBytes\":1,\"reclaim\":\"Keep\"}", "reclaim")]
    [InlineData("{\"capacityBytes\":1,\"storageClass\":\"fast\"}", "storageClass")]
    public async Task Serializer_WithUnreadableVolume_ShouldThrow(string properties, string cause)
    {
        // Act
        var exception = await Should.ThrowAsync<InvalidDataException>(() => ReadAsync(Document(properties)));

        // Assert
        _output.WriteLine(exception.Message);
        exception.Message.ShouldContain(cause, Case.Sensitive);
    }

    [Fact(DisplayName = "Cohesion Test [Storage] - VolumeResourceDefinition: Should accept a valid volume")]
    public async Task ValidateAsync_WithValidVolume_ShouldReportNothing()
    {
        // Arrange
        var volume = new VolumeResource("data");
        volume.Properties.CapacityBytes = 1;

        // Act
        var context = await ValidateAsync(volume);

        // Assert
        context.Diagnostics.ShouldBeEmpty();
    }

    [Theory(DisplayName = "Cohesion Test [Storage] - VolumeResourceDefinition: Should report a capacity of zero or below")]
    [InlineData(0L)]
    [InlineData(-1L)]
    public async Task ValidateAsync_WithCapacityNotAboveZero_ShouldReportCapacityInvalid(long capacity)
    {
        // Arrange
        var volume = new VolumeResource("data");
        volume.Properties.CapacityBytes = capacity;

        // Act
        var context = await ValidateAsync(volume);

        // Assert
        AssertSingle(context, "StorageVolumeCapacityInvalid", "capacityBytes");
    }

    [Fact(DisplayName = "Cohesion Test [Storage] - VolumeResourceDefinition: Should report an undeclared access mode")]
    public async Task ValidateAsync_WithUndeclaredAccessMode_ShouldReportAccessModeInvalid()
    {
        // Arrange
        var volume = new VolumeResource("data");
        volume.Properties.CapacityBytes = 1;
        volume.Properties.AccessMode = (VolumeAccessMode)1;

        // Act
        var context = await ValidateAsync(volume);

        // Assert
        AssertSingle(context, "StorageVolumeAccessModeInvalid", "accessMode");
    }

    [Fact(DisplayName = "Cohesion Test [Storage] - VolumeResourceDefinition: Should report an undeclared reclaim policy")]
    public async Task ValidateAsync_WithUndeclaredReclaim_ShouldReportReclaimInvalid()
    {
        // Arrange
        var volume = new VolumeResource("data");
        volume.Properties.CapacityBytes = 1;
        volume.Properties.Reclaim = (VolumeReclaim)7;

        // Act
        var context = await ValidateAsync(volume);

        // Assert
        AssertSingle(context, "StorageVolumeReclaimInvalid", "reclaim");
    }

    [Fact(DisplayName = "Cohesion Test [Storage] - VolumeResourceDefinition: Should let a change replace the capacity and nothing else")]
    public void WithChanges_WithCapacity_ShouldReplaceCapacityOnly()
    {
        // Arrange
        var volume = new VolumeResource("data");
        volume.Properties.CapacityBytes = 1L << 30;
        var definition = Define(volume);

        // Act
        var changed = definition.WithChanges([new ResourcePropertyChange("capacityBytes", 2L << 30)]);

        // Assert
        definition.Writable.Select(static property => property.Name).ShouldBe(["capacityBytes"]);
        changed.ShouldBeOfType<VolumeResourceDefinition>().Resource.Properties.CapacityBytes.ShouldBe(2L << 30);
        volume.Properties.CapacityBytes.ShouldBe(1L << 30);
        definition.Resource.Properties.CapacityBytes.ShouldBe(1L << 30);
    }

    [Fact(DisplayName = "Cohesion Test [Storage] - VolumeResourceDefinition: Should report a capacity changed to zero")]
    public async Task WithChanges_WithZeroCapacity_ShouldReportCapacityInvalid()
    {
        // Arrange
        var volume = new VolumeResource("data");
        volume.Properties.CapacityBytes = 1L << 30;
        var changed = Define(volume).WithChanges([new ResourcePropertyChange("capacityBytes", 0L)]);
        var context = new ResourceValidationContext();

        // Act
        await changed.ValidateAsync(context);

        // Assert
        AssertSingle(context, "StorageVolumeCapacityInvalid", "capacityBytes");
    }

    [Theory(DisplayName = "Cohesion Test [Storage] - VolumeResourceDefinition: Should refuse a change to a property that is not writable")]
    [InlineData("accessMode")]
    [InlineData("reclaim")]
    public void WithChanges_WithNotWritableProperty_ShouldThrow(string property)
    {
        // Arrange
        var volume = new VolumeResource("data");
        volume.Properties.CapacityBytes = 1;
        object value = property == "accessMode" ? VolumeAccessMode.ReadWriteMany : VolumeReclaim.Retain;

        // Act & Assert
        Should.Throw<InvalidOperationException>(() => Define(volume).WithChanges([new ResourcePropertyChange(property, value)]));
    }

    private static void AssertSingle(ResourceValidationContext context, string code, string path)
    {
        var diagnostic = context.Diagnostics.ShouldHaveSingleItem();
        diagnostic.Severity.ShouldBe(Diagnostics.ResourceDiagnosticSeverity.Error);
        diagnostic.Code.ShouldBe(code);
        diagnostic.Path.ShouldBe(path);
        diagnostic.Message.ShouldNotBeNullOrWhiteSpace();
    }

    private static VolumeResourceDefinition Define(VolumeResource volume)
        => new ResourceModelBuilder(_application).AddResource(volume).Build().Definitions.ShouldHaveSingleItem()
            .ShouldBeOfType<VolumeResourceDefinition>();

    private static async Task<ResourceValidationContext> ValidateAsync(VolumeResource volume)
    {
        var context = new ResourceValidationContext();
        await Define(volume).ValidateAsync(context);
        return context;
    }

    private static string Document(string properties)
        => "{\"application\":\"" + application + "\",\"resources\":[{\"id\":\"cohesion.storage/volume/data\",\"properties\":" + properties + "}]}";

    private static async Task<string> WriteAsync(IResourceModel model)
    {
        using var stream = new MemoryStream();
        await ResourceModelSerializer.Default.SerializeResourceModelAsync(model, stream);
        return Encoding.UTF8.GetString(stream.ToArray());
    }

    private static async Task<IResourceModel> ReadAsync(string json)
    {
        var context = new ResourceModelSerializerContext().Add<VolumeResource>();
        using var stream = new MemoryStream(Encoding.UTF8.GetBytes(json));
        return await ResourceModelSerializer.Default.DeserializeResourceModelAsync(stream, context);
    }
}
