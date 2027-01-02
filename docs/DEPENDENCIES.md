<!--
    GENERATED FILE - DO NOT EDIT BY HAND.
    Regenerate with: pwsh scripts/Update-CohesionDependencyGraph.ps1
    Verify with:     pwsh scripts/Update-CohesionDependencyGraph.ps1 -Check
-->

# Dependency Graph

Every reference declared by every Cohesion project, read straight from the csprojs. This is
the 10,000-foot view: which assembly depends on which, which areas cross, and what the
most-depended-on assemblies are.

**This file is generated.** Edit the csprojs, then rerun the generator:

```bash
pwsh scripts/Update-CohesionDependencyGraph.ps1
```

An arrow always means "references" / "depends on", the same direction the dependency rules are
written in: `Web.Hosting --> Web` reads "`Web.Hosting` references `Assimalign.Cohesion.Web`".
The `Assimalign.Cohesion.` prefix is stripped from node labels; tables carry the exact names.

A `CohesionSharedSource` link — compiling a selected `shared/<Module>/` folder into this
assembly — counts as an edge here, because it couples the two exactly as a reference does. It
also has its own column in the per-area tables. No edge is counted twice when a project both
references a project and links its shared source, and a project naming itself (how it compiles
its own shared module, which sits outside its `src/` directory) is shown in the table but is
not an edge.

| | Count |
| --- | --- |
| Projects indexed | 637 |
| Shipped library/resource projects | 245 |
| Library areas | 22 |
| Resource areas | 18 |
| Declared project references | 615 |
| Declared shared-source links | 144 |

## Ambiguous project names

More than one project file shares each of these base names. That matters beyond this
document: `CohesionProjectReference` resolves **by file name**
(`build/Targets/Build.References.Projects.targets`), so a reference to one of these names is
ambiguous and the winner is whichever the resolver indexed last. Where a name is shared by a
`src/` project and a harness, this document resolves it to the `src/` one.

| Name | Files |
| --- | --- |
| `Assimalign.Cohesion.Database.Cache.Tests` | `resources/Database/Assimalign.Cohesion.Database.Cache/src/Assimalign.Cohesion.Database.Cache.Tests.csproj`<br>`resources/Database/Assimalign.Cohesion.Database.Cache/tests/Assimalign.Cohesion.Database.Cache.Tests.csproj` |
| `CohesionProject` | `tooling/templates/Assimalign.Cohesion.Templates/src/content/cohesion-configurationstore/CohesionProject.csproj`<br>`tooling/templates/Assimalign.Cohesion.Templates/src/content/cohesion-console/CohesionProject.csproj`<br>`tooling/templates/Assimalign.Cohesion.Templates/src/content/cohesion-database/CohesionProject.csproj`<br>`tooling/templates/Assimalign.Cohesion.Templates/src/content/cohesion-identityhub/CohesionProject.csproj`<br>`tooling/templates/Assimalign.Cohesion.Templates/src/content/cohesion-library/CohesionProject.csproj`<br>`tooling/templates/Assimalign.Cohesion.Templates/src/content/cohesion-rezolvr/CohesionProject.csproj`<br>`tooling/templates/Assimalign.Cohesion.Templates/src/content/cohesion-secretstore/CohesionProject.csproj`<br>`tooling/templates/Assimalign.Cohesion.Templates/src/content/cohesion-spa/CohesionProject.csproj`<br>`tooling/templates/Assimalign.Cohesion.Templates/src/content/cohesion-web/CohesionProject.csproj` |

## Area roll-up

Which areas reference which, collapsed to one node per area. Resource areas sit on library
areas; library areas sit on each other in L1 dependency order. An area never appears as its
own target — intra-area references are in the per-area sections below.

**Depends on no other area:** `libraries/Content`, `libraries/Core`, `libraries/IdentityModel`, `libraries/JsonSchema`, `libraries/ObjectValidation`, `libraries/Orm`, `libraries/Security`.

**Depends on `libraries/Core` and nothing else:** `libraries/Cache`, `libraries/Connections`, `libraries/DependencyInjection`, `libraries/Dns`, `libraries/FileSystem`, `libraries/Hosting`, `libraries/Logging`, `libraries/ObjectMapping`, `libraries/ObjectPool`, `libraries/OpenTelemetry`.

Every remaining library area, with the resource areas collapsed into one node:

```mermaid
flowchart LR
    L0["Amqp"]
    L1["Configuration"]
    L2["Connections"]
    L3["Content"]
    L4["Core"]
    L5["FileSystem"]
    L6["Http"]
    L7["ObjectPool"]
    L8["OpenApi"]
    L9["Resilience"]
    L0 --> L2
    L0 --> L4
    L1 --> L4
    L1 --> L5
    L6 --> L2
    L6 --> L4
    L8 --> L3
    L9 --> L4
    L9 --> L7
```

No shipped library references `resources/**`: resources consume libraries, never the reverse.
Test projects and the fixtures that drive real resource runtimes may, and are listed under
*Harnesses*. `COHLIB001` enforces that direction for `libraries/**`, `fabric/**`, and `sdks/**`.
An `sdks/Assimalign.Cohesion.Sdk.<Area>` project may reference resources in its own area.

| Area | References |
| --- | --- |
| `fabric/Core` | libraries/Configuration, libraries/Core, libraries/DependencyInjection, libraries/Hosting, libraries/Logging, resources/Web |
| `fabric/Identity` | fabric/Core |
| `fabric/InProcess` | fabric/Core, fabric/Storage, fabric/Workloads, libraries/Core, libraries/Hosting |
| `fabric/Networking` | fabric/Core |
| `fabric/Programs` | fabric/Core |
| `fabric/Storage` | fabric/Core |
| `fabric/Web` | fabric/Core, fabric/Identity, fabric/Programs, fabric/Workloads |
| `fabric/Workloads` | fabric/Core, fabric/Programs, libraries/Core |
| `libraries/Amqp` | libraries/Connections, libraries/Core |
| `libraries/Cache` | libraries/Core |
| `libraries/Configuration` | libraries/Core, libraries/FileSystem |
| `libraries/Connections` | libraries/Core |
| `libraries/Content` | _(none)_ |
| `libraries/Core` | _(none)_ |
| `libraries/DependencyInjection` | libraries/Core |
| `libraries/Dns` | libraries/Core |
| `libraries/FileSystem` | libraries/Core |
| `libraries/Hosting` | libraries/Core |
| `libraries/Http` | libraries/Connections, libraries/Core |
| `libraries/IdentityModel` | _(none)_ |
| `libraries/JsonSchema` | _(none)_ |
| `libraries/Logging` | libraries/Core |
| `libraries/ObjectMapping` | libraries/Core |
| `libraries/ObjectPool` | libraries/Core |
| `libraries/ObjectValidation` | _(none)_ |
| `libraries/OpenApi` | libraries/Content |
| `libraries/OpenTelemetry` | libraries/Core |
| `libraries/Orm` | _(none)_ |
| `libraries/Resilience` | libraries/Core, libraries/ObjectPool |
| `libraries/Security` | _(none)_ |
| `resources/ApiManager` | libraries/Core, libraries/DependencyInjection, libraries/Hosting |
| `resources/ConfigurationStore` | libraries/Core, libraries/DependencyInjection, libraries/Hosting, resources/Web |
| `resources/Database` | libraries/Configuration, libraries/Connections, libraries/Core, libraries/DependencyInjection, libraries/FileSystem, libraries/Hosting, libraries/IdentityModel, libraries/Logging, libraries/Orm, resources/Web |
| `resources/EmailHub` | libraries/Core, libraries/DependencyInjection, libraries/Hosting |
| `resources/EventHub` | libraries/Connections, libraries/DependencyInjection, libraries/Hosting |
| `resources/IdentityHub` | libraries/Connections, libraries/Core, libraries/DependencyInjection, libraries/Hosting, libraries/Http, libraries/IdentityModel, resources/Web |
| `resources/IoTHub` | libraries/Connections, libraries/DependencyInjection, libraries/Hosting |
| `resources/LoadBalancer` | libraries/DependencyInjection, libraries/Hosting, libraries/Http |
| `resources/LogSpace` | libraries/Connections, libraries/Core, libraries/DependencyInjection, libraries/Hosting, libraries/Http, resources/Web |
| `resources/MediaHub` | libraries/Core, libraries/DependencyInjection, libraries/Hosting |
| `resources/MessageHub` | libraries/Core, libraries/DependencyInjection, libraries/Hosting |
| `resources/NatGateway` | libraries/Core, libraries/DependencyInjection, libraries/Hosting |
| `resources/NotificationHub` | libraries/Core, libraries/DependencyInjection, libraries/Hosting |
| `resources/Rezolvr` | libraries/Core, libraries/DependencyInjection, libraries/Hosting |
| `resources/Scheduler` | libraries/Core, libraries/DependencyInjection, libraries/Hosting |
| `resources/SecretStore` | libraries/Connections, libraries/Core, libraries/DependencyInjection, libraries/Hosting, libraries/Http, libraries/Security, resources/Web |
| `resources/VpnGateway` | libraries/Core, libraries/DependencyInjection, libraries/Hosting |
| `resources/Web` | libraries/Cache, libraries/Configuration, libraries/Connections, libraries/Core, libraries/DependencyInjection, libraries/FileSystem, libraries/Hosting, libraries/Http, libraries/IdentityModel, libraries/Logging, libraries/ObjectValidation, libraries/OpenApi, libraries/Security |

## Areas

### `fabric/Core`

7 shipped projects.

Intra-area references:

```mermaid
flowchart LR
    N0["Fabric"]
    N1["Fabric.Application"]
    N2["Fabric.Application.Hosting"]
    N3["Fabric.Platforms"]
    N4["Fabric.ResourceManager"]
    N5["Fabric.ResourceManager.Client"]
    N6["Fabric.ResourceManager.Hosting"]
    N1 --> N0
    N2 --> N1
    N3 --> N0
    N4 --> N0
    N4 --> N3
    N5 --> N1
    N5 --> N4
    N6 --> N1
    N6 --> N3
    N6 --> N4
```

| Project | References | Private references | Shared source | Packages |
| --- | --- | --- | --- | --- |
| `Assimalign.Cohesion.Fabric` | `Assimalign.Cohesion.Core` | — | — | — |
| `Assimalign.Cohesion.Fabric.Application` | `Assimalign.Cohesion.Fabric` | — | — | — |
| `Assimalign.Cohesion.Fabric.Application.Hosting` | `Assimalign.Cohesion.Configuration`<br>`Assimalign.Cohesion.DependencyInjection`<br>`Assimalign.Cohesion.Fabric.Application`<br>`Assimalign.Cohesion.Hosting`<br>`Assimalign.Cohesion.Logging` | — | — | — |
| `Assimalign.Cohesion.Fabric.Platforms` | `Assimalign.Cohesion.Fabric` | — | — | — |
| `Assimalign.Cohesion.Fabric.ResourceManager` | `Assimalign.Cohesion.Fabric`<br>`Assimalign.Cohesion.Fabric.Platforms` | — | — | — |
| `Assimalign.Cohesion.Fabric.ResourceManager.Client` | `Assimalign.Cohesion.Fabric.Application`<br>`Assimalign.Cohesion.Fabric.ResourceManager` | — | `Assimalign.Cohesion.Fabric.ResourceManager/ApplicationRunner`<br>`Assimalign.Cohesion.Fabric.ResourceManager/Http` | — |
| `Assimalign.Cohesion.Fabric.ResourceManager.Hosting` | `Assimalign.Cohesion.Fabric.Application`<br>`Assimalign.Cohesion.Fabric.Platforms`<br>`Assimalign.Cohesion.Fabric.ResourceManager`<br>`Assimalign.Cohesion.Hosting` | `Assimalign.Cohesion.Web.Hosting`<br>`Assimalign.Cohesion.Web.Routing` | `Assimalign.Cohesion.Fabric.ResourceManager/ApplicationRunner`<br>`Assimalign.Cohesion.Fabric.ResourceManager/Http` | — |

### `fabric/Identity`

2 shipped projects.

Intra-area references:

```mermaid
flowchart LR
    N0["Fabric.Identity"]
    N1["Fabric.ResourceManager.Identity"]
    N1 --> N0
```

| Project | References | Private references | Shared source | Packages |
| --- | --- | --- | --- | --- |
| `Assimalign.Cohesion.Fabric.Identity` | `Assimalign.Cohesion.Fabric` | — | — | — |
| `Assimalign.Cohesion.Fabric.ResourceManager.Identity` | `Assimalign.Cohesion.Fabric.Identity`<br>`Assimalign.Cohesion.Fabric.ResourceManager` | — | — | — |

### `fabric/InProcess`

2 shipped projects.

Intra-area references:

```mermaid
flowchart LR
    N0["Fabric.ResourceManager.Hosting.InProcess"]
    N1["Fabric.ResourceManager.InProcess"]
    N0 --> N1
```

