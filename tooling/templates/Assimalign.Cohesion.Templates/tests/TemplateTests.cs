using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Xml.Linq;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Connections.Tcp;
using Assimalign.Cohesion.Database.Client;
using Assimalign.Cohesion.Database.Sql.Client;

namespace Assimalign.Cohesion.Templates.Tests;

/// <summary>Verifies the package as a dotnet new consumer.</summary>
public sealed class TemplateTests : IClassFixture<TemplatePackageFixture>
{
    // Elements of the retired generated application model. No template project may set one.
    private static readonly string[] _retiredElements =
    [
        "CohesionApplicationModel", "CohesionResourceReference", "CohesionResourceName", "CohesionEndpoint",
        "CohesionSetting", "CohesionMount", "CohesionProbe", "CohesionCommand", "CohesionGateways",
        "CohesionGatewayInProcess", "CohesionApplicationName"
    ];

    private readonly TemplateWorkspace _workspace;

    /// <summary>Uses the test collection's private template installation.</summary>
    /// <param name="fixture">The packed and installed template package.</param>
    public TemplateTests(TemplatePackageFixture fixture) => _workspace = fixture.Workspace;

    /// <summary>Instantiates the complete roster and checks every feed-independent scaffold contract.</summary>
    /// <returns>A task representing package instantiation and structural verification.</returns>
    [Fact(DisplayName = "Cohesion Test [Templates] - Instantiate: Every template follows the scaffold contract")]
    public async Task Instantiate_AllTemplates_ShouldFollowScaffoldContractAsync()
    {
        // Arrange: the source roster and unique identities must match the design exactly.
        string[] configs = Directory.GetFiles(TemplateRepository.ContentRoot, "template.json", SearchOption.AllDirectories);
        configs.Length.ShouldBe(TemplateRepository.Roster.Length);
        string[] identities = configs.Select(file =>
        {
            using JsonDocument config = TemplateRepository.ReadJson(file);
            return config.RootElement.GetProperty("identity").GetString()!;
        }).ToArray();
        identities.Distinct(StringComparer.Ordinal).Count().ShouldBe(identities.Length);
        configs.Select(file => Directory.GetParent(Path.GetDirectoryName(file)!)!.Name).Order().ToArray()
            .ShouldBe(TemplateRepository.Roster.Order().ToArray());
        AssertNoRetiredContent(TemplateRepository.ContentRoot, emitted: false);
        SourceProjects(TemplateRepository.ContentRoot).Length.ShouldBe(TemplateRepository.Roster.Length + 1);

        // Act and assert: the installed package, rather than raw content copying, owns every output.
        foreach (string template in TemplateRepository.Roster)
        {
            foreach (string project in SourceProjects(Path.Combine(TemplateRepository.ContentRoot, template)))
            {
                AssertLaunchProfile(project, template);
            }

            string name = template == "cohesion-app" ? "Acme" : "Northwind.Service";
            string output = await _workspace.InstantiateAsync(template, name, cancellationToken: CancellationToken.None);
            AssertScaffold(output, template, name);
        }
    }

