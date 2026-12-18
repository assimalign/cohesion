using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Hosting.Internal;

namespace Assimalign.Cohesion.Hosting.Tests;

public sealed class DevelopmentManifestTests
{
    private const string document = """
        {
          "schema": 1,
          "processId": 42,
          "processStartTime": "2026-12-12T22:41:07.1230000Z",
          "application": "Shop",
          "host": "example",
          "files": ["example.json"]
        }
        """;

    [Theory(DisplayName = "Cohesion Test [Hosting] - TryParse: Reject invalid process fields and file lists")]
    [InlineData("\"schema\": 1", "\"schema\": 2")]
    [InlineData("\"schema\": 1", "\"schema\": 2, \"schema\": 1")]
    [InlineData("42", "0")]
    [InlineData("42", "2147483648")]
    [InlineData("42", "1.5")]
    [InlineData("07.1230000Z", "07.1230000")]
    [InlineData("07.1230000Z", "07.1230000+00:00")]
    [InlineData("2026-12-12", "2026-12-32")]
    [InlineData("Shop", "\\uD800")]
    [InlineData("\"files\":", "\"\\uD800\": 1, \"files\":")]
    [InlineData("Shop", "  ")]
    [InlineData("\"host\"", "\"other\"")]
    [InlineData("\"example\"", "\"\"")]
    [InlineData("\"files\"", "\"other\"")]
    [InlineData("\"files\":", "\"environment\": false, \"files\":")]
    [InlineData("\"files\":", "\"cohesionVersion\": 11, \"files\":")]
    [InlineData("\"example.json\"", "null")]
    [InlineData("\"example.json\"", "\"a\", \"a\"")]
    [InlineData("example.json", "manifest.json")]
    [InlineData("example.json", "../file")]
    [InlineData("example.json", ".hidden")]
    [InlineData("example.json", "Upper")]
    [InlineData("example.json", "a_b")]
    [InlineData("example.json", "")]
    public void TryParse_InvalidFields_ShouldRejectManifest(string original, string replacement)
    {
        byte[] bytes = Encoding.UTF8.GetBytes(document.Replace(original, replacement, StringComparison.Ordinal));

        DevelopmentManifest.TryParse(bytes, out var parsed).ShouldBeFalse();
        parsed.ShouldBeNull();
    }

    [Fact(DisplayName = "Cohesion Test [Hosting] - TryParse: Enforce the 64 KiB limit and tolerate unknown properties")]
    public void TryParse_PaddedDocument_ShouldAcceptExactlyTheByteLimit()
    {
        string extended = document.Replace("\"files\":", "\"future\":{},\"files\":", StringComparison.Ordinal);
        byte[] bytes = Encoding.UTF8.GetBytes(extended.PadRight(64 * 1024 + 1));

        DevelopmentManifest.TryParse(bytes.AsMemory(0, bytes.Length - 1), out var parsed).ShouldBeTrue();
        DevelopmentManifest.TryParse(bytes, out _).ShouldBeFalse();
        parsed.ShouldNotBeNull().Lists("example.json").ShouldBeTrue();
        bytes[bytes.AsSpan().IndexOf("future"u8)] = 0xff;
        DevelopmentManifest.TryParse(bytes.AsMemory(0, bytes.Length - 1), out _).ShouldBeFalse();
    }

    [Fact(DisplayName = "Cohesion Test [Hosting] - TryParse: Enforce file count and name and string limits")]
    public void TryParse_CollectionAndStringLimits_ShouldRejectOnlyAboveLimit()
    {
        string[] names = [.. Enumerable.Range(0, 16).Select(i => $"part-{i}.json")];
        names[0] = new string('a', 64);
        var manifest = new DevelopmentManifest(42, DateTime.UnixEpoch, new string('é', 512), "example", names);

        DevelopmentManifest.TryParse(manifest.Serialize(), out _).ShouldBeTrue();
        DevelopmentManifest.TryParse((manifest with { Files = [.. names, "extra"] }).Serialize(), out _).ShouldBeFalse();
        DevelopmentManifest.TryParse((manifest with { Files = [names[0] + "a"] }).Serialize(), out _).ShouldBeFalse();
        DevelopmentManifest.TryParse((manifest with { Application = manifest.Application + "é" }).Serialize(), out _).ShouldBeFalse();
    }

