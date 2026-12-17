using System;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Configuration.CommandLine;
using Assimalign.Cohesion.Connections.InMemory;
using Assimalign.Cohesion.Connections.Tcp;
using Assimalign.Cohesion.Database.Sql;
using Assimalign.Cohesion.Hosting.Internal;
using Assimalign.Cohesion.JsonSchema;

namespace Assimalign.Cohesion.Database.Hosting.Tests;

public sealed class ConnectionFilePublisherTests
{
    [Fact(DisplayName = "Cohesion Test [Database.Hosting] - Start: Local publishes the bound SQL endpoint and open databases until stop")]
    public async Task Start_LocalApplication_ShouldPublishBoundServerUntilStop()
    {
        // Arrange
        using var program = new LocalDatabaseProgram();
        using var process = Process.GetCurrentProcess();
        await using IDatabaseApplication application = program.CreateBuilder().Build();
        Directory.Exists(program.RunDirectory).ShouldBeFalse();

        // Act
        await application.StartAsync(TestTimeout.Token());

        // Assert
        var endpoint = application.Context.Servers.ShouldHaveSingleItem().ShouldBeOfType<SqlDatabaseServer>()
            .EndPoint.ShouldBeOfType<IPEndPoint>();
        endpoint.Port.ShouldBeGreaterThan(0);
        string path = Directory.GetFiles(program.RunDirectory).ShouldHaveSingleItem();
        byte[] data = File.ReadAllBytes(path);
        ConnectionFile.TryParse(data, out var parsed).ShouldBeTrue();
        ConnectionFile file = parsed.ShouldNotBeNull();
        ConnectionFile.TryGetProcessId(Path.GetFileName(path), out int owner).ShouldBeTrue();
        owner.ShouldBe(file.ProcessId);
        file.ProcessId.ShouldBe(process.Id);
        file.ProcessStartTime.ShouldBe(process.StartTime.ToUniversalTime(), TimeSpan.FromSeconds(2));
        file.Application.ShouldBe(Assembly.GetEntryAssembly()?.GetName().Name ?? "database");
        file.Environment.ShouldBe("Local");
        file.CohesionVersion.ShouldBe(typeof(DatabaseApplication).Assembly
            .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion.Split('+', 2)[0]);
        var resource = file.Resources.ShouldHaveSingleItem().ShouldBeOfType<DatabaseResource>();
        resource.Kind.ShouldBe("database");
        resource.Model.ShouldBe("Sql");
        resource.Engine.ShouldBe("orders");
        resource.Endpoints.ShouldBe([$"cohesion-db://127.0.0.1:{endpoint.Port}"]);
        resource.Databases.ShouldBe(["store"]);

        using var document = JsonDocument.Parse(data);
        document.RootElement.TryGetProperty("projectPath", out _).ShouldBeFalse();
        document.RootElement.GetProperty("resources")[0].TryGetProperty("authentication", out _).ShouldBeFalse();
        var schema = JsonSchemaDocument.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "cohesion.run.json")));
        var options = new JsonSchemaEvaluationOptions { FormatAssertion = true };
        schema.IsValid(document.RootElement, options).ShouldBeTrue();
        var mixed = JsonNode.Parse(data)!;
        JsonNode other = new JsonObject { ["kind"] = "other" };
        mixed["resources"]!.AsArray().Add(other);
        schema.IsValid(JsonElement.Parse(mixed.ToJsonString()), options).ShouldBeTrue();

        var examples = schema.Source.GetProperty("examples");
        foreach (JsonElement example in examples.EnumerateArray())
        {
            schema.IsValid(example, options).ShouldBeTrue();
            ConnectionFile.TryParse(Encoding.UTF8.GetBytes(example.GetRawText()), out _).ShouldBeTrue();
        }

        await application.StopAsync(TestTimeout.Token());
        Directory.GetFiles(program.RunDirectory).ShouldBeEmpty();
    }

    [Fact(DisplayName = "Cohesion Test [Database.Hosting] - Local connection files identify the key-value model using the version 1 schema")]
    public async Task Start_KeyValuePair_ShouldPublishVersionOneModelName()
    {
        // Arrange
        using var program = new LocalDatabaseProgram();
        var builder = program.CreateBuilder();
        await using var engine = new RecordingEngine("keys", EngineModel.KeyValuePair);
        engine.AddServer(owner => new RecordingServer([], engine: owner)
        {
            BoundEndPoint = new IPEndPoint(IPAddress.Loopback, 5740),
        });
        builder.AddEngine(engine);
        await using IDatabaseApplication application = builder.Build();

        // Act
        await application.StartAsync(TestTimeout.Token());

        // Assert
        string path = Directory.GetFiles(program.RunDirectory).ShouldHaveSingleItem();
        ConnectionFile.TryRead(path, out var parsed).ShouldBeTrue();
        parsed.ShouldNotBeNull().Resources.OfType<DatabaseResource>().Single(resource => resource.Engine == "keys").Model.ShouldBe("KeyValueStore");
    }

    [Fact(DisplayName = "Cohesion Test [Database.Hosting] - Stop: applications in one process remove only their own connection files")]
    public async Task Stop_TwoLocalApplications_ShouldLeaveTheOtherFile()
    {
        // Arrange
        using var program = new LocalDatabaseProgram();
        await using IDatabaseApplication first = program.CreateBuilder().Build();
        await using IDatabaseApplication second = program.CreateBuilder().Build();
        await first.StartAsync(TestTimeout.Token());
        string firstPath = Directory.GetFiles(program.RunDirectory).ShouldHaveSingleItem();

        // Act
        await second.StartAsync(TestTimeout.Token());
        string[] paths = Directory.GetFiles(program.RunDirectory);
        await first.StopAsync(TestTimeout.Token());

        // Assert
        paths.Length.ShouldBe(2);
        string secondPath = paths.Where(path => path != firstPath).ShouldHaveSingleItem();
        Directory.GetFiles(program.RunDirectory).ShouldHaveSingleItem().ShouldBe(secondPath);
        ConnectionFile.TryRead(secondPath, out var parsed).ShouldBeTrue();
        var file = parsed.ShouldNotBeNull();
        string prefix = Path.GetFileNameWithoutExtension(file.FileName) + ".";
        string stem = Path.GetFileNameWithoutExtension(secondPath);
        stem.ShouldStartWith(prefix, Case.Sensitive);
        long.TryParse(stem.AsSpan(prefix.Length), NumberStyles.None, CultureInfo.InvariantCulture, out long sequence).ShouldBeTrue();
        sequence.ShouldBeGreaterThan(0L);
        file.Resources.ShouldHaveSingleItem().Endpoints.ShouldBe([$"cohesion-db://{second.Context.Servers.Single().EndPoint}"]);
        await second.StopAsync(TestTimeout.Token());
        Directory.GetFiles(program.RunDirectory).ShouldBeEmpty();
    }

    [Theory(DisplayName = "Cohesion Test [Database.Hosting] - Dispose: wildcard listeners advertise loopback and disposal removes the file")]
    [InlineData("0.0.0.0", "127.0.0.1")]
    [InlineData("::", "[::1]")]
    public async Task Dispose_WildcardListener_ShouldPublishLoopbackAndRemoveFile(string bind, string host)
    {
        // Arrange
        if (bind == "::" && !Socket.OSSupportsIPv6) { return; }
        using var program = new LocalDatabaseProgram();
        var builder = program.CreateBuilder(address: IPAddress.Parse(bind));

        // Act
        await using (IDatabaseApplication application = builder.Build())
        {
            await application.StartAsync(TestTimeout.Token());
            var endpoint = application.Context.Servers.ShouldHaveSingleItem().EndPoint.ShouldBeOfType<IPEndPoint>();
            string path = Directory.GetFiles(program.RunDirectory).ShouldHaveSingleItem();
            ConnectionFile.TryRead(path, out var file).ShouldBeTrue();
            file.ShouldNotBeNull().Resources.ShouldHaveSingleItem().Endpoints.ShouldBe([$"cohesion-db://{host}:{endpoint.Port}"]);
        }

        // Assert
        Directory.GetFiles(program.RunDirectory).ShouldBeEmpty();
    }

    [Theory(DisplayName = "Cohesion Test [Database.Hosting] - Build: only Local publishes and only false opts out at build time")]
    [InlineData("Production", "true", false)]
    [InlineData("Development", "true", false)]
    [InlineData("Local", "FaLsE", false)]
    [InlineData("local", "other", true)]
    public async Task Build_ConnectionFileSetting_ShouldDecideOnce(string environment, string setting, bool published)
    {
        // Arrange
        using var program = new LocalDatabaseProgram();
        var builder = program.CreateBuilder(environment);
        builder.Configuration.AddCommandLine([$"--Cohesion:ConnectionFile={setting}"]);
        await using IDatabaseApplication application = builder.Build();
        builder.Configuration["Cohesion:ConnectionFile"] = (!published).ToString();
        builder.Configuration["Cohesion:ConnectionFile"].ShouldBe((!published).ToString());

        // Act
        await application.StartAsync(TestTimeout.Token());

        // Assert
        Directory.Exists(program.RunDirectory).ShouldBe(published);
        if (published) { Directory.GetFiles(program.RunDirectory).ShouldHaveSingleItem(); }
    }

    [Fact(DisplayName = "Cohesion Test [Database.Hosting] - Start: an in-memory listener has no connection file")]
    public async Task Start_NoIpEndpoint_ShouldSkipPublication()
    {
        // Arrange
        using var program = new LocalDatabaseProgram();
        var builder = new DatabaseApplicationBuilder(new DatabaseApplicationOptions { Environment = "Local" })
        {
            ConnectionFileDirectory = program.RunDirectory,
        };
        builder.AddSql("memory", sql => sql.AddServer(options => options.Listener = new InMemoryConnectionListener()));
        await using IDatabaseApplication application = builder.Build();

        // Act
        await application.StartAsync(TestTimeout.Token());

        // Assert
        Directory.Exists(program.RunDirectory).ShouldBeFalse();
    }

    [Fact(DisplayName = "Cohesion Test [Database.Hosting] - Start: mixed listeners preserve IP endpoint and database order")]
    public async Task Start_MixedListeners_ShouldPublishOnlyIpServersInOrder()
    {
        // Arrange
        using var program = new LocalDatabaseProgram();
        var builder = program.CreateBuilder();
        builder.AddSql("embedded", sql => sql.AddDatabase("private"));
        builder.AddSql("archive", sql =>
        {
            sql.AddDatabase("retired").AddDatabase("closed");
            sql.AddServer(options => options.Listener = TcpConnectionListener.Create(tcp => tcp.EndPoint = new IPEndPoint(IPAddress.Loopback, 0)));
            sql.AddServer(options => options.Listener = new InMemoryConnectionListener());
            sql.AddServer(options => options.Listener = TcpConnectionListener.Create(tcp => tcp.EndPoint = new IPEndPoint(IPAddress.Loopback, 0)));
        });
        await using IDatabaseApplication application = builder.Build();

        // Act
        await application.StartAsync(TestTimeout.Token());

        // Assert
        ConnectionFile.TryRead(Directory.GetFiles(program.RunDirectory).ShouldHaveSingleItem(), out var file).ShouldBeTrue();
        var resources = file.ShouldNotBeNull().Resources.Cast<DatabaseResource>().ToArray();
        resources.Select(resource => resource.Engine).ShouldBe(["orders", "archive"]);
        var archive = application.Context.GetEngine("archive");
        resources[1].Endpoints.ShouldBe([$"cohesion-db://{archive.Servers[0].EndPoint}", $"cohesion-db://{archive.Servers[2].EndPoint}"]);
        resources[1].Databases.ShouldBe(archive.OpenDatabases.Select(database => database.Name.ToString()));
    }

    [Fact(DisplayName = "Cohesion Test [Database.Hosting] - Start: Unix directory and file permissions are owner-only")]
    public async Task Start_ExistingUnixDirectory_ShouldTightenPermissions()
    {
        // Arrange
        if (OperatingSystem.IsWindows()) { return; }
        using var program = new LocalDatabaseProgram();
        Directory.CreateDirectory(program.RunDirectory);
        const UnixFileMode fileMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        const UnixFileMode directoryMode = fileMode | UnixFileMode.UserExecute;
        File.SetUnixFileMode(program.RunDirectory, directoryMode | UnixFileMode.GroupRead | UnixFileMode.OtherRead);
        await using IDatabaseApplication application = program.CreateBuilder().Build();

        // Act
        await application.StartAsync(TestTimeout.Token());

        // Assert
        File.GetUnixFileMode(program.RunDirectory).ShouldBe(directoryMode);
        File.GetUnixFileMode(Directory.GetFiles(program.RunDirectory).ShouldHaveSingleItem()).ShouldBe(fileMode);
    }

    [Fact(DisplayName = "Cohesion Test [Database.Hosting] - Start: sweep removes stale connection files and keeps live or unrelated files")]
    public async Task Start_StaleFiles_ShouldSweepOnlyRecognizedDeadFiles()
    {
        // Arrange
        using var program = new LocalDatabaseProgram();
        using var process = Process.GetCurrentProcess();
        var start = OperatingSystem.IsWindows()
            ? new ProcessStartInfo("cmd.exe", "/d /c exit 0")
            : new ProcessStartInfo("/bin/sh", "-c \"exit 0\"");
        int deadId;
        using (Process child = Process.Start(start).ShouldNotBeNull())
        {
            deadId = child.Id;
            await child.WaitForExitAsync(TestTimeout.Token());
        }
        Directory.CreateDirectory(program.RunDirectory);
        var live = new ConnectionFile(process.Id, process.StartTime.ToUniversalTime(), "live", []);
        var dead = live with { ProcessId = deadId, Application = "dead" };
        var previous = live with { Application = "previous", ProcessStartTime = live.ProcessStartTime.AddHours(-1) };
        File.WriteAllBytes(Path.Combine(program.RunDirectory, live.FileName), live.Serialize());
        File.WriteAllBytes(Path.Combine(program.RunDirectory, dead.FileName), dead.Serialize());
        File.WriteAllBytes(Path.Combine(program.RunDirectory, previous.FileName), previous.Serialize());
        string[] keep = [$"{process.Id}-invalid.json", $"{process.Id}-live.tmp", $"{deadId}.json", "unrelated.tmp", $"{deadId}-other.txt"];
        string[] remove = [$"{deadId}-invalid.json", $"{deadId}-dead.web.1.json", $"{deadId}.tmp", $"{deadId}-dead.json.abcd.tmp"];
        foreach (string name in keep) { File.WriteAllText(Path.Combine(program.RunDirectory, name), "{"); }
        foreach (string name in remove) { File.WriteAllText(Path.Combine(program.RunDirectory, name), "{"); }
        await using IDatabaseApplication application = program.CreateBuilder().Build();

        // Act
        await application.StartAsync(TestTimeout.Token());
        await application.StopAsync(TestTimeout.Token());

        // Assert
        File.ReadAllBytes(Path.Combine(program.RunDirectory, live.FileName)).ShouldBe(live.Serialize());
        File.Exists(Path.Combine(program.RunDirectory, dead.FileName)).ShouldBeFalse();
        File.Exists(Path.Combine(program.RunDirectory, previous.FileName)).ShouldBeFalse();
        foreach (string name in keep) { File.Exists(Path.Combine(program.RunDirectory, name)).ShouldBeTrue(); }
        foreach (string name in remove) { File.Exists(Path.Combine(program.RunDirectory, name)).ShouldBeFalse(); }
    }
}