    /// <summary>
    /// Checks that only an explicit request for libraries adds the App hosting kernel.
    /// </summary>
    /// <param name="template">The base SDK template to instantiate.</param>
    /// <returns>A task representing verification of both generated projects.</returns>
    [Theory(DisplayName = "Cohesion Test [Templates] - Instantiate: Base SDK templates reference App only with --libraries")]
    [InlineData("cohesion-library")]
    [InlineData("cohesion-console")]
    public async Task Instantiate_BaseSdkTemplates_ShouldReferenceAppOnlyWithLibrariesAsync(string template)
    {
        // Arrange
        const string name = "Northwind.Service";

        // Act
        string plain = await _workspace.InstantiateAsync(template, name, cancellationToken: CancellationToken.None);
        string withLibraries = await _workspace.InstantiateAsync(template, name, ["--libraries", "true"], CancellationToken.None);

        // Assert
        AssertScaffold(plain, template, name);
        AssertScaffold(withLibraries, template, name);
        string source = Directory.GetFiles(plain, "*.cs").ShouldHaveSingleItem();
        string appSource = Directory.GetFiles(withLibraries, "*.cs").ShouldHaveSingleItem();
        File.ReadAllText(appSource).ShouldBe(File.ReadAllText(source));

        XDocument project = XDocument.Load(Path.Combine(plain, name + ".csproj"));
        XDocument appProject = XDocument.Load(Path.Combine(withLibraries, name + ".csproj"));
        project.Root!.Attribute("Sdk")!.Value.ShouldBe("Assimalign.Cohesion.Sdk");
        appProject.Root!.Attribute("Sdk")!.Value.ShouldBe("Assimalign.Cohesion.Sdk");
        project.Descendants("FrameworkReference").ShouldBeEmpty();
        project.Descendants("SelfContained").ShouldBeEmpty();
        project.Descendants("RuntimeIdentifier").ShouldBeEmpty();
        appProject.Descendants("FrameworkReference").ShouldHaveSingleItem()
            .Attribute("Include")!.Value.ShouldBe("Assimalign.Cohesion.App");

        if (template == "cohesion-console")
        {
            appProject.Descendants("SelfContained").ShouldHaveSingleItem().Value.ShouldBe("true");
            XElement runtime = appProject.Descendants("RuntimeIdentifier").ShouldHaveSingleItem();
            runtime.Attribute("Condition")!.Value.ShouldBe("'$(RuntimeIdentifier)' == ''");
            runtime.Value.ShouldBe("$(NETCoreSdkRuntimeIdentifier)");
        }
        else
        {
            appProject.Descendants("SelfContained").ShouldBeEmpty();
            appProject.Descendants("RuntimeIdentifier").ShouldBeEmpty();
        }
    }

    /// <summary>Checks name replacement across the multi-project scaffold.</summary>
    /// <returns>A task representing template instantiation and identity checks.</returns>
    [Fact(DisplayName = "Cohesion Test [Templates] - Identity: Name replacement is explicit")]
    public async Task Instantiate_CustomIdentity_ShouldReplaceNamesAsync()
    {
        string application = await _workspace.InstantiateAsync("cohesion-app", "Northwind");
        AssertScaffold(application, "cohesion-app", "Northwind");
        File.Exists(Path.Combine(application, "Northwind.Api", "Northwind.Api.csproj")).ShouldBeTrue();
        File.Exists(Path.Combine(application, "Northwind.Database", "Northwind.Database.csproj")).ShouldBeTrue();
        File.ReadAllText(Path.Combine(application, "Northwind.slnx"))
            .ShouldContain("Northwind.Api", Case.Sensitive);
    }

    private async Task<string> BuildTemplateAsync(string template, bool libraries = false,
        CancellationToken cancellationToken = default)
    {
        string name = template == "cohesion-app" ? "Acme" : "Northwind.Service";
        string[] arguments = libraries ? ["--libraries", "true"] : [];
        string output = await _workspace.InstantiateAsync(template, name, arguments, cancellationToken);
        // Assert canonical shipped pins before the single feed-version substitution.
        AssertScaffold(output, template, name);
        await _workspace.BuildAsync(output, cancellationToken);
        if (template == "cohesion-spa")
        {
            Directory.GetFiles(Path.Combine(output, "bin"), "index.html", SearchOption.AllDirectories)
                .ShouldNotBeEmpty("The standalone SPA must carry the page served by Program.cs into its output.");
        }

        if (template is "cohesion-web" or "cohesion-spa")
        {
            // The plain templates must answer with no code changes: the self-contained build starts
            // on a machine without Cohesion shared frameworks installed, and the entry point binds
            // the configured endpoint without a UseServer call.
            byte[]? index = template == "cohesion-spa"
                ? await File.ReadAllBytesAsync(Path.Combine(output, "wwwroot", "index.html"), cancellationToken)
                : null;
            string body = await _workspace.GetFromBuiltWebApplicationAsync(output, name, "/", cancellationToken,
                index is null ? null : (client, token) => AssertSpaRoutesAsync(client, index, token));
            body.ShouldContain(template == "cohesion-web" ? "Hello from" : "<html", Case.Insensitive);
        }

        // Nothing is generated from a project file: no manifest and no resource or gateway surface.
        foreach (string project in SourceProjects(output))
        {
            string obj = Path.Combine(Path.GetDirectoryName(project)!, "obj");
            Directory.Exists(obj).ShouldBeTrue($"{project} did not build.");
            Directory.GetFiles(obj, "resource.json", SearchOption.AllDirectories).ShouldBeEmpty();
            Directory.GetFiles(obj, "Resource*.g.cs", SearchOption.AllDirectories).ShouldBeEmpty();
            Directory.GetFiles(obj, "Gateway*.g.cs", SearchOption.AllDirectories).ShouldBeEmpty();
        }

        return output;
    }

