using System;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Fabric.InProcess.AppHostFixture;
using Assimalign.Cohesion.Fabric.Web;

namespace Assimalign.Cohesion.Fabric.ResourceManager.Hosting.InProcess.Tests;

/// <summary>
/// Covers the image map and image deployment through the runnable AppHost fixture.
/// </summary>
[Collection("AppHost")]
public sealed class ProgramImagesTests
{
    private const string displayPrefix = "Cohesion Test [Fabric.ResourceManager.Hosting.InProcess] - ";
    private const string image = "registry.example/storefront:1";

    [Fact(DisplayName = displayPrefix + "ProgramImages: Should copy the changed resources and preserve existing images")]
    public async Task ApplyAsync_WithImageFile_ShouldCopyTheProgramResources()
    {
        string path = Path.GetTempFileName();
        try
        {
            File.WriteAllText(path, $$"""{"web/Storefront.csproj":"{{image}}","web/Existing.csproj":"unused"}""");
            var web = Web("storefront", "web/Storefront.csproj");
            web.Metadata["owner"] = "sales";
            var existing = Web("existing", "web/Existing.csproj", "registry.example/existing:1");
            var original = Model(web, existing);
            var copy = await new ProgramImages { ImagesFile = path, ProjectFile = "absent.csproj" }.ApplyAsync(original);

            copy.ShouldNotBeSameAs(original);
            copy.Scope.ShouldBe(original.Scope);
            var updated = (WebResource)copy.Definitions[0].Resource;
            updated.Properties!.Program.Image.ShouldBe(image);
            updated.Properties!.Program.ProjectPath.ShouldBe(web.Properties!.Program.ProjectPath);
            updated.Metadata["owner"].ShouldBe("sales");
            web.Properties!.Program.Image.ShouldBeNull();
            copy.Definitions[1].Resource.ShouldBeSameAs(existing);
            existing.Properties!.Program.Image.ShouldBe("registry.example/existing:1");
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact(DisplayName = displayPrefix + "ProgramImages: Should name the unmapped resource and project")]
    public async Task ApplyAsync_WithMissingImage_ShouldNameTheResourceAndProject()
    {
        string path = Path.GetTempFileName();
        try
        {
            File.WriteAllText(path, $$"""{"web/Storefront.csproj":"{{image}}"}""");
            var web = Web("storefront", "web/Storefront.csproj");
            var original = Model(web, Web("unmapped", "web/Unmapped.csproj"));
            var exception = await Should.ThrowAsync<InvalidOperationException>(
                () => new ProgramImages { ImagesFile = path }.ApplyAsync(original));

            exception.Message.ShouldContain("cohesion.web/app/unmapped");
            exception.Message.ShouldContain("web/Unmapped.csproj");
            web.Properties!.Program.Image.ShouldBeNull();
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact(DisplayName = displayPrefix + "ProgramImages: Should return the original model without reading or building when it needs no images")]
    public async Task ApplyAsync_WithoutProgramsNeedingImages_ShouldReturnTheOriginalModel()
    {
        var empty = Model();
        (await new ProgramImages { ImagesFile = "absent.json" }.ApplyAsync(empty)).ShouldBeSameAs(empty);
        (await new ProgramImages { ProjectFile = "absent.csproj" }.ApplyAsync(empty)).ShouldBeSameAs(empty);

        var imaged = Model(Web("storefront", null, image));
        (await new ProgramImages { ImagesFile = "absent.json" }.ApplyAsync(imaged)).ShouldBeSameAs(imaged);
    }

    [Fact(DisplayName = displayPrefix + "ProgramImages: Should require an image file or the AppHost project")]
    public async Task ApplyAsync_WithoutOptions_ShouldRequireAnImageSource()
    {
        var exception = await Should.ThrowAsync<InvalidOperationException>(
            () => new ProgramImages().ApplyAsync(Model(Web("storefront", "web/Storefront.csproj"))));
        exception.Message.ShouldContain(nameof(ProgramImages.ImagesFile));
        exception.Message.ShouldContain(nameof(ProgramImages.ProjectFile));
    }

    [Theory(DisplayName = displayPrefix + "ProgramImages: Should wrap invalid image maps in InvalidDataException")]
    [InlineData("{")]
    [InlineData("[]")]
    [InlineData("null")]
    [InlineData("{\"web/Storefront.csproj\":123}")]
    [InlineData("{\"web/Storefront.csproj\":null}")]
    public async Task ApplyAsync_WithInvalidImageMap_ShouldWrapTheJsonException(string json)
    {
        string path = Path.GetTempFileName();
        try
        {
            File.WriteAllText(path, json);
            var model = Model(Web("storefront", "web/Storefront.csproj"));

            var exception = await Should.ThrowAsync<InvalidDataException>(
                () => new ProgramImages { ImagesFile = path }.ApplyAsync(model));

            exception.Message.ShouldContain(path);
            exception.InnerException.ShouldBeOfType<JsonException>();
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact(DisplayName = displayPrefix + "DeployImagesAsync: Should hand the deployment callback the program image supplied by the pipeline")]
    public async Task DeployImagesAsync_WithFile_ShouldApplyImagesBeforeRunning()
    {
        string path = Path.GetTempFileName();
        try
        {
            ResourceModel? submitted = null;
            var model = Program.BuildModel();
            var images = new ProgramImages { ImagesFile = path };
            File.WriteAllText(path, $$"""{"{{JsonEncodedText.Encode(Program.WebProjectPath)}}":"{{image}}"}""");
            await Program.DeployImagesAsync(model, images, value => { submitted = value; return Task.CompletedTask; });

            ProgramOf(submitted!).Image.ShouldBe(image);
            ProgramOf(model).Image.ShouldBeNull();
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact(DisplayName = displayPrefix + "DeployImagesAsync: Should leave the deployment callback uncalled when applying images fails")]
    public async Task DeployImagesAsync_WithMissingEntry_ShouldLeaveDeploymentUncalled()
    {
        string path = Path.GetTempFileName();
        try
        {
            File.WriteAllText(path, "{}");
            ResourceModel? submitted = null;
            var model = Program.BuildModel();
            var images = new ProgramImages { ImagesFile = path };

            var exception = await Should.ThrowAsync<InvalidOperationException>(() => Program.DeployImagesAsync(model, images, value => { submitted = value; return Task.CompletedTask; }));

            exception.Message.ShouldContain(Program.WebProjectPath);
            submitted.ShouldBeNull();
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact(DisplayName = displayPrefix + "DeployImagesAsync: Should build a program archive through the fixture AppHost")]
    public async Task DeployImagesAsync_WithAppHostProject_ShouldBuildAndApplyTheArchiveReference()
    {
        string archive = Path.Combine(Path.GetTempPath(), $"cohesion-{Guid.NewGuid():N}.tar.gz");
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(5));
        // The source fixture loads the repository's build tasks in the test's configuration.
#if DEBUG
        const string configuration = "Debug";
#else
        const string configuration = "Release";
#endif
        try
        {
            ResourceModel? submitted = null;
            var model = Program.BuildModel();
            var images = new ProgramImages { Archive = archive, Configuration = configuration };
            await Program.DeployImagesAsync(model, images, value => { submitted = value; return Task.CompletedTask; }, timeout.Token);

            File.Exists(archive).ShouldBeTrue();
            var program = ProgramOf(submitted!);
            program.ProjectPath.ShouldBe(Program.WebProjectPath);
            program.Image.ShouldNotBeNull().ShouldMatch("^assimalign.cohesion.fabric.inprocess.webfixture:[a-f0-9]{64}$");
            ProgramOf(model).Image.ShouldBeNull();
        }
        finally
        {
            File.Delete(archive);
        }
    }

    private static ProgramInfo ProgramOf(ResourceModel model)
        => ((WebResource)model.Definitions.Single().Resource).Properties!.Program;

    private static ResourceModel Model(params WebResource[] resources)
    {
        var builder = new ResourceModelBuilder(new ApplicationId(new TenantId("local"), "storefront"));
        foreach (var resource in resources)
        {
            builder.AddResource(resource);
        }
        return builder.Build();
    }

    private static WebResource Web(string name, string? project, string? existingImage = null)
        => new(name) { Properties = new WebResourceProperties { Program = new ProgramInfo { ProjectPath = project, Image = existingImage } } };
}
