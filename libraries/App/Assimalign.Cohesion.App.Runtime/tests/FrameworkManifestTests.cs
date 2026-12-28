using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Xml.Linq;

using Shouldly;
using Xunit;

namespace Assimalign.Cohesion.App.Runtime.Tests;

public sealed class FrameworkManifestTests
{
    private const string AppFramework = "Assimalign.Cohesion.App";
    private const string CohesionAssemblyPrefix = "Assimalign.Cohesion.";
    private static readonly string _repositoryRoot = FindRepositoryRoot();
    private static readonly string _resourcesRoot = Path.Combine(_repositoryRoot, "resources");

    // App's list: the one ItemGroup App.props conditions on $(CohesionFrameworkName).
    // Area lists live in resources/<Area>/Assimalign.Cohesion.<Area>.Runtime/Directory.Build.props.
    private static readonly string _appManifestPath = Path.Combine(
        _repositoryRoot,
        "libraries",
        "App",
        "Assimalign.Cohesion.App.props");
    private static readonly string[] _expectedAreas =
    [
        "ApiManager", "ConfigurationStore", "Database", "EmailHub", "EventHub",
        "IdentityHub", "IoTHub", "LoadBalancer", "LogSpace", "MediaHub", "MessageHub",
        "NatGateway", "NotificationHub", "Rezolvr", "Scheduler", "SecretStore",
        "VpnGateway", "Web"
    ];

    [Fact(DisplayName = "Cohesion Test [Framework] - App manifest is the project-graph closure of its kernel roots")]
    public void AppManifest_KernelRoots_EqualsProjectReferenceClosure()
    {
        // Arrange
        IReadOnlyDictionary<string, ProjectNode> graph = LoadProjectGraph();
        XElement appGroup = LoadFrameworkGroups()[AppFramework];
        string[] roots = ReadItems(appGroup, "CohesionAppKernelRoot");
        string[] declaredAssemblies = ReadItems(appGroup, "CohesionFrameworkAssembly");
        string[] expectedClosure =
        [
            "Assimalign.Cohesion.App",
            "Assimalign.Cohesion.Configuration",
            "Assimalign.Cohesion.Configuration.CommandLine",
            "Assimalign.Cohesion.Configuration.EnvironmentVariables",
            "Assimalign.Cohesion.Configuration.FileSystem",
            "Assimalign.Cohesion.Configuration.Json",
            "Assimalign.Cohesion.Connections",
            "Assimalign.Cohesion.Connections.StreamAbort",
            "Assimalign.Cohesion.Connections.StreamLimits",
            "Assimalign.Cohesion.Connections.Tls",
            "Assimalign.Cohesion.Core",
            "Assimalign.Cohesion.DependencyInjection",
            "Assimalign.Cohesion.FileSystem",
            "Assimalign.Cohesion.FileSystem.Physical",
            "Assimalign.Cohesion.Hosting",
            "Assimalign.Cohesion.Logging",
            "Assimalign.Cohesion.Logging.Console",
            "Assimalign.Cohesion.Logging.EventSource",
            "Assimalign.Cohesion.OpenTelemetry"
        ];

        // Act
        string[] actualClosure = ComputeClosure(graph, roots)
            .Append(AppFramework)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(name => name, StringComparer.OrdinalIgnoreCase)
            .ToArray();

        // Assert
        roots.Length.ShouldBe(14);
        declaredAssemblies.ShouldBe([AppFramework]);
        actualClosure.ShouldBe(expectedClosure);
    }

    [Fact(DisplayName = "Cohesion Test [Framework] - App manifest carries the package assemblies its kernel references")]
    public void AppManifest_KernelPackageReferences_AreCarriedAsPrivateAssemblies()
    {
        // Arrange
        IReadOnlyDictionary<string, ProjectNode> graph = LoadProjectGraph();
        XElement appGroup = LoadFrameworkGroups()[AppFramework];
        string[] roots = ReadItems(appGroup, "CohesionAppKernelRoot");
        string[] privateAssemblies = ReadItems(appGroup, "CohesionFrameworkPrivateAssembly")
            .OrderBy(name => name, StringComparer.OrdinalIgnoreCase)
            .ToArray();
        // The kernel references no package outside Microsoft.NETCore.App.
        string[] expectedPackages = [];

        // Act
        string[] actualPackages = ComputePackageClosure(graph, ComputeClosure(graph, roots));

        // Assert
        actualPackages.ShouldBe(expectedPackages);
        privateAssemblies.ShouldBe(
            expectedPackages,
            $"App must carry exactly its kernel's package assemblies as private members; the kernel references: {string.Join(", ", actualPackages)}");
    }

