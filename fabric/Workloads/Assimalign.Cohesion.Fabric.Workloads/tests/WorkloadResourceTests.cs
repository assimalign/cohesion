using System;
using System.IO;
using System.Text;
using System.Threading.Tasks;

using Assimalign.Cohesion.Fabric.Diagnostics;
using Assimalign.Cohesion.Fabric.Serialization;

using Shouldly;
using Xunit;
using Xunit.Abstractions;

namespace Assimalign.Cohesion.Fabric.Workloads.Tests;

public sealed class WorkloadResourceTests
{
    private static readonly ApplicationId _application = new(new TenantId("test"), "reports");
    private static readonly ResourceId _volume = new("data", new ResourceCategory("cohesion.storage", "volume"));
    private const string application = "tenants/test/applications/reports";

    private readonly ITestOutputHelper _output;

    public WorkloadResourceTests(ITestOutputHelper output)
    {
        _output = output;
    }

    [Fact(DisplayName = "Cohesion Test [Workloads] - WorkloadResource: Should preserve the image and entry point of a published program")]
    public async Task Serializer_WithPublishedProgram_ShouldRoundTripBothSources()
    {
        const string image = "example.com/jobs:1";
        var workload = Program(properties =>
        {
            properties.Program!.Image = image;
            properties.Tier = "batch";
        });

        var (json, copy) = await RoundTripAsync(workload);

        json.ShouldContain($"\"image\":\"{image}\"");
        copy.Properties.Program.ShouldBe(workload.Properties.Program);
        copy.Source.Program.ShouldBe("Test.Jobs");
        copy.Source.Tier.ShouldBe("batch");
        copy.Source.Image.ShouldBe(image);
    }

    [Fact(DisplayName = "Cohesion Test [Workloads] - WorkloadResource: Should round trip a program workload through the serializer")]
    public async Task Serializer_WithProgramWorkload_ShouldRoundTrip()
    {
        // Arrange
        var workload = Program(properties =>
        {
            properties.Tier = "batch";
            properties.Replicas = 1;
            properties.Stateful = true;
            properties.Ports.Add(new WorkloadPort("http", 8080));
            properties.Ports.Add(new WorkloadPort("metrics", 9090, WorkloadPortProtocol.Udp));
            properties.Settings["Label"] = new ResourceValue<string>.Literal("jobs");
            properties.Settings["Upstream"] = new ResourceValue<string>.Output(new("test", "catalog", _volume, "url"));
            properties.Mounts.Add(new WorkloadMount(_volume, "/data"));
            properties.Readiness = new WorkloadProbe("http", "/ready", TimeSpan.FromSeconds(10));
            properties.Identity = new ResourceId("worker", new ResourceCategory("cohesion.identity", "identity"));
        });

        // Act
        var (json, copy) = await RoundTripAsync(workload);

        // Assert
        json.ShouldContain("\"program\":{\"projectPath\":\"Jobs/Jobs.csproj\",\"assemblyName\":\"Test.Jobs\"},\"tier\":\"batch\",\"replicas\":1", Case.Sensitive);
        json.ShouldContain("\"readiness\":{\"port\":\"http\",\"path\":\"/ready\",\"period\":\"00:00:10\"}", Case.Sensitive);
        json.ShouldNotContain("\"image\"");
        copy.Properties.Image.ShouldBeNull();
        copy.Properties.Program.ShouldBe(workload.Properties.Program);
        copy.Properties.Tier.ShouldBe("batch");
        copy.Properties.Replicas.ShouldBe(1);
        copy.Properties.Ports.ShouldBe(workload.Properties.Ports);
        copy.Properties.Settings.ShouldBe(workload.Properties.Settings, ignoreOrder: true);
        copy.Properties.Stateful.ShouldBeTrue();
        copy.Properties.OneShot.ShouldBeFalse();
        copy.Properties.Mounts.ShouldBe(workload.Properties.Mounts);
        copy.Properties.Readiness.ShouldBe(workload.Properties.Readiness);
        copy.Properties.Identity.ShouldBe(workload.Properties.Identity);
        copy.Source.ShouldBe(WorkloadSource.FromProgram("Test.Jobs", "batch"));
    }