| Project | References | Private references | Shared source | Packages |
| --- | --- | --- | --- | --- |
| `Assimalign.Cohesion.Fabric.ResourceManager.Hosting.InProcess` | `Assimalign.Cohesion.Fabric.Application`<br>`Assimalign.Cohesion.Fabric.ResourceManager.Hosting`<br>`Assimalign.Cohesion.Fabric.ResourceManager.InProcess`<br>`Assimalign.Cohesion.Hosting` | — | — | — |
| `Assimalign.Cohesion.Fabric.ResourceManager.InProcess` | `Assimalign.Cohesion.Core`<br>`Assimalign.Cohesion.Fabric.Platforms`<br>`Assimalign.Cohesion.Fabric.ResourceManager`<br>`Assimalign.Cohesion.Fabric.ResourceManager.Storage`<br>`Assimalign.Cohesion.Fabric.ResourceManager.Workloads` | — | — | — |

### `fabric/Networking`

2 shipped projects.

Intra-area references:

```mermaid
flowchart LR
    N0["Fabric.Networking"]
    N1["Fabric.ResourceManager.Networking"]
    N1 --> N0
```

| Project | References | Private references | Shared source | Packages |
| --- | --- | --- | --- | --- |
| `Assimalign.Cohesion.Fabric.Networking` | `Assimalign.Cohesion.Fabric` | — | — | — |
| `Assimalign.Cohesion.Fabric.ResourceManager.Networking` | `Assimalign.Cohesion.Fabric.Networking` | — | — | — |

### `fabric/Programs`

1 shipped project.

| Project | References | Private references | Shared source | Packages |
| --- | --- | --- | --- | --- |
| `Assimalign.Cohesion.Fabric.Programs` | `Assimalign.Cohesion.Fabric` | — | — | — |

### `fabric/Storage`

2 shipped projects.

Intra-area references:

```mermaid
flowchart LR
    N0["Fabric.ResourceManager.Storage"]
    N1["Fabric.Storage"]
    N0 --> N1
```

| Project | References | Private references | Shared source | Packages |
| --- | --- | --- | --- | --- |
| `Assimalign.Cohesion.Fabric.ResourceManager.Storage` | `Assimalign.Cohesion.Fabric.ResourceManager`<br>`Assimalign.Cohesion.Fabric.Storage` | — | — | — |
| `Assimalign.Cohesion.Fabric.Storage` | `Assimalign.Cohesion.Fabric` | — | — | — |

### `fabric/Web`

2 shipped projects.

Intra-area references:

```mermaid
flowchart LR
    N0["Fabric.ResourceManager.Web"]
    N1["Fabric.Web"]
    N0 --> N1
```

| Project | References | Private references | Shared source | Packages |
| --- | --- | --- | --- | --- |
| `Assimalign.Cohesion.Fabric.ResourceManager.Web` | `Assimalign.Cohesion.Fabric`<br>`Assimalign.Cohesion.Fabric.Identity`<br>`Assimalign.Cohesion.Fabric.Programs`<br>`Assimalign.Cohesion.Fabric.ResourceManager`<br>`Assimalign.Cohesion.Fabric.Web`<br>`Assimalign.Cohesion.Fabric.Workloads` | — | — | — |
| `Assimalign.Cohesion.Fabric.Web` | `Assimalign.Cohesion.Fabric.Programs` | — | — | — |

### `fabric/Workloads`

2 shipped projects.

Intra-area references:

```mermaid
flowchart LR
    N0["Fabric.ResourceManager.Workloads"]
    N1["Fabric.Workloads"]
    N0 --> N1
```

| Project | References | Private references | Shared source | Packages |
| --- | --- | --- | --- | --- |
| `Assimalign.Cohesion.Fabric.ResourceManager.Workloads` | `Assimalign.Cohesion.Core`<br>`Assimalign.Cohesion.Fabric.Platforms`<br>`Assimalign.Cohesion.Fabric.ResourceManager`<br>`Assimalign.Cohesion.Fabric.Workloads` | — | — | — |
| `Assimalign.Cohesion.Fabric.Workloads` | `Assimalign.Cohesion.Fabric`<br>`Assimalign.Cohesion.Fabric.Programs` | — | — | — |

### `libraries/Amqp`

2 shipped projects.

Intra-area references:

```mermaid
flowchart LR
    N0["Amqp"]
    N1["Amqp.Connections"]
    N1 --> N0
```

| Project | References | Private references | Shared source | Packages |
| --- | --- | --- | --- | --- |
| `Assimalign.Cohesion.Amqp` | `Assimalign.Cohesion.Connections`<br>`Assimalign.Cohesion.Core` | — | — | — |
| `Assimalign.Cohesion.Amqp.Connections` | `Assimalign.Cohesion.Amqp`<br>`Assimalign.Cohesion.Connections`<br>`Assimalign.Cohesion.Core` | — | — | — |

### `libraries/Cache`

2 shipped projects.

Intra-area references:

```mermaid
flowchart LR
    N0["Caching"]
    N1["Caching.InMemory"]
    N1 --> N0
```

| Project | References | Private references | Shared source | Packages |
| --- | --- | --- | --- | --- |
| `Assimalign.Cohesion.Caching` | `Assimalign.Cohesion.Core` | — | — | — |
| `Assimalign.Cohesion.Caching.InMemory` | `Assimalign.Cohesion.Caching` | — | — | — |

### `libraries/Configuration`

7 shipped projects.

Intra-area references:

```mermaid
flowchart LR
    N0["Configuration"]
    N1["Configuration.CommandLine"]
    N2["Configuration.EnvironmentVariables"]
    N3["Configuration.FileSystem"]
    N4["Configuration.Ini"]
    N5["Configuration.Json"]
    N6["Configuration.Xml"]
    N1 --> N0
    N2 --> N0
    N3 --> N0
    N4 --> N3
    N5 --> N3
    N6 --> N3
```

| Project | References | Private references | Shared source | Packages |
| --- | --- | --- | --- | --- |
| `Assimalign.Cohesion.Configuration` | `Assimalign.Cohesion.Core` | — | — | — |
| `Assimalign.Cohesion.Configuration.CommandLine` | `Assimalign.Cohesion.Configuration` | — | — | — |
| `Assimalign.Cohesion.Configuration.EnvironmentVariables` | `Assimalign.Cohesion.Configuration` | — | — | — |
| `Assimalign.Cohesion.Configuration.FileSystem` | `Assimalign.Cohesion.Configuration`<br>`Assimalign.Cohesion.FileSystem` | — | — | — |
| `Assimalign.Cohesion.Configuration.Ini` | `Assimalign.Cohesion.Configuration.FileSystem` | — | — | — |
| `Assimalign.Cohesion.Configuration.Json` | `Assimalign.Cohesion.Configuration.FileSystem` | — | — | — |
| `Assimalign.Cohesion.Configuration.Xml` | `Assimalign.Cohesion.Configuration.FileSystem` | — | — | `System.Security.Cryptography.Xml` |

### `libraries/Connections`

10 shipped projects.

Intra-area references:

```mermaid
flowchart LR
    N0["Connections"]
    N1["Connections.InMemory"]
    N2["Connections.NamedPipes"]
    N3["Connections.Quic"]
    N4["Connections.Security"]
    N5["Connections.StreamAbort"]
    N6["Connections.StreamLimits"]
    N7["Connections.Tcp"]
    N8["Connections.Tls"]
    N9["Connections.Udp"]
    N1 --> N0
    N1 --> N5
    N2 --> N0
    N3 --> N0
    N3 --> N5
    N3 --> N6
    N3 --> N8
    N4 --> N0
    N4 --> N5
    N4 --> N8
    N5 --> N0
    N6 --> N0
    N7 --> N0
    N8 --> N0
    N9 --> N0
```

| Project | References | Private references | Shared source | Packages |
| --- | --- | --- | --- | --- |
| `Assimalign.Cohesion.Connections` | `Assimalign.Cohesion.Core` | — | — | — |
| `Assimalign.Cohesion.Connections.InMemory` | `Assimalign.Cohesion.Connections`<br>`Assimalign.Cohesion.Connections.StreamAbort`<br>`Assimalign.Cohesion.Core` | — | — | — |
| `Assimalign.Cohesion.Connections.NamedPipes` | `Assimalign.Cohesion.Connections`<br>`Assimalign.Cohesion.Core` | — | — | — |
| `Assimalign.Cohesion.Connections.Quic` | `Assimalign.Cohesion.Connections`<br>`Assimalign.Cohesion.Connections.StreamAbort`<br>`Assimalign.Cohesion.Connections.StreamLimits`<br>`Assimalign.Cohesion.Connections.Tls`<br>`Assimalign.Cohesion.Core` | — | `Assimalign.Cohesion.Connections/Pipes` | — |
| `Assimalign.Cohesion.Connections.Security` | `Assimalign.Cohesion.Connections`<br>`Assimalign.Cohesion.Connections.StreamAbort`<br>`Assimalign.Cohesion.Connections.Tls`<br>`Assimalign.Cohesion.Core` | — | — | — |
| `Assimalign.Cohesion.Connections.StreamAbort` | `Assimalign.Cohesion.Connections` | — | — | — |
| `Assimalign.Cohesion.Connections.StreamLimits` | `Assimalign.Cohesion.Connections` | — | — | — |
| `Assimalign.Cohesion.Connections.Tcp` | `Assimalign.Cohesion.Connections`<br>`Assimalign.Cohesion.Core` | — | `Assimalign.Cohesion.Connections/Pipes` | — |
| `Assimalign.Cohesion.Connections.Tls` | `Assimalign.Cohesion.Connections` | — | — | — |
| `Assimalign.Cohesion.Connections.Udp` | `Assimalign.Cohesion.Connections`<br>`Assimalign.Cohesion.Core` | — | — | — |

### `libraries/Content`

13 shipped projects.

_More than twelve projects: the table below is the area's graph (see the node ceiling in `.claude/rules/documentation.md`)._

| Project | References | Private references | Shared source | Packages |
| --- | --- | --- | --- | --- |
| `Assimalign.Cohesion.Content` | — | — | — | — |
| `Assimalign.Cohesion.Content.Binary` | `Assimalign.Cohesion.Content` | — | — | — |
| `Assimalign.Cohesion.Content.Bmff` | `Assimalign.Cohesion.Content.Media` | — | — | — |
| `Assimalign.Cohesion.Content.Ebml` | `Assimalign.Cohesion.Content.Binary` | — | — | — |
| `Assimalign.Cohesion.Content.Exe` | `Assimalign.Cohesion.Content.Binary` | — | — | — |
| `Assimalign.Cohesion.Content.Heif` | `Assimalign.Cohesion.Content.Bmff` | — | — | — |
| `Assimalign.Cohesion.Content.Markdown` | `Assimalign.Cohesion.Content`<br>`Assimalign.Cohesion.Content.Text` | — | — | — |
| `Assimalign.Cohesion.Content.Media` | `Assimalign.Cohesion.Content.Binary` | — | — | — |
| `Assimalign.Cohesion.Content.Mkv` | `Assimalign.Cohesion.Content.Ebml`<br>`Assimalign.Cohesion.Content.Media` | — | — | — |
| `Assimalign.Cohesion.Content.Mpeg` | `Assimalign.Cohesion.Content.Bmff`<br>`Assimalign.Cohesion.Content.Media` | — | — | — |
| `Assimalign.Cohesion.Content.Pdf` | `Assimalign.Cohesion.Content.Binary` | — | — | — |
| `Assimalign.Cohesion.Content.Text` | `Assimalign.Cohesion.Content` | — | — | — |
| `Assimalign.Cohesion.Content.Yaml` | `Assimalign.Cohesion.Content`<br>`Assimalign.Cohesion.Content.Text` | — | — | — |

### `libraries/Core`

1 shipped project.

| Project | References | Private references | Shared source | Packages |
| --- | --- | --- | --- | --- |
| `Assimalign.Cohesion.Core` | — | — | — | — |

### `libraries/DependencyInjection`

1 shipped project.

| Project | References | Private references | Shared source | Packages |
| --- | --- | --- | --- | --- |
| `Assimalign.Cohesion.DependencyInjection` | `Assimalign.Cohesion.Core` | — | — | — |

### `libraries/Dns`

5 shipped projects.

Intra-area references:

```mermaid
flowchart LR
    N0["Dns"]
    N1["Dns.Client"]
    N2["Dns.Client.Doh"]
    N3["Dns.Client.Doq"]
    N4["Dns.Client.Dot"]
    N1 --> N0
    N2 --> N1
    N3 --> N1
    N4 --> N1
```

| Project | References | Private references | Shared source | Packages |
| --- | --- | --- | --- | --- |
| `Assimalign.Cohesion.Dns` | `Assimalign.Cohesion.Core` | — | — | — |
| `Assimalign.Cohesion.Dns.Client` | `Assimalign.Cohesion.Dns` | — | — | — |
| `Assimalign.Cohesion.Dns.Client.Doh` | `Assimalign.Cohesion.Dns.Client` | — | — | — |
| `Assimalign.Cohesion.Dns.Client.Doq` | `Assimalign.Cohesion.Dns.Client` | — | — | — |
| `Assimalign.Cohesion.Dns.Client.Dot` | `Assimalign.Cohesion.Dns.Client` | — | — | — |

### `libraries/FileSystem`

6 shipped projects.

Intra-area references:

```mermaid
flowchart LR
    N0["FileSystem"]
    N1["FileSystem.Aggregate"]
    N2["FileSystem.Globbing"]
    N3["FileSystem.InMemory"]
    N4["FileSystem.IsolatedStorage"]
    N5["FileSystem.Physical"]
    N1 --> N0
    N2 --> N0
    N3 --> N0
    N4 --> N0
    N5 --> N0
```