    [Fact(DisplayName = "Cohesion Test [Framework] - every area framework covers its shipped project closure")]
    public void AreaManifests_ShippedSurfaceClosures_AreCoveredByAppAndAreaFramework()
    {
        // Arrange
        IReadOnlyDictionary<string, ProjectNode> graph = LoadProjectGraph();
        IReadOnlyDictionary<string, XElement> groups = LoadFrameworkGroups();
        string[] kernelRoots = ReadItems(groups[AppFramework], "CohesionAppKernelRoot");
        var kernel = ComputeClosure(graph, kernelRoots)
            .Append(AppFramework)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        string[] actualAreas = ReadAreas(groups);

        // Act / Assert
        actualAreas.ShouldBe(_expectedAreas);
        foreach (string area in actualAreas)
        {
            string frameworkName = $"{AppFramework}.{area}";
            XElement group = groups[frameworkName];
            IReadOnlyDictionary<string, bool> closure = ComputeAreaClosure(graph, area, group);
            var covered = kernel
                .Concat(ReadMembers(group))
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
            string[] missing = closure.Keys
                .Where(name => !covered.Contains(name))
                .OrderBy(name => name, StringComparer.OrdinalIgnoreCase)
                .ToArray();
            missing.ShouldBeEmpty(
                $"{frameworkName} is missing project-graph dependencies: {string.Join(", ", missing)}");
        }
    }

    [Fact(DisplayName = "Cohesion Test [Framework] - every area framework carries the package assemblies its closure references")]
    public void AreaManifests_ShippedSurfacePackageReferences_AreCarriedByAppOrAreaFramework()
    {
        // Arrange
        IReadOnlyDictionary<string, ProjectNode> graph = LoadProjectGraph();
        IReadOnlyDictionary<string, XElement> groups = LoadFrameworkGroups();
        string[] appPackages = ReadMembers(groups[AppFramework]).Where(IsPackageAssembly).ToArray();
        var failures = new List<string>();

        // Act
        foreach (string area in ReadAreas(groups))
        {
            string frameworkName = $"{AppFramework}.{area}";
            XElement group = groups[frameworkName];
            string[] packages = ComputePackageClosure(graph, ComputeAreaClosure(graph, area, group).Keys);
            string[] areaPackages = ReadMembers(group).Where(IsPackageAssembly).ToArray();
            var covered = appPackages
                .Concat(areaPackages)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
            string[] missing = packages
                .Where(name => !covered.Contains(name))
                .ToArray();
            string[] unreferenced = areaPackages
                .Where(name => !packages.Contains(name, StringComparer.OrdinalIgnoreCase))
                .OrderBy(name => name, StringComparer.OrdinalIgnoreCase)
                .ToArray();

            if (missing.Length != 0)
            {
                failures.Add($"{frameworkName} is missing package assemblies its closure references: {string.Join(", ", missing)}");
            }

            if (unreferenced.Length != 0)
            {
                failures.Add($"{frameworkName} lists package assemblies no member references: {string.Join(", ", unreferenced)}");
            }
        }

        // Assert - every area is reported in one run.
        failures.ShouldBeEmpty();
    }