    [Fact(DisplayName = "Cohesion Test [Workloads] - WorkloadResource: Should round trip an image workload through the serializer")]
    public async Task Serializer_WithImageWorkload_ShouldRoundTrip()
    {
        // Arrange
        var workload = Image(properties => { properties.Replicas = 3; properties.OneShot = true; });

        // Act
        var (json, copy) = await RoundTripAsync(workload);

        // Assert
        json.ShouldContain("\"properties\":{\"image\":\"example.com/jobs:1\",\"replicas\":3,\"ports\":[],\"settings\":{},\"stateful\":false,\"oneShot\":true,\"mounts\":[]}", Case.Sensitive);
        copy.Properties.Image.ShouldBe("example.com/jobs:1");
        copy.Properties.Program.ShouldBeNull();
        copy.Properties.Replicas.ShouldBe(3);
        copy.Properties.OneShot.ShouldBeTrue();
        copy.Properties.Readiness.ShouldBeNull();
        copy.Properties.Identity.ShouldBeNull();
        copy.Source.ShouldBe(WorkloadSource.FromImage("example.com/jobs:1"));
    }

    [Fact(DisplayName = "Cohesion Test [Workloads] - WorkloadResource: Should read a minimal document with its defaults")]
    public async Task Serializer_WithMinimalDocument_ShouldUseDefaults()
    {
        // Act
        var read = await ReadAsync(Document("{\"image\":\"example.com/jobs:1\"}"));

        // Assert
        var workload = read.Definitions.ShouldHaveSingleItem().Resource.ShouldBeOfType<WorkloadResource>();
        workload.Properties.Replicas.ShouldBe(1);
        workload.Properties.Ports.ShouldBeEmpty();
        workload.Properties.Settings.ShouldBeEmpty();
        workload.Properties.Stateful.ShouldBeFalse();
        workload.Properties.Mounts.ShouldBeEmpty();
    }

    [Theory(DisplayName = "Cohesion Test [Workloads] - WorkloadResource: Should read a document with both or neither source and leave it to the definition")]
    [InlineData("{}", "WorkloadSourceRequired")]
    [InlineData("{\"image\":\"example.com/jobs:1\",\"program\":{\"projectPath\":\"Jobs/Jobs.csproj\"}}", "WorkloadSourceAmbiguous")]
    public async Task Serializer_WithBadSource_ShouldReadAndReport(string properties, string code)
    {
        // Act
        var definition = (await ReadAsync(Document(properties))).Definitions.ShouldHaveSingleItem().ShouldBeOfType<WorkloadResourceDefinition>();
        var context = new ResourceValidationContext();
        await definition.ValidateAsync(context);

        // Assert
        context.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe(code);
    }