| Project | References | Private references | Shared source | Packages |
| --- | --- | --- | --- | --- |
| `Assimalign.Cohesion.FileSystem` | `Assimalign.Cohesion.Core` | — | — | — |
| `Assimalign.Cohesion.FileSystem.Aggregate` | `Assimalign.Cohesion.FileSystem` | — | — | — |
| `Assimalign.Cohesion.FileSystem.Globbing` | `Assimalign.Cohesion.FileSystem` | — | — | — |
| `Assimalign.Cohesion.FileSystem.InMemory` | `Assimalign.Cohesion.FileSystem` | — | — | — |
| `Assimalign.Cohesion.FileSystem.IsolatedStorage` | `Assimalign.Cohesion.FileSystem` | — | — | — |
| `Assimalign.Cohesion.FileSystem.Physical` | `Assimalign.Cohesion.FileSystem` | — | — | — |

### `libraries/Hosting`

1 shipped project.

| Project | References | Private references | Shared source | Packages |
| --- | --- | --- | --- | --- |
| `Assimalign.Cohesion.Hosting` | `Assimalign.Cohesion.Core` | — | — | — |

### `libraries/Http`

18 shipped projects.

_More than twelve projects: the table below is the area's graph (see the node ceiling in `.claude/rules/documentation.md`)._

| Project | References | Private references | Shared source | Packages |
| --- | --- | --- | --- | --- |
| `Assimalign.Cohesion.Http` | `Assimalign.Cohesion.Core` | — | — | — |
| `Assimalign.Cohesion.Http.Antiforgery` | `Assimalign.Cohesion.Http`<br>`Assimalign.Cohesion.Http.Cookies`<br>`Assimalign.Cohesion.Http.Forms`<br>`Assimalign.Cohesion.Http.Forwarded` | — | — | — |
| `Assimalign.Cohesion.Http.ClientFactory` | `Assimalign.Cohesion.Http` | — | `Assimalign.Cohesion.Core/ComponentIntegration` | — |
| `Assimalign.Cohesion.Http.Connections` | `Assimalign.Cohesion.Connections`<br>`Assimalign.Cohesion.Connections.StreamAbort`<br>`Assimalign.Cohesion.Connections.StreamLimits`<br>`Assimalign.Cohesion.Connections.Tls`<br>`Assimalign.Cohesion.Http` | — | — | — |
| `Assimalign.Cohesion.Http.Cookies` | `Assimalign.Cohesion.Http` | — | — | — |
| `Assimalign.Cohesion.Http.DigestFields` | `Assimalign.Cohesion.Http` | — | — | — |
| `Assimalign.Cohesion.Http.ExtendedConnect` | `Assimalign.Cohesion.Http` | — | — | — |
| `Assimalign.Cohesion.Http.Forms` | `Assimalign.Cohesion.Http` | — | — | — |
| `Assimalign.Cohesion.Http.Forwarded` | `Assimalign.Cohesion.Http` | — | — | — |
| `Assimalign.Cohesion.Http.InterimResponses` | `Assimalign.Cohesion.Http` | — | — | — |
| `Assimalign.Cohesion.Http.ProtocolUpgrade` | `Assimalign.Cohesion.Http` | — | — | — |
| `Assimalign.Cohesion.Http.Proxy` | `Assimalign.Cohesion.Http`<br>`Assimalign.Cohesion.Http.ExtendedConnect`<br>`Assimalign.Cohesion.Http.Forwarded`<br>`Assimalign.Cohesion.Http.ProtocolUpgrade`<br>`Assimalign.Cohesion.Http.Streaming` | — | — | — |
| `Assimalign.Cohesion.Http.RequestLimits` | `Assimalign.Cohesion.Http` | — | — | — |
| `Assimalign.Cohesion.Http.ServerSentEvents` | `Assimalign.Cohesion.Http`<br>`Assimalign.Cohesion.Http.Streaming` | — | — | — |
| `Assimalign.Cohesion.Http.Sessions` | `Assimalign.Cohesion.Http`<br>`Assimalign.Cohesion.Http.Cookies` | — | — | — |
| `Assimalign.Cohesion.Http.Streaming` | `Assimalign.Cohesion.Http` | — | — | — |
| `Assimalign.Cohesion.Http.Tls` | `Assimalign.Cohesion.Connections.Tls`<br>`Assimalign.Cohesion.Http` | — | — | — |
| `Assimalign.Cohesion.Http.WebSockets` | `Assimalign.Cohesion.Http`<br>`Assimalign.Cohesion.Http.ExtendedConnect`<br>`Assimalign.Cohesion.Http.ProtocolUpgrade` | — | — | — |

### `libraries/IdentityModel`

7 shipped projects.

Intra-area references:

```mermaid
flowchart LR
    N0["IdentityModel"]
    N1["IdentityModel.Protocols"]
    N2["IdentityModel.Protocols.OpenIdConnect"]
    N3["IdentityModel.Protocols.Saml"]
    N4["IdentityModel.Token"]
    N5["IdentityModel.Token.JsonWebToken"]
    N6["IdentityModel.Token.Saml"]
    N1 --> N0
    N2 --> N0
    N2 --> N1
    N3 --> N0
    N3 --> N1
    N4 --> N0
    N5 --> N4
    N6 --> N4
```

| Project | References | Private references | Shared source | Packages |
| --- | --- | --- | --- | --- |
| `Assimalign.Cohesion.IdentityModel` | — | — | `Assimalign.Cohesion.IdentityModel/Materialization` | — |
| `Assimalign.Cohesion.IdentityModel.Protocols` | `Assimalign.Cohesion.IdentityModel` | — | `Assimalign.Cohesion.IdentityModel.Protocols/Endpoints`<br>`Assimalign.Cohesion.IdentityModel/Materialization` | — |
| `Assimalign.Cohesion.IdentityModel.Protocols.OpenIdConnect` | `Assimalign.Cohesion.IdentityModel.Protocols` | — | `Assimalign.Cohesion.IdentityModel.Protocols/Endpoints`<br>`Assimalign.Cohesion.IdentityModel/Materialization` | — |
| `Assimalign.Cohesion.IdentityModel.Protocols.Saml` | `Assimalign.Cohesion.IdentityModel.Protocols` | — | `Assimalign.Cohesion.IdentityModel/Materialization` | — |
| `Assimalign.Cohesion.IdentityModel.Token` | `Assimalign.Cohesion.IdentityModel` | — | — | — |
| `Assimalign.Cohesion.IdentityModel.Token.JsonWebToken` | `Assimalign.Cohesion.IdentityModel.Token` | — | `Assimalign.Cohesion.IdentityModel.Token.JsonWebToken/Validation` | — |
| `Assimalign.Cohesion.IdentityModel.Token.Saml` | `Assimalign.Cohesion.IdentityModel.Token` | — | — | — |

### `libraries/JsonSchema`

2 shipped projects.

Intra-area references:

```mermaid
flowchart LR
    N0["JsonSchema"]
    N1["JsonSchema.Generation"]
    N1 --> N0
```

| Project | References | Private references | Shared source | Packages |
| --- | --- | --- | --- | --- |
| `Assimalign.Cohesion.JsonSchema` | — | — | — | — |
| `Assimalign.Cohesion.JsonSchema.Generation` | `Assimalign.Cohesion.JsonSchema` | — | — | — |

### `libraries/Logging`

4 shipped projects.

Intra-area references:

```mermaid
flowchart LR
    N0["Logging"]
    N1["Logging.Console"]
    N2["Logging.Debug"]
    N3["Logging.EventSource"]
    N1 --> N0
    N2 --> N0
    N3 --> N0
```

| Project | References | Private references | Shared source | Packages |
| --- | --- | --- | --- | --- |
| `Assimalign.Cohesion.Logging` | `Assimalign.Cohesion.Core` | — | — | — |
| `Assimalign.Cohesion.Logging.Console` | `Assimalign.Cohesion.Logging` | — | `Assimalign.Cohesion.Logging/Formatting` | — |
| `Assimalign.Cohesion.Logging.Debug` | `Assimalign.Cohesion.Logging` | — | `Assimalign.Cohesion.Logging/Formatting` | — |
| `Assimalign.Cohesion.Logging.EventSource` | `Assimalign.Cohesion.Logging` | — | — | — |

### `libraries/ObjectMapping`

1 shipped project.

| Project | References | Private references | Shared source | Packages |
| --- | --- | --- | --- | --- |
| `Assimalign.Cohesion.ObjectMapping` | `Assimalign.Cohesion.Core` | — | — | — |

### `libraries/ObjectPool`

1 shipped project.

| Project | References | Private references | Shared source | Packages |
| --- | --- | --- | --- | --- |
| `Assimalign.Cohesion.ObjectPool` | `Assimalign.Cohesion.Core` | — | — | — |

### `libraries/ObjectValidation`

1 shipped project.

| Project | References | Private references | Shared source | Packages |
| --- | --- | --- | --- | --- |
| `Assimalign.Cohesion.ObjectValidation` | — | — | — | — |

### `libraries/OpenApi`

8 shipped projects.

Intra-area references:

```mermaid
flowchart LR
    N0["OpenApi"]
    N1["OpenApi.Attributes"]
    N2["OpenApi.Fluent"]
    N3["OpenApi.Generation"]
    N4["OpenApi.Integration"]
    N5["OpenApi.Serialization"]
    N6["OpenApi.Validation"]
    N7["OpenApi.Versioning"]
    N1 --> N0
    N2 --> N0
    N3 --> N0
    N3 --> N1
    N4 --> N0
    N4 --> N1
    N4 --> N3
    N4 --> N5
    N4 --> N7
    N5 --> N0
    N6 --> N0
    N6 --> N5
    N7 --> N0
    N7 --> N5
    N7 --> N6
```

| Project | References | Private references | Shared source | Packages |
| --- | --- | --- | --- | --- |
| `Assimalign.Cohesion.OpenApi` | — | — | — | — |
| `Assimalign.Cohesion.OpenApi.Attributes` | `Assimalign.Cohesion.OpenApi` | — | — | — |
| `Assimalign.Cohesion.OpenApi.Fluent` | `Assimalign.Cohesion.OpenApi` | — | — | — |
| `Assimalign.Cohesion.OpenApi.Generation` | `Assimalign.Cohesion.OpenApi`<br>`Assimalign.Cohesion.OpenApi.Attributes` | — | — | — |
| `Assimalign.Cohesion.OpenApi.Integration` | `Assimalign.Cohesion.OpenApi`<br>`Assimalign.Cohesion.OpenApi.Attributes`<br>`Assimalign.Cohesion.OpenApi.Generation`<br>`Assimalign.Cohesion.OpenApi.Serialization`<br>`Assimalign.Cohesion.OpenApi.Versioning` | — | — | — |
| `Assimalign.Cohesion.OpenApi.Serialization` | `Assimalign.Cohesion.Content.Yaml`<br>`Assimalign.Cohesion.OpenApi` | — | — | — |
| `Assimalign.Cohesion.OpenApi.Validation` | `Assimalign.Cohesion.OpenApi`<br>`Assimalign.Cohesion.OpenApi.Serialization` | — | — | — |
| `Assimalign.Cohesion.OpenApi.Versioning` | `Assimalign.Cohesion.OpenApi`<br>`Assimalign.Cohesion.OpenApi.Serialization`<br>`Assimalign.Cohesion.OpenApi.Validation` | — | — | — |

### `libraries/OpenTelemetry`

1 shipped project.

| Project | References | Private references | Shared source | Packages |
| --- | --- | --- | --- | --- |
| `Assimalign.Cohesion.OpenTelemetry` | `Assimalign.Cohesion.Core` | — | — | — |

### `libraries/Orm`

1 shipped project.

| Project | References | Private references | Shared source | Packages |
| --- | --- | --- | --- | --- |
| `Assimalign.Cohesion.Orm` | — | — | `Assimalign.Cohesion.Orm/References`<br>`Assimalign.Cohesion.Orm/Selectors` | — |

### `libraries/Resilience`

7 shipped projects.

Intra-area references:

```mermaid
flowchart LR
    N0["Resilience"]
    N1["Resilience.CircuitBreaker"]
    N2["Resilience.Fallback"]
    N3["Resilience.Hedging"]
    N4["Resilience.RateLimiting"]
    N5["Resilience.Retry"]
    N6["Resilience.Timeout"]
    N1 --> N0
    N2 --> N0
    N3 --> N0
    N4 --> N0
    N5 --> N0
    N6 --> N0
```

| Project | References | Private references | Shared source | Packages |
| --- | --- | --- | --- | --- |
| `Assimalign.Cohesion.Resilience` | `Assimalign.Cohesion.Core`<br>`Assimalign.Cohesion.ObjectPool` | — | — | — |
| `Assimalign.Cohesion.Resilience.CircuitBreaker` | `Assimalign.Cohesion.Resilience` | — | — | — |
| `Assimalign.Cohesion.Resilience.Fallback` | `Assimalign.Cohesion.Resilience` | — | — | — |
| `Assimalign.Cohesion.Resilience.Hedging` | `Assimalign.Cohesion.Resilience` | — | — | — |
| `Assimalign.Cohesion.Resilience.RateLimiting` | `Assimalign.Cohesion.Resilience` | — | — | `System.Threading.RateLimiting` |
| `Assimalign.Cohesion.Resilience.Retry` | `Assimalign.Cohesion.Resilience` | — | — | — |
| `Assimalign.Cohesion.Resilience.Timeout` | `Assimalign.Cohesion.Resilience` | — | — | — |

