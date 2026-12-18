# JSON schemas

The JSON schemas in this folder describe files that Cohesion applications and tools read.
`.github/workflows/schemas.yml` checks every one of them on each push and publishes them from
`main`, so an editor can validate and complete those files.

| Schema | Describes | Published at |
| --- | --- | --- |
| `appconfig.web.schema.json` | `appconfig.json` and `appconfig.{Environment}.json` of an `Assimalign.Cohesion.Sdk.Web` application: the `Http` section and `Cohesion:DevelopmentFiles` | `https://raw.githubusercontent.com/assimalign/cohesion/schemas/appconfig.web.schema.json` |
| `development.database.schema.json` | The engines and open databases in [database.json](../../resources/Database/Assimalign.Cohesion.Database.Hosting/docs/DESIGN.md#development-files). | `https://raw.githubusercontent.com/assimalign/cohesion/schemas/development.database.schema.json` |
| `development.manifest.schema.json` | The process, host and files listed in [manifest.json](../../libraries/Hosting/Assimalign.Cohesion.Hosting/docs/DESIGN.md#development-files) in each Local host folder under `~/.cohesion/run/`. | `https://raw.githubusercontent.com/assimalign/cohesion/schemas/development.manifest.schema.json` |
| `development.web.schema.json` | The listeners, routes and OpenAPI document locations in [web.json](../../resources/Web/Assimalign.Cohesion.Web.Hosting/docs/DESIGN.md#development-files). | `https://raw.githubusercontent.com/assimalign/cohesion/schemas/development.web.schema.json` |

## Using a schema

Point the file at its schema with a `$schema` property. Visual Studio, Visual Studio Code and
Rider read it and validate the file as you type:

```json
{
  "$schema": "https://raw.githubusercontent.com/assimalign/cohesion/schemas/appconfig.web.schema.json",
  "Http": {
    "Endpoints": {
      "Internal": { "Protocol": "Http1", "Host": "localhost", "Port": 8080 }
    }
  }
}
```

The host ignores `$schema`: it is not a key any area reads. A schema allows every key it does not
describe, because the rest of the file is the application's own configuration.

The published URL always serves the copy from the newest `main`. A copy that matches a release is
in that release's tag: `https://raw.githubusercontent.com/assimalign/cohesion/<tag>/assets/schemas/<file name>`.

## How publishing works

On `main`, the workflow copies every `*.json` file directly in this folder, flat, to the `schemas`
branch, which only the workflow writes. GitHub serves that branch at
`https://raw.githubusercontent.com/assimalign/cohesion/schemas/<file name>`, and that URL is the
schema's `$id`. Before anything is published, `fixtures/SchemaCheck` checks each file (see its
[design notes](../../fixtures/SchemaCheck/docs/DESIGN.md)). Files in subfolders are never
published, and this README is not published either.

Why a branch served by `raw.githubusercontent.com`:

- **It works today, with nothing to set up.** The repository is public, and the URL needs no
  GitHub Pages site, no domain and no release.
- **The URL does not follow the source layout.** It names the branch and the file name only, so
  this folder can move without breaking a URL that editors and `appconfig.json` files hold.
- **It changes only after the check passes**, and only from `main`.

What it costs: GitHub serves the file as `text/plain` with a five-minute cache, which editors do not
mind. A release asset was rejected because its URL changes with every release, and GitHub's
`releases/latest` URL skips prereleases, which every Cohesion release is today. GitHub Pages, or a
domain such as `cohesion.assimalign.com`, would give the schemas a nicer URL. Moving there later
changes every `$id`; keep the branch published so the old URLs go on working, and list the new
ones in the SchemaStore catalog when the schemas are submitted there.

## Rules for a schema in this folder

`SchemaCheck` enforces the first four, and the publish job the fifth:

1. **The file name is lowercase letters, digits, `.` and `-`**, because it becomes part of a URL.
   A schema for an area's `appconfig*.json` is named `appconfig.<area>.schema.json`.
2. **`$schema` names the dialect.** Use draft-07 (`http://json-schema.org/draft-07/schema#`),
   the latest draft that Visual Studio, Visual Studio Code and Rider all read.
3. **`$id` is the published URL**: `https://raw.githubusercontent.com/assimalign/cohesion/schemas/`
   followed by the file name.
4. **The schema conforms to its meta-schema, every `$ref` resolves among the schemas in this
   folder, and every entry of its root `examples` is valid against it.** A reference to another
   file in this folder is relative (`"$ref": "./appconfig.web.schema.json#/definitions/limits"`).
5. **Removing a published schema is deliberate.** Files and editors point at the URL, so the
   publish job fails when a published file is missing from this folder. Until the first public
   release a schema may be renamed or deleted on its merits: delete the old file from the
   `schemas` branch by hand in the same change, and the next publish passes.

Treat a change to a schema like a change to a public API: until the first public release it is free
to change, and after it narrowing what a key accepts flags files that worked before.

## Adding a schema for another area

1. Find every key the area's hosting module reads from configuration. Describe them in
   `appconfig.<area>.schema.json`, in the shape and casing the binder reads, with a `description`
   and the binder's `default` for each, and a root `examples` entry.
2. Add a test beside the area's binder that holds the two to each other, as
   `resources/Web/Assimalign.Cohesion.Web.Hosting/tests/AppConfigSchemaTests.cs` does: it records
   every key the binder reads and fails when the schema does not describe one, or describes one the
   binder never reads, and it checks that documents the binder accepts are valid and documents it
   refuses are not.
3. Add the schema's path to the area workflow's `paths`, so a schema change runs that test.
4. Add the file to the `assets/schemas` folder of `Assimalign.Cohesion.slnx` and a row to the
   table above.
5. Run the check from the repository root:
   `dotnet run --project fixtures/SchemaCheck/Assimalign.Cohesion.SchemaCheck.csproj`.
