# Schema check

This executable checks every JSON schema `.github/workflows/schemas.yml` publishes, before it
publishes it. The workflow copies each top-level `*.json` file of `assets/schemas`, flat, to the
`schemas` branch, which GitHub serves at `https://raw.githubusercontent.com/assimalign/cohesion/schemas/`.
A schema's URL is therefore that base followed by its file name, and the check holds each file to
it. `assets/schemas/README.md` gives the rules from the author's side.

```powershell
dotnet run --project fixtures/SchemaCheck/Assimalign.Cohesion.SchemaCheck.csproj -- [--directory <folder>] [--base-uri <uri>]
```

The folder defaults to `assets/schemas` of the repository around the working directory, and the
base URI to the published one. Exit code 0 means every schema passed, 1 that at least one failed,
and 2 that the arguments were wrong. Each problem is one line naming the file; on GitHub Actions
(`GITHUB_ACTIONS=true`) it is an error annotation on the file.

## What is checked

The check runs in two passes. The first loads every file into one `JsonSchemaRegistry`, so the
second can resolve a reference from one schema to another by the target's published URL, as an
editor does.

```mermaid
flowchart TD
    Folder["Top-level *.json files"] --> Name["File name is URL-safe"]
    Name --> Parse["Parses as JSON, root is an object"]
    Parse --> Ids["$schema present, $id is the published URL"]
    Ids --> Load["Loads against its meta-schema into the shared registry"]
    Load --> Refs["Every $ref resolves in the registry"]
    Load --> Examples["Every root example is valid"]
```

In order, for each file:

1. **Nothing is nested.** A `*.json` file in a subfolder is reported, because the workflow would
   not publish it.
2. **The file name** is lowercase letters, digits, `.` and `-`, because it becomes part of a URL.
3. **The file parses as JSON**, strictly: no comments and no trailing commas, which some editors
   accept and others do not. Its root is an object.
4. **`$schema` is present**, so every editor reads the file in the same dialect. Without it each
   tool picks its own default; the JsonSchema library assumes 2020-12.
5. **`$id` is the published URL.** An editor resolves the schema's relative references against
   `$id`, so a wrong one breaks them for every consumer even when the file itself is served.
6. **The schema loads with `ValidateSchema` set**: it conforms to the meta-schema its `$schema`
   names. Every later pass skips a file that fails here.
7. **Every `$ref` resolves.** The check walks the keywords that hold schemas (`properties`,
   `definitions`, `items`, `allOf` and the rest, draft-04 to 2020-12) and asks the registry for each
   reference, resolved against the base URI in force at that point. It does not walk `examples`,
   `default`, `const` or `enum`: a `$ref` there is data. A reference to anything but the folder's
   schemas and the official meta-schemas fails, because the published schemas must stand on their
   own.
8. **Every entry of the root `examples` is valid**, with format assertion on. Basic output lists a
   failing keyword and every keyword above it; only the deepest failures are reported.

## Why a fixture, and not a test

The check is a repository-wide contract on a folder of data files that no project owns: the
schemas describe what several areas' hosting modules read. Root `fixtures/` holds checks of that
kind. A per-area test still holds each schema to its own binder (for Web,
`resources/Web/Assimalign.Cohesion.Web.Hosting/tests/AppConfigSchemaTests.cs`); this check holds
the folder to what publishing needs, whichever area a schema describes.

It is an executable rather than a script so it validates with the repository's own
`Assimalign.Cohesion.JsonSchema`, the same library the area tests use, and needs nothing but the
.NET SDK the repository pins.

## Non-goals

- **It does not check what a schema says about an area.** Whether the schema matches the keys a
  binder reads is the area test's job.
- **It does not fetch anything.** A remote reference fails rather than being downloaded.
- **It does not publish.** The workflow's publish job does, and only from `main`.