### `libraries/Security`

2 shipped projects.

| Project | References | Private references | Shared source | Packages |
| --- | --- | --- | --- | --- |
| `Assimalign.Cohesion.Security` | — | — | — | — |
| `Assimalign.Cohesion.Security.DataProtection` | — | — | — | — |

### `resources/ApiManager`

2 shipped projects.

Intra-area references:

```mermaid
flowchart LR
    N0["ApiManager"]
    N1["ApiManager.Hosting"]
    N1 --> N0
```

| Project | References | Private references | Shared source | Packages |
| --- | --- | --- | --- | --- |
| `Assimalign.Cohesion.ApiManager` | `Assimalign.Cohesion.Core` | — | — | — |
| `Assimalign.Cohesion.ApiManager.Hosting` | `Assimalign.Cohesion.ApiManager`<br>`Assimalign.Cohesion.DependencyInjection`<br>`Assimalign.Cohesion.Hosting` | — | — | — |

### `resources/ConfigurationStore`

3 shipped projects.

Intra-area references:

```mermaid
flowchart LR
    N0["ConfigurationStore"]
    N1["ConfigurationStore.Client"]
    N2["ConfigurationStore.Hosting"]
    N2 --> N0
```

| Project | References | Private references | Shared source | Packages |
| --- | --- | --- | --- | --- |
| `Assimalign.Cohesion.ConfigurationStore` | `Assimalign.Cohesion.Core` | — | — | — |
| `Assimalign.Cohesion.ConfigurationStore.Client` | `Assimalign.Cohesion.Core` | — | — | — |
| `Assimalign.Cohesion.ConfigurationStore.Hosting` | `Assimalign.Cohesion.ConfigurationStore`<br>`Assimalign.Cohesion.DependencyInjection`<br>`Assimalign.Cohesion.Hosting` | `Assimalign.Cohesion.Web.Hosting` | — | — |

### `resources/Database`

47 shipped projects.

_More than twelve projects: the table below is the area's graph (see the node ceiling in `.claude/rules/documentation.md`)._

| Project | References | Private references | Shared source | Packages |
| --- | --- | --- | --- | --- |
| `Assimalign.Cohesion.Database` | `Assimalign.Cohesion.Connections`<br>`Assimalign.Cohesion.Core`<br>`Assimalign.Cohesion.Database.Execution`<br>`Assimalign.Cohesion.Database.Indexing`<br>`Assimalign.Cohesion.Database.Language`<br>`Assimalign.Cohesion.Database.Protocol`<br>`Assimalign.Cohesion.Database.Security`<br>`Assimalign.Cohesion.Database.Storage`<br>`Assimalign.Cohesion.Database.Transactions`<br>`Assimalign.Cohesion.Database.Types`<br>`Assimalign.Cohesion.Database.Types.Spatial`<br>`Assimalign.Cohesion.Database.Types.Text` | `Assimalign.Cohesion.Web` | `Assimalign.Cohesion.Database.Types/DatabaseNames`<br>`Assimalign.Cohesion.Database/EventThrottle` | — |
| `Assimalign.Cohesion.Database.Blob` | `Assimalign.Cohesion.Connections`<br>`Assimalign.Cohesion.Database`<br>`Assimalign.Cohesion.Database.Blob.Protocol`<br>`Assimalign.Cohesion.Database.Protocol`<br>`Assimalign.Cohesion.Database.Storage`<br>`Assimalign.Cohesion.Database.Transactions` | — | `Assimalign.Cohesion.Core/ComponentIntegration`<br>`Assimalign.Cohesion.Database.Protocol/Login`<br>`Assimalign.Cohesion.Database.Security/CallerClaims`<br>`Assimalign.Cohesion.Database.Storage/JournalFormat`<br>`Assimalign.Cohesion.Database.Transactions/RecordDirectory`<br>`Assimalign.Cohesion.Database.Types/DatabaseNames`<br>`Assimalign.Cohesion.Database/Engine`<br>`Assimalign.Cohesion.Database/EventThrottle` | — |
| `Assimalign.Cohesion.Database.Blob.Client` | `Assimalign.Cohesion.Connections`<br>`Assimalign.Cohesion.Database.Blob.Protocol`<br>`Assimalign.Cohesion.Database.Client`<br>`Assimalign.Cohesion.Database.Protocol`<br>`Assimalign.Cohesion.Database.Types` | — | `Assimalign.Cohesion.Database.Client/Diagnostics` | — |
| `Assimalign.Cohesion.Database.Blob.Protocol` | `Assimalign.Cohesion.Database.Protocol` | — | — | — |
| `Assimalign.Cohesion.Database.Cache` | — | — | — | — |
| `Assimalign.Cohesion.Database.Cache.Client` | — | — | — | — |
| `Assimalign.Cohesion.Database.Cache.Language` | — | — | — | — |
| `Assimalign.Cohesion.Database.Cache.Tests` | — | — | — | — |
| `Assimalign.Cohesion.Database.Client` | `Assimalign.Cohesion.Connections`<br>`Assimalign.Cohesion.Database.Protocol`<br>`Assimalign.Cohesion.Database.Types` | — | `Assimalign.Cohesion.Database.Client/Diagnostics`<br>`Assimalign.Cohesion.Database.Protocol/Login`<br>`Assimalign.Cohesion.Database.Types/DatabaseNames` | — |
| `Assimalign.Cohesion.Database.Documents` | `Assimalign.Cohesion.Connections`<br>`Assimalign.Cohesion.Database`<br>`Assimalign.Cohesion.Database.Documents.Language`<br>`Assimalign.Cohesion.Database.Documents.Protocol`<br>`Assimalign.Cohesion.Database.Indexing`<br>`Assimalign.Cohesion.Database.Storage`<br>`Assimalign.Cohesion.Database.Transactions`<br>`Assimalign.Cohesion.Database.Types`<br>`Assimalign.Cohesion.Database.Types.Spatial` | — | `Assimalign.Cohesion.Core/ComponentIntegration`<br>`Assimalign.Cohesion.Database.Execution/Parameters`<br>`Assimalign.Cohesion.Database.Indexing/Build`<br>`Assimalign.Cohesion.Database.Indexing/Maintenance`<br>`Assimalign.Cohesion.Database.Protocol/Login`<br>`Assimalign.Cohesion.Database.Security/CallerClaims`<br>`Assimalign.Cohesion.Database.Storage/JournalFormat`<br>`Assimalign.Cohesion.Database.Transactions/RecordDirectory`<br>`Assimalign.Cohesion.Database.Types/DatabaseNames`<br>`Assimalign.Cohesion.Database.Types/Numbers`<br>`Assimalign.Cohesion.Database/Engine` | — |
| `Assimalign.Cohesion.Database.Documents.Client` | `Assimalign.Cohesion.Connections`<br>`Assimalign.Cohesion.Database.Client`<br>`Assimalign.Cohesion.Database.Documents.Protocol`<br>`Assimalign.Cohesion.Database.Execution`<br>`Assimalign.Cohesion.Database.Protocol`<br>`Assimalign.Cohesion.Database.Types` | — | `Assimalign.Cohesion.Database.Types/Numbers` | — |
| `Assimalign.Cohesion.Database.Documents.Language` | `Assimalign.Cohesion.Database.Language` | — | `Assimalign.Cohesion.Database.Execution/Parameters`<br>`Assimalign.Cohesion.Database.Language/ParseMemory` | — |
| `Assimalign.Cohesion.Database.Documents.Orm` | `Assimalign.Cohesion.Database.Documents.Client`<br>`Assimalign.Cohesion.Orm` | — | `Assimalign.Cohesion.Orm/Context`<br>`Assimalign.Cohesion.Orm/Json`<br>`Assimalign.Cohesion.Orm/Naming`<br>`Assimalign.Cohesion.Orm/Queries`<br>`Assimalign.Cohesion.Orm/References`<br>`Assimalign.Cohesion.Orm/Select`<br>`Assimalign.Cohesion.Orm/Selectors`<br>`Assimalign.Cohesion.Orm/Texts` | — |
| `Assimalign.Cohesion.Database.Documents.Protocol` | `Assimalign.Cohesion.Database.Protocol`<br>`Assimalign.Cohesion.Database.Types` | — | — | — |
| `Assimalign.Cohesion.Database.Embedded` | `Assimalign.Cohesion.Database` | — | — | — |
| `Assimalign.Cohesion.Database.Execution` | `Assimalign.Cohesion.Database.Types` | — | — | — |
| `Assimalign.Cohesion.Database.Graph` | `Assimalign.Cohesion.Connections`<br>`Assimalign.Cohesion.Database`<br>`Assimalign.Cohesion.Database.Graph.Language`<br>`Assimalign.Cohesion.Database.Graph.Protocol`<br>`Assimalign.Cohesion.Database.Indexing`<br>`Assimalign.Cohesion.Database.Storage`<br>`Assimalign.Cohesion.Database.Transactions`<br>`Assimalign.Cohesion.Database.Types`<br>`Assimalign.Cohesion.Database.Types.Spatial`<br>`Assimalign.Cohesion.Database.Types.Text` | — | `Assimalign.Cohesion.Core/ComponentIntegration`<br>`Assimalign.Cohesion.Database.Execution/Parameters`<br>`Assimalign.Cohesion.Database.Graph.Protocol/Encoding`<br>`Assimalign.Cohesion.Database.Indexing/Build`<br>`Assimalign.Cohesion.Database.Indexing/Maintenance`<br>`Assimalign.Cohesion.Database.Protocol/Login`<br>`Assimalign.Cohesion.Database.Security/CallerClaims`<br>`Assimalign.Cohesion.Database.Storage/JournalFormat`<br>`Assimalign.Cohesion.Database.Types/DatabaseNames`<br>`Assimalign.Cohesion.Database.Types/Numbers`<br>`Assimalign.Cohesion.Database/Engine`<br>`Assimalign.Cohesion.Database/EventThrottle` | — |
| `Assimalign.Cohesion.Database.Graph.Client` | `Assimalign.Cohesion.Connections`<br>`Assimalign.Cohesion.Database.Client`<br>`Assimalign.Cohesion.Database.Graph.Protocol`<br>`Assimalign.Cohesion.Database.Protocol`<br>`Assimalign.Cohesion.Database.Types` | — | `Assimalign.Cohesion.Database.Client/Diagnostics` | — |
| `Assimalign.Cohesion.Database.Graph.Language` | `Assimalign.Cohesion.Database.Language` | — | `Assimalign.Cohesion.Database.Execution/Parameters`<br>`Assimalign.Cohesion.Database.Language/ParseMemory` | — |
| `Assimalign.Cohesion.Database.Graph.Orm` | `Assimalign.Cohesion.Database.Graph.Client`<br>`Assimalign.Cohesion.Orm` | — | `Assimalign.Cohesion.Orm/Context`<br>`Assimalign.Cohesion.Orm/Queries`<br>`Assimalign.Cohesion.Orm/Selectors`<br>`Assimalign.Cohesion.Orm/Texts` | — |
| `Assimalign.Cohesion.Database.Graph.Protocol` | `Assimalign.Cohesion.Database.Protocol`<br>`Assimalign.Cohesion.Database.Types` | — | `Assimalign.Cohesion.Database.Graph.Protocol/Encoding` | — |
| `Assimalign.Cohesion.Database.Graph.Schema` | `Assimalign.Cohesion.Database`<br>`Assimalign.Cohesion.Database.Graph.Language`<br>`Assimalign.Cohesion.Database.Types` | — | — | — |
| `Assimalign.Cohesion.Database.Graph.Schema.Migrations` | `Assimalign.Cohesion.Database.Graph`<br>`Assimalign.Cohesion.Database.Graph.Schema` | — | — | — |
| `Assimalign.Cohesion.Database.Hosting` | `Assimalign.Cohesion.Configuration`<br>`Assimalign.Cohesion.Configuration.CommandLine`<br>`Assimalign.Cohesion.Configuration.EnvironmentVariables`<br>`Assimalign.Cohesion.Configuration.Json`<br>`Assimalign.Cohesion.Database`<br>`Assimalign.Cohesion.DependencyInjection`<br>`Assimalign.Cohesion.FileSystem.Physical`<br>`Assimalign.Cohesion.Hosting`<br>`Assimalign.Cohesion.Logging` | `Assimalign.Cohesion.Web.Health`<br>`Assimalign.Cohesion.Web.Hosting` | `Assimalign.Cohesion.Database.Hosting/DatabaseDevelopmentFiles`<br>`Assimalign.Cohesion.Hosting/DevelopmentFiles` | — |
| `Assimalign.Cohesion.Database.Indexing` | `Assimalign.Cohesion.Database.Storage`<br>`Assimalign.Cohesion.Database.Transactions`<br>`Assimalign.Cohesion.Database.Types`<br>`Assimalign.Cohesion.Database.Types.Text` | — | — | — |
| `Assimalign.Cohesion.Database.KeyValuePair` | `Assimalign.Cohesion.Connections`<br>`Assimalign.Cohesion.Database`<br>`Assimalign.Cohesion.Database.Indexing`<br>`Assimalign.Cohesion.Database.KeyValuePair.Protocol`<br>`Assimalign.Cohesion.Database.Storage`<br>`Assimalign.Cohesion.Database.Types` | — | `Assimalign.Cohesion.Core/ComponentIntegration`<br>`Assimalign.Cohesion.Database.Indexing/Build`<br>`Assimalign.Cohesion.Database.Indexing/Maintenance`<br>`Assimalign.Cohesion.Database.Language/ParseMemory`<br>`Assimalign.Cohesion.Database.Protocol/Login`<br>`Assimalign.Cohesion.Database.Security/CallerClaims`<br>`Assimalign.Cohesion.Database.Storage/JournalFormat`<br>`Assimalign.Cohesion.Database.Types/DatabaseNames`<br>`Assimalign.Cohesion.Database/Engine`<br>`Assimalign.Cohesion.Database/EventThrottle` | — |
| `Assimalign.Cohesion.Database.KeyValuePair.Client` | `Assimalign.Cohesion.Connections`<br>`Assimalign.Cohesion.Database.Client`<br>`Assimalign.Cohesion.Database.KeyValuePair.Protocol`<br>`Assimalign.Cohesion.Database.Protocol`<br>`Assimalign.Cohesion.Database.Types` | — | `Assimalign.Cohesion.Database.Client/Diagnostics` | — |
| `Assimalign.Cohesion.Database.KeyValuePair.Orm` | `Assimalign.Cohesion.Database.KeyValuePair.Client`<br>`Assimalign.Cohesion.Orm` | — | `Assimalign.Cohesion.Orm/Context`<br>`Assimalign.Cohesion.Orm/Json`<br>`Assimalign.Cohesion.Orm/Naming`<br>`Assimalign.Cohesion.Orm/References`<br>`Assimalign.Cohesion.Orm/Texts` | — |
| `Assimalign.Cohesion.Database.KeyValuePair.Protocol` | `Assimalign.Cohesion.Database.Protocol` | — | — | — |
| `Assimalign.Cohesion.Database.Language` | `Assimalign.Cohesion.Database.Types` | — | — | — |
| `Assimalign.Cohesion.Database.Memory` | — | — | — | — |
| `Assimalign.Cohesion.Database.Protocol` | — | — | — | — |
| `Assimalign.Cohesion.Database.Security` | — | — | `Assimalign.Cohesion.Database.Security/CallerClaims` | — |
| `Assimalign.Cohesion.Database.Sql` | `Assimalign.Cohesion.Connections`<br>`Assimalign.Cohesion.Database`<br>`Assimalign.Cohesion.Database.Indexing`<br>`Assimalign.Cohesion.Database.Sql.Language`<br>`Assimalign.Cohesion.Database.Sql.Protocol`<br>`Assimalign.Cohesion.Database.Storage`<br>`Assimalign.Cohesion.Database.Types` | — | `Assimalign.Cohesion.Core/ComponentIntegration`<br>`Assimalign.Cohesion.Database.Execution/Parameters`<br>`Assimalign.Cohesion.Database.Indexing/Build`<br>`Assimalign.Cohesion.Database.Indexing/Maintenance`<br>`Assimalign.Cohesion.Database.Protocol/Login`<br>`Assimalign.Cohesion.Database.Security/CallerClaims`<br>`Assimalign.Cohesion.Database.Sql.Language/Scripts`<br>`Assimalign.Cohesion.Database.Sql.Language/Types`<br>`Assimalign.Cohesion.Database.Storage/JournalFormat`<br>`Assimalign.Cohesion.Database.Types/Arrays`<br>`Assimalign.Cohesion.Database.Types/Collation`<br>`Assimalign.Cohesion.Database.Types/DatabaseNames`<br>`Assimalign.Cohesion.Database.Types/Numbers`<br>`Assimalign.Cohesion.Database/Engine`<br>`Assimalign.Cohesion.Database/EventThrottle` | — |
| `Assimalign.Cohesion.Database.Sql.Client` | `Assimalign.Cohesion.Connections`<br>`Assimalign.Cohesion.Database.Client`<br>`Assimalign.Cohesion.Database.Protocol`<br>`Assimalign.Cohesion.Database.Sql.Protocol`<br>`Assimalign.Cohesion.Database.Types` | — | `Assimalign.Cohesion.Database.Client/Diagnostics` | — |
| `Assimalign.Cohesion.Database.Sql.Language` | `Assimalign.Cohesion.Database.Language`<br>`Assimalign.Cohesion.Database.Types` | — | `Assimalign.Cohesion.Database.Execution/Parameters`<br>`Assimalign.Cohesion.Database.Language/ParseMemory`<br>`Assimalign.Cohesion.Database.Sql.Language/Types` | — |
| `Assimalign.Cohesion.Database.Sql.Orm` | `Assimalign.Cohesion.Database.Sql.Client`<br>`Assimalign.Cohesion.Orm` | — | `Assimalign.Cohesion.Orm/Context`<br>`Assimalign.Cohesion.Orm/Queries`<br>`Assimalign.Cohesion.Orm/References`<br>`Assimalign.Cohesion.Orm/Select`<br>`Assimalign.Cohesion.Orm/Selectors` | — |
| `Assimalign.Cohesion.Database.Sql.Protocol` | `Assimalign.Cohesion.Database.Protocol` | — | — | — |
| `Assimalign.Cohesion.Database.Sql.Schema` | `Assimalign.Cohesion.Database`<br>`Assimalign.Cohesion.Database.Sql.Language`<br>`Assimalign.Cohesion.Database.Types` | — | `Assimalign.Cohesion.Database.Sql.Language/Types`<br>`Assimalign.Cohesion.Database.Sql.Schema/Defaults`<br>`Assimalign.Cohesion.Database.Sql.Schema/MigrationLowering`<br>`Assimalign.Cohesion.Database.Types/DatabaseNames` | — |
| `Assimalign.Cohesion.Database.Sql.Schema.Migrations` | `Assimalign.Cohesion.Database.Sql`<br>`Assimalign.Cohesion.Database.Sql.Schema` | — | `Assimalign.Cohesion.Database.Sql.Language/Scripts` | — |
| `Assimalign.Cohesion.Database.Storage` | `Assimalign.Cohesion.FileSystem`<br>`Assimalign.Cohesion.FileSystem.Physical` | — | `Assimalign.Cohesion.Database.Storage/JournalFormat` | — |
| `Assimalign.Cohesion.Database.Tcp` | `Assimalign.Cohesion.Connections.Security`<br>`Assimalign.Cohesion.Connections.Tcp`<br>`Assimalign.Cohesion.Database` | — | — | — |
| `Assimalign.Cohesion.Database.Testing` | `Assimalign.Cohesion.Core`<br>`Assimalign.Cohesion.Database.Hosting`<br>`Assimalign.Cohesion.Hosting`<br>`Assimalign.Cohesion.IdentityModel.Token.JsonWebToken` | — | — | — |
| `Assimalign.Cohesion.Database.Transactions` | `Assimalign.Cohesion.Database.Storage` | — | — | — |
| `Assimalign.Cohesion.Database.Types` | — | — | `Assimalign.Cohesion.Database.Types/Arrays`<br>`Assimalign.Cohesion.Database.Types/Collation` | — |
| `Assimalign.Cohesion.Database.Types.Spatial` | `Assimalign.Cohesion.Database.Types` | — | — | — |
| `Assimalign.Cohesion.Database.Types.Text` | `Assimalign.Cohesion.Database.Types` | — | — | — |