    [Fact(DisplayName = "Cohesion Test [Framework] - each area list lives in its Runtime producer's Directory.Build.props")]
    public void AreaManifests_RuntimeDirectoryBuildProps_HoldOneUnconditionedListPerArea()
    {
        // Arrange
        AreaFrameworkList[] lists = FindAreaFrameworkLists();
        XElement[] appPropsFrameworkGroups = ReadElements(_appManifestPath, "ItemGroup")
            .Where(group => ((string?)group.Attribute("Condition") ?? string.Empty)
                .Contains("$(CohesionFrameworkName)", StringComparison.Ordinal))
            .ToArray();

        // Act
        string[] actualAreas = lists
            .Select(list => list.Area)
            .OrderBy(name => name, StringComparer.OrdinalIgnoreCase)
            .ToArray();

        // Assert
        lists.Length.ShouldBe(18);
        actualAreas.ShouldBe(_expectedAreas);
        foreach (AreaFrameworkList list in lists)
        {
            string runtimeFolder = $"Assimalign.Cohesion.{list.Area}.Runtime";
            string refsListPath = Path.Combine(
                _resourcesRoot,
                list.Area,
                $"Assimalign.Cohesion.{list.Area}.Refs",
                "Directory.Build.props");

            Path.GetFileName(list.RuntimeDirectory).ShouldBe(
                runtimeFolder,
                $"{list.ListPath} must sit in the area's conventional Runtime producer folder.");
            ReadImports(list.ListPath)
                .ShouldHaveSingleItem($"{list.ListPath} must import only the area's Directory.Build.props.")
                .ShouldBe(@"..\Directory.Build.props", $"{list.ListPath} must import the area's Directory.Build.props.");
            _ = ReadAreaFrameworkGroup(
                ReadElements(list.ListPath, "ItemGroup"), list.FrameworkName, list.ListPath);

            File.Exists(refsListPath).ShouldBeTrue($"{refsListPath} is missing.");
            ReadImports(refsListPath)
                .ShouldHaveSingleItem($"{refsListPath} must import only its Runtime sibling's list.")
                .ShouldBe($@"..\{runtimeFolder}\Directory.Build.props", $"{refsListPath} must import its Runtime sibling's list.");
            ReadElements(refsListPath, "ItemGroup").ShouldBeEmpty(
                $"{refsListPath} must not declare members of its own.");
        }

        XElement appGroup = appPropsFrameworkGroups.ShouldHaveSingleItem(
            "App.props must condition exactly one ItemGroup on $(CohesionFrameworkName).");
        ReadFrameworkCondition((string?)appGroup.Attribute("Condition")).ShouldBe(AppFramework);
    }

    [Fact(DisplayName = "Cohesion Test [Framework] - App.Database: Should expose both schema builders and their migrations to SDK consumers")]
    public void AreaManifests_DatabaseSchemaPackages_ShouldBePublic()
    {
        // Arrange
        var database = LoadFrameworkGroups()[$"{AppFramework}.Database"];

        // Act
        var visible = ReadItems(database, "CohesionFrameworkAssembly");
        var privateMembers = ReadItems(database, "CohesionFrameworkPrivateAssembly");

        // Assert
        foreach (string package in new[] { "Sql.Schema", "Sql.Schema.Migrations", "Graph.Schema", "Graph.Schema.Migrations" })
        {
            string assembly = $"Assimalign.Cohesion.Database.{package}";
            visible.ShouldContain(assembly);
            privateMembers.ShouldNotContain(assembly);
        }
    }

    [Fact(DisplayName = "Cohesion Test [Framework] - split membership groups retain public, private and analyzer entries")]
    public void ReadAreaFrameworkGroup_SplitItemKinds_ShouldRetainEveryMember()
    {
        // Arrange
        XElement[] groups = CreateAreaMembershipGroups();

        // Act
        XElement group = ReadAreaFrameworkGroup(groups, "Assimalign.Cohesion.App.Sample", "sample.props");

        // Assert
        ReadItems(group, "CohesionFrameworkAssembly").ShouldBe(
            ["Assimalign.Cohesion.App.Sample", "Assimalign.Cohesion.Sample.Feature"]);
        ReadItems(group, "CohesionFrameworkPrivateAssembly").ShouldBe(["Assimalign.Cohesion.Sample.Private"]);
        ReadItems(group, "CohesionFrameworkAnalyzer").ShouldBe(["Assimalign.Cohesion.Sample.Generator"]);
        groups.SelectMany(item => item.Elements()).Count().ShouldBe(4);
    }

    [Fact(DisplayName = "Cohesion Test [Framework] - existing single-group area lists preserve their membership")]
    public void ReadAreaFrameworkGroup_LegacySingleGroup_ShouldRetainEveryItemKind()
    {
        // Arrange
        XElement legacy = new("ItemGroup", CreateAreaMembershipGroups().SelectMany(group => group.Elements()));

        // Act
        XElement group = ReadAreaFrameworkGroup([legacy], "Assimalign.Cohesion.App.Sample", "sample.props");

        // Assert
        ReadItems(group, "CohesionFrameworkAssembly").ShouldBe(
            ["Assimalign.Cohesion.App.Sample", "Assimalign.Cohesion.Sample.Feature"]);
        ReadItems(group, "CohesionFrameworkPrivateAssembly").ShouldBe(["Assimalign.Cohesion.Sample.Private"]);
        ReadItems(group, "CohesionFrameworkAnalyzer").ShouldBe(["Assimalign.Cohesion.Sample.Generator"]);
    }