    [Theory(DisplayName = "Cohesion Test [Workloads] - WorkloadResource: Should refuse a document it cannot read and name the cause")]
    [InlineData("{\"image\":\"i\",\"replicas\":\"two\"}", "replicas")]
    [InlineData("{\"image\":\"i\",\"replicas\":4294967296}", "replicas")]
    [InlineData("{\"image\":\"i\",\"ports\":[{\"number\":80}]}", "ports[0].name")]
    [InlineData("{\"image\":\"i\",\"ports\":[{\"name\":\"http\"}]}", "ports[0].number")]
    [InlineData("{\"image\":\"i\",\"ports\":[{\"name\":\"Http\",\"number\":80}]}", "ports[0]")]
    [InlineData("{\"image\":\"i\",\"ports\":[{\"name\":\"http\",\"number\":80,\"protocol\":\"Sctp\"}]}", "ports[0].protocol")]
    [InlineData("{\"image\":\"i\",\"ports\":[{\"name\":\"http\",\"number\":80,\"protocol\":\"1\"}]}", "ports[0].protocol")]
    [InlineData("{\"image\":\"i\",\"settings\":{\"Label\":null}}", "settings.Label")]
    [InlineData("{\"image\":\"i\",\"mounts\":[{\"path\":\"/data\"}]}", "mounts[0].volume")]
    [InlineData("{\"image\":\"i\",\"mounts\":[{\"volume\":\"cohesion.storage/volume/data\",\"path\":\"data\"}]}", "mounts[0]")]
    [InlineData("{\"image\":\"i\",\"mounts\":[{\"volume\":\"data\",\"path\":\"/data\"}]}", "mounts[0].volume")]
    [InlineData("{\"image\":\"i\",\"readiness\":{\"path\":\"/ready\"}}", "readiness.port")]
    [InlineData("{\"image\":\"i\",\"readiness\":{\"port\":\"http\",\"path\":\"/ready\",\"period\":\"10s\"}}", "readiness.period")]
    [InlineData("{\"image\":\"i\",\"identity\":\"worker\"}", "identity")]
    [InlineData("{\"image\":\"i\",\"scale\":2}", "scale")]
    [InlineData("{\"program\":{\"projectPath\":\"p\",\"framework\":\"net10.0\"}}", "framework")]
    public async Task Serializer_WithUnreadableWorkload_ShouldThrow(string properties, string cause)
    {
        // Act
        var exception = await Should.ThrowAsync<InvalidDataException>(() => ReadAsync(Document(properties)));

        // Assert
        _output.WriteLine(exception.ToString());
        exception.ToString().ShouldContain(cause, Case.Sensitive);
    }

    [Fact(DisplayName = "Cohesion Test [Workloads] - WorkloadResourceDefinition: Should report nothing for a valid workload")]
    public async Task ValidateAsync_WithValidWorkload_ShouldReportNothing()
    {
        (await ValidateAsync(Image())).Diagnostics.ShouldBeEmpty();
        (await ValidateAsync(Program(properties => { properties.Tier = "batch"; properties.Stateful = true; properties.Mounts.Add(new WorkloadMount(_volume, "/data")); })))
            .Diagnostics.ShouldBeEmpty();
    }

    [Fact(DisplayName = "Cohesion Test [Workloads] - WorkloadResourceDefinition: Should report a workload without a source")]
    public async Task ValidateAsync_WithoutSource_ShouldReportSourceRequired()
    {
        var workload = new WorkloadResource("jobs");
        workload.Properties.Program = new ProgramInfo();

        AssertSingle(await ValidateAsync(workload), "WorkloadSourceRequired", null);
        Should.Throw<InvalidOperationException>(() => workload.Source);
    }

    [Fact(DisplayName = "Cohesion Test [Workloads] - WorkloadResourceDefinition: Should report a workload with an image and a program")]
    public async Task ValidateAsync_WithImageAndProgram_ShouldReportSourceAmbiguous()
    {
        var workload = Image(properties => properties.Program = new ProgramInfo { AssemblyName = "Test.Jobs" });

        AssertSingle(await ValidateAsync(workload), "WorkloadSourceAmbiguous", null);
        Should.Throw<InvalidOperationException>(() => workload.Source);
    }

    [Fact(DisplayName = "Cohesion Test [Workloads] - WorkloadResourceDefinition: Should accept a standalone image with an empty program")]
    public async Task ValidateAsync_WithImageAndEmptyProgram_ShouldUseTheStandaloneImage()
    {
        var workload = Image(properties => properties.Program = new ProgramInfo());

        (await ValidateAsync(workload)).Diagnostics.ShouldBeEmpty();
        workload.Source.ShouldBe(WorkloadSource.FromImage(workload.Properties.Image!));
    }