### `resources/EmailHub`

2 shipped projects.

Intra-area references:

```mermaid
flowchart LR
    N0["EmailHub"]
    N1["EmailHub.Hosting"]
    N1 --> N0
```

| Project | References | Private references | Shared source | Packages |
| --- | --- | --- | --- | --- |
| `Assimalign.Cohesion.EmailHub` | `Assimalign.Cohesion.Core` | — | — | — |
| `Assimalign.Cohesion.EmailHub.Hosting` | `Assimalign.Cohesion.DependencyInjection`<br>`Assimalign.Cohesion.EmailHub`<br>`Assimalign.Cohesion.Hosting` | — | — | — |

### `resources/EventHub`

2 shipped projects.

Intra-area references:

```mermaid
flowchart LR
    N0["EventHub"]
    N1["EventHub.Hosting"]
    N1 --> N0
```

| Project | References | Private references | Shared source | Packages |
| --- | --- | --- | --- | --- |
| `Assimalign.Cohesion.EventHub` | `Assimalign.Cohesion.Connections` | — | — | — |
| `Assimalign.Cohesion.EventHub.Hosting` | `Assimalign.Cohesion.DependencyInjection`<br>`Assimalign.Cohesion.EventHub`<br>`Assimalign.Cohesion.Hosting` | — | — | — |

### `resources/IdentityHub`

4 shipped projects.

Intra-area references:

```mermaid
flowchart LR
    N0["IdentityHub"]
    N1["IdentityHub.Client"]
    N2["IdentityHub.Hosting"]
    N3["IdentityHub.Models"]
    N0 --> N3
    N1 --> N3
    N2 --> N0
```

| Project | References | Private references | Shared source | Packages |
| --- | --- | --- | --- | --- |
| `Assimalign.Cohesion.IdentityHub` | `Assimalign.Cohesion.Core`<br>`Assimalign.Cohesion.IdentityHub.Models`<br>`Assimalign.Cohesion.IdentityModel` | — | — | — |
| `Assimalign.Cohesion.IdentityHub.Client` | `Assimalign.Cohesion.Core`<br>`Assimalign.Cohesion.IdentityHub.Models`<br>`Assimalign.Cohesion.IdentityModel` | — | — | — |
| `Assimalign.Cohesion.IdentityHub.Hosting` | `Assimalign.Cohesion.DependencyInjection`<br>`Assimalign.Cohesion.Hosting`<br>`Assimalign.Cohesion.IdentityHub` | `Assimalign.Cohesion.Connections`<br>`Assimalign.Cohesion.Connections.Security`<br>`Assimalign.Cohesion.Connections.Tcp`<br>`Assimalign.Cohesion.Http`<br>`Assimalign.Cohesion.Http.Connections`<br>`Assimalign.Cohesion.Http.Forms`<br>`Assimalign.Cohesion.IdentityModel`<br>`Assimalign.Cohesion.IdentityModel.Token`<br>`Assimalign.Cohesion.IdentityModel.Token.JsonWebToken`<br>`Assimalign.Cohesion.Web`<br>`Assimalign.Cohesion.Web.Hosting`<br>`Assimalign.Cohesion.Web.SecurityHeaders` | — | — |
| `Assimalign.Cohesion.IdentityHub.Models` | `Assimalign.Cohesion.Core`<br>`Assimalign.Cohesion.IdentityModel` | — | — | — |

### `resources/IoTHub`

2 shipped projects.

Intra-area references:

```mermaid
flowchart LR
    N0["IoTHub"]
    N1["IoTHub.Hosting"]
    N1 --> N0
```

| Project | References | Private references | Shared source | Packages |
| --- | --- | --- | --- | --- |
| `Assimalign.Cohesion.IoTHub` | `Assimalign.Cohesion.Connections` | — | — | — |
| `Assimalign.Cohesion.IoTHub.Hosting` | `Assimalign.Cohesion.DependencyInjection`<br>`Assimalign.Cohesion.Hosting`<br>`Assimalign.Cohesion.IoTHub` | — | — | — |

### `resources/LoadBalancer`

2 shipped projects.

Intra-area references:

```mermaid
flowchart LR
    N0["LoadBalancer"]
    N1["LoadBalancer.Hosting"]
    N1 --> N0
```

| Project | References | Private references | Shared source | Packages |
| --- | --- | --- | --- | --- |
| `Assimalign.Cohesion.LoadBalancer` | `Assimalign.Cohesion.Http` | — | — | — |
| `Assimalign.Cohesion.LoadBalancer.Hosting` | `Assimalign.Cohesion.DependencyInjection`<br>`Assimalign.Cohesion.Hosting`<br>`Assimalign.Cohesion.LoadBalancer` | — | — | — |

### `resources/LogSpace`

3 shipped projects.

Intra-area references:

```mermaid
flowchart LR
    N0["LogSpace"]
    N1["LogSpace.Hosting"]
    N2["LogSpace.Telemetry"]
    N1 --> N0
```

| Project | References | Private references | Shared source | Packages |
| --- | --- | --- | --- | --- |
| `Assimalign.Cohesion.LogSpace` | `Assimalign.Cohesion.Core` | — | — | — |
| `Assimalign.Cohesion.LogSpace.Hosting` | `Assimalign.Cohesion.DependencyInjection`<br>`Assimalign.Cohesion.Hosting`<br>`Assimalign.Cohesion.LogSpace` | `Assimalign.Cohesion.Connections`<br>`Assimalign.Cohesion.Connections.Security`<br>`Assimalign.Cohesion.Connections.Tcp`<br>`Assimalign.Cohesion.Http`<br>`Assimalign.Cohesion.Http.Connections`<br>`Assimalign.Cohesion.Http.RequestLimits`<br>`Assimalign.Cohesion.Web`<br>`Assimalign.Cohesion.Web.Hosting` | — | — |
| `Assimalign.Cohesion.LogSpace.Telemetry` | — | — | — | — |

### `resources/MediaHub`

2 shipped projects.

Intra-area references:

```mermaid
flowchart LR
    N0["MediaHub"]
    N1["MediaHub.Hosting"]
    N1 --> N0
```