    [Theory(DisplayName = "Cohesion Test [Framework] - malformed split membership lists are rejected")]
    [InlineData("no-groups")]
    [InlineData("empty-group")]
    [InlineData("conditioned-group")]
    [InlineData("conditioned-member")]
    [InlineData("mixed-kinds")]
    [InlineData("unknown-kind")]
    [InlineData("missing-include")]
    [InlineData("blank-include")]
    [InlineData("duplicate-member")]
    [InlineData("duplicate-member-case")]
    [InlineData("missing-umbrella")]
    [InlineData("umbrella-not-first")]
    [InlineData("private-before-umbrella")]
    public void ReadAreaFrameworkGroup_MalformedSplitList_ShouldReject(string malformed)
    {
        // Arrange
        XElement[] groups = CreateAreaMembershipGroups();
        switch (malformed)
        {
            case "private-before-umbrella": groups = [groups[1], groups[0], groups[2]]; break;
            case "no-groups": groups = []; break;
            case "empty-group": groups[1].RemoveNodes(); break;
            case "conditioned-group": groups[1].SetAttributeValue("Condition", "'$(Configuration)' == 'Release'"); break;
            case "conditioned-member": groups[1].Elements().Single().SetAttributeValue("Condition", "'$(Configuration)' == 'Release'"); break;
            case "mixed-kinds": groups[0].Add(new XElement("CohesionFrameworkPrivateAssembly", new XAttribute("Include", "Assimalign.Cohesion.Sample.Extra"))); break;
            case "unknown-kind": groups[1].Elements().Single().Name = "Compile"; break;
            case "missing-include": groups[1].Elements().Single().Attribute("Include")!.Remove(); break;
            case "blank-include": groups[1].Elements().Single().SetAttributeValue("Include", " "); break;
            case "duplicate-member": groups[1].Elements().Single().SetAttributeValue("Include", "Assimalign.Cohesion.App.Sample"); break;
            case "duplicate-member-case": groups[1].Elements().Single().SetAttributeValue("Include", "assimalign.cohesion.app.sample"); break;
            case "missing-umbrella": groups[0].Elements().First().SetAttributeValue("Include", "Assimalign.Cohesion.Sample.Other"); break;
            case "umbrella-not-first": groups[0].AddFirst(new XElement("CohesionFrameworkAssembly", new XAttribute("Include", "Assimalign.Cohesion.Sample.Before"))); break;
        }

        // Act / Assert
        Should.Throw<ShouldAssertException>(() =>
            ReadAreaFrameworkGroup(groups, "Assimalign.Cohesion.App.Sample", "sample.props"));
    }

    [Fact(DisplayName = "Cohesion Test [Framework] - closure keeps private dependencies and their descendants private")]
    public void ComputeVisibilityClosure_PrivateDependency_ShouldRetainPrivateDescendants()
    {
        // Arrange
        var graph = new Dictionary<string, ProjectNode>(StringComparer.OrdinalIgnoreCase)
        {
            ["Assimalign.Cohesion.Sample.Feature"] = new("Assimalign.Cohesion.Sample.Feature", "feature.csproj",
                [new("Assimalign.Cohesion.Sample.Private", true), new("Assimalign.Cohesion.Sample.Public", false)], []),
            ["Assimalign.Cohesion.Sample.Private"] = new("Assimalign.Cohesion.Sample.Private", "private.csproj",
                [new("Assimalign.Cohesion.Sample.PrivateChild", false)], []),
            ["Assimalign.Cohesion.Sample.PrivateChild"] = new("Assimalign.Cohesion.Sample.PrivateChild", "private-child.csproj", [], []),
            ["Assimalign.Cohesion.Sample.Public"] = new("Assimalign.Cohesion.Sample.Public", "public.csproj", [], [])
        };

        // Act
        IReadOnlyDictionary<string, bool> closure = ComputeVisibilityClosure(graph, ["Assimalign.Cohesion.Sample.Feature"], []);

        // Assert
        closure.Keys.OrderBy(name => name, StringComparer.Ordinal).ShouldBe(
            ["Assimalign.Cohesion.Sample.Feature", "Assimalign.Cohesion.Sample.Private", "Assimalign.Cohesion.Sample.PrivateChild", "Assimalign.Cohesion.Sample.Public"]);
        closure["Assimalign.Cohesion.Sample.Feature"].ShouldBeFalse();
        closure["Assimalign.Cohesion.Sample.Private"].ShouldBeTrue();
        closure["Assimalign.Cohesion.Sample.PrivateChild"].ShouldBeTrue();
        closure["Assimalign.Cohesion.Sample.Public"].ShouldBeFalse();
    }