    private static async Task AssertSpaRoutesAsync(HttpClient client, byte[] index,
        CancellationToken cancellationToken = default)
    {
        // Arrange: a dot in an earlier segment must not turn a client route into an asset path.
        string[] routes = ["/settings", "/settings/profile", "/release.v1/settings"];
        string[] missingAssets = ["/missing.js", "/assets/missing.css", "/settings/profile.json"];
        HttpMethod[] methods = [HttpMethod.Get, HttpMethod.Head];

        foreach (string route in routes)
        {
            foreach (HttpMethod method in methods)
            {
                // Act
                using var request = new HttpRequestMessage(method, route);
                using HttpResponseMessage response = await client.SendAsync(request, cancellationToken);
                byte[] body = await response.Content.ReadAsByteArrayAsync(cancellationToken);

                // Assert
                response.StatusCode.ShouldBe(HttpStatusCode.OK, $"{method} {route} should serve index.html.");
                (response.Content.Headers.ContentType?.MediaType).ShouldBe("text/html");
                response.Content.Headers.ContentLength.ShouldBe(index.LongLength);
                body.ShouldBe(method == HttpMethod.Get ? index : []);
            }
        }

        foreach (string asset in missingAssets)
        {
            foreach (HttpMethod method in methods)
            {
                // Act
                using var request = new HttpRequestMessage(method, asset);
                using HttpResponseMessage response = await client.SendAsync(request, cancellationToken);

                // Assert
                response.StatusCode.ShouldBe(HttpStatusCode.NotFound, $"{method} {asset} must not fall back to index.html.");
            }
        }
    }