| Project | References | Private references | Shared source | Packages |
| --- | --- | --- | --- | --- |
| `Assimalign.Cohesion.MediaHub` | `Assimalign.Cohesion.Core` | — | — | — |
| `Assimalign.Cohesion.MediaHub.Hosting` | `Assimalign.Cohesion.DependencyInjection`<br>`Assimalign.Cohesion.Hosting`<br>`Assimalign.Cohesion.MediaHub` | — | — | — |

### `resources/MessageHub`

3 shipped projects.

Intra-area references:

```mermaid
flowchart LR
    N0["MessageHub"]
    N1["MessageHub.Client"]
    N2["MessageHub.Hosting"]
    N2 --> N0
```

| Project | References | Private references | Shared source | Packages |
| --- | --- | --- | --- | --- |
| `Assimalign.Cohesion.MessageHub` | `Assimalign.Cohesion.Core` | — | — | — |
| `Assimalign.Cohesion.MessageHub.Client` | — | — | — | — |
| `Assimalign.Cohesion.MessageHub.Hosting` | `Assimalign.Cohesion.DependencyInjection`<br>`Assimalign.Cohesion.Hosting`<br>`Assimalign.Cohesion.MessageHub` | — | — | — |

### `resources/NatGateway`

2 shipped projects.

Intra-area references:

```mermaid
flowchart LR
    N0["NatGateway"]
    N1["NatGateway.Hosting"]
    N1 --> N0
```

| Project | References | Private references | Shared source | Packages |
| --- | --- | --- | --- | --- |
| `Assimalign.Cohesion.NatGateway` | `Assimalign.Cohesion.Core` | — | — | — |
| `Assimalign.Cohesion.NatGateway.Hosting` | `Assimalign.Cohesion.DependencyInjection`<br>`Assimalign.Cohesion.Hosting`<br>`Assimalign.Cohesion.NatGateway` | — | — | — |

### `resources/NotificationHub`

3 shipped projects.

Intra-area references:

```mermaid
flowchart LR
    N0["NotificationHub"]
    N1["NotificationHub.Client"]
    N2["NotificationHub.Hosting"]
    N2 --> N0
```

| Project | References | Private references | Shared source | Packages |
| --- | --- | --- | --- | --- |
| `Assimalign.Cohesion.NotificationHub` | `Assimalign.Cohesion.Core` | — | — | — |
| `Assimalign.Cohesion.NotificationHub.Client` | — | — | — | — |
| `Assimalign.Cohesion.NotificationHub.Hosting` | `Assimalign.Cohesion.DependencyInjection`<br>`Assimalign.Cohesion.Hosting`<br>`Assimalign.Cohesion.NotificationHub` | — | — | — |

### `resources/Rezolvr`

2 shipped projects.

Intra-area references:

```mermaid
flowchart LR
    N0["Rezolvr"]
    N1["Rezolvr.Hosting"]
    N1 --> N0
```

| Project | References | Private references | Shared source | Packages |
| --- | --- | --- | --- | --- |
| `Assimalign.Cohesion.Rezolvr` | `Assimalign.Cohesion.Core` | — | — | — |
| `Assimalign.Cohesion.Rezolvr.Hosting` | `Assimalign.Cohesion.DependencyInjection`<br>`Assimalign.Cohesion.Hosting`<br>`Assimalign.Cohesion.Rezolvr` | — | — | — |

### `resources/Scheduler`

4 shipped projects.

Intra-area references:

```mermaid
flowchart LR
    N0["Scheduler"]
    N1["Scheduler.Cron"]
    N2["Scheduler.Hosting"]
    N3["Scheduler.Timer"]
    N1 --> N0
    N2 --> N0
    N3 --> N0
```

| Project | References | Private references | Shared source | Packages |
| --- | --- | --- | --- | --- |
| `Assimalign.Cohesion.Scheduler` | `Assimalign.Cohesion.Core` | — | — | — |
| `Assimalign.Cohesion.Scheduler.Cron` | `Assimalign.Cohesion.Scheduler` | — | — | — |
| `Assimalign.Cohesion.Scheduler.Hosting` | `Assimalign.Cohesion.DependencyInjection`<br>`Assimalign.Cohesion.Hosting`<br>`Assimalign.Cohesion.Scheduler` | — | — | — |
| `Assimalign.Cohesion.Scheduler.Timer` | `Assimalign.Cohesion.Scheduler` | — | — | — |

### `resources/SecretStore`

3 shipped projects.

Intra-area references:

```mermaid
flowchart LR
    N0["SecretStore"]
    N1["SecretStore.Client"]
    N2["SecretStore.Hosting"]
    N2 --> N0
    N2 --> N1
```

| Project | References | Private references | Shared source | Packages |
| --- | --- | --- | --- | --- |
| `Assimalign.Cohesion.SecretStore` | `Assimalign.Cohesion.Core` | — | — | — |
| `Assimalign.Cohesion.SecretStore.Client` | `Assimalign.Cohesion.Core` | — | `Assimalign.Cohesion.SecretStore.Client/Certificates` | — |
| `Assimalign.Cohesion.SecretStore.Hosting` | `Assimalign.Cohesion.DependencyInjection`<br>`Assimalign.Cohesion.Hosting`<br>`Assimalign.Cohesion.SecretStore` | `Assimalign.Cohesion.Connections`<br>`Assimalign.Cohesion.Connections.Security`<br>`Assimalign.Cohesion.Connections.Tcp`<br>`Assimalign.Cohesion.Http`<br>`Assimalign.Cohesion.Http.Connections`<br>`Assimalign.Cohesion.Security.DataProtection`<br>`Assimalign.Cohesion.Web`<br>`Assimalign.Cohesion.Web.Hosting` | `Assimalign.Cohesion.SecretStore.Client/Certificates` | — |

### `resources/VpnGateway`

2 shipped projects.

Intra-area references:

```mermaid
flowchart LR
    N0["VpnGateway"]
    N1["VpnGateway.Hosting"]
    N1 --> N0
```

| Project | References | Private references | Shared source | Packages |
| --- | --- | --- | --- | --- |
| `Assimalign.Cohesion.VpnGateway` | `Assimalign.Cohesion.Core` | — | — | — |
| `Assimalign.Cohesion.VpnGateway.Hosting` | `Assimalign.Cohesion.DependencyInjection`<br>`Assimalign.Cohesion.Hosting`<br>`Assimalign.Cohesion.VpnGateway` | — | — | — |

### `resources/Web`

36 shipped projects.

_More than twelve projects: the table below is the area's graph (see the node ceiling in `.claude/rules/documentation.md`)._