    [Fact(DisplayName = "Cohesion Test [Workloads] - WorkloadResourceDefinition: Should report ambiguity for standalone and program images")]
    public async Task ValidateAsync_WithStandaloneAndProgramImages_ShouldReportSourceAmbiguous()
    {
        var workload = Image(properties => properties.Program = new ProgramInfo { Image = "example.com/program:1" });

        AssertSingle(await ValidateAsync(workload), "WorkloadSourceAmbiguous", null);
        Should.Throw<InvalidOperationException>(() => workload.Source);
    }

    [Theory(DisplayName = "Cohesion Test [Workloads] - WorkloadResourceDefinition: Should report a tier on an image or a blank tier")]
    [InlineData(true, "batch")]
    [InlineData(false, " ")]
    public async Task ValidateAsync_WithInvalidTier_ShouldReportTierRequiresProgram(bool image, string tier)
    {
        var workload = image ? Image(properties => properties.Tier = tier) : Program(properties => properties.Tier = tier);

        AssertSingle(await ValidateAsync(workload), "WorkloadTierRequiresProgram", "tier");
    }

    [Fact(DisplayName = "Cohesion Test [Workloads] - WorkloadResourceDefinition: Should report a negative replica count")]
    public async Task ValidateAsync_WithNegativeReplicas_ShouldReportReplicasInvalid()
        => AssertSingle(await ValidateAsync(Image(properties => properties.Replicas = -1)), "WorkloadReplicasInvalid", "replicas");

    [Fact(DisplayName = "Cohesion Test [Workloads] - WorkloadResourceDefinition: Should report a stateful workload with more than one replica")]
    public async Task ValidateAsync_WithScaledStatefulWorkload_ShouldReportStatefulReplicasInvalid()
        => AssertSingle(await ValidateAsync(Image(properties => { properties.Stateful = true; properties.Replicas = 2; })),
            "WorkloadStatefulReplicasInvalid", "replicas");

    [Fact(DisplayName = "Cohesion Test [Workloads] - WorkloadResourceDefinition: Should report a mount on a workload that is not stateful")]
    public async Task ValidateAsync_WithMountWithoutState_ShouldReportMountRequiresStateful()
        => AssertSingle(await ValidateAsync(Image(properties => properties.Mounts.Add(new WorkloadMount(_volume, "/data")))),
            "WorkloadMountRequiresStateful", "mounts");

    [Fact(DisplayName = "Cohesion Test [Workloads] - WorkloadResourceDefinition: Should report two volumes at one path")]
    public async Task ValidateAsync_WithDuplicateMountPath_ShouldReportMountPathDuplicate()
    {
        var other = new ResourceId("logs", _volume.Category);
        var workload = Image(properties =>
        {
            properties.Stateful = true;
            properties.Mounts.Add(new WorkloadMount(_volume, "/data"));
            properties.Mounts.Add(new WorkloadMount(other, "/data"));
        });

        AssertSingle(await ValidateAsync(workload), "WorkloadMountPathDuplicate", "mounts[1].path");
    }

    [Fact(DisplayName = "Cohesion Test [Workloads] - WorkloadResourceDefinition: Should replace the replica count through a change")]
    public async Task WithChanges_Replicas_ShouldReplaceReplicas()
    {
        var definition = Define(Image());

        var changed = definition.WithChanges([new ResourcePropertyChange("replicas", 4)]);

        changed.ShouldBeOfType<WorkloadResourceDefinition>().Resource.Properties.Replicas.ShouldBe(4);
        definition.Resource.Properties.Replicas.ShouldBe(1);
        var context = new ResourceValidationContext();
        await changed.ValidateAsync(context);
        context.Diagnostics.ShouldBeEmpty();
    }