    private static void AssertScaffold(string output, string template, string name)
    {
        using JsonDocument global = TemplateRepository.ReadJson(Path.Combine(output, "global.json"));
        using JsonDocument repositoryGlobal = TemplateRepository.ReadJson(Path.Combine(TemplateRepository.Root, "global.json"));
        JsonProperty[] pins = global.RootElement.GetProperty("msbuild-sdks").EnumerateObject().ToArray();
        pins.Select(pin => pin.Name).Order().ToArray().ShouldBe(TemplateRepository.SdkIds().Order().ToArray());
        pins.Length.ShouldBe(19);
        foreach (JsonProperty pin in pins)
        {
            pin.Value.GetString().ShouldBe(TemplateRepository.Version);
        }

        foreach (string property in new[] { "version", "rollForward" })
        {
            global.RootElement.GetProperty("sdk").GetProperty(property).GetString()
                .ShouldBe(repositoryGlobal.RootElement.GetProperty("sdk").GetProperty(property).GetString());
        }

        string[] projects = SourceProjects(output);
        projects.Length.ShouldBe(template == "cohesion-app" ? 2 : 1);
        foreach (string project in projects)
        {
            AssertLaunchProfile(project, template);
            XDocument document = XDocument.Load(project);
            foreach (string element in _retiredElements)
            {
                document.Descendants(element).ShouldBeEmpty($"{project} sets the retired {element}.");
            }

            // Every package the content adds explicitly is pinned to the SDK's own version.
            foreach (XElement reference in document.Descendants("CohesionPackageReference"))
            {
                reference.Attribute("Version")?.Value.ShouldBe("$(CohesionVersion)", $"{project} must pin its package to the SDK version.");
            }
        }

        foreach (string file in projects.Concat(Directory.GetFiles(output, "Directory.Build.props", SearchOption.AllDirectories)))
        {
            XDocument document = XDocument.Load(file);
            foreach (string property in TemplateRepository.SdkDefaults)
            {
                if (template == "cohesion-console" && property == "OutputType" && file == Path.Combine(output, name + ".csproj"))
                {
                    document.Descendants(property).ShouldHaveSingleItem().Value.ShouldBe("Exe");
                    continue;
                }

                document.Descendants(property).ShouldBeEmpty($"{file} duplicates SDK-owned {property}.");
            }

            document.Descendants("ProjectReference").ShouldBeEmpty();
            document.Descendants("PackageReference").ShouldBeEmpty();
        }

        string ignore = File.ReadAllText(Path.Combine(output, ".gitignore"));
        ignore.ShouldNotContain(".cohesion/", Case.Sensitive);
        ignore.ShouldNotContain("appconfig", Case.Sensitive);
        File.Exists(Path.Combine(output, ".github", "workflows", "credential-guard.yml")).ShouldBeTrue();
        XDocument nuget = XDocument.Load(Path.Combine(output, "nuget.config"));
        nuget.Descendants("packageSource" + "Credentials").ShouldBeEmpty();
        foreach (XElement source in nuget.Descendants("packageSources").Elements("add"))
        {
            source.Attribute("key")!.Value.ShouldNotBe("cohesion-local");
            source.Attribute("key")!.Value.ShouldNotBe("cohesion-smoke");
            source.Attribute("value")!.Value.ShouldStartWith("https://", Case.Sensitive);
        }

        nuget.Descendants("packageSource").Single(source => source.Attribute("key")!.Value == "nuget.org")
            .Elements("package").Select(package => package.Attribute("pattern")!.Value).ToArray()
            .ShouldBe(["Assimalign.Cohesion.*", "*"]);
        AssertNoRetiredContent(output, emitted: true);
    }

    private static string[] SourceProjects(string output) => Directory.GetFiles(output, "*.csproj", SearchOption.AllDirectories);

    private static void AssertLaunchProfile(string project, string template)
    {
        string file = Path.Combine(Path.GetDirectoryName(project)!, "Properties", "launchSettings.json");
        if (template == "cohesion-library")
        {
            File.Exists(file).ShouldBeFalse(project);
            return;
        }

        File.Exists(file).ShouldBeTrue(project);
        using JsonDocument document = TemplateRepository.ReadJson(file);
        JsonProperty profile = document.RootElement.GetProperty("profiles").EnumerateObject().Single();
        profile.Name.ShouldBe(Path.GetFileNameWithoutExtension(project));
        profile.Value.GetProperty("commandName").GetString().ShouldBe("Project");
        JsonProperty environment = profile.Value.GetProperty("environmentVariables").EnumerateObject().Single();
        environment.Name.ShouldBe("COHESION_ENVIRONMENT");
        environment.Value.GetString().ShouldBe("Local");
    }