| Project | References | Private references | Shared source | Packages |
| --- | --- | --- | --- | --- |
| `Assimalign.Cohesion.Web` | `Assimalign.Cohesion.Http` | — | — | — |
| `Assimalign.Cohesion.Web.Antiforgery` | `Assimalign.Cohesion.Http`<br>`Assimalign.Cohesion.Http.Antiforgery`<br>`Assimalign.Cohesion.Http.Forms`<br>`Assimalign.Cohesion.Http.Streaming`<br>`Assimalign.Cohesion.Security.DataProtection`<br>`Assimalign.Cohesion.Web`<br>`Assimalign.Cohesion.Web.ProblemDetails`<br>`Assimalign.Cohesion.Web.Routing`<br>`Assimalign.Cohesion.Web.Server` | — | `Assimalign.Cohesion.Core/ComponentIntegration` | — |
| `Assimalign.Cohesion.Web.Api` | `Assimalign.Cohesion.Web`<br>`Assimalign.Cohesion.Web.ProblemDetails`<br>`Assimalign.Cohesion.Web.Routing` | — | — | — |
| `Assimalign.Cohesion.Web.Authentication` | `Assimalign.Cohesion.Http`<br>`Assimalign.Cohesion.Security.DataProtection`<br>`Assimalign.Cohesion.Web` | — | `Assimalign.Cohesion.Core/ComponentIntegration` | — |
| `Assimalign.Cohesion.Web.Authentication.Bearer` | `Assimalign.Cohesion.Http`<br>`Assimalign.Cohesion.IdentityModel.Token.JsonWebToken`<br>`Assimalign.Cohesion.Web.Authentication`<br>`Assimalign.Cohesion.Web.Server` | — | — | — |
| `Assimalign.Cohesion.Web.Authentication.Certificate` | `Assimalign.Cohesion.Http.Tls`<br>`Assimalign.Cohesion.Web.Authentication`<br>`Assimalign.Cohesion.Web.Server` | — | — | — |
| `Assimalign.Cohesion.Web.Authentication.Cookie` | `Assimalign.Cohesion.Http`<br>`Assimalign.Cohesion.Http.Cookies`<br>`Assimalign.Cohesion.Http.Forwarded`<br>`Assimalign.Cohesion.Security.DataProtection`<br>`Assimalign.Cohesion.Web.Authentication`<br>`Assimalign.Cohesion.Web.Routing`<br>`Assimalign.Cohesion.Web.Server` | — | — | — |
| `Assimalign.Cohesion.Web.Authorization` | `Assimalign.Cohesion.Http`<br>`Assimalign.Cohesion.Web`<br>`Assimalign.Cohesion.Web.Authentication`<br>`Assimalign.Cohesion.Web.Routing`<br>`Assimalign.Cohesion.Web.Server` | — | `Assimalign.Cohesion.Core/ComponentIntegration` | — |
| `Assimalign.Cohesion.Web.Caching` | `Assimalign.Cohesion.Caching`<br>`Assimalign.Cohesion.Caching.InMemory`<br>`Assimalign.Cohesion.Http`<br>`Assimalign.Cohesion.Http.Forwarded`<br>`Assimalign.Cohesion.Http.Streaming`<br>`Assimalign.Cohesion.Web`<br>`Assimalign.Cohesion.Web.Routing`<br>`Assimalign.Cohesion.Web.Server` | — | `Assimalign.Cohesion.Core/ComponentIntegration` | — |
| `Assimalign.Cohesion.Web.Compression` | `Assimalign.Cohesion.Http`<br>`Assimalign.Cohesion.Http.Forwarded`<br>`Assimalign.Cohesion.Http.Streaming`<br>`Assimalign.Cohesion.Web`<br>`Assimalign.Cohesion.Web.Server` | — | `Assimalign.Cohesion.Core/ComponentIntegration` | — |
| `Assimalign.Cohesion.Web.CookiePolicy` | `Assimalign.Cohesion.Http`<br>`Assimalign.Cohesion.Http.Cookies`<br>`Assimalign.Cohesion.Http.Forwarded`<br>`Assimalign.Cohesion.Web` | — | `Assimalign.Cohesion.Core/ComponentIntegration` | — |
| `Assimalign.Cohesion.Web.Cors` | `Assimalign.Cohesion.Http`<br>`Assimalign.Cohesion.Web`<br>`Assimalign.Cohesion.Web.Routing`<br>`Assimalign.Cohesion.Web.Server` | — | `Assimalign.Cohesion.Core/ComponentIntegration` | — |
| `Assimalign.Cohesion.Web.Diagnostics` | `Assimalign.Cohesion.Http.Forwarded`<br>`Assimalign.Cohesion.Http.Streaming`<br>`Assimalign.Cohesion.Logging`<br>`Assimalign.Cohesion.Web`<br>`Assimalign.Cohesion.Web.Routing`<br>`Assimalign.Cohesion.Web.Server` | — | `Assimalign.Cohesion.Core/ComponentIntegration` | — |
| `Assimalign.Cohesion.Web.ErrorHandling` | `Assimalign.Cohesion.Http`<br>`Assimalign.Cohesion.Http.Streaming`<br>`Assimalign.Cohesion.Web`<br>`Assimalign.Cohesion.Web.ProblemDetails`<br>`Assimalign.Cohesion.Web.Server` | — | `Assimalign.Cohesion.Core/ComponentIntegration` | — |
| `Assimalign.Cohesion.Web.Forms` | `Assimalign.Cohesion.Http.Forms`<br>`Assimalign.Cohesion.Http.Streaming`<br>`Assimalign.Cohesion.Web`<br>`Assimalign.Cohesion.Web.ProblemDetails`<br>`Assimalign.Cohesion.Web.Server` | — | — | — |
| `Assimalign.Cohesion.Web.ForwardedHeaders` | `Assimalign.Cohesion.Http.Forwarded`<br>`Assimalign.Cohesion.Web`<br>`Assimalign.Cohesion.Web.Server` | — | `Assimalign.Cohesion.Core/ComponentIntegration` | — |
| `Assimalign.Cohesion.Web.Health` | `Assimalign.Cohesion.Web` | — | — | — |
| `Assimalign.Cohesion.Web.HostFiltering` | `Assimalign.Cohesion.Http`<br>`Assimalign.Cohesion.Http.Forwarded`<br>`Assimalign.Cohesion.Web`<br>`Assimalign.Cohesion.Web.Server` | — | `Assimalign.Cohesion.Core/ComponentIntegration` | — |
| `Assimalign.Cohesion.Web.Hosting` | `Assimalign.Cohesion.Configuration`<br>`Assimalign.Cohesion.Configuration.CommandLine`<br>`Assimalign.Cohesion.Configuration.EnvironmentVariables`<br>`Assimalign.Cohesion.Configuration.Json`<br>`Assimalign.Cohesion.Connections`<br>`Assimalign.Cohesion.Connections.Quic`<br>`Assimalign.Cohesion.Connections.Security`<br>`Assimalign.Cohesion.Connections.Tcp`<br>`Assimalign.Cohesion.DependencyInjection`<br>`Assimalign.Cohesion.FileSystem`<br>`Assimalign.Cohesion.FileSystem.Physical`<br>`Assimalign.Cohesion.Hosting`<br>`Assimalign.Cohesion.Http.Connections`<br>`Assimalign.Cohesion.Http.ExtendedConnect`<br>`Assimalign.Cohesion.Http.ProtocolUpgrade`<br>`Assimalign.Cohesion.Http.RequestLimits`<br>`Assimalign.Cohesion.Logging`<br>`Assimalign.Cohesion.Logging.Console`<br>`Assimalign.Cohesion.Logging.EventSource`<br>`Assimalign.Cohesion.Web`<br>`Assimalign.Cohesion.Web.Routing`<br>`Assimalign.Cohesion.Web.Server` | — | `Assimalign.Cohesion.Hosting/DevelopmentFiles`<br>`Assimalign.Cohesion.Web.Hosting/WebDevelopmentFiles` | — |
| `Assimalign.Cohesion.Web.HttpsPolicy` | `Assimalign.Cohesion.Http`<br>`Assimalign.Cohesion.Http.Forwarded`<br>`Assimalign.Cohesion.Web` | — | `Assimalign.Cohesion.Core/ComponentIntegration` | — |
| `Assimalign.Cohesion.Web.OpenApi` | `Assimalign.Cohesion.Http`<br>`Assimalign.Cohesion.Http.Forms`<br>`Assimalign.Cohesion.OpenApi`<br>`Assimalign.Cohesion.OpenApi.Attributes`<br>`Assimalign.Cohesion.OpenApi.Integration`<br>`Assimalign.Cohesion.Web`<br>`Assimalign.Cohesion.Web.Api`<br>`Assimalign.Cohesion.Web.Authentication`<br>`Assimalign.Cohesion.Web.Authorization`<br>`Assimalign.Cohesion.Web.ProblemDetails`<br>`Assimalign.Cohesion.Web.Routing`<br>`Assimalign.Cohesion.Web.Serialization` | — | `Assimalign.Cohesion.Core/ComponentIntegration` | — |
| `Assimalign.Cohesion.Web.ProblemDetails` | `Assimalign.Cohesion.Http` | — | — | — |
| `Assimalign.Cohesion.Web.Proxy` | `Assimalign.Cohesion.Http`<br>`Assimalign.Cohesion.Http.ExtendedConnect`<br>`Assimalign.Cohesion.Http.Forwarded`<br>`Assimalign.Cohesion.Http.Proxy`<br>`Assimalign.Cohesion.Web`<br>`Assimalign.Cohesion.Web.Server` | — | `Assimalign.Cohesion.Core/ComponentIntegration` | — |
| `Assimalign.Cohesion.Web.Query` | `Assimalign.Cohesion.Web` | — | `Assimalign.Cohesion.Core/ComponentIntegration` | — |
| `Assimalign.Cohesion.Web.RateLimiting` | `Assimalign.Cohesion.Http`<br>`Assimalign.Cohesion.Http.Forwarded`<br>`Assimalign.Cohesion.Http.Streaming`<br>`Assimalign.Cohesion.Web`<br>`Assimalign.Cohesion.Web.Routing`<br>`Assimalign.Cohesion.Web.Server` | — | `Assimalign.Cohesion.Core/ComponentIntegration` | `System.Threading.RateLimiting` |
| `Assimalign.Cohesion.Web.RequestTimeouts` | `Assimalign.Cohesion.Http.Streaming`<br>`Assimalign.Cohesion.Web`<br>`Assimalign.Cohesion.Web.ProblemDetails`<br>`Assimalign.Cohesion.Web.Routing`<br>`Assimalign.Cohesion.Web.Server` | — | `Assimalign.Cohesion.Core/ComponentIntegration` | — |
| `Assimalign.Cohesion.Web.Rewrite` | `Assimalign.Cohesion.Http`<br>`Assimalign.Cohesion.Http.Forwarded`<br>`Assimalign.Cohesion.Web`<br>`Assimalign.Cohesion.Web.Routing` | — | `Assimalign.Cohesion.Core/ComponentIntegration` | — |
| `Assimalign.Cohesion.Web.Routing` | `Assimalign.Cohesion.Http.Forwarded`<br>`Assimalign.Cohesion.Web` | — | `Assimalign.Cohesion.Core/ComponentIntegration` | — |
| `Assimalign.Cohesion.Web.SecurityHeaders` | `Assimalign.Cohesion.Http`<br>`Assimalign.Cohesion.Web`<br>`Assimalign.Cohesion.Web.Routing`<br>`Assimalign.Cohesion.Web.Server` | — | `Assimalign.Cohesion.Core/ComponentIntegration` | — |
| `Assimalign.Cohesion.Web.Serialization` | `Assimalign.Cohesion.Http`<br>`Assimalign.Cohesion.Web` | — | `Assimalign.Cohesion.Core/ComponentIntegration` | — |
| `Assimalign.Cohesion.Web.Server` | `Assimalign.Cohesion.Connections`<br>`Assimalign.Cohesion.Http`<br>`Assimalign.Cohesion.Http.Connections`<br>`Assimalign.Cohesion.Web`<br>`Assimalign.Cohesion.Web.Routing` | — | — | — |
| `Assimalign.Cohesion.Web.Sessions` | `Assimalign.Cohesion.Http`<br>`Assimalign.Cohesion.Http.Cookies`<br>`Assimalign.Cohesion.Http.Forwarded`<br>`Assimalign.Cohesion.Http.Sessions`<br>`Assimalign.Cohesion.Http.Streaming`<br>`Assimalign.Cohesion.Web`<br>`Assimalign.Cohesion.Web.Server` | — | `Assimalign.Cohesion.Core/ComponentIntegration` | — |
| `Assimalign.Cohesion.Web.StaticFiles` | `Assimalign.Cohesion.FileSystem`<br>`Assimalign.Cohesion.FileSystem.Physical`<br>`Assimalign.Cohesion.Http`<br>`Assimalign.Cohesion.Web`<br>`Assimalign.Cohesion.Web.Routing`<br>`Assimalign.Cohesion.Web.Server` | — | `Assimalign.Cohesion.Core/ComponentIntegration` | — |
| `Assimalign.Cohesion.Web.Testing` | `Assimalign.Cohesion.Connections`<br>`Assimalign.Cohesion.Connections.InMemory`<br>`Assimalign.Cohesion.DependencyInjection`<br>`Assimalign.Cohesion.Hosting`<br>`Assimalign.Cohesion.Http.Connections`<br>`Assimalign.Cohesion.Web`<br>`Assimalign.Cohesion.Web.Hosting` | — | — | — |
| `Assimalign.Cohesion.Web.Validation` | `Assimalign.Cohesion.Http`<br>`Assimalign.Cohesion.ObjectValidation`<br>`Assimalign.Cohesion.Web`<br>`Assimalign.Cohesion.Web.ProblemDetails`<br>`Assimalign.Cohesion.Web.Routing`<br>`Assimalign.Cohesion.Web.Serialization` | — | `Assimalign.Cohesion.Core/ComponentIntegration` | — |
| `Assimalign.Cohesion.Web.WebSockets` | `Assimalign.Cohesion.Http`<br>`Assimalign.Cohesion.Http.Forwarded`<br>`Assimalign.Cohesion.Http.WebSockets`<br>`Assimalign.Cohesion.Web`<br>`Assimalign.Cohesion.Web.Routing`<br>`Assimalign.Cohesion.Web.Server` | — | `Assimalign.Cohesion.Core/ComponentIntegration` | — |

## Most-referenced assemblies

Fan-in across every indexed project, harnesses included. A high count is a change-blast-radius
warning, not a problem in itself: these are the assemblies whose contracts cost the most to move.

| Assembly | Referenced by | Top referrers |
| --- | --- | --- |
| `Assimalign.Cohesion.Http` | 91 | Assimalign.Cohesion.ConfigurationStore.Hosting.Tests, Assimalign.Cohesion.Connections.NamedPipes.Tests, Assimalign.Cohesion.Connections.Tcp.Tests, Assimalign.Cohesion.Database.Hosting.Tests, … |
| `Assimalign.Cohesion.Core` | 88 | Assimalign.Cohesion.Amqp, Assimalign.Cohesion.Amqp.Connections, Assimalign.Cohesion.ApiManager, Assimalign.Cohesion.Caching, … |
| `Assimalign.Cohesion.Web` | 64 | Assimalign.Cohesion.ConfigurationStore.Hosting.Tests, Assimalign.Cohesion.Database, Assimalign.Cohesion.Database.Hosting.Tests, Assimalign.Cohesion.IdentityHub.Hosting, … |
| `Assimalign.Cohesion.Connections` | 46 | Assimalign.Cohesion.Amqp, Assimalign.Cohesion.Amqp.Connections, Assimalign.Cohesion.Amqp.Connections.Tests, Assimalign.Cohesion.Connections.InMemory, … |
| `Assimalign.Cohesion.Connections.InMemory` | 41 | Assimalign.Cohesion.Amqp.Connections.Tests, Assimalign.Cohesion.Amqp.Tests, Assimalign.Cohesion.Connections.InMemory.Tests, Assimalign.Cohesion.Connections.Security.Tests, … |
| `Assimalign.Cohesion.Web.Routing` | 39 | Assimalign.Cohesion.Fabric.ResourceManager.Hosting, Assimalign.Cohesion.Ide.Web.WebFixture, Assimalign.Cohesion.IntegrationCheck, Assimalign.Cohesion.SourceGeneration.Web.Tests, … |
| `Assimalign.Cohesion.Connections.Tcp` | 37 | Assimalign.Cohesion.Amqp.Connections.AotSample, Assimalign.Cohesion.Amqp.Connections.Tests, Assimalign.Cohesion.Connections.Tcp.Tests, Assimalign.Cohesion.Database.Blob.Client.Tests, … |
| `Assimalign.Cohesion.Web.Hosting` | 34 | Assimalign.Cohesion.ConfigurationStore.Hosting, Assimalign.Cohesion.Database.Hosting, Assimalign.Cohesion.Fabric.InProcess.WebFixture, Assimalign.Cohesion.Fabric.ResourceManager.Hosting, … |
| `Assimalign.Cohesion.Hosting` | 30 | Assimalign.Cohesion.ApiManager.Hosting, Assimalign.Cohesion.ConfigurationStore.Hosting, Assimalign.Cohesion.Database.Hosting, Assimalign.Cohesion.Database.Testing, … |
| `Assimalign.Cohesion.Http.Streaming` | 26 | Assimalign.Cohesion.Http.Connections.Tests, Assimalign.Cohesion.Http.Proxy, Assimalign.Cohesion.Http.ServerSentEvents, Assimalign.Cohesion.Http.ServerSentEvents.Examples.Sse, … |
| `Assimalign.Cohesion.Web.Testing` | 26 | Assimalign.Cohesion.Web.Antiforgery.Tests, Assimalign.Cohesion.Web.Api.Tests, Assimalign.Cohesion.Web.Authentication.Bearer.Tests, Assimalign.Cohesion.Web.Authentication.Cookie.Tests, … |
| `Assimalign.Cohesion.Database.Types` | 25 | Assimalign.Cohesion.Database, Assimalign.Cohesion.Database.Blob, Assimalign.Cohesion.Database.Blob.Client, Assimalign.Cohesion.Database.Client, … |
| `Assimalign.Cohesion.DependencyInjection` | 24 | Assimalign.Cohesion.ApiManager.Hosting, Assimalign.Cohesion.ConfigurationStore.Hosting, Assimalign.Cohesion.Database.Hosting, Assimalign.Cohesion.DependencyInjection.Tests, … |
| `Assimalign.Cohesion.Http.Forwarded` | 22 | Assimalign.Cohesion.Http.Antiforgery, Assimalign.Cohesion.Http.Antiforgery.Tests, Assimalign.Cohesion.Http.Forwarded.Tests, Assimalign.Cohesion.Http.Proxy, … |
| `Assimalign.Cohesion.Web.Server` | 22 | Assimalign.Cohesion.Web.Antiforgery, Assimalign.Cohesion.Web.Authentication.Bearer, Assimalign.Cohesion.Web.Authentication.Certificate, Assimalign.Cohesion.Web.Authentication.Cookie, … |
| `Assimalign.Cohesion.Http.Connections` | 21 | Assimalign.Cohesion.Connections.NamedPipes.Tests, Assimalign.Cohesion.Connections.Tcp.Tests, Assimalign.Cohesion.Http.Connections.Examples.Http1, Assimalign.Cohesion.Http.Connections.Examples.Http2, … |
| `Assimalign.Cohesion.Database` | 20 | Assimalign.Cohesion.Database.Blob, Assimalign.Cohesion.Database.Blob.Tests, Assimalign.Cohesion.Database.Client.Tests, Assimalign.Cohesion.Database.Documents, … |
| `Assimalign.Cohesion.Database.Protocol` | 19 | Assimalign.Cohesion.Database, Assimalign.Cohesion.Database.Blob, Assimalign.Cohesion.Database.Blob.Client, Assimalign.Cohesion.Database.Blob.Protocol, … |
| `Assimalign.Cohesion.Database.Sql` | 17 | Assimalign.Cohesion.Database.Client.Tests, Assimalign.Cohesion.Database.Hosting.Tests, Assimalign.Cohesion.Database.Sql.AotSample, Assimalign.Cohesion.Database.Sql.Benchmarks, … |
| `Assimalign.Cohesion.FileSystem` | 17 | Assimalign.Cohesion.Configuration.FileSystem, Assimalign.Cohesion.Configuration.FileSystem.Tests, Assimalign.Cohesion.Configuration.Ini.Tests, Assimalign.Cohesion.Configuration.Json.Tests, … |
| `Assimalign.Cohesion.Connections.Security` | 15 | Assimalign.Cohesion.Amqp.Connections.Tests, Assimalign.Cohesion.Connections.Security.Tests, Assimalign.Cohesion.Database.Client.Tests, Assimalign.Cohesion.Database.Sql.Tests, … |
| `Assimalign.Cohesion.Database.Graph` | 14 | Assimalign.Cohesion.Database.Graph.AotSample, Assimalign.Cohesion.Database.Graph.Client.Tests, Assimalign.Cohesion.Database.Graph.Orm.AotSample, Assimalign.Cohesion.Database.Graph.Orm.Tests, … |
| `Assimalign.Cohesion.Database.Documents` | 13 | Assimalign.Cohesion.Database.Documents.AotSample, Assimalign.Cohesion.Database.Documents.Client.Tests, Assimalign.Cohesion.Database.Documents.Orm.AotSample, Assimalign.Cohesion.Database.Documents.Orm.Tests, … |
| `Assimalign.Cohesion.Web.Authentication` | 13 | Assimalign.Cohesion.IntegrationCheck, Assimalign.Cohesion.Web.AotGuard, Assimalign.Cohesion.Web.Authentication.Bearer, Assimalign.Cohesion.Web.Authentication.Certificate, … |
| `Assimalign.Cohesion.Configuration` | 12 | Assimalign.Cohesion.Configuration.CommandLine, Assimalign.Cohesion.Configuration.EnvironmentVariables, Assimalign.Cohesion.Configuration.FileSystem, Assimalign.Cohesion.Configuration.FileSystem.Tests, … |

