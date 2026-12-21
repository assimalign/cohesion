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
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Configuration.CommandLine;
using Assimalign.Cohesion.Connections.InMemory;
using Assimalign.Cohesion.Connections.Tcp;
using Assimalign.Cohesion.Database.Hosting.Internal;
using Assimalign.Cohesion.Database.Sql;
using Assimalign.Cohesion.Hosting.Internal;
using Assimalign.Cohesion.JsonSchema;

namespace Assimalign.Cohesion.Database.Hosting.Tests;

public sealed class DatabaseDevelopmentFilePublisherTests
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
        string folder = Directory.GetDirectories(program.RunDirectory).ShouldHaveSingleItem();
        DevelopmentDirectory.TryReadFile(folder, DatabaseDevelopmentFile.FileName, out var parsed, out var bytes).ShouldBeTrue();
        DevelopmentManifest file = parsed.ShouldNotBeNull();
        file.Host.ShouldBe("database");
        file.Files.ShouldBe(["database.json"]);
        DevelopmentDirectory.TryGetProcessId(Path.GetFileName(folder), out int owner).ShouldBeTrue();
        owner.ShouldBe(file.ProcessId);
        file.ProcessId.ShouldBe(process.Id);
        file.ProcessStartTime.ShouldBe(process.StartTime.ToUniversalTime(), TimeSpan.FromSeconds(2));
        file.Application.ShouldBe(Assembly.GetEntryAssembly()?.GetName().Name ?? "database");
        file.Environment.ShouldBe("Local");
        file.CohesionVersion.ShouldBe(typeof(DatabaseApplication).Assembly
            .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion.Split('+', 2)[0]);
        DatabaseDevelopmentFile.TryParse(bytes, out var database).ShouldBeTrue();
        var resource = database.ShouldNotBeNull().Engines.ShouldHaveSingleItem();
        resource.Model.ShouldBe("Sql");
        resource.Name.ShouldBe("orders");
        resource.Endpoints.ShouldBe([$"cohesion-db://127.0.0.1:{endpoint.Port}"]);
        resource.Databases.ShouldBe(["store"]);

        using var document = JsonDocument.Parse(bytes);
        document.RootElement.GetProperty("engines")[0].TryGetProperty("authentication", out _).ShouldBeFalse();
        var options = new JsonSchemaEvaluationOptions { FormatAssertion = true };
        var schema = JsonSchemaDocument.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "development.database.schema.json")));
        schema.IsValid(document.RootElement, options).ShouldBeTrue();
        foreach (JsonElement example in schema.Source.GetProperty("examples").EnumerateArray())
        {
            schema.IsValid(example, options).ShouldBeTrue();
            DatabaseDevelopmentFile.TryParse(Encoding.UTF8.GetBytes(example.GetRawText()), out _).ShouldBeTrue();
        }
        var manifest = JsonSchemaDocument.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "development.manifest.schema.json")));
        manifest.IsValid(JsonElement.Parse(File.ReadAllBytes(Path.Combine(folder, DevelopmentManifest.FileName))), options).ShouldBeTrue();
        foreach (JsonElement example in manifest.Source.GetProperty("examples").EnumerateArray())
        {
            manifest.IsValid(example, options).ShouldBeTrue();
            DevelopmentManifest.TryParse(Encoding.UTF8.GetBytes(example.GetRawText()), out _).ShouldBeTrue();
        }

        await application.StopAsync(TestTimeout.Token());
        Directory.GetFileSystemEntries(program.RunDirectory).ShouldBeEmpty();
    }

    [Fact(DisplayName = "Cohesion Test [Database.Hosting] - Start: database.json uses the engine model name")]
    public async Task Start_KeyValuePair_ShouldPublishEnumName()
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
        string folder = Directory.GetDirectories(program.RunDirectory).ShouldHaveSingleItem();
        ReadDatabaseFile(folder).Engines.Single(engine => engine.Name == "keys").Model.ShouldBe("KeyValuePair");
    }

    [Fact(DisplayName = "Cohesion Test [Database.Hosting] - Stop: applications in one process remove only their own folders")]
    public async Task Stop_TwoLocalApplications_ShouldLeaveTheOtherFolder()
    {
        // Arrange
        using var program = new LocalDatabaseProgram();
        await using IDatabaseApplication first = program.CreateBuilder().Build();
        await using IDatabaseApplication second = program.CreateBuilder().Build();
        await first.StartAsync(TestTimeout.Token());
        string firstPath = Directory.GetDirectories(program.RunDirectory).ShouldHaveSingleItem();

        // Act
        await second.StartAsync(TestTimeout.Token());
        string[] paths = Directory.GetDirectories(program.RunDirectory);
        await first.StopAsync(TestTimeout.Token());

        // Assert
        paths.Length.ShouldBe(2);
        string secondPath = paths.Where(path => path != firstPath).ShouldHaveSingleItem();
        Directory.GetDirectories(program.RunDirectory).ShouldHaveSingleItem().ShouldBe(secondPath);
        var file = ReadDatabaseFile(secondPath);
        DevelopmentManifest.TryRead(secondPath, out var manifest).ShouldBeTrue();
        string prefix = DevelopmentDirectory.GetFolderName(Environment.ProcessId, manifest.ShouldNotBeNull().Application, "database", 0) + ".";
        string stem = Path.GetFileName(secondPath);
        stem.ShouldStartWith(prefix, Case.Sensitive);
        long.TryParse(stem.AsSpan(prefix.Length), NumberStyles.None, CultureInfo.InvariantCulture, out long sequence).ShouldBeTrue();
        sequence.ShouldBeGreaterThan(0L);
        file.Engines.ShouldHaveSingleItem().Endpoints.ShouldBe([$"cohesion-db://{second.Context.Servers.Single().EndPoint}"]);
        await second.StopAsync(TestTimeout.Token());
        Directory.GetFileSystemEntries(program.RunDirectory).ShouldBeEmpty();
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
            string path = Directory.GetDirectories(program.RunDirectory).ShouldHaveSingleItem();
            ReadDatabaseFile(path).Engines.ShouldHaveSingleItem().Endpoints.ShouldBe([$"cohesion-db://{host}:{endpoint.Port}"]);
        }

        // Assert
        Directory.GetFileSystemEntries(program.RunDirectory).ShouldBeEmpty();
    }

    [Theory(DisplayName = "Cohesion Test [Database.Hosting] - Build: only Local publishes and only false opts out at build time")]
    [InlineData("Production", "true", false)]
    [InlineData("Development", "true", false)]
    [InlineData("Local", "FaLsE", false)]
    [InlineData("local", "other", true)]
    public async Task Build_DevelopmentFilesSetting_ShouldDecideOnce(string environment, string setting, bool published)
    {
        // Arrange
        using var program = new LocalDatabaseProgram();
        var builder = program.CreateBuilder(environment);
        builder.Configuration.AddCommandLine([$"--Cohesion:DevelopmentFiles={setting}"]);
        await using IDatabaseApplication application = builder.Build();
        builder.Configuration["Cohesion:DevelopmentFiles"] = (!published).ToString();
        builder.Configuration["Cohesion:DevelopmentFiles"].ShouldBe((!published).ToString());

        // Act
        await application.StartAsync(TestTimeout.Token());

        // Assert
        Directory.Exists(program.RunDirectory).ShouldBe(published);
        if (published) { Directory.GetDirectories(program.RunDirectory).ShouldHaveSingleItem(); }
    }

    [Fact(DisplayName = "Cohesion Test [Database.Hosting] - Start: an in-memory listener publishes no development files")]
    public async Task Start_NoIpEndpoint_ShouldSkipPublication()
    {
        // Arrange
        using var program = new LocalDatabaseProgram();
        var builder = new DatabaseApplicationBuilder(new DatabaseApplicationOptions { Environment = "Local" })
        {
            DevelopmentFilesDirectory = program.RunDirectory,
        };
        builder.AddSqlEngine("memory", sql => sql.AddServer(options => options.Listener = new InMemoryConnectionListener()));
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
        builder.AddSqlEngine("embedded", sql => sql.AddDatabase("private"));
        builder.AddSqlEngine("archive", sql =>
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
        var resources = ReadDatabaseFile(Directory.GetDirectories(program.RunDirectory).ShouldHaveSingleItem()).Engines;
        resources.Select(resource => resource.Name).ShouldBe(["orders", "archive"]);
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
        string folder = Directory.GetDirectories(program.RunDirectory).ShouldHaveSingleItem();
        File.GetUnixFileMode(folder).ShouldBe(directoryMode);
        File.GetUnixFileMode(Path.Combine(folder, DevelopmentManifest.FileName)).ShouldBe(fileMode);
        File.GetUnixFileMode(Path.Combine(folder, DatabaseDevelopmentFile.FileName)).ShouldBe(fileMode);
    }

    [Fact(DisplayName = "Cohesion Test [Database.Hosting] - Start: sweep removes only dead and reused host folders")]
    public async Task Start_StaleFolders_ShouldKeepLiveAndUncertainOwners()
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
        var live = new DevelopmentManifest(process.Id, process.StartTime.ToUniversalTime(), "live", "database", ["database.json"]);
        string CreateFolder(int pid, string app, DevelopmentManifest? manifest)
        {
            string name = DevelopmentDirectory.GetFolderName(pid, app, "database", 0);
            string folder = Directory.CreateDirectory(Path.Combine(program.RunDirectory, name)).FullName;
            File.WriteAllText(Path.Combine(folder, "database.json"), "{}");
            File.WriteAllText(Path.Combine(folder, "pending.tmp"), "{");
            if (manifest is not null) { File.WriteAllBytes(Path.Combine(folder, DevelopmentManifest.FileName), manifest.Serialize()); }
            return folder;
        }
        string current = CreateFolder(process.Id, "live", live);
        string dead = CreateFolder(deadId, "dead", null);
        string reused = CreateFolder(process.Id, "previous", live with { Application = "previous", ProcessStartTime = live.ProcessStartTime.AddHours(-1) });
        string missing = CreateFolder(process.Id, "incomplete", null);
        string invalid = CreateFolder(process.Id, "invalid", null);
        File.WriteAllText(Path.Combine(invalid, DevelopmentManifest.FileName), "{");
        string mismatch = CreateFolder(process.Id, "mismatch", live with { ProcessId = deadId, ProcessStartTime = live.ProcessStartTime.AddHours(-1) });
        string unrelated = Directory.CreateDirectory(Path.Combine(program.RunDirectory, "unrelated")).FullName;
        string[] keep = [$"{deadId}-dead.json", $"{deadId}-dead.web.1.json", $"{deadId}.tmp", $"{deadId}-dead.json.abcd.tmp"];
        foreach (string name in keep) { File.WriteAllText(Path.Combine(program.RunDirectory, name), "{"); }
        await using IDatabaseApplication application = program.CreateBuilder().Build();

        // Act
        await application.StartAsync(TestTimeout.Token());
        await application.StopAsync(TestTimeout.Token());

        // Assert
        Directory.Exists(dead).ShouldBeFalse();
        Directory.Exists(reused).ShouldBeFalse();
        foreach (string folder in new[] { current, missing, invalid, mismatch })
        {
            File.Exists(Path.Combine(folder, "database.json")).ShouldBeTrue();
        }
        Directory.Exists(unrelated).ShouldBeTrue();
        foreach (string name in keep) { File.Exists(Path.Combine(program.RunDirectory, name)).ShouldBeTrue(); }
    }

    private static DatabaseDevelopmentFile ReadDatabaseFile(string folder)
    {
        DevelopmentDirectory.TryReadFile(folder, DatabaseDevelopmentFile.FileName, out _, out var bytes).ShouldBeTrue();
        DatabaseDevelopmentFile.TryParse(bytes, out var file).ShouldBeTrue();
        return file.ShouldNotBeNull();
    }
}
