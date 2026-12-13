using System.IO;
using System.Text;
using System.Threading.Tasks;

using Assimalign.Cohesion.Fabric.ResourceManager;
using Assimalign.Cohesion.Fabric.Serialization;
using Assimalign.Cohesion.Fabric.Storage.ResourceModel;

using Shouldly;
using Xunit;
using Xunit.Abstractions;

namespace Assimalign.Cohesion.Fabric.Storage.Tests;

public sealed class VolumeResourceTests
{
    private static readonly ApplicationId _application = new(new TenantId("tenant"), "app");
    private static readonly ResourcePatchOptions _patchOptions = new ResourcePatchOptions()
        .Add<VolumeResourceProperties>(ResourceCategory.StorageVolume);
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
        entry.Category.ShouldBe(entry.Resource.Id.Category);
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
        var exception = await Should.ThrowAsync<System.Text.Json.JsonException>(() => ReadAsync(Document(properties)));

        // Assert
        _output.WriteLine(exception.Message);
        exception.Message.ShouldContain(cause, Case.Sensitive);
    }

    [Fact(DisplayName = "Cohesion Test [Storage] - VolumeResource: Should accept a valid volume")]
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

    [Theory(DisplayName = "Cohesion Test [Storage] - VolumeResource: Should report a capacity of zero or below")]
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

    [Fact(DisplayName = "Cohesion Test [Storage] - VolumeResource: Should report an undeclared access mode")]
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

    [Fact(DisplayName = "Cohesion Test [Storage] - VolumeResource: Should report an undeclared reclaim policy")]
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

    [Fact(DisplayName = "Cohesion Test [Storage] - VolumeResource: Should preserve properties omitted from a capacity change")]
    public void Patch_WithCapacity_ShouldReplaceCapacityOnly()
    {
        // Arrange
        var volume = new VolumeResource("data");
        volume.Properties.CapacityBytes = 1L << 30;
        volume.Properties.AccessMode = VolumeAccessMode.ReadWriteMany;
        volume.Properties.Reclaim = VolumeReclaim.Retain;
        var definition = Define(volume);

        // Act
        var changed = new ResourcePatchDocument<VolumeResourceProperties>()
            .Replace(static properties => properties.CapacityBytes, 2L << 30)
            .Apply(definition, _patchOptions, _application);

        // Assert
        var properties = changed.Resource.ShouldBeOfType<VolumeResource>().Properties;
        properties.CapacityBytes.ShouldBe(2L << 30);
        properties.AccessMode.ShouldBe(VolumeAccessMode.ReadWriteMany);
        properties.Reclaim.ShouldBe(VolumeReclaim.Retain);
        volume.Properties.CapacityBytes.ShouldBe(1L << 30);
        definition.Resource.Properties.CapacityBytes.ShouldBe(1L << 30);
    }

    [Fact(DisplayName = "Cohesion Test [Storage] - VolumeResource: Should report a capacity changed to zero")]
    public async Task Patch_WithZeroCapacity_ShouldReportCapacityInvalid()
    {
        // Arrange
        var volume = new VolumeResource("data");
        volume.Properties.CapacityBytes = 1L << 30;
        var changed = new ResourcePatchDocument<VolumeResourceProperties>()
            .Replace(static properties => properties.CapacityBytes, 0L)
            .Apply(Define(volume), _patchOptions, _application);
        var context = new ResourceValidationContext();

        // Act
        await changed.Resource.ValidateAsync(context);

        // Assert
        AssertSingle(context, "StorageVolumeCapacityInvalid", "capacityBytes");
    }

    [Fact(DisplayName = "Cohesion Test [Storage] - VolumeResource: Should replace the access mode and reclaim policy")]
    public void Patch_WithAccessModeAndReclaim_ShouldReplaceBoth()
    {
        // Arrange
        var volume = new VolumeResource("data");
        volume.Properties.CapacityBytes = 1;
        var definition = Define(volume);

        // Act
        var changed = new ResourcePatchDocument<VolumeResourceProperties>()
            .Replace(static properties => properties.AccessMode, VolumeAccessMode.ReadWriteMany)
            .Replace(static properties => properties.Reclaim, VolumeReclaim.Retain)
            .Apply(definition, _patchOptions, _application);

        // Assert
        var changedProperties = changed.Resource.ShouldBeOfType<VolumeResource>().Properties;
        changedProperties.AccessMode.ShouldBe(VolumeAccessMode.ReadWriteMany);
        changedProperties.Reclaim.ShouldBe(VolumeReclaim.Retain);
        definition.Resource.Properties.AccessMode.ShouldBe(VolumeAccessMode.ReadWriteOnce);
        definition.Resource.Properties.Reclaim.ShouldBe(VolumeReclaim.Delete);
    }

    private static void AssertSingle(ResourceValidationContext context, string code, string path)
    {
        var diagnostic = context.Diagnostics.ShouldHaveSingleItem();
        diagnostic.Severity.ShouldBe(Diagnostics.ResourceDiagnosticSeverity.Error);
        diagnostic.Code.ShouldBe(code);
        diagnostic.Path.ShouldBe(path);
        diagnostic.Message.ShouldNotBeNullOrWhiteSpace();
    }

    private static ResourceDefinition<VolumeResource> Define(VolumeResource volume)
        => new(volume, volume.Id.Category);

    private static async Task<ResourceValidationContext> ValidateAsync(VolumeResource volume)
    {
        var context = new ResourceValidationContext();
        await volume.ValidateAsync(context);
        return context;
    }

    private static string Document(string properties)
        => "{\"application\":\"" + application + "\",\"definitions\":[{\"category\":\"cohesion.storage/volume\",\"resource\":{\"id\":\"cohesion.storage/volume/data\",\"properties\":" + properties + "}}]}";

    private static async Task<string> WriteAsync(Fabric.ResourceModel model)
    {
        using var stream = new MemoryStream();
        await ResourceModelSerializer.Default.SerializeResourceModelAsync(stream, model);
        return Encoding.UTF8.GetString(stream.ToArray());
    }

    private static async Task<Fabric.ResourceModel> ReadAsync(string json)
    {
        using var stream = new MemoryStream(Encoding.UTF8.GetBytes(json));
        return await ResourceModelSerializer.Default.DeserializeResourceModelAsync(stream);
    }
}