## Harnesses

306 test, sample, example, and fixture projects are indexed for fan-in but excluded from the
area graphs above: they consume the shipped assemblies rather than forming part of the product
graph, and the dependency guards exempt them by path.

38 shared-framework producer projects (`Assimalign.Cohesion.<Owner>.Refs` / `.Runtime`) are
likewise indexed but kept out of the area graphs: they are packaging shells whose framework
membership is an item list, not a project reference: App's kernel roots in
`libraries/App/Assimalign.Cohesion.App.props`, and each area's members in
`resources/<Area>/Assimalign.Cohesion.<Area>.Runtime/Directory.Build.props`.

| Kind | Count |
| --- | --- |
| `examples/` | 5 |
| `fixtures/` | 23 |
| `samples/` | 18 |
| `tests/` | 260 |

Samples, which live in the repository-root `samples/` tree:

| Sample | Path | References |
| --- | --- | --- |
| `Assimalign.Cohesion.Amqp.Connections.AotSample` | `libraries/Amqp/Assimalign.Cohesion.Amqp.Connections/samples/Assimalign.Cohesion.Amqp.Connections.AotSample/Assimalign.Cohesion.Amqp.Connections.AotSample.csproj` | `Assimalign.Cohesion.Amqp`<br>`Assimalign.Cohesion.Amqp.Connections`<br>`Assimalign.Cohesion.Connections.Tcp` |
| `Assimalign.Cohesion.Database.Client.AotSample` | `resources/Database/Assimalign.Cohesion.Database.Client/samples/Assimalign.Cohesion.Database.Client.AotSample/Assimalign.Cohesion.Database.Client.AotSample.csproj` | `Assimalign.Cohesion.Connections.InMemory`<br>`Assimalign.Cohesion.Database.Blob.Client`<br>`Assimalign.Cohesion.Database.Documents.Client`<br>`Assimalign.Cohesion.Database.Graph.Client`<br>`Assimalign.Cohesion.Database.KeyValuePair.Client`<br>`Assimalign.Cohesion.Database.Sql.Client` |
| `Assimalign.Cohesion.Database.Documents.AotSample` | `resources/Database/Assimalign.Cohesion.Database.Documents.Client/samples/Assimalign.Cohesion.Database.Documents.AotSample/Assimalign.Cohesion.Database.Documents.AotSample.csproj` | `Assimalign.Cohesion.Connections.InMemory`<br>`Assimalign.Cohesion.Connections.Tcp`<br>`Assimalign.Cohesion.Database.Documents`<br>`Assimalign.Cohesion.Database.Documents.Client` |
| `Assimalign.Cohesion.Database.Documents.Orm.AotSample` | `resources/Database/Assimalign.Cohesion.Database.Documents.Orm/samples/Assimalign.Cohesion.Database.Documents.Orm.AotSample/Assimalign.Cohesion.Database.Documents.Orm.AotSample.csproj` | `Assimalign.Cohesion.Connections.InMemory`<br>`Assimalign.Cohesion.Database.Documents`<br>`Assimalign.Cohesion.Database.Documents.Orm` |
| `Assimalign.Cohesion.Database.Graph.AotSample` | `resources/Database/Assimalign.Cohesion.Database.Graph/samples/Assimalign.Cohesion.Database.Graph.AotSample/Assimalign.Cohesion.Database.Graph.AotSample.csproj` | `Assimalign.Cohesion.Database.Graph`<br>`Assimalign.Cohesion.Database.Graph.Schema.Migrations` |
| `Assimalign.Cohesion.Database.Graph.Orm.AotSample` | `resources/Database/Assimalign.Cohesion.Database.Graph.Orm/samples/Assimalign.Cohesion.Database.Graph.Orm.AotSample/Assimalign.Cohesion.Database.Graph.Orm.AotSample.csproj` | `Assimalign.Cohesion.Connections.InMemory`<br>`Assimalign.Cohesion.Database.Graph`<br>`Assimalign.Cohesion.Database.Graph.Orm` |
| `Assimalign.Cohesion.Database.KeyValuePair.Orm.AotSample` | `resources/Database/Assimalign.Cohesion.Database.KeyValuePair.Orm/samples/Assimalign.Cohesion.Database.KeyValuePair.Orm.AotSample/Assimalign.Cohesion.Database.KeyValuePair.Orm.AotSample.csproj` | `Assimalign.Cohesion.Connections.InMemory`<br>`Assimalign.Cohesion.Database.KeyValuePair`<br>`Assimalign.Cohesion.Database.KeyValuePair.Orm` |
| `Assimalign.Cohesion.Database.Sql.AotSample` | `resources/Database/Assimalign.Cohesion.Database.Sql/samples/Assimalign.Cohesion.Database.Sql.AotSample/Assimalign.Cohesion.Database.Sql.AotSample.csproj` | `Assimalign.Cohesion.Connections.InMemory`<br>`Assimalign.Cohesion.Database.Sql`<br>`Assimalign.Cohesion.Database.Sql.Client`<br>`Assimalign.Cohesion.Database.Sql.Schema.Migrations` |
| `Assimalign.Cohesion.Database.Sql.Benchmarks` | `resources/Database/Assimalign.Cohesion.Database.Sql/samples/Assimalign.Cohesion.Database.Sql.Benchmarks/Assimalign.Cohesion.Database.Sql.Benchmarks.csproj` | `Assimalign.Cohesion.Database.Sql`<br>`Assimalign.Cohesion.Database.Sql.Schema.Migrations` |
| `Assimalign.Cohesion.Database.Sql.Orm.AotSample` | `resources/Database/Assimalign.Cohesion.Database.Sql.Orm/samples/Assimalign.Cohesion.Database.Sql.Orm.AotSample/Assimalign.Cohesion.Database.Sql.Orm.AotSample.csproj` | `Assimalign.Cohesion.Connections.InMemory`<br>`Assimalign.Cohesion.Database.Sql`<br>`Assimalign.Cohesion.Database.Sql.Orm` |
| `Assimalign.Cohesion.Database.Tcp.AotSample` | `resources/Database/Assimalign.Cohesion.Database.Tcp/samples/Assimalign.Cohesion.Database.Tcp.AotSample/Assimalign.Cohesion.Database.Tcp.AotSample.csproj` | `Assimalign.Cohesion.Connections.Security`<br>`Assimalign.Cohesion.Connections.Tcp`<br>`Assimalign.Cohesion.Database.Blob`<br>`Assimalign.Cohesion.Database.Documents`<br>`Assimalign.Cohesion.Database.Graph`<br>`Assimalign.Cohesion.Database.Hosting`<br>`Assimalign.Cohesion.Database.KeyValuePair`<br>`Assimalign.Cohesion.Database.Sql`<br>`Assimalign.Cohesion.Database.Tcp` |
| `Assimalign.Cohesion.Database.Types.Spatial.AotSample` | `resources/Database/Assimalign.Cohesion.Database.Types.Spatial/samples/Assimalign.Cohesion.Database.Types.Spatial.AotSample/Assimalign.Cohesion.Database.Types.Spatial.AotSample.csproj` | `Assimalign.Cohesion.Database.Types.Spatial` |
| `Assimalign.Cohesion.Database.Types.Text.AotSample` | `resources/Database/Assimalign.Cohesion.Database.Types.Text/samples/Assimalign.Cohesion.Database.Types.Text.AotSample/Assimalign.Cohesion.Database.Types.Text.AotSample.csproj` | `Assimalign.Cohesion.Database.Types.Text` |
| `Assimalign.Cohesion.IdentityModel.AotSample` | `libraries/IdentityModel/Assimalign.Cohesion.IdentityModel/samples/Assimalign.Cohesion.IdentityModel.AotSample/Assimalign.Cohesion.IdentityModel.AotSample.csproj` | `Assimalign.Cohesion.IdentityModel`<br>`Assimalign.Cohesion.IdentityModel.Protocols`<br>`Assimalign.Cohesion.IdentityModel.Protocols.OpenIdConnect`<br>`Assimalign.Cohesion.IdentityModel.Protocols.Saml`<br>`Assimalign.Cohesion.IdentityModel.Token`<br>`Assimalign.Cohesion.IdentityModel.Token.JsonWebToken`<br>`Assimalign.Cohesion.IdentityModel.Token.Saml` |
| `Assimalign.Cohesion.JsonSchema.AotSample` | `libraries/JsonSchema/Assimalign.Cohesion.JsonSchema/samples/Assimalign.Cohesion.JsonSchema.AotSample/Assimalign.Cohesion.JsonSchema.AotSample.csproj` | `Assimalign.Cohesion.JsonSchema`<br>`Assimalign.Cohesion.JsonSchema.Generation` |
| `Assimalign.Cohesion.ObjectMapping.AotSample` | `libraries/ObjectMapping/Assimalign.Cohesion.ObjectMapping/samples/Assimalign.Cohesion.ObjectMapping.AotSample/Assimalign.Cohesion.ObjectMapping.AotSample.csproj` | `Assimalign.Cohesion.ObjectMapping` |
| `Assimalign.Cohesion.Orm.AotSample` | `libraries/Orm/Assimalign.Cohesion.Orm/samples/Assimalign.Cohesion.Orm.AotSample/Assimalign.Cohesion.Orm.AotSample.csproj` | `Assimalign.Cohesion.Database.Documents.Orm`<br>`Assimalign.Cohesion.Database.Graph.Orm`<br>`Assimalign.Cohesion.Database.KeyValuePair.Orm`<br>`Assimalign.Cohesion.Database.Sql.Orm` |
| `Assimalign.Cohesion.Web.AotGuard` | `resources/Web/Assimalign.Cohesion.Web.Hosting/samples/Assimalign.Cohesion.Web.AotGuard/Assimalign.Cohesion.Web.AotGuard.csproj` | `Assimalign.Cohesion.Web`<br>`Assimalign.Cohesion.Web.Antiforgery`<br>`Assimalign.Cohesion.Web.Api`<br>`Assimalign.Cohesion.Web.Authentication`<br>`Assimalign.Cohesion.Web.Authentication.Bearer`<br>`Assimalign.Cohesion.Web.Authentication.Cookie`<br>`Assimalign.Cohesion.Web.Authorization`<br>`Assimalign.Cohesion.Web.Compression`<br>`Assimalign.Cohesion.Web.CookiePolicy`<br>`Assimalign.Cohesion.Web.Cors`<br>`Assimalign.Cohesion.Web.ErrorHandling`<br>`Assimalign.Cohesion.Web.Hosting`<br>`Assimalign.Cohesion.Web.OpenApi`<br>`Assimalign.Cohesion.Web.RateLimiting`<br>`Assimalign.Cohesion.Web.RequestTimeouts`<br>`Assimalign.Cohesion.Web.Rewrite`<br>`Assimalign.Cohesion.Web.Routing`<br>`Assimalign.Cohesion.Web.SecurityHeaders`<br>`Assimalign.Cohesion.Web.Serialization`<br>`Assimalign.Cohesion.Web.StaticFiles`<br>`Assimalign.Cohesion.Web.Validation`<br>`Assimalign.Cohesion.Web.WebSockets` |