    [Fact(DisplayName = "Cohesion Test [Workloads] - WorkloadResourceDefinition: Should report a stateful workload changed to two replicas")]
    public async Task WithChanges_StatefulToTwoReplicas_ShouldReport()
    {
        var definition = Define(Image(properties => properties.Stateful = true));

        var changed = definition.WithChanges([new ResourcePropertyChange("replicas", 2)]);
        var context = new ResourceValidationContext();
        await changed.ValidateAsync(context);

        AssertSingle(context, "WorkloadStatefulReplicasInvalid", "replicas");
    }

    [Theory(DisplayName = "Cohesion Test [Workloads] - WorkloadResourceDefinition: Should refuse a change of another property or of another type")]
    [InlineData("image", "example.com/jobs:2", typeof(InvalidOperationException))]
    [InlineData("replicas", 4L, typeof(ArgumentException))]
    public void WithChanges_NotWritable_ShouldThrow(string property, object value, Type exception)
    {
        var definition = Define(Image());

        Should.Throw(() => definition.WithChanges([new ResourcePropertyChange(property, value)]), exception);
    }

    private static WorkloadResource Image(Action<WorkloadResourceProperties>? configure = null)
    {
        var workload = new WorkloadResource("jobs");
        workload.Properties.Image = "example.com/jobs:1";
        configure?.Invoke(workload.Properties);
        return workload;
    }

    private static WorkloadResource Program(Action<WorkloadResourceProperties>? configure = null)
    {
        var workload = new WorkloadResource("jobs");
        workload.Properties.Program = new ProgramInfo { ProjectPath = "Jobs/Jobs.csproj", AssemblyName = "Test.Jobs" };
        configure?.Invoke(workload.Properties);
        return workload;
    }

    private static void AssertSingle(ResourceValidationContext context, string code, string? path)
    {
        var diagnostic = context.Diagnostics.ShouldHaveSingleItem();
        diagnostic.Severity.ShouldBe(ResourceDiagnosticSeverity.Error);
        diagnostic.Code.ShouldBe(code);
        diagnostic.Path.ShouldBe(path);
        diagnostic.Message.ShouldNotBeNullOrWhiteSpace();
    }

    private static WorkloadResourceDefinition Define(WorkloadResource workload)
        => new ResourceModelBuilder(_application).AddResource(workload).Build().Definitions.ShouldHaveSingleItem()
            .ShouldBeOfType<WorkloadResourceDefinition>();

    private static async Task<ResourceValidationContext> ValidateAsync(WorkloadResource workload)
    {
        var context = new ResourceValidationContext();
        await Define(workload).ValidateAsync(context);
        return context;
    }

    private async Task<(string Json, WorkloadResource Copy)> RoundTripAsync(WorkloadResource workload)
    {
        var json = await WriteAsync(new ResourceModelBuilder(_application).AddResource(workload).Build());
        _output.WriteLine(json);
        var entry = (await ReadAsync(json)).Definitions.ShouldHaveSingleItem();
        entry.ShouldBeOfType<WorkloadResourceDefinition>();
        var copy = entry.Resource.ShouldBeOfType<WorkloadResource>();
        copy.Id.ShouldBe(workload.Id);
        return (json, copy);
    }

    private static string Document(string properties)
        => "{\"application\":\"" + application + "\",\"resources\":[{\"id\":\"cohesion.workloads/workload/jobs\",\"properties\":" + properties + "}]}";

    private static async Task<string> WriteAsync(IResourceModel model)
    {
        using var stream = new MemoryStream();
        await ResourceModelSerializer.Default.SerializeResourceModelAsync(model, stream);
        return Encoding.UTF8.GetString(stream.ToArray());
    }

    private static async Task<IResourceModel> ReadAsync(string json)
    {
        var context = new ResourceModelSerializerContext().Add<WorkloadResource>();
        using var stream = new MemoryStream(Encoding.UTF8.GetBytes(json));
        return await ResourceModelSerializer.Default.DeserializeResourceModelAsync(stream, context);
    }
}
