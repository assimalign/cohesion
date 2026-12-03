using System.Linq;
using System.Text.Json;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Fabric.ResourceModel;

namespace Assimalign.Cohesion.Fabric.Workloads.ResourceModel.Tests;

public class WorkloadsJsonContextTests
{
    private const string spec = """
        {
          "source": { "image": "registry.acme.example/orders-api@sha256:9b1e" },
          "replicas": 3,
          "settings": {
            "Orders:Database": { "$ref": "Cohesion.Database/databases/orders-db", "path": "outputs.connectionString" },
            "Cors:Origins": "https://shop.acme.example"
          },
          "ports": [ { "name": "http", "port": 8080 }, { "name": "syslog", "port": 514, "protocol": "Udp" } ],
          "mounts": [ { "volume": { "$ref": "Cohesion.Storage/volumes/orders-data" }, "path": "/data" } ],
          "platforms": { "kubernetes": { "apiVersion": "2026-12-01", "nodeSelector": { "pool": "general" } } }
        }
        """;

    [Fact(DisplayName = "Cohesion Test [Workloads] - WorkloadsJsonContext: Should read literals, references and platform blocks")]
    public void Deserialize_Spec_ShouldReadEveryPart()
    {
        // Act
        var workload = JsonSerializer.Deserialize(spec, WorkloadsJsonContext.Default.WorkloadSpec);

        // Assert
        workload.ShouldNotBeNull();
        workload.Source.Image.ShouldBe("registry.acme.example/orders-api@sha256:9b1e");
        workload.Replicas.ShouldBe(3);
        var port = workload.Ports[0];
        port.Name.ShouldBe("http");
        port.Number.ShouldBe(8080);
        port.Protocol.ShouldBe(WorkloadPortProtocol.Tcp);
        workload.Ports[1].Protocol.ShouldBe(WorkloadPortProtocol.Udp);
        using var roundTrip = JsonDocument.Parse(JsonSerializer.Serialize(workload, WorkloadsJsonContext.Default.WorkloadSpec));
        var portJson = roundTrip.RootElement.GetProperty("ports")[0];
        portJson.GetProperty("port").GetInt32().ShouldBe(8080);
        portJson.TryGetProperty("protocol", out _).ShouldBeFalse();
        roundTrip.RootElement.GetProperty("ports")[1].GetProperty("protocol").GetString().ShouldBe("Udp");
        workload.Settings["Orders:Database"].Ref!.Path.ShouldBe("outputs.connectionString");
        workload.Settings["Cors:Origins"].Literal.ShouldBe("https://shop.acme.example");
        workload.Mounts.Single().Volume.Name.ShouldBe(new ResourceName("orders-data"));
        workload.Platforms[new PlatformName("kubernetes")].GetProperty("apiVersion").GetString().ShouldBe("2026-12-01");
    }

    [Fact(DisplayName = "Cohesion Test [Workloads] - WorkloadsJsonContext: Should refuse an unknown portable field")]
    public void Deserialize_UnknownField_ShouldThrow()
    {
        // Arrange
        var misspelled = spec.Replace("\"replicas\"", "\"replica\"");

        // Act & Assert
        Should.Throw<JsonException>(() => JsonSerializer.Deserialize(misspelled, WorkloadsJsonContext.Default.WorkloadSpec));
    }
}