    [Fact(DisplayName = "Cohesion Test [Framework] - a public path wins over a private path to the same dependency")]
    public void ComputeVisibilityClosure_SharedDependency_ShouldPreservePublicPath()
    {
        // Arrange
        var graph = new Dictionary<string, ProjectNode>(StringComparer.OrdinalIgnoreCase)
        {
            ["Assimalign.Cohesion.Sample.Feature"] = new("Assimalign.Cohesion.Sample.Feature", "feature.csproj",
                [new("Assimalign.Cohesion.Sample.Private", true), new("Assimalign.Cohesion.Sample.Public", false)], []),
            ["Assimalign.Cohesion.Sample.Private"] = new("Assimalign.Cohesion.Sample.Private", "private.csproj",
                [new("Assimalign.Cohesion.Sample.Shared", false)], []),
            ["Assimalign.Cohesion.Sample.Public"] = new("Assimalign.Cohesion.Sample.Public", "public.csproj",
                [new("Assimalign.Cohesion.Sample.Shared", false)], []),
            ["Assimalign.Cohesion.Sample.Shared"] = new("Assimalign.Cohesion.Sample.Shared", "shared.csproj", [], [])
        };

        // Act
        IReadOnlyDictionary<string, bool> closure = ComputeVisibilityClosure(graph, ["Assimalign.Cohesion.Sample.Feature"], []);

        // Assert
        closure.Count.ShouldBe(4);
        closure["Assimalign.Cohesion.Sample.Private"].ShouldBeTrue();
        closure["Assimalign.Cohesion.Sample.Public"].ShouldBeFalse();
        closure["Assimalign.Cohesion.Sample.Shared"].ShouldBeFalse();
    }

    private static XElement[] CreateAreaMembershipGroups() => XElement.Parse("""
        <Project>
          <ItemGroup>
            <CohesionFrameworkAssembly Include="Assimalign.Cohesion.App.Sample" />
            <CohesionFrameworkAssembly Include="Assimalign.Cohesion.Sample.Feature" />
          </ItemGroup>
          <ItemGroup>
            <CohesionFrameworkPrivateAssembly Include="Assimalign.Cohesion.Sample.Private" />
          </ItemGroup>
          <ItemGroup>
            <CohesionFrameworkAnalyzer Include="Assimalign.Cohesion.Sample.Generator" />
          </ItemGroup>
        </Project>
        """).Elements("ItemGroup").ToArray();

    private static IReadOnlyDictionary<string, ProjectNode> LoadProjectGraph()
    {
        string[] projectPaths =
        [
            .. Directory.EnumerateFiles(Path.Combine(_repositoryRoot, "libraries"), "*.csproj", SearchOption.AllDirectories),
            .. Directory.EnumerateFiles(Path.Combine(_repositoryRoot, "resources"), "*.csproj", SearchOption.AllDirectories)
        ];
        var assemblyByPath = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var documentsByPath = new Dictionary<string, XDocument>(StringComparer.OrdinalIgnoreCase);

        foreach (string projectPath in projectPaths.Where(IsIndexedProject))
        {
            string fullPath = Path.GetFullPath(projectPath);
            XDocument document = XDocument.Load(fullPath, LoadOptions.None);
            string assemblyName = document.Descendants()
                .Where(element => element.Name.LocalName == "AssemblyName")
                .Select(element => element.Value.Trim())
                .FirstOrDefault(value => value.Length != 0 && !value.Contains("$(", StringComparison.Ordinal))
                ?? Path.GetFileNameWithoutExtension(fullPath);
            assemblyByPath[fullPath] = assemblyName;
            documentsByPath[fullPath] = document;
        }

        var graph = new Dictionary<string, ProjectNode>(StringComparer.OrdinalIgnoreCase);
        foreach ((string projectPath, string assemblyName) in assemblyByPath)
        {
            XDocument document = documentsByPath[projectPath];
            var references = new List<ProjectEdge>();
            AddNamedReferences(document, references, "CohesionProjectReference", isPrivate: false);
            AddNamedReferences(document, references, "CohesionPrivateProjectReference", isPrivate: true);

            foreach (XElement element in document.Descendants().Where(
                element => element.Name.LocalName == "ProjectReference"))
            {
                string include = (string?)element.Attribute("Include") ?? string.Empty;
                if (include.Length == 0 || include.Contains("$(", StringComparison.Ordinal) ||
                    include.Contains("@(", StringComparison.Ordinal))
                {
                    continue;
                }

                string normalizedInclude = include.Replace('\\', Path.DirectorySeparatorChar);
                string referencePath = Path.GetFullPath(Path.Combine(
                    Path.GetDirectoryName(projectPath)!,
                    normalizedInclude));
                if (assemblyByPath.TryGetValue(referencePath, out string? referenceName))
                {
                    bool isPrivate = string.Equals(
                        (string?)element.Attribute("PrivateAssets"),
                        "all",
                        StringComparison.OrdinalIgnoreCase);
                    references.Add(new ProjectEdge(referenceName, isPrivate));
                }
            }

            graph[assemblyName] = new ProjectNode(assemblyName, projectPath, references, ReadPackageReferences(document));
        }

        return graph;
    }