    private static void AssertNoRetiredContent(string directory, bool emitted)
    {
        foreach (string file in Directory.GetFiles(directory, "*", SearchOption.AllDirectories))
        {
            Path.GetFileName(file).ShouldNotBe("Resource.cs");
            Path.GetFileName(file).ShouldNotBe("Gateway.cs");
            string text = File.ReadAllText(file);
            text.ShouldNotContain("Aspire");
            text.ShouldNotContain("!!REPLACE_WITH_", Case.Sensitive);
            // The retired surfaces: generated manifests, accessors and gateway builders, and the
            // gateway/instance application model (AddResource, platform opt-ins, Sdk.Gateway).
            foreach (string retired in new[] { "Manifests.", "Resource.References", "Resource.Endpoints", "Resource.Mounts", "UseGateway(", "ResourceContext", "ApplicationModel.Orchestration", "AddResource(", "UseInProcess(", "ApplicationGateway.", "Assimalign.Cohesion.Sdk.Gateway", "Hosting.ApplicationModel" })
            {
                text.ShouldNotContain(retired, Case.Sensitive);
            }

            foreach (string token in new[] { "packageSource" + "Credentials", "ClearText" + "Password", "gh" + "p_", "github_" + "pat_" })
            {
                text.ShouldNotContain(token, Case.Sensitive);
            }

            if (emitted)
            {
                text.ShouldNotContain("#if", Case.Sensitive);
                text.ShouldNotContain("#endif", Case.Sensitive);
                text.ShouldNotContain("__COHESION_", Case.Sensitive);
                text.ShouldNotContain("__APPLICATION_NAME__", Case.Sensitive);
                text.ShouldNotContain("__ORGANIZATION_NAME__", Case.Sensitive);
                text.ShouldNotContain("__RESOURCE_NAME__", Case.Sensitive);
            }
        }
    }

    /// <summary>Builds the app scaffold against its available package closure.</summary>
    /// <returns>A task representing consumer build verification.</returns>
    [TemplateFeedFact("cohesion-app", DisplayName = "Cohesion Test [Templates] - Build: app builds with no generated resource surface")]
    public Task Build_App_ShouldBuildWithoutGeneratedSurfaceAsync() => BuildTemplateAsync("cohesion-app");

    /// <summary>
    /// Builds the library with and without the App framework reference.
    /// </summary>
    /// <returns>A task representing verification of both library builds.</returns>
    [TemplateFeedFact("cohesion-library", DisplayName = "Cohesion Test [Templates] - Build: Library builds with and without --libraries")]
    public async Task Build_Library_ShouldProduceAssemblyWithAndWithoutLibrariesAsync()
    {
        // Arrange
        const string template = "cohesion-library";

        // Act
        string plain = await BuildTemplateAsync(template, cancellationToken: CancellationToken.None);
        string withLibraries = await BuildTemplateAsync(template, libraries: true, cancellationToken: CancellationToken.None);

        // Assert
        foreach (string output in new[] { plain, withLibraries })
        {
            string assembly = Path.Combine(output, "bin", "Debug", "net11.0", "Northwind.Service.dll");
            File.Exists(assembly).ShouldBeTrue(assembly);
        }
    }

