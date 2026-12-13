using System;
using System.Collections.Generic;
using System.IO;

using Assimalign.Cohesion.SchemaCheck;

// Checks the schemas .github/workflows/schemas.yml publishes, before it publishes them.
//
//   dotnet run --project fixtures/SchemaCheck/Assimalign.Cohesion.SchemaCheck.csproj -- [--directory <folder>] [--base-uri <uri>]
//
// The folder defaults to assets/schemas of the repository around the working directory, and the base
// URI to where the workflow publishes it. Exit code 0 means every schema passed, 1 that one failed,
// and 2 that the arguments were wrong.

const string defaultBaseUri = "https://raw.githubusercontent.com/assimalign/cohesion/schemas/";

string? directory = null;
string baseUriText = defaultBaseUri;
for (int index = 0; index < args.Length; index++)
{
    switch (args[index])
    {
        case "--directory" when index + 1 < args.Length:
            directory = Path.GetFullPath(args[++index]);
            break;
        case "--base-uri" when index + 1 < args.Length:
            baseUriText = args[++index];
            break;
        default:
            Console.Error.WriteLine($"Unknown argument '{args[index]}'. Usage: [--directory <folder>] [--base-uri <uri>]");
            return 2;
    }
}

if (!Uri.TryCreate(baseUriText, UriKind.Absolute, out Uri? baseUri) || !baseUri.AbsoluteUri.EndsWith('/'))
{
    Console.Error.WriteLine($"The base URI '{baseUriText}' must be absolute and end with '/'.");
    return 2;
}

directory ??= FindSchemaFolder(Environment.CurrentDirectory) ?? FindSchemaFolder(AppContext.BaseDirectory);
if (directory is null)
{
    Console.Error.WriteLine("No assets/schemas folder above the working directory. Pass --directory.");
    return 2;
}

SchemaFolderCheck check = new(directory, baseUri);
IReadOnlyList<SchemaDiagnostic> diagnostics = check.Run();

// On GitHub Actions each problem becomes an error annotation on the file.
bool annotate = string.Equals(Environment.GetEnvironmentVariable("GITHUB_ACTIONS"), "true", StringComparison.Ordinal);
foreach (SchemaDiagnostic diagnostic in diagnostics)
{
    string path = Path.GetRelativePath(Environment.CurrentDirectory, diagnostic.FilePath).Replace('\\', '/');
    Console.Error.WriteLine(annotate
        ? $"::error file={path}::{diagnostic.Message}"
        : $"{path}: error: {diagnostic.Message}");
}

foreach (string name in check.Schemas.Keys)
{
    Console.WriteLine($"{new Uri(baseUri, name)}");
}

Console.WriteLine(diagnostics.Count == 0
    ? $"{check.Schemas.Count} schema(s) in {directory} passed."
    : $"{diagnostics.Count} problem(s) in {directory}.");
return diagnostics.Count == 0 ? 0 : 1;

static string? FindSchemaFolder(string start)
{
    for (DirectoryInfo? current = new(start); current is not null; current = current.Parent)
    {
        string candidate = Path.Combine(current.FullName, "assets", "schemas");
        if (File.Exists(Path.Combine(current.FullName, "global.json")) && Directory.Exists(candidate))
        {
            return candidate;
        }
    }

    return null;
}