    [Fact(DisplayName = "Cohesion Test [Hosting] - GetFolderName: Sanitize only the folder and truncate the application at 64")]
    public void GetFolderName_UnsafeCharacters_ShouldKeepOriginalApplication()
    {
        string application = "Aa9._- /é" + new string('z', 80);
        var file = new DevelopmentManifest(42, DateTime.UtcNow, application, "test", ["sample"]);

        string name = DevelopmentDirectory.GetFolderName(file.ProcessId, file.Application, "test", 0);
        string numbered = DevelopmentDirectory.GetFolderName(file.ProcessId, file.Application, "test", 12);

        name.ShouldBe("42-Aa9._-___" + new string('z', 55) + ".test");
        numbered.ShouldBe(name + ".12");
        DevelopmentManifest.TryParse(file.Serialize(), out var parsed).ShouldBeTrue();
        parsed.ShouldNotBeNull().Application.ShouldBe(application);
    }

    [Theory(DisplayName = "Cohesion Test [Hosting] - TryGetProcessId: Only positive process ids followed by a hyphen qualify")]
    [InlineData("42-Shop.test", true)]
    [InlineData("42-Shop.test.1", true)]
    [InlineData("42.tmp", false)]
    [InlineData("42", false)]
    [InlineData("42Shop.test", false)]
    [InlineData("0-Shop.test", false)]
    [InlineData("x42-Shop.test", false)]
    [InlineData("2147483648-Shop.test", false)]
    public void TryGetProcessId_FolderName_ShouldRequireProcessPrefix(string name, bool matches)
    {
        DevelopmentDirectory.TryGetProcessId(name, out int processId).ShouldBe(matches);
        if (matches) { processId.ShouldBe(42); }
    }

    [Fact(DisplayName = "Cohesion Test [Hosting] - IsLive: Allow two seconds of clock skew")]
    public void IsLive_ProcessStartSkew_ShouldDistinguishAReusedId()
    {
        using Process process = Process.GetCurrentProcess();
        DateTime start = process.StartTime.ToUniversalTime();

        DevelopmentDirectory.IsLive(process.Id, start.AddSeconds(1)).ShouldBeTrue();
        DevelopmentDirectory.IsLive(process.Id, start.AddSeconds(-5)).ShouldBeFalse();
    }

    [Theory(DisplayName = "Cohesion Test [Hosting] - TryReadFile: Skip links and enforce separate limits for content and manifest")]
    [InlineData(true)]
    [InlineData(false)]
    public void TryReadFile_UnsafeEntry_ShouldRefuseFile(bool manifest)
    {
        var root = Directory.CreateTempSubdirectory();
        try
        {
            var publisher = new TestDevelopmentFilePublisher(root.FullName);
            publisher.Publish([new("sample", [1])]);
            string path = Path.Combine(publisher.Folder, manifest ? DevelopmentManifest.FileName : "sample");
            int limit = manifest ? 64 * 1024 : 1024 * 1024;
            string target = Path.Combine(root.FullName, "original");
            File.Move(path, target);
            File.WriteAllBytes(path, new byte[limit + 1]);
            DevelopmentDirectory.TryReadFile(publisher.Folder, "sample", out _, out _).ShouldBeFalse();
            if (!OperatingSystem.IsWindows())
            {
                File.Delete(path);
                File.CreateSymbolicLink(path, target);
                DevelopmentDirectory.TryReadFile(publisher.Folder, "sample", out _, out _).ShouldBeFalse();
            }
        }
        finally { root.Delete(recursive: true); }
    }
}