    private static string[] ReadPackageReferences(XDocument document)
    {
        // A package reference puts its runtime assembly in the Runtime producer's bin, and the
        // framework ships it only when its list names it. A reference that excludes runtime assets
        // ships nothing. Each package here names its assembly by its package id.
        return document.Descendants()
            .Where(element => element.Name.LocalName is "CohesionPackageReference" or "PackageReference")
            .Where(element => !ExcludesRuntimeAssets(element))
            .SelectMany(element => ((string?)element.Attribute("Include") ?? string.Empty)
                .Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            .Where(name => !name.Contains("$(", StringComparison.Ordinal) && !name.Contains("@(", StringComparison.Ordinal))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    private static bool ExcludesRuntimeAssets(XElement packageReference)
    {
        string excludeAssets = (string?)packageReference.Attribute("ExcludeAssets")
            ?? packageReference.Elements().FirstOrDefault(element => element.Name.LocalName == "ExcludeAssets")?.Value
            ?? string.Empty;
        return excludeAssets
            .Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Any(asset => asset.Equals("runtime", StringComparison.OrdinalIgnoreCase) ||
                          asset.Equals("all", StringComparison.OrdinalIgnoreCase));
    }

    private static void AddNamedReferences(
        XDocument document,
        List<ProjectEdge> references,
        string itemName,
        bool isPrivate)
    {
        foreach (XElement element in document.Descendants().Where(element => element.Name.LocalName == itemName))
        {
            string include = (string?)element.Attribute("Include") ?? string.Empty;
            foreach (string name in include.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                if (!name.Contains("$(", StringComparison.Ordinal) && !name.Contains("@(", StringComparison.Ordinal))
                {
                    references.Add(new ProjectEdge(name, isPrivate));
                }
            }
        }
    }

    private static string[] ComputeClosure(
        IReadOnlyDictionary<string, ProjectNode> graph,
        IEnumerable<string> roots)
    {
        var closure = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var pending = new Queue<string>(roots);
        while (pending.Count != 0)
        {
            string assemblyName = pending.Dequeue();
            graph.ContainsKey(assemblyName).ShouldBeTrue(
                $"Assembly '{assemblyName}' does not resolve through the libraries/resources project index.");
            if (!closure.Add(assemblyName))
            {
                continue;
            }

            foreach (ProjectEdge edge in graph[assemblyName].References.Where(
                edge => edge.AssemblyName.StartsWith(CohesionAssemblyPrefix, StringComparison.Ordinal)))
            {
                pending.Enqueue(edge.AssemblyName);
            }
        }

        return closure.OrderBy(name => name, StringComparer.OrdinalIgnoreCase).ToArray();
    }

    private static IReadOnlyDictionary<string, bool> ComputeVisibilityClosure(
        IReadOnlyDictionary<string, ProjectNode> graph,
        IEnumerable<string> publicRoots,
        IEnumerable<string> privateRoots)
    {
        var visibility = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
        var pending = new Queue<(string AssemblyName, bool IsPrivate)>(
            publicRoots.Select(name => (name, false)).Concat(privateRoots.Select(name => (name, true))));

        while (pending.Count != 0)
        {
            (string assemblyName, bool isPrivate) = pending.Dequeue();
            if (!graph.TryGetValue(assemblyName, out ProjectNode? project))
            {
                continue;
            }

            if (visibility.TryGetValue(assemblyName, out bool previous) && (!previous || previous == isPrivate))
            {
                continue;
            }

            visibility[assemblyName] = isPrivate;
            foreach (ProjectEdge edge in project.References.Where(
                edge => edge.AssemblyName.StartsWith(CohesionAssemblyPrefix, StringComparison.Ordinal)))
            {
                pending.Enqueue((edge.AssemblyName, isPrivate || edge.IsPrivate));
            }
        }

        return visibility;
    }

    private static IReadOnlyDictionary<string, bool> ComputeAreaClosure(
        IReadOnlyDictionary<string, ProjectNode> graph,
        string area,
        XElement group)
    {
        string hostingAssembly = $"Assimalign.Cohesion.{area}.Hosting";
        string hostingPrefix = hostingAssembly + ".";
        string[] hostingRoots = graph.Values
            .Where(project => IsSourceProject(project.ProjectPath))
            .Select(project => project.AssemblyName)
            .Where(name =>
                string.Equals(name, hostingAssembly, StringComparison.OrdinalIgnoreCase) ||
                name.StartsWith(hostingPrefix, StringComparison.OrdinalIgnoreCase))
            .ToArray();

        // The hosting family is mandatory. The area list's own entries are roots too, so
        // feature assemblies such as Web.Caching cannot rely on an App eviction.
        string[] publicRoots = ReadItems(group, "CohesionFrameworkAssembly")
            .Where(graph.ContainsKey)
            .Concat(hostingRoots)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        string[] privateRoots = ReadItems(group, "CohesionFrameworkPrivateAssembly")
            .Where(graph.ContainsKey)
            .ToArray();
        return ComputeVisibilityClosure(graph, publicRoots, privateRoots);
    }

    private static string[] ComputePackageClosure(
        IReadOnlyDictionary<string, ProjectNode> graph,
        IEnumerable<string> assemblies)
    {
        // Direct package references of every closure member. A package's own dependencies are not
        // read: none of the packages a shipped library references has one on net11.0.
        return assemblies
            .SelectMany(name => graph[name].Packages)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(name => name, StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    private static string[] ReadAreas(IReadOnlyDictionary<string, XElement> groups)
    {
        return groups.Keys
            .Where(name => name.StartsWith(AppFramework + ".", StringComparison.Ordinal))
            .Select(name => name[(AppFramework.Length + 1)..])
            .OrderBy(name => name, StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    private static string[] ReadMembers(XElement group)
    {
        return ReadItems(group, "CohesionFrameworkAssembly")
            .Concat(ReadItems(group, "CohesionFrameworkPrivateAssembly"))
            .ToArray();
    }

    private static bool IsPackageAssembly(string assemblyName)
    {
        return !assemblyName.StartsWith(CohesionAssemblyPrefix, StringComparison.Ordinal);
    }

    private static IReadOnlyDictionary<string, XElement> LoadFrameworkGroups()
    {
        // App's group comes from App.props, keyed by its $(CohesionFrameworkName) condition.
        // An area's unconditioned membership groups form one logical list in its Runtime
        // producer's Directory.Build.props. Add throws on a framework defined twice.
        var groups = new Dictionary<string, XElement>(StringComparer.OrdinalIgnoreCase);
        foreach (XElement group in ReadElements(_appManifestPath, "ItemGroup"))
        {
            string? framework = ReadFrameworkCondition((string?)group.Attribute("Condition"));
            if (framework is not null)
            {
                groups.Add(framework, group);
            }
        }

        foreach (AreaFrameworkList list in FindAreaFrameworkLists())
        {
            XElement group = ReadAreaFrameworkGroup(
                ReadElements(list.ListPath, "ItemGroup"), list.FrameworkName, list.ListPath);
            groups.Add(list.FrameworkName, group);
        }

        return groups;
    }

    private static XElement ReadAreaFrameworkGroup(XElement[] groups, string frameworkName, string listPath)
    {
        groups.ShouldNotBeEmpty($"{listPath} must declare its framework members.");
        string[] allowedKinds = ["CohesionFrameworkAssembly", "CohesionFrameworkPrivateAssembly", "CohesionFrameworkAnalyzer"];
        foreach (XElement group in groups)
        {
            group.Attribute("Condition").ShouldBeNull($"{listPath} must not condition a membership group.");
            XElement[] items = group.Elements().ToArray();
            items.ShouldNotBeEmpty($"{listPath} must not declare an empty membership group.");
            // Older area lists still mix kinds in one group. Supporting split lists must not
            // silently accept a new mixed group or require rewriting those other areas here.
            if (groups.Length > 1)
            {
                items.Select(item => item.Name.LocalName).Distinct(StringComparer.Ordinal)
                    .ShouldHaveSingleItem($"{listPath} must keep one item kind per membership group.");
            }
            foreach (XElement item in items)
            {
                allowedKinds.Contains(item.Name.LocalName, StringComparer.Ordinal)
                    .ShouldBeTrue($"{listPath} declares unsupported membership kind '{item.Name.LocalName}'.");
                item.Attribute("Condition").ShouldBeNull($"{listPath} must not condition a framework member.");
                string.IsNullOrWhiteSpace((string?)item.Attribute("Include"))
                    .ShouldBeFalse($"{listPath} must name every framework member.");
            }
        }

        XElement combined = new("ItemGroup", groups.SelectMany(group => group.Elements()));
        string[] members = combined.Elements().Select(item => (string)item.Attribute("Include")!).ToArray();
        members.Distinct(StringComparer.OrdinalIgnoreCase).Count()
            .ShouldBe(members.Length, $"{listPath} must not declare a framework member more than once or as both public and private.");
        members[0].ShouldBe(frameworkName,
            $"{listPath} must put its umbrella assembly before every other member.");
        ReadItems(combined, "CohesionFrameworkAssembly").FirstOrDefault()
            .ShouldBe(frameworkName, $"{listPath} must list its public umbrella assembly first.");
        return combined;
    }

    private static AreaFrameworkList[] FindAreaFrameworkLists()
    {
        return Directory.EnumerateDirectories(_resourcesRoot)
            .SelectMany(areaDirectory => Directory
                .EnumerateDirectories(areaDirectory, "Assimalign.Cohesion.*.Runtime")
                .Select(runtimeDirectory => new AreaFrameworkList(Path.GetFileName(areaDirectory), runtimeDirectory)))
            .Where(list => IsIndexedProject(list.ListPath) && File.Exists(list.ListPath))
            .ToArray();
    }

    private static XElement[] ReadElements(string path, string localName)
    {
        XDocument document = XDocument.Load(path, LoadOptions.None);
        return document.Root!
            .Elements()
            .Where(element => element.Name.LocalName == localName)
            .ToArray();
    }

    private static string[] ReadImports(string path)
    {
        return ReadElements(path, "Import")
            .Select(element => (string?)element.Attribute("Project") ?? string.Empty)
            .ToArray();
    }

    private static string? ReadFrameworkCondition(string? condition)
    {
        const string marker = "== '";
        if (condition is null || !condition.Contains("$(CohesionFrameworkName)", StringComparison.Ordinal))
        {
            return null;
        }

        int start = condition.IndexOf(marker, StringComparison.Ordinal);
        if (start < 0)
        {
            return null;
        }

        start += marker.Length;
        int end = condition.IndexOf('\'', start);
        return end < 0 ? null : condition[start..end];
    }

    private static string[] ReadItems(XElement group, string itemName)
    {
        return group.Elements()
            .Where(element => element.Name.LocalName == itemName)
            .Select(element => (string?)element.Attribute("Include"))
            .Where(value => !string.IsNullOrWhiteSpace(value))
            .Select(value => value!)
            .ToArray();
    }

    private static bool IsIndexedProject(string projectPath)
    {
        return !projectPath.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.OrdinalIgnoreCase) &&
               !projectPath.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsSourceProject(string projectPath)
    {
        return projectPath.Contains(
            $"{Path.DirectorySeparatorChar}src{Path.DirectorySeparatorChar}",
            StringComparison.OrdinalIgnoreCase);
    }

    private static string FindRepositoryRoot()
    {
        DirectoryInfo? current = new(AppContext.BaseDirectory);
        while (current is not null)
        {
            if (File.Exists(Path.Combine(current.FullName, "libraries", "App", "Assimalign.Cohesion.App.props")))
            {
                return current.FullName;
            }

            current = current.Parent;
        }

        throw new DirectoryNotFoundException(
            $"Could not locate the Cohesion repository above '{AppContext.BaseDirectory}'.");
    }

    private sealed record ProjectNode(
        string AssemblyName,
        string ProjectPath,
        IReadOnlyList<ProjectEdge> References,
        IReadOnlyList<string> Packages);

    private sealed record ProjectEdge(string AssemblyName, bool IsPrivate);

    private sealed record AreaFrameworkList(string Area, string RuntimeDirectory)
    {
        public string FrameworkName => $"{AppFramework}.{Area}";

        public string ListPath => Path.Combine(RuntimeDirectory, "Directory.Build.props");
    }
}
