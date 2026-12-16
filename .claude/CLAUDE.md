# Cohesion

Code-first, multi-service application framework in C# — comparable to .NET Aspire, but designed for both in-process and out-of-process hosting. Everything targets `net11.0` (`LangVersion=Preview`, `EnablePreviewFeatures=true`); NativeAOT compatibility is a standing requirement. .NET SDK `11.0.100`+ is pinned in `global.json`. Layering model: L1 = foundation libraries + SDK/tooling, L2 = application runtime and composition, L3 = service platforms (see `docs/programs/DELIVERY_ROADMAP.md`).

## Coding standards

The rules in `.claude/rules/` are the canonical coding standard for this repo. They load automatically as matching files are touched — do not re-derive conventions from the code. Before modifying a library, read its `docs/DESIGN.md` and the area `README.md`; area context often determines which rule variant applies. If asked to do something that contradicts a rule, follow the exception protocol in `.claude/rules/deviations.md`.

## Breaking changes are free until the first public release

Nothing has shipped publicly (owner, 2026-12-15), and the owner says when stability starts to matter. Until then public APIs, names, namespaces, diagnostic and event ids, error codes, file and wire formats, schemas and environment-variable names change on their merits. Do not keep an alias, an `[Obsolete]` member, a default interface member, a compatibility reader, a reserved id gap or a migration note only so that an earlier build, file or caller keeps working, and do not choose a worse design to avoid a break. Where a rule in `.claude/rules/` still promises such stability, this section wins until that rule is corrected.

## Repository structure

- `fabric/` — the application model is being rebuilt here. The shared model, application and resource manager projects live under `fabric/Core/`. The area projects use the `Assimalign.Cohesion.Fabric.<Area>.` prefix. See [fabric.md](rules/fabric.md)
- `libraries/` — shared libraries, infrastructure, runtime, and cross-service foundations. `libraries/App/` holds the root `Assimalign.Cohesion.App` framework producers (`Assimalign.Cohesion.App.Refs` / `.Runtime`) plus `Assimalign.Cohesion.App.props` (the App hosting kernel's roots and the defaults every framework producer shares) and `Assimalign.Cohesion.App.targets` (App's closure derivation and every framework's pack logic)
- `resources/` — service and resource implementations. Every folder under `resources/` has a corresponding `Sdk.<Name>` and `App.<Name>` framework family, and produces its framework itself: `Assimalign.Cohesion.<Name>.Refs` / `.Runtime` sit beside the area's libraries while their assembly and package names keep the `App` segment (naming convention: `.claude/rules/build-system.md`). Each area's framework members are listed by hand in its Runtime producer's `Directory.Build.props`, which the Refs producer's `Directory.Build.props` imports
- `build/` — custom MSBuild logic, centralized targets, package-version management. `build/Targets/Build.Version.props` is the single source of truth for `$(CohesionVersion)`
- `sdks/` — Cohesion SDK projects; `Sdk` is the base and `Sdk.<Domain>` chain to it
- `analyzers/` — Roslyn analyzers/codefixes/generators; target `netstandard2.0` with `IsAotCompatible=false` — the one sanctioned exception to the repo-wide TFM/AOT defaults; placement and naming follow [analyzers.md](rules/analyzers.md)
- `assets/` — shared repo assets: `schemas/` (the JSON schemas `.github/workflows/schemas.yml` checks and publishes; see `assets/schemas/README.md`) and `branding/` (NuGet package icon, imported from the branding repo)
- `scripts/` — all repository PowerShell entry points. Area scripts mirror their owner (`resources/Database/`, `resources/Web/`, `build/`, `sdks/`); cross-repository commands stay at the scripts root. Reusable modules live in `modules/`, Pester tests in `tests/`. `modules/CohesionPackaging.psm1` is the authoritative release inventory. See `scripts/README.md`
- `extensions/` and `tooling/` — developer tooling and integration surfaces
- `fixtures/` — repository-wide IntegrationCheck, ResourceGenerationCheck, SchemaCheck, and the isolated SDK-consumer smoke tree. Project-owned acceptance hosts stay in their project's `fixtures/`; AOT guards stay in their library's `samples/`. See `fixtures/README.md`
- `docs/` — all repository-, program-, and **area**-level documentation. `docs/programs/` holds dated plans and roadmaps; `docs/resources/<Area>/` and `docs/libraries/<Area>/` mirror the repo root and hold each area's architecture record; `docs/DEPENDENCIES.md` is the generated reference graph. Area `README.md` files stay in the area; per-project `docs/` stay beside `src/`. Layout and rationale: `.claude/rules/documentation.md`
- Public API reference pages belong in the `cohesion-docs` companion repository. Keep XML documentation in source and project `OVERVIEW.md` / `DESIGN.md` here.

## Build & test

```powershell
dotnet build [path-to-csproj]                          # build repo or a single project
dotnet test <project>/tests/                           # run a project's tests
pwsh scripts/Install-Local.ps1               # dev loop: pack all SDKs + frameworks into _out/packages/
pwsh scripts/Pack-Release.ps1 -Version <v>   # strict release pack into _out/release/packages/
```

Outputs land in `_out/packages/`, `_out/release/packages/`, and `_out/dotnet/sdk/`. In a **fresh worktree**, build `build/Tasks` first — per-project builds fail with MSB4062 until the build tasks exist.

Release versions publish **only** from `.github/workflows/release.yml`. A published GitHub Release tagged `v$(CohesionVersion)` stages packages and publishes both editor previews. Each preview requires its extension build and passing IDE host tests on Ubuntu, Windows and macOS. A manual `extensions_only` dispatch on `main` runs the same tests and defaults to a dry run. Package promotion requires a published `release_tag` and `promote=true`. The only other publisher, `.github/workflows/ci-packages.yml`, stages uniquely versioned CI packages for `main` pushes and same-repository pull requests in GitHub Packages. `Assert-CohesionReleaseInventory` checks the NuGet inventory in `scripts/modules/CohesionPackaging.psm1` against the per-area CI builds. See [Build system](rules/build-system.md).
