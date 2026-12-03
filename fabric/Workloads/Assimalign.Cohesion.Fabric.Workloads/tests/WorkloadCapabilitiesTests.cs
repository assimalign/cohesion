using System.Linq;
using System.Text.Json;

using Assimalign.Cohesion.Fabric.ResourceModel;

using Shouldly;
using Xunit;

namespace Assimalign.Cohesion.Fabric.Workloads.ResourceModel.Tests;

public class WorkloadCapabilitiesTests
{
    private static readonly PlatformName _platform = new("local");

    private static readonly WorkloadCapabilities _capabilities = new(
        ProgramSource: WorkloadSupport.Native,
        ImageSource: WorkloadSupport.Unsupported,
        MaxReplicas: 1,
        PersistentMounts: WorkloadSupport.Emulated("A local directory."),
        Stateful: WorkloadSupport.Native,
        OneShotTasks: WorkloadSupport.Native,
        Probes: WorkloadSupport.Native,
        Isolation: WorkloadIsolation.None);

    [Fact(DisplayName = "Cohesion Test [Workloads] - Check: Should accept a spec the platform supports natively")]
    public void Check_NativeSpec_ShouldHaveNoFindings()
    {
        // Arrange
        var spec = new WorkloadSpec { Source = WorkloadSource.FromProgram("Orders.Api") };

        // Act
        var result = _capabilities.Check(spec, _platform, new FabricEnvironmentPolicy());

        // Assert
        result.Items.ShouldBeEmpty();
    }

    [Fact(DisplayName = "Cohesion Test [Workloads] - Check: Should refuse an unsupported field and too many replicas")]
    public void Check_UnsupportedSpec_ShouldReportErrors()
    {
        // Arrange
        var spec = new WorkloadSpec { Source = WorkloadSource.FromImage("registry.acme.example/orders-api@sha256:9b1e"), Replicas = 3 };

        // Act
        var result = _capabilities.Check(spec, _platform, new FabricEnvironmentPolicy());

        // Assert
        result.HasErrors.ShouldBeTrue();
        result.Items.Select(item => item.Code).ShouldBe(["CapabilityUnsupported", "ReplicasExceedMaximum"]);
        result.Items[0].Path.ShouldBe("spec.source.image");
    }

    [Fact(DisplayName = "Cohesion Test [Workloads] - Check: Should refuse emulation the policy denies and warn on emulation it allows")]
    public void Check_EmulatedField_ShouldFollowPolicy()
    {
        // Arrange
        var volume = new FabricReference(new ResourceTypeName("Cohesion.Storage/volumes"), new ResourceName("orders-data"));
        var spec = new WorkloadSpec { Source = WorkloadSource.FromProgram("Orders.Api"), Mounts = [new WorkloadMount(volume, "/data")] };

        // Act
        var denied = _capabilities.Check(spec, _platform, new FabricEnvironmentPolicy());
        var allowed = _capabilities.Check(spec, _platform, new FabricEnvironmentPolicy { AllowEmulation = true });

        // Assert
        denied.Items.Single().Code.ShouldBe("CapabilityEmulationDenied");
        denied.HasErrors.ShouldBeTrue();
        allowed.Items.Single().Severity.ShouldBe(FabricDiagnosticSeverity.Warning);
        allowed.HasErrors.ShouldBeFalse();
    }

    /// <summary>
    /// Checks the stored capability keys and the enum strings used by the renamed types.
    /// </summary>
    [Fact(DisplayName = "Cohesion Test [Workloads] - Capabilities JSON: Should preserve property names and enum strings")]
    public void Serialize_Capabilities_ShouldPreserveWireNames()
    {
        // Act
        var json = JsonSerializer.SerializeToElement(_capabilities, WorkloadsJsonContext.Default.WorkloadCapabilities);

        // Assert
        json.GetProperty("isolation").GetString().ShouldBe("None");
        json.GetProperty("programSource").GetProperty("level").GetString().ShouldBe("Native");
        json.GetProperty("imageSource").GetProperty("level").GetString().ShouldBe("Unsupported");
        var mounts = json.GetProperty("persistentMounts");
        mounts.GetProperty("level").GetString().ShouldBe("Emulated");
        mounts.GetProperty("note").GetString().ShouldBe("A local directory.");
    }
}