    /// <summary>
    /// Runs the framework-dependent console and the self-contained console with App.
    /// </summary>
    /// <returns>A task representing both builds and apphost runs.</returns>
    [TemplateFeedFact("cohesion-console", DisplayName = "Cohesion Test [Templates] - Run: Console greets with and without --libraries")]
    public async Task Run_Console_ShouldPrintGreetingWithAndWithoutLibrariesAsync()
    {
        const string name = "Northwind.Service";
        foreach (bool libraries in new[] { false, true })
        {
            // Arrange
            string output = await BuildTemplateAsync("cohesion-console", libraries, CancellationToken.None);
            string directory = Path.Combine(output, "bin", "Debug", "net11.0");
            if (libraries)
            {
                directory = Path.Combine(directory, RuntimeInformation.RuntimeIdentifier);
            }

            string appHost = Path.Combine(directory, OperatingSystem.IsWindows() ? name + ".exe" : name);
            File.Exists(appHost).ShouldBeTrue(appHost);
            var start = new ProcessStartInfo(appHost)
            {
                WorkingDirectory = directory,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true
            };

            // Act
            using Process process = Process.Start(start).ShouldNotBeNull();
            try
            {
                Task<string> stdout = process.StandardOutput.ReadToEndAsync();
                Task<string> stderr = process.StandardError.ReadToEndAsync();
                await process.WaitForExitAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(30));

                // Assert
                process.ExitCode.ShouldBe(0, await stderr);
                (await stdout).ShouldContain("Hello from Northwind.Service", Case.Sensitive);
            }
            finally
            {
                if (!process.HasExited)
                {
                    process.Kill(entireProcessTree: true);
                    await process.WaitForExitAsync(CancellationToken.None);
                }
            }
        }
    }

    /// <summary>Builds the web scaffold against its available package closure.</summary>
    /// <returns>A task representing consumer build verification.</returns>
    [TemplateFeedFact("cohesion-web", DisplayName = "Cohesion Test [Templates] - Build: web builds and answers")]
    public Task Build_Web_ShouldBuildAndAnswerAsync() => BuildTemplateAsync("cohesion-web");

    /// <summary>Builds the SPA scaffold and verifies client routes and missing assets.</summary>
    /// <returns>A task representing consumer build and request verification.</returns>
    [TemplateFeedFact("cohesion-spa", DisplayName = "Cohesion Test [Templates] - Build: SPA serves client routes and preserves missing asset responses")]
    public Task Build_Spa_ShouldServeClientRoutesAndPreserveMissingAssetsAsync() => BuildTemplateAsync("cohesion-spa");

    /// <summary>Builds the database scaffold against its available package closure.</summary>
    /// <returns>A task representing consumer build verification.</returns>
    [TemplateFeedFact("cohesion-database", DisplayName = "Cohesion Test [Templates] - Build: database builds with no generated resource surface")]
    public Task Build_Database_ShouldBuildWithoutGeneratedSurfaceAsync() => BuildTemplateAsync("cohesion-database");

    /// <summary>
    /// Starts the generated standalone database once. Its server listens only after application
    /// Build returns, and Build returns only after the SQL engine's build provisioned the declared
    /// database, so an accepted connection proves the schema applied on first start. A full
    /// customer row is then written and read back over the wire, so a record member the schema
    /// left out of its table fails here, not on a developer's first write.
    /// </summary>
    /// <returns>A task representing the build, the start and the stop of the generated program.</returns>
    [TemplateFeedFact("cohesion-database", DisplayName = "Cohesion Test [Templates] - Run: database provisions its schema and serves on first start")]
    public async Task Run_Database_ShouldProvisionAndServeAsync()
    {
        // Arrange: the private Cohesion frameworks are runtime packs, not installed frameworks, so
        // the program runs self-contained for the host RID (the SampleHost fixture does the same).
        const string name = "Northwind.Service";
        string output = await _workspace.InstantiateAsync("cohesion-database", name);
        string runtime = RuntimeInformation.RuntimeIdentifier;
        await _workspace.BuildAsync(output, [$"-p:RuntimeIdentifier={runtime}", "-p:SelfContained=true"]);
        string appHost = Path.Combine(output, "bin", "Debug", "net11.0", runtime, OperatingSystem.IsWindows() ? name + ".exe" : name);
        File.Exists(appHost).ShouldBeTrue($"The self-contained build did not produce '{appHost}'.");
        string data = Path.Combine(output, "data");
        int port = FreeLoopbackPort();

        // Act
        var start = new ProcessStartInfo(appHost)
        {
            WorkingDirectory = output,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };
        start.ArgumentList.Add($"--Database:Endpoint=cohesion-db://127.0.0.1:{port}");
        start.ArgumentList.Add($"--Database:DataPath={data}");
        using Process process = Process.Start(start) ?? throw new InvalidOperationException($"Could not start '{appHost}'.");
        Task<string> stdout = process.StandardOutput.ReadToEndAsync();
        Task<string> stderr = process.StandardError.ReadToEndAsync();
        bool listening = false;
        SqlResultSet? customers = null;
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(2));
            while (!listening && !process.HasExited && !timeout.IsCancellationRequested)
            {
                using var client = new TcpClient();
                try
                {
                    await client.ConnectAsync(IPAddress.Loopback, port, timeout.Token);
                    listening = true;
                }
                catch (SocketException)
                {
                    await Task.Delay(TimeSpan.FromMilliseconds(250), CancellationToken.None);
                }
                catch (OperationCanceledException)
                {
                }
            }

            // A full row over the wire: every member of the template's record must be a column of
            // its table, or the program's first ordinary write fails.
            if (listening)
            {
                await using SqlClient sql = SqlClient.Create(new SqlClientOptions
                {
                    Settings = DatabaseConnectionSettings.For(
                        new Uri($"cohesion-db://127.0.0.1:{port}"),
                        database: "customers",
                        principal: "template-test"),
                    ConnectionFactory = new TcpConnectionFactory(),
                });
                await using SqlConnection connection = await sql.ConnectAsync(timeout.Token);
                await connection.ExecuteAsync(
                    "INSERT INTO Customers (Id, Name, Email) VALUES (1, 'Ada Lovelace', 'ada@example.com')",
                    cancellationToken: timeout.Token);
                customers = await connection.QueryAsync(
                    "SELECT Id, Name, Email FROM Customers",
                    cancellationToken: timeout.Token);
            }
        }
        finally
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
            }

            await process.WaitForExitAsync(CancellationToken.None);
        }

        // Assert
        string log = await stdout + await stderr;
        listening.ShouldBeTrue($"The generated database never accepted a connection on port {port}:\n{log}");
        Directory.Exists(Path.Combine(data, "customers")).ShouldBeTrue($"The engine's build did not create database 'customers' under '{data}':\n{log}");
        Directory.EnumerateFiles(Path.Combine(data, "customers")).ShouldNotBeEmpty();
        customers.ShouldNotBeNull().Count.ShouldBe(1);
        customers[0].GetString("Name").ShouldBe("Ada Lovelace");
        customers[0].GetString("Email").ShouldBe("ada@example.com");
    }

    private static int FreeLoopbackPort()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        try
        {
            return ((IPEndPoint)listener.LocalEndpoint).Port;
        }
        finally
        {
            listener.Stop();
        }
    }

    /// <summary>Builds the secretstore scaffold against its available package closure.</summary>
    /// <returns>A task representing consumer build verification.</returns>
    [TemplateFeedFact("cohesion-secretstore", DisplayName = "Cohesion Test [Templates] - Build: secretstore builds with no generated resource surface")]
    public Task Build_SecretStore_ShouldBuildWithoutGeneratedSurfaceAsync() => BuildTemplateAsync("cohesion-secretstore");

    /// <summary>Builds the configurationstore scaffold against its available package closure.</summary>
    /// <returns>A task representing consumer build verification.</returns>
    [TemplateFeedFact("cohesion-configurationstore", DisplayName = "Cohesion Test [Templates] - Build: configurationstore builds with no generated resource surface")]
    public Task Build_ConfigurationStore_ShouldBuildWithoutGeneratedSurfaceAsync() => BuildTemplateAsync("cohesion-configurationstore");

    /// <summary>Builds the identityhub scaffold against its available package closure.</summary>
    /// <returns>A task representing consumer build verification.</returns>
    [TemplateFeedFact("cohesion-identityhub", DisplayName = "Cohesion Test [Templates] - Build: identityhub builds with no generated resource surface")]
    public Task Build_IdentityHub_ShouldBuildWithoutGeneratedSurfaceAsync() => BuildTemplateAsync("cohesion-identityhub");

    /// <summary>Builds the rezolvr scaffold against its available package closure.</summary>
    /// <returns>A task representing consumer build verification.</returns>
    [TemplateFeedFact("cohesion-rezolvr", DisplayName = "Cohesion Test [Templates] - Build: rezolvr builds with no generated resource surface")]
    public Task Build_Rezolvr_ShouldBuildWithoutGeneratedSurfaceAsync() => BuildTemplateAsync("cohesion-rezolvr");
}
